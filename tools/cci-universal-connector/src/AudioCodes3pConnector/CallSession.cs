using AudioCodes3pConnector.Universal;
using AudioCodes3pConnector.Rtp;
using AudioCodes3pConnector.Sip;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SIPSorcery.SIP;

namespace AudioCodes3pConnector;

/// <summary>
/// Represents one active call.  Owns the <see cref="RtpReceiver"/> instances
/// and the <see cref="UniversalServiceClient"/>.
///
/// Lifecycle:
///   1. Created on SIP INVITE (before 200 OK is sent).
///   2. Started once the SBC ACK arrives.
///   3. Stopped on SIP BYE or on error.
/// </summary>
internal sealed class CallSession : IAsyncDisposable
{
    // ── Identity ──────────────────────────────────────────────────────────────
    public string CallId    { get; }
    public string SessionId => _universal.SessionId;

    // ── Injected ──────────────────────────────────────────────────────────────
    private readonly ConnectorOptions        _opts;
    private readonly ILogger<CallSession>    _logger;
    private readonly RtpPortAllocator        _portAlloc;

    // ── Per-call resources ────────────────────────────────────────────────────
    private readonly int[]                    _allocatedPorts;  // one per SDP media section
    private readonly int                      _callerStreamIndex;
    private readonly (string ip, int port)?   _callerRtpTarget; // active mode only
    private RtpReceiver[]                     _receivers = [];
    private volatile RtpSender?               _rtpSender;       // active mode only
    private Channel<byte[]>?                  _ttsQueue;        // active mode only
    private volatile bool                     _byeRequested;    // prevents double-BYE
    private readonly string _callerSpeakerId = $"{Guid.NewGuid():D}";
    private readonly UniversalServiceClient _universal;
    private volatile string             _contentType = "audio/x-mulaw;rate=8000";

    // ── Active-mode events (ConnectorService subscribes and sends SIP) ────────
    /// <summary>Fired in active mode when the Universal Connector signals call.end.</summary>
    public event Action?           RequestBye;
    /// <summary>Fired in active mode when the Universal Connector signals call.transfer.
    /// First parameter is the desired transfer target URI (may be null — use config fallback).
    /// Second parameter is all output variables from the event (for UUI attachment).</summary>
    public event Action<string?, Dictionary<string, string>?>? RequestTransfer;

    // Inactivity watchdog
    private readonly CancellationTokenSource _cts = new();
    private Task?                             _watchdog;
    private IDisposable?                      _logScope;

    // Pre-computed silence frames (one allocation per call, reused every 20 ms by the silence loop)
    // pcmu: 0x7F = µ-law encoded zero.  pcma: 0xD5 = A-law encoded zero.  pcm*: all-zero bytes.
    private static byte[] BuildSilenceFrame(string audioFormat) =>
        audioFormat.ToLowerInvariant() switch
        {
            "pcma"   => Enumerable.Repeat((byte)0xD5, 160).ToArray(),
            "pcm16k" => new byte[640],
            "pcm24k" => new byte[960],
            _        => Enumerable.Repeat((byte)0x7F, 160).ToArray(),  // pcmu default
        };

    private volatile byte[] _silenceFrame = [];

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long>
        _lastRealAudioMs = new();

    // Per-speaker counters for audio forwarded to CCAI; reset every stats interval.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int>  _audioChunksSent = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _audioBytesSent  = new();

    // Counters for TTS received from CCAI; reset every stats interval.
    private int  _ttsChunksReceived;
    private long _ttsBytesReceived;

    // Per-speaker counters for silence injected to CCAI; reset every stats interval.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int>  _silenceChunksSent = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _silenceBytesSent  = new();

    public CallSession(
        string callId,
        int[]  allocatedPorts,
        int    callerStreamIndex,
        ConnectorOptions opts,
        ILogger<CallSession> logger,
        RtpPortAllocator portAlloc,
        (string ip, int port)? callerRtpTarget = null)
    {
        CallId             = callId;
        _allocatedPorts    = allocatedPorts;
        _callerStreamIndex = callerStreamIndex;
        _opts              = opts;
        _logger            = logger;
        _portAlloc         = portAlloc;
        _universal         = new UniversalServiceClient(opts, logger);
        _callerRtpTarget   = callerRtpTarget;
        // Sender is created in StartAsync after receivers, so it can share their socket
    }

    // ── Allocated RTP ports (exposed so SdpHelper can use them) ──────────────
    public IReadOnlyList<int> AllocatedPorts => _allocatedPorts;

    // ── Start (called after SBC sends ACK) ───────────────────────────────────

    public async Task StartAsync(
        SIPRequest           invite,
        SdpSession           parsedSdp,
        CancellationToken    ct)
    {
        // Open an MDC-style scope that flows into every log line for this call —
        // both on this thread and in all background tasks started below (they capture
        // the ExecutionContext, which includes AsyncLocal scope values).
        _logScope = _logger.BeginScope(
            "SipCallId={SipCallId} CcaiSessionId={CcaiSessionId}", CallId, SessionId);

        _logger.LogInformation("Starting call session CallId={CallId}", CallId);

        // ── 1. Build context variables from SIP headers + config ─────────────
        var ctx = BuildContextVariables(invite);

        // ── 2. Connect to Universal Connector and open session ───────────────────
        await _universal.ConnectAsync(ct);

        // Wire session.opened to a TCS so we wait before starting RTP
        var sessionOpenedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _universal.SessionOpened += v =>
        {
            _logger.LogInformation("Universal Connector session opened (sessionId={Id})", v.SessionId);
            sessionOpenedTcs.TrySetResult();
        };

        _universal.RequestUpdate  += v => _logger.LogInformation(
            "Request update: state={State}", v.State);
        _universal.SpeechTranscript += v => _logger.LogInformation(
            "Transcript [{Origin}]: {Text}", v.Origin, v.Text);
        _universal.CallTransfer   += v => OnCallTransfer(v);
        _universal.CallEnd        += v => OnCallEnd(v);

        _universal.DialogFailed   += v => _logger.LogWarning(
            "Dialog failed: {Reason} – {Message}", v.Reason, v.Message);
        _universal.Error          += v => _logger.LogError(
            "Universal Connector error: {Code} – {Message}", v.Code, v.Message);
        _universal.SessionClosed  += () =>
        {
            _logger.LogInformation("Universal Connector session closed for CallId={CallId}", CallId);
            if (!_cts.IsCancellationRequested)
            {
                _ = _cts.CancelAsync();
                // If the Universal Connector closed without a prior call.end
                // (e.g. server restart, network drop), send BYE so the caller is not
                // left in a dead call.
                if (!_byeRequested)
                {
                    _byeRequested = true;
                    _logger.LogWarning(
                        "Universal Connector session closed unexpectedly — sending BYE for CallId={CallId}", CallId);
                    RequestBye?.Invoke();
                }
            }
        };

        await _universal.SendSessionOpenAsync(_opts.AudioFormat, ctx, ct);

        // Wait for session.opened before sending audio (spec §7)
        using var openTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        openTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await sessionOpenedTcs.Task.WaitAsync(openTimeout.Token);
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("Timed out waiting for session.opened from Universal Connector");
        }

        // ── 3. Start RTP receivers ────────────────────────────────────────────
        // Only the caller stream is active; all other SDP streams were rejected with
        // port 0 / a=inactive in the SDP answer and have no socket.
        _contentType  = _opts.AudioFormat.ToLowerInvariant() switch
        {
            "pcma"   => "audio/x-alaw;rate=8000",
            "pcm16k" => "audio/L16;rate=16000;channels=1",
            "pcm24k" => "audio/L16;rate=24000;channels=1",
            _        => "audio/x-mulaw;rate=8000",
        };
        _silenceFrame = BuildSilenceFrame(_opts.AudioFormat);

        // One silence-insertion loop per active inbound speaker.
        // Sends a silence frame whenever real RTP has not arrived for 1 s, keeping the
        // Universal Connector audio-liveness watchdog alive during hold/mute.
        // Started after _silenceFrame is initialised so the loop captures the correct bytes.
        _ = Task.Run(() => InboundSilenceLoopAsync(_callerSpeakerId, _cts.Token), _cts.Token);

        var activeReceivers = new List<RtpReceiver>();
        for (int i = 0; i < _allocatedPorts.Length; i++)
        {
            if (_allocatedPorts[i] == 0) continue; // inactive stream — no socket needed

            var recv = new RtpReceiver(_allocatedPorts[i], i, _logger);
            recv.PacketReceived += OnRtpPacketReceived;
            recv.StreamEnded    += streamIdx => _logger.LogDebug(
                "RTP stream {Idx} ended for CallId={CallId}", streamIdx, CallId);
            recv.Start();
            activeReceivers.Add(recv);
        }
        _receivers = [.. activeReceivers];

        // ── Active mode: create RTP sender sharing the caller receiver's socket ──
        // Must be done AFTER receivers are created so we can reuse their socket.
        // Sharing the socket means our packets leave from port 20000 (the receiver's
        // bound port). The SBC uses symmetric RTP: it sees our traffic from port 20000
        // and sends its RTP back to port 20000 — which the receiver is already listening on.
        if (_callerRtpTarget.HasValue)
        {
            var callerRecv = activeReceivers.FirstOrDefault(r => r.StreamIndex == _callerStreamIndex);
            if (callerRecv != null)
                _rtpSender = new RtpSender(
                    callerRecv.UdpSocket,
                    _callerRtpTarget.Value.ip,
                    _callerRtpTarget.Value.port);
        }

        // Active mode: unified 20 ms audio output loop — sends TTS frames if
        // queued, silence otherwise.  This guarantees exactly one packet per
        // 20 ms slot; burst sending from large TTS payloads is avoided.
        if (_rtpSender != null)
        {
            _logger.LogInformation(
                "Active mode RTP sender target: {Ip}:{Port} for CallId={CallId}",
                _rtpSender.TargetIp, _rtpSender.TargetPort, CallId);

            // 250-slot bounded queue ≈ 5 seconds of audio; oldest frames are
            // dropped if the AI agent produces audio faster than real-time.
            int ttsFrameSize = _opts.AudioFormat.ToLowerInvariant() == "pcm16k" ? 640 : 160;
            _ttsQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(250)
            {
                FullMode = BoundedChannelFullMode.DropOldest
            });
            _universal.TtsChunkReceived += (payload, contentType) =>
            {
                Interlocked.Increment(ref _ttsChunksReceived);
                Interlocked.Add(ref _ttsBytesReceived, payload.Length);
                for (int offset = 0; offset < payload.Length; offset += ttsFrameSize)
                {
                    int len = Math.Min(ttsFrameSize, payload.Length - offset);
                    _ttsQueue.Writer.TryWrite(payload[offset..(offset + len)]);
                }
            };

            _ = Task.Run(() => AudioOutputLoopAsync(_cts.Token), _cts.Token);
        }

        _logger.LogInformation(
            "Started {Count} RTP receiver(s) for CallId={CallId}",
            _receivers.Length, CallId);

        // Periodic log of how many audio frames were forwarded to CCAI per speaker.
        _ = Task.Run(() => AudioForwardingStatsLoopAsync(_cts.Token), _cts.Token);

        // ── 4. Inactivity watchdog ────────────────────────────────────────────
        _watchdog = WatchdogAsync(_cts.Token);
    }

    // ── Stop (called on BYE or error) ─────────────────────────────────────────

    public async Task StopAsync(string closeReason = "normal")
    {
        _logger.LogInformation("Stopping call session CallId={CallId}", CallId);
        await _cts.CancelAsync();

        if (_universal.ShouldSendSessionClose)
        {
            try { await _universal.SendSessionCloseAsync(closeReason); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error sending session.close"); }
        }

        await DisposeAsync();
    }

    // ── IAsyncDisposable ──────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        _logScope?.Dispose();

        if (_rtpSender != null) await _rtpSender.DisposeAsync();

        foreach (var r in _receivers)
            await r.DisposeAsync();

        await _universal.DisposeAsync();

        // Only release ports that were actually allocated (port 0 = inactive, never allocated)
        foreach (int p in _allocatedPorts.Where(p => p > 0))
            _portAlloc.Release(p);

        if (_watchdog != null)
        {
            try { await _watchdog.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { /* ignore */ }
        }

        _cts.Dispose();
    }

    // ── Private ───────────────────────────────────────────────────────────────

    private async void OnRtpPacketReceived(int streamIndex, RtpPacket packet)
    {
        try
        {
            // RFC 2833/4733 telephone-event (PT=101): decode and send as a dtmf command.
            // DTMF must NOT be forwarded as audio — the binary telephone-event payload
            // is not PCM audio and would corrupt the speech stream.
            // Only the caller stream is active; all packets belong to the caller.
            string speaker = _callerSpeakerId;

            if (packet.PayloadType == RtpPacket.TelephoneEventPayloadType)
            {
                var digit = RtpPacket.TryDecodeDtmfDigit(packet.Payload);
                if (digit != null)
                {
                    _logger.LogDebug("DTMF from={Speaker}", speaker);
                    await _universal.SendDtmfAsync(digit, speaker, _cts.Token);
                }
                return; // never forward telephone-event bytes as audio
            }
            await _universal.SendMediaChunkAsync(packet.Payload, _contentType, speaker, _cts.Token);
            _lastRealAudioMs[speaker] = Environment.TickCount64;
            _audioChunksSent.AddOrUpdate(speaker, 1, (_, n) => n + 1);
            _audioBytesSent.AddOrUpdate(speaker, packet.Payload.Length, (_, b) => b + packet.Payload.Length);
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling RTP packet (PT={PT} stream={Stream}) for CallId={CallId}",
                packet.PayloadType, streamIndex, CallId);
        }
    }

    private async Task WatchdogAsync(CancellationToken ct)
    {
        var firstPacketDeadline   = TimeSpan.FromMilliseconds(_opts.RtpFirstPacketTimeoutMs);
        var inactivityTimeout     = TimeSpan.FromMilliseconds(_opts.RtpInactivityTimeoutMs);
        var startedAt             = DateTimeOffset.UtcNow;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(5_000, ct).ContinueWith(_ => { });
            if (ct.IsCancellationRequested) break;

            DateTimeOffset lastActivity = DateTimeOffset.MinValue;
            foreach (var r in _receivers)
                if (r.LastPacketAt > lastActivity)
                    lastActivity = r.LastPacketAt;

            if (lastActivity == DateTimeOffset.MinValue)
            {
                // No packets received yet
                if (DateTimeOffset.UtcNow - startedAt > firstPacketDeadline)
                {
                    _logger.LogWarning(
                        "No RTP received within {Timeout}s for CallId={CallId} – terminating",
                        firstPacketDeadline.TotalSeconds, CallId);
                    break;
                }
            }
            else if (DateTimeOffset.UtcNow - lastActivity > inactivityTimeout)
            {
                _logger.LogWarning(
                    "RTP inactivity for {Timeout}s on CallId={CallId} – terminating",
                    inactivityTimeout.TotalSeconds, CallId);
                break;
            }
        }
    }

    private Dictionary<string, string> BuildContextVariables(SIPRequest invite)
    {
        var ctx = new Dictionary<string, string>(_opts.StaticContextVariables,
                                                  StringComparer.OrdinalIgnoreCase);

        // Extract ANI / DNIS from SIP From/To using the keys the Universal Connector expects
        ctx["ani"]  = invite.Header.From?.FromURI?.ToString() ?? "";
        ctx["dnis"] = invite.Header.To?.ToURI?.ToString()     ?? "";
        ctx["callId"] = CallId;

        // Map configured SIP headers to context variables
        foreach (var (headerName, contextKey) in _opts.SipHeaderContextMapping)
        {
            var val = invite.Header.UnknownHeaders
                           .FirstOrDefault(h => h.StartsWith(headerName + ":",
                               StringComparison.OrdinalIgnoreCase));
            if (val != null)
            {
                int colonIdx = val.IndexOf(':');
                if (colonIdx >= 0)
                    ctx[contextKey] = val[(colonIdx + 1)..].Trim();
            }
        }

        return ctx;
    }

    /// <summary>
    /// Unified 20 ms RTP output loop for active mode.
    /// Each tick dequeues one pre-split TTS frame if available, otherwise sends
    /// a silence frame.  Because every frame is sent on a PeriodicTimer tick,
    /// the SBC receives exactly one 20 ms packet per slot — no bursts.
    /// </summary>
    private async Task AudioOutputLoopAsync(CancellationToken ct)
    {
        _logger.LogDebug("RTP audio output loop started for CallId={CallId}", CallId);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (_rtpSender == null) continue;
            byte[] frame = (_ttsQueue != null && _ttsQueue.Reader.TryRead(out var tts))
                ? tts
                : _silenceFrame;
            try   { await _rtpSender.SendAsync(frame, ct: ct); }
            catch (OperationCanceledException) { break; }
            catch { /* transient network error — keep going */ }
        }
        _logger.LogDebug("RTP audio output loop stopped for CallId={CallId}", CallId);
    }

    private async Task AudioForwardingStatsLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct))
        {
            // Me → CCAI: inbound audio forwarded from SBC per speaker
            foreach (var (speakerId, count) in _audioChunksSent)
            {
                long bytes         = _audioBytesSent.TryRemove(speakerId, out var b) ? b : 0;
                long bytesPerFrame = count > 0 ? bytes / count : 0;
                if (_audioChunksSent.TryUpdate(speakerId, 0, count) && count > 0)
                    _logger.LogDebug(
                        "[Me → CCAI] forwarded {Count} frames × {BytesPerFrame} bytes/frame = {Bytes} bytes ({Speaker}) in last 1s",
                        count, bytesPerFrame, bytes, speakerId);
            }

            // Me → CCAI: silence injected per speaker (shown when real RTP is absent)
            foreach (var (speakerId, count) in _silenceChunksSent)
            {
                long bytes         = _silenceBytesSent.TryRemove(speakerId, out var b) ? b : 0;
                long bytesPerFrame = count > 0 ? bytes / count : 0;
                if (_silenceChunksSent.TryUpdate(speakerId, 0, count) && count > 0)
                    _logger.LogDebug(
                        "[Me → CCAI] injected {Count} silence frames × {BytesPerFrame} bytes/frame = {Bytes} bytes ({Speaker}) in last 1s",
                        count, bytesPerFrame, bytes, speakerId);
            }

            // CCAI → Me: TTS media.chunk packets received from CCAI
            int  ttsCount        = Interlocked.Exchange(ref _ttsChunksReceived, 0);
            long ttsBytes        = Interlocked.Exchange(ref _ttsBytesReceived, 0);
            long bytesPerPacket  = ttsCount > 0 ? ttsBytes / ttsCount : 0;
            if (ttsCount > 0)
                _logger.LogDebug(
                    "[CCAI → Me] received {Count} TTS packets × {BytesPerPacket} bytes/packet = {Bytes} bytes in last 1s",
                    ttsCount, bytesPerPacket, ttsBytes);
        }
    }

    private async Task InboundSilenceLoopAsync(string speakerId, CancellationToken ct)
    {
        var  silence       = _silenceFrame;
        bool inSilence     = false;
        long framesInjected = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (!_lastRealAudioMs.TryGetValue(speakerId, out long lastMs)) continue;
            if (Environment.TickCount64 - lastMs < 1_000)
            {
                if (inSilence)
                {
                    double durationMs = framesInjected * 20;
                    long   totalBytes = framesInjected * silence.Length;
                    _logger.LogDebug(
                        "Inbound silence injection ended for speaker {Speaker} — " +
                        "injected {Frames} frames ({DurationMs:F0} ms / {TotalBytes} bytes) before real RTP resumed",
                        speakerId, framesInjected, durationMs, totalBytes);
                    inSilence      = false;
                    framesInjected = 0;
                }
                continue;
            }

            if (!inSilence)
            {
                // Log once when silence injection starts (not every 20 ms frame)
                _logger.LogDebug(
                    "Inbound silence injection started for speaker {Speaker} " +
                    "({Bytes} bytes/{Format} per frame) — no real RTP for ≥1 s",
                    speakerId, silence.Length, _opts.AudioFormat);
                inSilence = true;
            }

            try
            {
                await _universal.SendMediaChunkAsync(silence, _contentType, speakerId, ct);
                framesInjected++;
                _silenceChunksSent.AddOrUpdate(speakerId, 1, (_, n) => n + 1);
                _silenceBytesSent.AddOrUpdate(speakerId, silence.Length, (_, b) => b + silence.Length);
            }
            catch (OperationCanceledException) { break; }
            catch { /* session closing */ }
        }
    }

    /// <summary>
    /// Called when the SBC sends a re-INVITE (hold, resume, or RTP endpoint change).
    /// Logs the direction change and updates the active-mode RTP sender if the
    /// caller's endpoint changed.
    /// </summary>
    public async Task OnReInviteAsync(SdpSession newSdp)
    {
        for (int i = 0; i < newSdp.Media.Count; i++)
        {
            string direction = newSdp.Media[i].GetDirection();
            bool onHold      = direction is "inactive" or "recvonly";
            _logger.LogInformation(
                "Re-INVITE: stream {Idx} direction={Dir}{Hold} for CallId={CallId}",
                i, direction, onHold ? " [hold]" : "", CallId);
        }

        if (_rtpSender == null || _callerStreamIndex >= newSdp.Media.Count)
            return;

        var callerMedia = newSdp.Media[_callerStreamIndex];
        string? newIp   = newSdp.GetConnectionFor(callerMedia);
        int     newPort = callerMedia.Port;

        if (!string.IsNullOrEmpty(newIp) && newPort > 0
            && (newIp != _rtpSender.TargetIp || newPort != _rtpSender.TargetPort))
        {
            _logger.LogInformation(
                "Re-INVITE: active-mode RTP target {OldIp}:{OldPort} → {NewIp}:{NewPort} for CallId={CallId}",
                _rtpSender.TargetIp, _rtpSender.TargetPort, newIp, newPort, CallId);
            await _rtpSender.UpdateTargetAsync(newIp, newPort);
        }
    }

    private void OnCallTransfer(CallVariablesValue value)
    {
        string? target = null;
        value.ContextVariables?.TryGetValue("transferDestination", out target);

        _logger.LogInformation(
            "Call transfer requested. Target={Target} Variables={Vars}",
            target ?? "(from config)",
            value.ContextVariables == null ? "(none)"
            : string.Join(", ", value.ContextVariables.Select(kv => $"{kv.Key}={kv.Value}")));

        // Prevent SessionClosed from also firing BYE — the SBC will BYE us once the
        // transfer completes, we should not race it with our own BYE.
        _byeRequested = true;
        RequestTransfer?.Invoke(target, value.ToFlatDictionary());
    }

    private void OnCallEnd(CallVariablesValue value)
    {
        _logger.LogInformation("Call end signalled by Universal Connector. Output variables: {Vars}",
            value.ContextVariables == null ? "(none)"
            : string.Join(", ", value.ContextVariables.Select(kv => $"{kv.Key}={kv.Value}")));

        _byeRequested = true;
        RequestBye?.Invoke();
    }
}
