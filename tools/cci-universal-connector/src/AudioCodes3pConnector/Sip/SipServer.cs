using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SIPSorcery.SIP;

namespace AudioCodes3pConnector.Sip;

/// <summary>
/// Raw SIP server that supports both TCP and UDP transports, configured via
/// <see cref="ConnectorOptions.SipTransport"/>.  SIPSorcery is used only for
/// message parsing and response building; all I/O is handled directly.
/// </summary>
internal sealed class SipServer : IAsyncDisposable
{
    private readonly ConnectorOptions        _opts;
    private readonly ILogger<SipServer>      _logger;
    private string                           _localAddress = "127.0.0.1";
    private readonly CancellationTokenSource _cts = new();

    // ── TCP transport ─────────────────────────────────────────────────────────
    private TcpListener?                                          _tcpListener;
    private readonly ConcurrentDictionary<string, NetworkStream> _branchStreams = new();
    private readonly ConcurrentDictionary<string, NetworkStream> _dialogStreams  = new();

    // ── UDP transport ─────────────────────────────────────────────────────────
    private UdpClient?                                           _udpClient;
    private readonly ConcurrentDictionary<string, IPEndPoint>   _udpBranchEndpoints = new();
    private readonly ConcurrentDictionary<string, IPEndPoint>   _udpDialogEndpoints  = new();

    private bool IsUdp => _opts.SipTransport.Equals("udp", StringComparison.OrdinalIgnoreCase);

    // ── Callbacks ─────────────────────────────────────────────────────────────
    public Func<SIPRequest, Task>? OnInvite  { get; set; }
    public Func<SIPRequest, Task>? OnBye     { get; set; }
    public Action<SIPRequest>?     OnAck     { get; set; }
    public Func<SIPRequest, Task>? OnCancel  { get; set; }
    public Func<SIPRequest, Task>? OnOptions { get; set; }

    public SipServer(IOptions<ConnectorOptions> opts, ILogger<SipServer> logger)
    {
        _opts   = opts.Value;
        _logger = logger;
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    public async Task StartAsync(CancellationToken ct)
    {
        _localAddress = ResolveLocalAddress();

        var listenIp = string.IsNullOrEmpty(_opts.SipListenAddress) || _opts.SipListenAddress == "0.0.0.0"
            ? IPAddress.Any
            : IPAddress.Parse(_opts.SipListenAddress);

        if (IsUdp)
        {
            _udpClient = new UdpClient(new IPEndPoint(listenIp, _opts.SipPort));
            _ = UdpReceiveLoopAsync(_cts.Token);
        }
        else
        {
            _tcpListener = new TcpListener(listenIp, _opts.SipPort);
            _tcpListener.Start();
            _ = AcceptLoopAsync(_cts.Token);
        }

        _logger.LogInformation("SIP server listening on {Transport}/{Ip}:{Port} (Contact: {Contact})",
            _opts.SipTransport.ToUpperInvariant(), listenIp, _opts.SipPort, _localAddress);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _tcpListener?.Stop();
        _udpClient?.Dispose();
        _cts.Dispose();
    }

    // ── Response helpers ──────────────────────────────────────────────────────

    public async Task SendResponseAsync(SIPResponse response)
    {
        InjectContactHeader(response);

        var branch = response.Header.Vias?.TopViaHeader?.Branch;
        if (branch == null)
        {
            _logger.LogWarning("Cannot send {Status} — response has no Via branch", response.Status);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(response.ToString());
        bool final = (int)response.Status >= 200;

        if (IsUdp)
        {
            if (_udpBranchEndpoints.TryGetValue(branch, out var endpoint))
            {
                try   { await _udpClient!.SendAsync(bytes, endpoint, _cts.Token); }
                catch (Exception ex) { _logger.LogWarning(ex, "UDP send error (branch={Branch})", branch); }
                if (final) _udpBranchEndpoints.TryRemove(branch, out _);
            }
            else
            {
                _logger.LogWarning("No UDP endpoint for branch={Branch} — cannot send {Status}", branch, response.Status);
            }
        }
        else
        {
            if (_branchStreams.TryGetValue(branch, out var stream))
            {
                try   { await stream.WriteAsync(bytes, _cts.Token); }
                catch (Exception ex) { _logger.LogWarning(ex, "TCP write error (branch={Branch})", branch); }
                if (final) _branchStreams.TryRemove(branch, out _);
            }
            else
            {
                _logger.LogWarning("No TCP stream for branch={Branch} — cannot send {Status}", branch, response.Status);
            }
        }
    }

    public static SIPResponse BuildResponse(SIPRequest req, SIPResponseStatusCodesEnum code,
                                            string? reason = null)
        => SIPResponse.GetResponse(req, code, reason);

    /// <summary>Builds and sends a 200 OK with an SDP body, returning the response
    /// so the caller can read the To-tag for dialog tracking.</summary>
    public async Task<SIPResponse> SendOkWithSdpAsync(SIPRequest req, string sdpBody)
    {
        var resp = BuildResponse(req, SIPResponseStatusCodesEnum.Ok);

        // RFC 3261 §12.1.1: UAS MUST add a To-tag in the final response to INVITE.
        // SIPSorcery's GetResponse does not generate one automatically.
        if (string.IsNullOrEmpty(resp.Header.To?.ToTag))
            resp.Header.To!.ToTag = Guid.NewGuid().ToString("N")[..8];

        resp.Header.ContentType   = "application/sdp";
        resp.Header.ContentLength = sdpBody.Length;
        resp.Body = sdpBody;
        await SendResponseAsync(resp);
        return resp;
    }

    /// <summary>Registers the TCP stream for a confirmed dialog so BYE/REFER can be sent.</summary>
    public void RegisterDialogStream(string callId, NetworkStream stream)
        => _dialogStreams[callId] = stream;

    /// <summary>Removes the dialog stream when the call ends.</summary>
    public void UnregisterDialogStream(string callId)
        => _dialogStreams.TryRemove(callId, out _);

    /// <summary>Sends a BYE to terminate an active dialog from our side.</summary>
    public async Task SendByeAsync(SipDialogState dialog)
    {
        string branch = $"z9hG4bK{Guid.NewGuid():N}";
        // Use explicit \r\n — Environment.NewLine is \n on Linux and SIP requires CRLF.
        var bye = new StringBuilder();
        bye.Append($"BYE {dialog.RemoteContactUri} SIP/2.0\r\n");
        bye.Append($"Via: SIP/2.0/{_opts.SipTransport.ToUpperInvariant()} {_localAddress}:{_opts.SipPort};branch={branch}\r\n");
        bye.Append($"From: <{dialog.LocalAddress}>;tag={dialog.LocalTag}\r\n");
        bye.Append($"To: <{dialog.RemoteAddress}>;tag={dialog.RemoteTag}\r\n");
        bye.Append($"Call-ID: {dialog.CallId}\r\n");
        bye.Append("CSeq: 2 BYE\r\n");
        bye.Append("Max-Forwards: 70\r\n");
        bye.Append("Content-Length: 0\r\n");
        bye.Append("\r\n");
        await SendDialogRequestAsync(dialog, bye.ToString(), "BYE");
    }

    /// <summary>Sends a REFER to transfer an active call to <paramref name="referToUri"/>.</summary>
    /// <param name="uuiHeader">
    /// Optional pre-encoded User-to-User header value (e.g. "aabbcc;encoding=hex").
    /// When supplied the header is included in the REFER per RFC 7433.
    /// </param>
    public async Task SendReferAsync(SipDialogState dialog, string referToUri,
                                     string? uuiHeader = null)
    {
        string branch = $"z9hG4bK{Guid.NewGuid():N}";
        var refer = new StringBuilder();
        refer.Append($"REFER {dialog.RemoteContactUri} SIP/2.0\r\n");
        refer.Append($"Via: SIP/2.0/{_opts.SipTransport.ToUpperInvariant()} {_localAddress}:{_opts.SipPort};branch={branch}\r\n");
        refer.Append($"From: <{dialog.LocalAddress}>;tag={dialog.LocalTag}\r\n");
        refer.Append($"To: <{dialog.RemoteAddress}>;tag={dialog.RemoteTag}\r\n");
        refer.Append($"Call-ID: {dialog.CallId}\r\n");
        refer.Append("CSeq: 3 REFER\r\n");
        refer.Append("Max-Forwards: 70\r\n");
        refer.Append($"Contact: <sip:{_localAddress}:{_opts.SipPort};transport={_opts.SipTransport.ToLowerInvariant()}>\r\n");
        refer.Append($"Refer-To: <{referToUri}>\r\n");
        refer.Append($"Referred-By: <sip:{_localAddress}:{_opts.SipPort}>\r\n");
        if (!string.IsNullOrEmpty(uuiHeader))
            refer.Append($"User-to-User: {uuiHeader}\r\n");
        refer.Append("Content-Length: 0\r\n");
        refer.Append("\r\n");
        await SendDialogRequestAsync(dialog, refer.ToString(), "REFER");
    }

    /// <summary>
    /// Sends an in-dialog request (BYE, REFER).
    /// UDP: sends a datagram to the remote endpoint stored when the INVITE arrived.
    /// TCP: reuses the established INVITE connection (RFC 3261 §18.1); falls back
    ///      to a fresh outbound connection if that stream is dead.
    /// </summary>
    private async Task SendDialogRequestAsync(SipDialogState dialog, string message, string method)
    {
        var bytes = Encoding.UTF8.GetBytes(message);

        // ── UDP path ─────────────────────────────────────────────────────────
        if (IsUdp)
        {
            if (_udpDialogEndpoints.TryGetValue(dialog.CallId, out var endpoint))
            {
                try
                {
                    await _udpClient!.SendAsync(bytes, endpoint, _cts.Token);
                    _logger.LogInformation("[SBC ← Me] {Method} (UDP) for CallId={CallId}",
                        method, dialog.CallId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "UDP send failed for {Method} CallId={CallId}", method, dialog.CallId);
                }
            }
            else
            {
                _logger.LogWarning("No UDP dialog endpoint for {Method} CallId={CallId}", method, dialog.CallId);
            }
            return;
        }

        // ── TCP primary path: reuse the INVITE stream ─────────────────────────
        if (_dialogStreams.TryGetValue(dialog.CallId, out var existingStream))
        {
            try
            {
                await existingStream.WriteAsync(bytes, _cts.Token);
                _logger.LogInformation("[SBC ← Me] {Method} (INVITE stream) for CallId={CallId}",
                    method, dialog.CallId);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "INVITE stream dead for {Method} — opening new outbound connection", method);
            }
        }

        // ── TCP fallback: new outbound connection ─────────────────────────────
        var (host, port) = ParseSipContactHostPort(dialog.RemoteContactUri);
        _logger.LogDebug("[SBC ← Me] {Method} fallback: new connection to {Host}:{Port} for CallId={CallId}",
            method, host, port, dialog.CallId);

        if (string.IsNullOrEmpty(host))
        {
            _logger.LogWarning("No TCP path available to send {Method} for CallId={CallId}", method, dialog.CallId);
            return;
        }

        try
        {
            using var tcp = new TcpClient();
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            connectCts.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(host, port, connectCts.Token);

            var stream = tcp.GetStream();
            await stream.WriteAsync(bytes, _cts.Token);
            _logger.LogInformation("[SBC ← Me] {Method} → {Host}:{Port} (new connection) for CallId={CallId}",
                method, host, port, dialog.CallId);

            // Read the 200 OK with a 5 s timeout
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            readCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var buf = new byte[2048];
                int n = await stream.ReadAsync(buf, readCts.Token);
                if (n > 0)
                    _logger.LogInformation("[SBC → Me] {Method} response: {FirstLine}",
                        method, Encoding.UTF8.GetString(buf, 0, n).Split('\n')[0].Trim());
                else
                    _logger.LogWarning("SBC closed connection without sending {Method} response for CallId={CallId}",
                        method, dialog.CallId);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("No SIP response to {Method} from {Host}:{Port} within 5s for CallId={CallId}",
                    method, host, port, dialog.CallId);
            }
            catch (IOException ex)
            {
                _logger.LogDebug("TCP connection closed by SBC after {Method}: {Msg}", method, ex.Message);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "New TCP connection to {Host}:{Port} failed for {Method} CallId={CallId}",
                host, port, method, dialog.CallId);
        }
    }

    /// <summary>
    /// Parses the host and port out of a SIP Contact URI such as
    /// <c>sip:user@10.32.2.196:5060;transport=tcp</c> or <c>&lt;sip:10.32.2.196&gt;</c>.
    /// Returns port 5060 when no explicit port is present.
    /// </summary>
    private static (string host, int port) ParseSipContactHostPort(string contactUri)
    {
        if (string.IsNullOrEmpty(contactUri)) return (string.Empty, 5060);

        var uri = contactUri.Trim().TrimStart('<').TrimEnd('>');

        var schemeEnd = uri.IndexOf(':');
        if (schemeEnd < 0) return (string.Empty, 5060);
        uri = uri[(schemeEnd + 1)..];

        var atIdx = uri.IndexOf('@');
        if (atIdx >= 0) uri = uri[(atIdx + 1)..];

        var semicolonIdx = uri.IndexOf(';');
        if (semicolonIdx >= 0) uri = uri[..semicolonIdx];

        var colonIdx = uri.LastIndexOf(':');
        if (colonIdx >= 0 && int.TryParse(uri[(colonIdx + 1)..], out int p) && p > 0)
            return (uri[..colonIdx], p);

        return (uri, 5060);
    }

    // ── UDP receive loop ──────────────────────────────────────────────────────

    private async Task UdpReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udpClient!.ReceiveAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "UDP receive error");
                continue;
            }

            var text   = Encoding.UTF8.GetString(result.Buffer);
            var remote = result.RemoteEndPoint.ToString();
            _ = ProcessMessageAsync(text, tcpStream: null, udpRemote: result.RemoteEndPoint, remote, ct);
        }
    }

    // ── TCP accept loop ───────────────────────────────────────────────────────

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _tcpListener!.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleConnectionAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _logger.LogError(ex, "TCP accept error"); }
        }
    }

    private async Task HandleConnectionAsync(TcpClient tcpClient, CancellationToken ct)
    {
        var remote = tcpClient.Client.RemoteEndPoint?.ToString() ?? "?";
        _logger.LogDebug("TCP connection from {Remote}", remote);

        var stream      = tcpClient.GetStream();
        var accumulated = new List<byte>(8192);
        var buf         = new byte[8192];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await stream.ReadAsync(buf, ct);
                if (n == 0) break;

                accumulated.AddRange(new ArraySegment<byte>(buf, 0, n));

                while (TryExtractSipMessage(accumulated, out var msg))
                    _ = ProcessMessageAsync(msg, tcpStream: stream, udpRemote: null, remote, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "TCP connection error from {Remote}", remote);
        }
        finally
        {
            tcpClient.Dispose();
            _logger.LogDebug("TCP disconnected: {Remote}", remote);
        }
    }

    // ── SIP message framing (TCP only) ────────────────────────────────────────

    private static bool TryExtractSipMessage(List<byte> buf, out string message)
    {
        message = string.Empty;

        var text = Encoding.UTF8.GetString(buf.ToArray());

        // Skip leading CRLF keepalives (RFC 5626)
        while (text.StartsWith("\r\n"))
        {
            buf.RemoveRange(0, 2);
            text = text[2..];
        }

        int sepIdx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (sepIdx < 0) return false;

        int contentLength = 0;
        foreach (var line in text[..sepIdx].Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
                break;
            }
        }

        int total = sepIdx + 4 + contentLength;
        if (buf.Count < total) return false;

        message = Encoding.UTF8.GetString(buf.ToArray(), 0, total);
        buf.RemoveRange(0, total);
        return true;
    }

    // ── SIP message processing ────────────────────────────────────────────────

    private async Task ProcessMessageAsync(string text, NetworkStream? tcpStream,
                                           IPEndPoint? udpRemote, string remote,
                                           CancellationToken ct)
    {
        // SIP responses (e.g. "200 OK" to our BYE/REFER) arrive on the established
        // connection.  Log and ignore — no further processing needed.
        if (text.StartsWith("SIP/2.0", StringComparison.Ordinal))
        {
            _logger.LogInformation("[SBC → Me] response: {FirstLine}",
                text.Split('\n')[0].Trim());
            return;
        }

        SIPRequest request;
        try
        {
            request = SIPRequest.ParseSIPRequest(text);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse SIP message from {Remote}", remote);
            return;
        }

        // Register branch → transport so SendResponseAsync can route responses back
        var branch = request.Header.Vias?.TopViaHeader?.Branch;
        if (branch != null)
        {
            if (tcpStream != null) _branchStreams[branch]      = tcpStream;
            else if (udpRemote != null) _udpBranchEndpoints[branch] = udpRemote;
        }

        StampViaReceived(request, remote);

        using var _scope = _logger.BeginScope("SipCallId={SipCallId}", request.Header.CallId);

        _logger.LogDebug("[SBC → Me] {Method} from {Remote} CallId={CallId}",
            request.Method, remote, request.Header.CallId);

        try
        {
            switch (request.Method)
            {
                case SIPMethodsEnum.INVITE:
                    // Store dialog transport so BYE/REFER can be sent later
                    if (tcpStream != null) _dialogStreams[request.Header.CallId]        = tcpStream;
                    else if (udpRemote != null) _udpDialogEndpoints[request.Header.CallId] = udpRemote;
                    if (OnInvite != null) await OnInvite(request);
                    break;

                case SIPMethodsEnum.BYE:
                    if (OnBye != null) await OnBye(request);
                    else await SendResponseAsync(BuildResponse(request, SIPResponseStatusCodesEnum.Ok));
                    break;

                case SIPMethodsEnum.ACK:
                    OnAck?.Invoke(request);
                    break;

                case SIPMethodsEnum.CANCEL:
                    if (OnCancel != null) await OnCancel(request);
                    else await SendResponseAsync(BuildResponse(request, SIPResponseStatusCodesEnum.Ok));
                    break;

                case SIPMethodsEnum.OPTIONS:
                    if (OnOptions != null) await OnOptions(request);
                    else await SendResponseAsync(BuildResponse(request, SIPResponseStatusCodesEnum.Ok));
                    break;

                case SIPMethodsEnum.NOTIFY:
                    // REFER subscription status (RFC 3515): acknowledge and log the transfer result.
                    await SendResponseAsync(BuildResponse(request, SIPResponseStatusCodesEnum.Ok));
                    _logger.LogInformation("[SBC → Me] NOTIFY (transfer status): {Body}",
                        string.IsNullOrWhiteSpace(request.Body) ? "(empty)" : request.Body.Trim());
                    break;

                default:
                    _logger.LogDebug("Unhandled method {Method}", request.Method);
                    await SendResponseAsync(BuildResponse(request, SIPResponseStatusCodesEnum.MethodNotAllowed));
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling {Method} CallId={CallId}",
                request.Method, request.Header.CallId);
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static void StampViaReceived(SIPRequest request, string remoteEndpoint)
    {
        var via = request.Header.Vias?.TopViaHeader;
        if (via == null) return;

        var parts = remoteEndpoint.Split(':');
        if (parts.Length >= 2 && int.TryParse(parts[^1], out int port))
        {
            via.ReceivedFromIPAddress = parts[0];
            via.ReceivedFromPort = port;
        }
    }

    private void InjectContactHeader(SIPResponse response)
    {
        string contact = $"<sip:{_localAddress}:{_opts.SipPort}" +
                         $";transport={_opts.SipTransport.ToLowerInvariant()}>";
        response.Header.Contact = SIPContactHeader.ParseContactHeader(contact);
        response.Header.Allow   = "INVITE, ACK, BYE, CANCEL, OPTIONS, UPDATE";
    }

    private string ResolveLocalAddress()
    {
        if (!string.IsNullOrEmpty(_opts.SipListenAddress) && _opts.SipListenAddress != "0.0.0.0")
            return _opts.SipListenAddress;

        if (!string.IsNullOrEmpty(_opts.RtpAdvertisedAddress))
            return _opts.RtpAdvertisedAddress;

        var addr = Dns.GetHostEntry(Dns.GetHostName())
                      .AddressList
                      .FirstOrDefault(a =>
                          a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                          && !IPAddress.IsLoopback(a));
        return addr?.ToString() ?? "127.0.0.1";
    }
}
