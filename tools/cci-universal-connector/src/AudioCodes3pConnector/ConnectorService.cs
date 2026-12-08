using System.Net;
using System.Text;
using System.Text.Json;
using AudioCodes3pConnector.Sip;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SIPSorcery.SIP;

namespace AudioCodes3pConnector;

/// <summary>
/// The main <see cref="IHostedService"/> that ties everything together:
/// starts the <see cref="SipServer"/>, registers SIP event handlers, and
/// delegates to <see cref="CallSessionManager"/> for per-call lifecycle.
/// </summary>
internal sealed class ConnectorService : IHostedService, IAsyncDisposable
{
    private readonly SipServer           _sip;
    private readonly CallSessionManager  _sessions;
    private readonly ConnectorOptions    _opts;
    private readonly ILogger<ConnectorService> _logger;

    // We keep the most-recently-parsed SDP for an invite so the ACK handler
    // can pass it to the session manager without re-parsing.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SdpSession>
        _pendingSdp = new();

    public ConnectorService(
        SipServer sipServer,
        CallSessionManager sessions,
        IOptions<ConnectorOptions> opts,
        ILogger<ConnectorService> logger)
    {
        _sip      = sipServer;
        _sessions = sessions;
        _opts     = opts.Value;
        _logger   = logger;
    }

    // ── IHostedService ────────────────────────────────────────────────────────

    public async Task StartAsync(CancellationToken ct)
    {
        _sip.OnInvite  = HandleInviteAsync;
        _sip.OnAck     = HandleAck;
        _sip.OnBye     = HandleByeAsync;
        _sip.OnCancel  = HandleCancelAsync;
        _sip.OnOptions = HandleOptionsAsync;

        await _sip.StartAsync(ct);
        _logger.LogInformation("Universal on-prem connector started");
    }

    public async Task StopAsync(CancellationToken ct)
    {
        _logger.LogInformation("Universal on-prem connector stopping");
        await _sessions.DisposeAsync();
        await _sip.DisposeAsync();
    }

    // ── SIP handlers ──────────────────────────────────────────────────────────

    private async Task HandleInviteAsync(SIPRequest invite)
    {
        string callId = invite.Header.CallId;
        using var _scope = _logger.BeginScope("SipCallId={SipCallId}", callId);

        // Re-INVITE: in-dialog INVITE for an existing session (hold/resume/endpoint change)
        if (_sessions.HasSession(callId))
        {
            await HandleReInviteAsync(invite, callId);
            return;
        }

        _logger.LogInformation("[SBC → Me] INVITE CallId={CallId} From={From} To={To}",
            callId,
            MaskSipUri(invite.Header.From?.FromURI?.ToString()),
            MaskSipUri(invite.Header.To?.ToURI?.ToString()));

        // 1. Immediate 100 Trying
        await _sip.SendResponseAsync(
            SipServer.BuildResponse(invite, SIPResponseStatusCodesEnum.Trying));
        _logger.LogDebug("[SBC ← Me] 100 Trying for CallId={CallId}", callId);

        // 2. Extract SDP
        string contentType = invite.Header.ContentType ?? "";
        string body        = invite.Body ?? "";

        string? sdpText = SdpHelper.ExtractSdp(contentType, body);
        if (sdpText == null)
        {
            _logger.LogError("INVITE has no parsable SDP (Content-Type={CT})", contentType);
            await _sip.SendResponseAsync(
                SipServer.BuildResponse(invite, SIPResponseStatusCodesEnum.NotAcceptableHere));
            return;
        }

        SdpSession parsed = SdpHelper.Parse(sdpText);
        if (parsed.Media.Count == 0)
        {
            _logger.LogError("SDP has no media sections for CallId={CallId}", callId);
            await _sip.SendResponseAsync(
                SipServer.BuildResponse(invite, SIPResponseStatusCodesEnum.NotAcceptableHere));
            return;
        }

        // 3. Determine caller stream index from configuration
        int callerStreamIndex = _opts.CallerStreamIndex;

        // 4. Determine caller's RTP target (we send AI agent audio to this address)
        (string ip, int port)? callerRtpTarget = null;
        if (callerStreamIndex < parsed.Media.Count)
        {
            string? ip = parsed.GetConnectionFor(parsed.Media[callerStreamIndex]);
            int port   = parsed.Media[callerStreamIndex].Port;
            if (!string.IsNullOrEmpty(ip) && port > 0)
            {
                callerRtpTarget = (ip, port);
                _logger.LogInformation(
                    "Active mode: caller RTP target from SDP = {Ip}:{Port} (stream {Idx})",
                    ip, port, callerStreamIndex);
            }
            else
            {
                _logger.LogWarning(
                    "Active mode: SDP has no valid connection address for stream {Idx} — " +
                    "AI agent audio cannot be sent to caller", callerStreamIndex);
            }
        }

        // 5. Allocate RTP ports and create session
        CallSession session;
        try
        {
            session = _sessions.CreateSession(callId, parsed, callerStreamIndex, callerRtpTarget);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Could not create session for CallId={CallId}", callId);
            await _sip.SendResponseAsync(
                SipServer.BuildResponse(invite, SIPResponseStatusCodesEnum.ServiceUnavailable));
            return;
        }

        // 6. Determine our RTP advertised address
        string rtpIp = ResolveRtpAddress();

        // 7. Build the response SDP
        string responseSdp = SdpHelper.BuildResponseSdp(
            parsed, rtpIp, session.AllocatedPorts);

        _logger.LogInformation(
            "[SBC ← Me] 200 OK (sendrecv) RTP={Ip}:[{Ports}] for CallId={CallId}",
            rtpIp, string.Join(",", session.AllocatedPorts), callId);

        // 8. Send 200 OK — capture the response to extract our To-tag for the dialog
        var okResponse = await _sip.SendOkWithSdpAsync(invite, responseSdp);

        // 9. Build and register dialog state for BYE/REFER
        {
            var contactList = invite.Header.Contact;
            string remoteContact = contactList != null && contactList.Count > 0
                ? contactList[0].ContactURI?.ToString() ?? ""
                : invite.Header.From?.FromURI?.ToString() ?? "";

            var dialogState = new SipDialogState(
                CallId:           callId,
                LocalTag:         okResponse.Header.To?.ToTag ?? "",
                RemoteTag:        invite.Header.From?.FromTag ?? "",
                // SIPSorcery's ToString() may append ?Header=Value (URI headers).
                // Strip everything from '?' onward — SBC parsers reject '?' in these fields.
                RemoteContactUri: StripUriHeaders(remoteContact),
                LocalAddress:     StripUriHeaders(invite.Header.To?.ToURI  ?.ToString() ?? ""),
                RemoteAddress:    StripUriHeaders(invite.Header.From?.FromURI?.ToString() ?? "")
            );

            // Wire up session events so BYE/REFER are sent when the AI agent signals them
            session.RequestBye      += () => _ = Task.Run(() => _sip.SendByeAsync(dialogState));
            session.RequestTransfer += (target, allVars) =>
            {
                string resolvedTarget = (!string.IsNullOrWhiteSpace(target) ? target : _opts.TransferTarget).Trim();
                if (string.IsNullOrEmpty(resolvedTarget))
                {
                    _logger.LogWarning(
                        "call.transfer received but no transfer target in output variables or " +
                        "TransferTarget config — REFER not sent for CallId={CallId}", callId);
                    return;
                }
                string? uuiHeader = BuildUuiHeader(allVars, _opts.UuiEncoding);
                _ = Task.Run(() => _sip.SendReferAsync(dialogState, resolvedTarget, uuiHeader));
            };
        }

        // Stash the parsed SDP so the ACK handler can start the session
        _pendingSdp[callId] = parsed;
    }

    private async Task HandleReInviteAsync(SIPRequest invite, string callId)
    {
        using var _scope = _logger.BeginScope("SipCallId={SipCallId}", callId);
        _logger.LogInformation("[SBC → Me] Re-INVITE CallId={CallId}", callId);

        await _sip.SendResponseAsync(
            SipServer.BuildResponse(invite, SIPResponseStatusCodesEnum.Trying));

        string contentType = invite.Header.ContentType ?? "";
        string body        = invite.Body ?? "";
        string? sdpText    = SdpHelper.ExtractSdp(contentType, body);

        if (sdpText == null)
        {
            _logger.LogWarning("Re-INVITE has no SDP for CallId={CallId} — sending 200 OK unchanged", callId);
            await _sip.SendResponseAsync(SipServer.BuildResponse(invite, SIPResponseStatusCodesEnum.Ok));
            return;
        }

        SdpSession newSdp = SdpHelper.Parse(sdpText);
        await _sessions.OnReInviteAsync(callId, newSdp);

        var ourPorts = _sessions.GetSessionPorts(callId);
        if (ourPorts == null)
        {
            await _sip.SendResponseAsync(
                SipServer.BuildResponse(invite, SIPResponseStatusCodesEnum.ServiceUnavailable));
            return;
        }

        string rtpIp        = ResolveRtpAddress();
        string responseSdp  = SdpHelper.BuildReInviteResponseSdp(newSdp, rtpIp, ourPorts);

        await _sip.SendOkWithSdpAsync(invite, responseSdp);
        _logger.LogInformation("[SBC ← Me] 200 OK (re-INVITE) for CallId={CallId}", callId);
        // ACK arrives next — HandleAck finds no _pendingSdp entry and returns cleanly
    }

    private void HandleAck(SIPRequest ack)
    {
        string callId = ack.Header.CallId;
        using var _scope = _logger.BeginScope("SipCallId={SipCallId}", callId);
        _logger.LogInformation("[SBC → Me] ACK CallId={CallId}", callId);

        if (!_pendingSdp.TryRemove(callId, out var parsedSdp))
        {
            // Re-INVITE ACK — nothing to start, session already running
            _logger.LogDebug("[SBC → Me] ACK for re-INVITE or duplicate — no session start needed (CallId={CallId})", callId);
            return;
        }

        // Start the session on a background task to avoid blocking the SIP thread
        _ = Task.Run(async () =>
        {
            try
            {
                await _sessions.OnAckAsync(ack, parsedSdp);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error starting session after ACK for CallId={CallId}", callId);
            }
        });
    }

    private async Task HandleByeAsync(SIPRequest bye)
    {
        string callId = bye.Header.CallId;
        using var _scope = _logger.BeginScope("SipCallId={SipCallId}", callId);
        _logger.LogInformation("[SBC → Me] BYE CallId={CallId}", callId);

        await _sip.SendResponseAsync(
            SipServer.BuildResponse(bye, SIPResponseStatusCodesEnum.Ok));
        _logger.LogDebug("[SBC ← Me] 200 OK (BYE) for CallId={CallId}", callId);

        _pendingSdp.TryRemove(callId, out _);
        await _sessions.OnByeAsync(callId);
    }

    private async Task HandleCancelAsync(SIPRequest cancel)
    {
        string callId = cancel.Header.CallId;
        using var _scope = _logger.BeginScope("SipCallId={SipCallId}", callId);
        _logger.LogInformation("[SBC → Me] CANCEL CallId={CallId}", callId);

        await _sip.SendResponseAsync(
            SipServer.BuildResponse(cancel, SIPResponseStatusCodesEnum.Ok));
        _logger.LogDebug("[SBC ← Me] 200 OK (CANCEL) for CallId={CallId}", callId);

        _pendingSdp.TryRemove(callId, out _);
        await _sessions.OnCancelAsync(callId);
    }

    private async Task HandleOptionsAsync(SIPRequest options)
    {
        await _sip.SendResponseAsync(
            SipServer.BuildResponse(options, SIPResponseStatusCodesEnum.Ok));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Serialises transfer output variables as JSON, encodes with the configured
    /// scheme, and returns the full User-to-User header value (data;encoding=X).
    /// Returns null if there are no variables to include.
    /// </summary>
    private static string? BuildUuiHeader(Dictionary<string, string>? vars, string encoding)
    {
        if (vars == null || vars.Count == 0) return null;

        var json  = JsonSerializer.Serialize(vars);
        var bytes = Encoding.UTF8.GetBytes(json);

        string data = encoding.ToLowerInvariant() switch
        {
            "base64" => Convert.ToBase64String(bytes),
            "ascii"  => Uri.EscapeDataString(json),   // percent-encode to keep SIP header safe
            _        => Convert.ToHexString(bytes).ToLowerInvariant()  // hex (default)
        };

        return $"{data};encoding={encoding.ToLowerInvariant()}";
    }

    /// <summary>
    /// Strips the URI-headers portion (everything from '?' onward) from a SIP URI
    /// string.  SIPSorcery's SIPURI.ToString() may include ?Header=Value which
    /// AudioCodes and other strict SBC parsers reject as malformed.
    /// </summary>
    private static string StripUriHeaders(string uri)
    {
        var q = uri.IndexOf('?');
        return q >= 0 ? uri[..q] : uri;
    }

    /// <summary>
    /// Masks the user (telephone-number) part of a SIP URI for logging — e.g.
    /// <c>sip:+14255551234@host</c> → <c>sip:*******1234@host</c> — so caller/callee phone-number PII is not
    /// written to logs while the host/routing stays diagnosable. Returns the input unchanged when it has no
    /// user part, and an empty string for null/empty input.
    /// </summary>
    private static string MaskSipUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return "";
        int colon = uri.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0) return uri; // no scheme — nothing identifiable to mask
        int at = uri.IndexOf('@', StringComparison.Ordinal);
        // The user (number) part runs from after the scheme colon to '@' (sip:user@host) or to the end for
        // hostless / tel: forms (tel:+14255551234, sip:+14255551234). Mask it in both shapes.
        int userEnd = at > colon ? at : uri.Length;
        string user = uri[(colon + 1)..userEnd];
        if (user.Length == 0) return uri;
        string masked = user.Length > 4 ? new string('*', user.Length - 4) + user[^4..] : new string('*', user.Length);
        return string.Concat(uri.AsSpan(0, colon + 1), masked, uri.AsSpan(userEnd));
    }

    private string ResolveRtpAddress()
    {
        if (!string.IsNullOrEmpty(_opts.RtpAdvertisedAddress))
            return _opts.RtpAdvertisedAddress;

        // Auto-detect: find the first non-loopback IPv4 address
        var address = Dns.GetHostEntry(Dns.GetHostName())
                         .AddressList
                         .FirstOrDefault(a =>
                             a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                             && !IPAddress.IsLoopback(a));

        return address?.ToString() ?? "127.0.0.1";
    }

    public async ValueTask DisposeAsync()
    {
        await _sessions.DisposeAsync();
        await _sip.DisposeAsync();
    }
}
