using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Client;

namespace AudioCodes3pConnector.Universal;

/// <summary>
/// WebSocket client for the Universal Connector service.
///
/// Protocol (Activity Protocol):
///   We SEND   → commands: session.open, media.chunk, session.close
///   We RECEIVE → events:  session.opened, request.update, call.transfer,
///                          call.end, dialog.failed, error, speech.transcript,
///                          media.chunk (TTS outbound), session.closed
/// </summary>
internal sealed class UniversalServiceClient : IAsyncDisposable
{
    // ── Serialiser options shared across the instance ─────────────────────────
    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly ConnectorOptions     _opts;
    private readonly ILogger              _logger;
    private readonly string               _sessionId;
    private string                        _requestId;
    private volatile ClientWebSocket?     _ws;
    private readonly CancellationTokenSource _cts = new();
    private Task?                         _receiveLoop;

    // ── Event callbacks ───────────────────────────────────────────────────────
    /// <summary>Fired when the server confirms the session is open.</summary>
    public event Action<SessionOpenedValue>? SessionOpened;
    /// <summary>Fired when the server sends a request.update event.</summary>
    public event Action<RequestUpdateValue>? RequestUpdate;
    /// <summary>Fired when the server sends a call.transfer event.</summary>
    public event Action<CallVariablesValue>? CallTransfer;
    /// <summary>Fired when the server sends a call.end event.</summary>
    public event Action<CallVariablesValue>? CallEnd;
    /// <summary>Fired when the server sends a dialog.failed event.</summary>
    public event Action<DialogFailedValue>?  DialogFailed;
    /// <summary>Fired when the server sends an error event.</summary>
    public event Action<ErrorValue>?         Error;
    /// <summary>Fired when the server sends a speech.transcript event.</summary>
    public event Action<SpeechTranscriptValue>? SpeechTranscript;
    /// <summary>Fired when the session is closed by the server.</summary>
    public event Action?                     SessionClosed;

    /// <summary>
    /// Fired when the Universal Connector sends a <c>media.chunk</c> event (TTS AI agent audio).
    /// Active mode: forward the payload as RTP to the caller.
    /// Parameters: (base64-decoded payload, contentType)
    /// </summary>
    public event Action<byte[], string>?     TtsChunkReceived;

    public UniversalServiceClient(ConnectorOptions opts, ILogger logger)
    {
        _opts      = opts;
        _logger    = logger;
        _sessionId = Guid.NewGuid().ToString();
        _requestId = Guid.NewGuid().ToString();
    }

    public string SessionId => _sessionId;

    // ── Connect ───────────────────────────────────────────────────────────────

    /// <summary>Establishes the WebSocket connection. Must be called before any other method.</summary>
    public async Task ConnectAsync(CancellationToken ct)
    {
        string url = $"{_opts.UniversalServiceBaseUrl.TrimEnd('/')}" +
                     $"{_opts.UniversalServicePath.TrimEnd('/')}/{_opts.OrganizationId}/{_opts.ChannelId}/{_sessionId}";

        _ws = new ClientWebSocket();
        _ws.Options.SetRequestHeader("Request-ID", _requestId);

        if (_opts.Auth.Enabled)
        {
            string token = await AcquireTokenAsync(ct);

            // Never log the bearer token itself — it is a replayable credential. Log only that one was acquired
            // (decode the Authorization header from a network trace if you need to inspect claims on jwt.ms).
            _logger.LogDebug("Acquired Entra token (length={Length})", token.Length);
            _ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        }

        _logger.LogInformation("Connecting to Universal Connector: {Url}", url);
        await _ws.ConnectAsync(new Uri(url), ct);
        _logger.LogInformation("WebSocket connected (sessionId={SessionId})", _sessionId);

        _receiveLoop = ReceiveLoopAsync(_cts.Token);
    }

    // ── Send commands ─────────────────────────────────────────────────────────

    public async Task SendSessionOpenAsync(
        string audioFormat,
        Dictionary<string, string>? contextVariables,
        CancellationToken ct = default)
    {
        _lastAudioFormat      = audioFormat;
        _lastContextVariables = contextVariables;
        var cmd = new
        {
            type  = ActivityTypes.Command,
            id    = Guid.NewGuid().ToString(),
            name  = MessageNames.SessionOpen,
            value = new
            {
                sessionType = "audio",
                audioFormat,
                contextVariables
            }
        };
        await SendJsonAsync(cmd, ct);
        _logger.LogInformation("[CCAI ← Me] session.open (format={Format})", audioFormat);
    }

    /// <param name="speakerId">
    /// Stable UUID v4 identifying the speaker. Generated once per call in <see cref="CallSession"/>
    /// and reused for every frame including across reconnects.
    /// </param>
    public async Task SendMediaChunkAsync(byte[] audioPayload, string contentType,
                                          string speakerId,
                                          CancellationToken ct = default)
    {
        int  seq           = Interlocked.Increment(ref _streamSequence) - 1;
        long samplesPerFrame = SamplesPerFrame;
        long sampleOffset  = _speakerSampleOffsets.AddOrUpdate(
                                 speakerId,
                                 samplesPerFrame,
                                 (_, prev) => prev + samplesPerFrame) - samplesPerFrame;

        var cmd = new
        {
            type  = ActivityTypes.Event,
            id    = Guid.NewGuid().ToString(),
            name  = MessageNames.MediaChunk,
            from  = new { id = speakerId, role = "caller" },
            value = new
            {
                contentType,
                content = Convert.ToBase64String(audioPayload)
            },
            entities = new[]
            {
                new { streamSequence = seq, sampleOffset }
            }
        };
        await SendJsonAsync(cmd, ct);
        _logger.LogTrace("[Me → CCAI] media.chunk speaker={Speaker} seq={Seq} offset={Offset}",
            speakerId, seq, sampleOffset);
    }

    private void ResetStreamSequence() => Interlocked.Exchange(ref _streamSequence, 0);

    public async Task SendDtmfAsync(string digit, string speakerId,
                                    CancellationToken ct = default)
    {
        var cmd = new
        {
            type  = ActivityTypes.Event,
            id    = Guid.NewGuid().ToString(),
            name  = MessageNames.Dtmf,
            from  = new { id = speakerId, role = "caller" },
            value = new { digit }
        };
        await SendJsonAsync(cmd, ct);
        _logger.LogDebug("[CCAI ← Me] dtmf (from={Speaker})", speakerId);
    }

    public async Task SendSessionCloseAsync(string reason = "normal",
                                            CancellationToken ct = default)
    {
        var cmd = new
        {
            type  = ActivityTypes.Command,
            id    = Guid.NewGuid().ToString(),
            name  = MessageNames.SessionClose,
            value = new { reason }
        };
        await SendJsonAsync(cmd, ct);
        _logger.LogInformation("[CCAI ← Me] session.close (reason={Reason})", reason);
    }

    // ── Internal ──────────────────────────────────────────────────────────────

    private int _sessionClosedFired;  // 0 = not fired; 1 = fired (Interlocked)
    private void FireSessionClosed()
    {
        if (Interlocked.Exchange(ref _sessionClosedFired, 1) == 0)
            SessionClosed?.Invoke();
    }

    private volatile bool _serverInitiatedClose;

    public bool ShouldSendSessionClose => !_serverInitiatedClose;

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private int  _streamSequence;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long>
        _speakerSampleOffsets = new();

    private string? _lastAudioFormat;
    private System.Collections.Generic.Dictionary<string, string>? _lastContextVariables;

    private int SamplesPerFrame => _opts.AudioFormat.ToLowerInvariant() switch
    {
        "pcm16k" => 320,
        "pcm24k" => 480,
        _        => 160,
    };

    private async Task SendJsonAsync(object payload, CancellationToken ct)
    {
        // If the session is already being torn down, throw so callers can exit cleanly
        ct.ThrowIfCancellationRequested();

        // Capture locally to avoid a null-dereference race if _ws is replaced by TryReconnectAsync
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open)
        {
            _logger.LogDebug("Cannot send: WebSocket is not open");
            return;
        }

        string json  = JsonSerializer.Serialize(payload);
        byte[] bytes = Encoding.UTF8.GetBytes(json);

        await _sendLock.WaitAsync(ct);
        try
        {
            await ws.SendAsync(new ArraySegment<byte>(bytes),
                               WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool disconnectedUnexpectedly = false;
            try
            {
                var buffer  = new byte[65536];
                var segment = new ArraySegment<byte>(buffer);
                var message = new StringBuilder();

                while (!ct.IsCancellationRequested && _ws?.State == WebSocketState.Open)
                {
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await _ws.ReceiveAsync(segment, ct);

                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            _logger.LogInformation("[CCAI → Me] WebSocket closed (sessionId={Id})", _sessionId);
                            FireSessionClosed();
                            return;
                        }

                        message.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    }
                    while (!result.EndOfMessage);

                    string json = message.ToString();
                    message.Clear();

                    await DispatchEventAsync(json);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (WebSocketException ex) when (
                ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely ||
                ex.Message.Contains("close handshake", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("[CCAI → Me] WebSocket connection closed unexpectedly (sessionId={Id})", _sessionId);
                disconnectedUnexpectedly = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "WebSocket receive loop error (sessionId={Id})", _sessionId);
                disconnectedUnexpectedly = true;
            }

            if (!disconnectedUnexpectedly || _serverInitiatedClose || ct.IsCancellationRequested)
                break;

            bool reconnected = await TryReconnectAsync(ct);
            if (!reconnected) break;
        }

        if (!_cts.IsCancellationRequested)
            await _cts.CancelAsync();

        FireSessionClosed();
    }

    private async Task<bool> TryReconnectAsync(CancellationToken ct)
    {
        if (_serverInitiatedClose || _lastAudioFormat is null) return false;

        int[] delaysMs = [100, 500, 2_000];
        for (int attempt = 0; attempt < delaysMs.Length; attempt++)
        {
            await Task.Delay(delaysMs[attempt], ct).ContinueWith(_ => { });
            if (ct.IsCancellationRequested || _serverInitiatedClose) return false;

            try
            {
                _requestId = Guid.NewGuid().ToString();
                ResetStreamSequence();

                string url = $"{_opts.UniversalServiceBaseUrl.TrimEnd('/')}" +
                             $"{_opts.UniversalServicePath.TrimEnd('/')}/{_opts.OrganizationId}/{_opts.ChannelId}/{_sessionId}";

                _ws?.Dispose();
                _ws = new ClientWebSocket();
                _ws.Options.SetRequestHeader("Request-ID", _requestId);
                if (_opts.Auth.Enabled)
                {
                    string token = await AcquireTokenAsync(ct);
                    _ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");
                }

                _logger.LogInformation("Reconnecting to Universal Connector (attempt {N}): {Url}", attempt + 1, url);
                await _ws.ConnectAsync(new Uri(url), ct);

                await SendSessionOpenAsync(_lastAudioFormat, _lastContextVariables, ct);
                _logger.LogInformation("Reconnected successfully (sessionId={Id})", _sessionId);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Reconnect attempt {N} failed", attempt + 1);
            }
        }
        return false;
    }

    private Task DispatchEventAsync(string json)
    {
        ActivityEnvelope? env;
        try
        {
            env = JsonSerializer.Deserialize<ActivityEnvelope>(json, _jsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to deserialise Universal Connector message");
            return Task.CompletedTask;
        }

        if (env == null) return Task.CompletedTask;

        _logger.LogTrace("[CCAI → Me] {Type} {Name}", env.Type, env.Name);

        try
        {
            switch (env.Name)
            {
                case MessageNames.SessionOpened:
                    var opened = env.Value.Deserialize<SessionOpenedValue>(_jsonOpts);
                    if (opened != null) SessionOpened?.Invoke(opened);
                    break;

                case MessageNames.RequestUpdate:
                    RequestUpdate?.Invoke(env.Value.Deserialize<RequestUpdateValue>(_jsonOpts)!);
                    break;

                case MessageNames.CallTransfer:
                    _serverInitiatedClose = true;
                    CallTransfer?.Invoke(env.Value.Deserialize<CallVariablesValue>(_jsonOpts)
                                         ?? new CallVariablesValue());
                    break;

                case MessageNames.CallEnd:
                    _serverInitiatedClose = true;
                    CallEnd?.Invoke(env.Value.Deserialize<CallVariablesValue>(_jsonOpts)
                                    ?? new CallVariablesValue());
                    break;

                case MessageNames.DialogFailed:
                    _serverInitiatedClose = true;
                    DialogFailed?.Invoke(env.Value.Deserialize<DialogFailedValue>(_jsonOpts)!);
                    break;

                case MessageNames.Error:
                    Error?.Invoke(env.Value.Deserialize<ErrorValue>(_jsonOpts)!);
                    break;

                case MessageNames.SpeechTranscript:
                    SpeechTranscript?.Invoke(env.Value.Deserialize<SpeechTranscriptValue>(_jsonOpts)!);
                    break;

                case MessageNames.SessionClosed:
                    _serverInitiatedClose = true;
                    FireSessionClosed();
                    break;

                case MessageNames.MediaChunk:
                    if (TtsChunkReceived != null)
                    {
                        // Deserialise and fire so active mode can forward to caller via RTP
                        var chunk = env.Value.Deserialize<MediaChunkValue>(_jsonOpts);
                        if (chunk != null && !string.IsNullOrEmpty(chunk.Content))
                        {
                            try
                            {
                                var payload = Convert.FromBase64String(chunk.Content);
                                TtsChunkReceived.Invoke(payload, chunk.ContentType);
                            }
                            catch (FormatException ex)
                            {
                                _logger.LogDebug(ex, "Malformed base64 in media.chunk from Universal Connector — frame dropped");
                            }
                        }
                    }
                    break;

                default:
                    _logger.LogDebug("Unknown event from Universal Connector: {Name}", env.Name);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error dispatching Universal Connector event {Name}", env.Name);
        }

        return Task.CompletedTask;
    }

    // ── Entra auth ────────────────────────────────────────────────────────────

    private async Task<string> AcquireTokenAsync(CancellationToken ct)
    {
        var auth = _opts.Auth;

        if (string.IsNullOrEmpty(auth.TenantId)
         || string.IsNullOrEmpty(auth.ClientId)
         || string.IsNullOrEmpty(auth.Scope))
        {
            throw new InvalidOperationException(
                "Entra auth is enabled but TenantId, ClientId, or Scope is not configured.");
        }

        var builder = ConfidentialClientApplicationBuilder
            .Create(auth.ClientId)
            .WithTenantId(auth.TenantId);

        if (!string.IsNullOrEmpty(auth.ClientSecret))
            builder.WithClientSecret(auth.ClientSecret);
        else if (!string.IsNullOrEmpty(auth.CertificateThumbprint))
            builder.WithCertificate(LoadCertificateByThumbprint(auth.CertificateThumbprint));
        else if (!string.IsNullOrEmpty(auth.CertificatePath))
            builder.WithCertificate(LoadCertificate(auth.CertificatePath));
        else
            throw new InvalidOperationException("One of ClientSecret, CertificateThumbprint, or CertificatePath must be configured.");

        var app    = builder.Build();
        var result = await app.AcquireTokenForClient([auth.Scope]).ExecuteAsync(ct);
        return result.AccessToken;
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2
        LoadCertificate(string path)
    {
        return System.Security.Cryptography.X509Certificates.X509CertificateLoader
                     .LoadPkcs12FromFile(path, password: null);
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2
        LoadCertificateByThumbprint(string thumbprint)
    {
        using var store = new System.Security.Cryptography.X509Certificates.X509Store(
            System.Security.Cryptography.X509Certificates.StoreName.My,
            System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser);
        store.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
        var matches = store.Certificates.Find(
            System.Security.Cryptography.X509Certificates.X509FindType.FindByThumbprint,
            thumbprint, validOnly: false);
        if (matches.Count == 0)
            throw new InvalidOperationException(
                $"Certificate with thumbprint '{thumbprint}' not found in CurrentUser\\My store.");
        return matches[0];
    }

    // ── Dispose ───────────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        if (_receiveLoop != null)
        {
            try { await _receiveLoop.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { /* ignore */ }
        }
        if (_ws != null)
        {
            try
            {
                if (_ws.State == WebSocketState.Open)
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "disposing", default);
            }
            catch { /* ignore */ }
            _ws.Dispose();
        }
        _cts.Dispose();
        _sendLock.Dispose();
    }
}
