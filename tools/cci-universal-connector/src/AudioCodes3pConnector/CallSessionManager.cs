using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AudioCodes3pConnector.Rtp;
using AudioCodes3pConnector.Sip;
using SIPSorcery.SIP;

namespace AudioCodes3pConnector;

/// <summary>
/// Creates, tracks, and tears down <see cref="CallSession"/> instances.
/// Acts as the bridge between the <see cref="SipServer"/> event callbacks
/// and the per-call lifecycle.
/// </summary>
internal sealed class CallSessionManager : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, CallSession> _sessions = new();
    private readonly ConnectorOptions        _opts;
    private readonly RtpPortAllocator        _portAlloc;
    private readonly ILogger<CallSessionManager> _logger;
    private readonly ILoggerFactory          _loggerFactory;

    public CallSessionManager(
        IOptions<ConnectorOptions> opts,
        RtpPortAllocator portAlloc,
        ILogger<CallSessionManager> logger,
        ILoggerFactory loggerFactory)
    {
        _opts          = opts.Value;
        _portAlloc     = portAlloc;
        _logger        = logger;
        _loggerFactory = loggerFactory;
    }

    // ── Called from SipServer ─────────────────────────────────────────────────

    /// <summary>
    /// Handles an incoming INVITE:
    ///   1. Allocates RTP ports (one per SDP media section).
    ///   2. Creates the <see cref="CallSession"/> and stores it.
    ///   3. Returns the allocated ports so the SDP 200 OK can be built.
    /// </summary>
    /// <param name="callerStreamIndex">
    /// 0-based SDP stream index for the caller (from <see cref="ConnectorOptions.CallerStreamIndex"/>).
    /// Only this stream receives an RTP port; all other SDP streams get port 0 / a=inactive.
    /// </param>
    public CallSession CreateSession(string callId, SdpSession parsedSdp, int callerStreamIndex,
                                     (string ip, int port)? callerRtpTarget = null)
    {
        if (_sessions.TryGetValue(callId, out var existing))
        {
            _logger.LogWarning("Duplicate INVITE for CallId={CallId} – ignoring", callId);
            return existing;
        }

        int mediaCount = parsedSdp.Media.Count;
        if (mediaCount == 0)
            throw new InvalidOperationException("SDP has no media sections.");

        int callerIdx = Math.Clamp(callerStreamIndex, 0, mediaCount - 1);

        // Only the caller stream gets an RTP port; all others stay 0
        // (port 0 in the SDP answer + a=inactive — no pool slot wasted).
        var ports = new int[mediaCount]; // default all to 0
        ports[callerIdx] = _portAlloc.Allocate();
        _logger.LogInformation(
            "Allocated RTP port {Port} for caller stream {Idx} for CallId={CallId}",
            ports[callerIdx], callerIdx, callId);

        var session = new CallSession(
            callId, ports, callerIdx, _opts,
            _loggerFactory.CreateLogger<CallSession>(), _portAlloc,
            callerRtpTarget);

        _sessions[callId] = session;
        return session;
    }

    /// <summary>
    /// Called when the SBC sends ACK.  Starts the RTP receivers and connects
    /// to the Universal Connector.
    /// </summary>
    public async Task OnAckAsync(SIPRequest ack, SdpSession parsedSdp, CancellationToken ct = default)
    {
        string callId = ack.Header.CallId;
        if (!_sessions.TryGetValue(callId, out var session))
        {
            _logger.LogWarning("ACK for unknown CallId={CallId}", callId);
            return;
        }

        try
        {
            await session.StartAsync(ack, parsedSdp, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start session for CallId={CallId}", callId);
            await RemoveAndStopAsync(callId, "error");
        }
    }

    public bool HasSession(string callId) => _sessions.ContainsKey(callId);

    public IReadOnlyList<int>? GetSessionPorts(string callId)
        => _sessions.TryGetValue(callId, out var s) ? s.AllocatedPorts : null;

    public async Task OnReInviteAsync(string callId, SdpSession newSdp)
    {
        if (_sessions.TryGetValue(callId, out var session))
            await session.OnReInviteAsync(newSdp);
        else
            _logger.LogWarning("Re-INVITE for unknown CallId={CallId}", callId);
    }

    /// <summary>Called when the SBC sends BYE.</summary>
    public async Task OnByeAsync(string callId)
    {
        await RemoveAndStopAsync(callId, "normal");
    }

    /// <summary>Called when the SBC sends CANCEL (before ACK).</summary>
    public async Task OnCancelAsync(string callId)
    {
        await RemoveAndStopAsync(callId, "normal");
    }

    // ── IAsyncDisposable ──────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        foreach (var (id, session) in _sessions)
        {
            try { await session.StopAsync("normal"); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error stopping session {Id}", id); }
        }
        _sessions.Clear();
    }

    // ── Private ───────────────────────────────────────────────────────────────

    private async Task RemoveAndStopAsync(string callId, string reason)
    {
        if (_sessions.TryRemove(callId, out var session))
        {
            try { await session.StopAsync(reason); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error stopping session for CallId={CallId}", callId);
            }
        }
        else
        {
            _logger.LogDebug("No active session found for CallId={CallId}", callId);
        }
    }
}
