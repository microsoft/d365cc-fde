namespace AudioCodes3pConnector;

public sealed class ConnectorOptions
{
    // ── SIP signalling ────────────────────────────────────────────────────────
    /// <summary>Transport protocol the SIP listener should use: "tcp" or "udp".</summary>
    public string SipTransport { get; set; } = "tcp";
    public int SipPort { get; set; } = 5060;
    /// <summary>Local IP on which the SIP listener binds. "0.0.0.0" = all interfaces.</summary>
    public string SipListenAddress { get; set; } = "0.0.0.0";

    // ── RTP media ─────────────────────────────────────────────────────────────
    /// <summary>
    /// IP address advertised to the SBC in the SDP 200 OK so it knows where to
    /// send RTP packets. Leave empty to auto-detect the primary interface.
    /// </summary>
    public string RtpAdvertisedAddress { get; set; } = "";
    public int RtpPortRangeStart { get; set; } = 20000;
    public int RtpPortRangeEnd { get; set; } = 30000;
    /// <summary>
    /// Maximum time (ms) to wait for the first RTP packet after the SIP ACK
    /// before tearing down the session.
    /// </summary>
    public int RtpFirstPacketTimeoutMs { get; set; } = 10_000;
    /// <summary>
    /// Maximum RTP gap (ms) before considering the stream dead and closing the session.
    /// </summary>
    public int RtpInactivityTimeoutMs { get; set; } = 30_000;

    // ── Universal Connector ───────────────────────────────────────────────────────
    /// <summary>Base URL of the Universal Connector service, e.g. "wss://host:8443".</summary>
    public string UniversalServiceBaseUrl { get; set; } = "wss://localhost:8443";
    /// <summary>WebSocket path prefix, defaults to the standard Universal Connector path.</summary>
    public string UniversalServicePath { get; set; } = "/connector/universal/api/v1/ws";
    /// <summary>
    /// Audio format to declare in session.open and use for media.chunk.
    /// Supported values: "pcmu", "pcma", "pcm16k".
    /// </summary>
    public string AudioFormat { get; set; } = "pcmu";

    /// <summary>
    /// SIP URI the SBC should transfer the caller to when the
    /// Universal Connector fires a <c>call.transfer</c> event and the event's
    /// <c>contextVariables</c> does not contain a <c>transferDestination</c> key.
    /// E.g. "sip:agent-queue@sbc.example.com"
    /// </summary>
    public string TransferTarget { get; set; } = "";

    /// <summary>
    /// Encoding used for the <c>User-to-User</c> SIP header attached to REFER
    /// requests (RFC 7433).  The call.transfer output variables are serialised as
    /// JSON and then encoded with this scheme.
    /// Supported values: "hex" (default), "base64", "ascii".
    /// </summary>
    public string UuiEncoding { get; set; } = "hex";

    // ── Entra / Azure AD auth ─────────────────────────────────────────────────
    public EntraAuthOptions Auth { get; set; } = new();

    // ── Omnichannel context (sent in session.open contextVariables) ───────────
    public string OrganizationId { get; set; } = "";
    public string ChannelId { get; set; } = "";

    /// <summary>
    /// 0-based index of the SDP media section that carries the caller's audio.
    /// Typically 0 (first m= line), but some SBC configurations put a second stream
    /// first and the caller on position 1.  All other SDP streams are rejected with
    /// port 0 / <c>a=inactive</c> in the SDP answer.
    /// </summary>
    public int CallerStreamIndex { get; set; } = 0;

    /// <summary>
    /// Static key/value pairs merged into every session.open contextVariables payload.
    /// </summary>
    public Dictionary<string, string> StaticContextVariables { get; set; } = [];

    /// <summary>
    /// Mapping of SIP header names → context variable keys.
    /// E.g. { "X-Custom-Id": "customId" } copies the SIP header value into contextVariables.
    /// </summary>
    public Dictionary<string, string> SipHeaderContextMapping { get; set; } = [];
}

public sealed class EntraAuthOptions
{
    /// <summary>Set to false to skip Bearer token acquisition (local development only).</summary>
    public bool Enabled { get; set; } = true;
    public string TenantId { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    /// <summary>Path to a PFX/PEM client certificate as an alternative to ClientSecret.</summary>
    public string CertificatePath { get; set; } = "";
    /// <summary>Thumbprint of a certificate in the CurrentUser\My store (Windows / local dev).</summary>
    public string CertificateThumbprint { get; set; } = "";
    /// <summary>OAuth2 scope to request, e.g. "api://&lt;app-id&gt;/.default".</summary>
    public string Scope { get; set; } = "";
}
