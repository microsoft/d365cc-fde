using System.Text;
using System.Text.RegularExpressions;

namespace AudioCodes3pConnector.Sip;

/// <summary>
/// Parsed representation of one SDP media section (m= block).
/// </summary>
internal sealed class SdpMediaSection
{
    public string MediaType  { get; set; } = "audio";
    public int    Port       { get; set; }
    public string Transport  { get; set; } = "RTP/AVP";
    public int    PayloadType { get; set; } = 0;
    /// <summary>Connection address from the media-level c= line (may be null if session-level applies).</summary>
    public string? ConnectionAddress { get; set; }
    public List<string> Attributes  { get; } = [];

    /// <summary>Returns the SDP direction attribute for this stream (RFC 3264 §5.1).
    /// Defaults to "sendrecv" when no direction attribute is present.</summary>
    public string GetDirection()
    {
        foreach (var attr in Attributes)
            if (attr is "sendrecv" or "sendonly" or "recvonly" or "inactive")
                return attr;
        return "sendrecv";
    }
}

/// <summary>
/// Parsed SDP session.
/// </summary>
internal sealed class SdpSession
{
    public string? SessionLevelConnection { get; set; }
    public List<SdpMediaSection> Media { get; } = [];

    /// <summary>
    /// Returns the connection address that applies to a given media section:
    /// prefers the media-level c= line, then falls back to the session-level one.
    /// </summary>
    public string? GetConnectionFor(SdpMediaSection m)
        => m.ConnectionAddress ?? SessionLevelConnection;
}

/// <summary>
/// Utility class for parsing incoming SDP and building the response SDP returned
/// to the SBC in the 200 OK.
///
/// Supports:
///   • Plain SDP bodies (Content-Type: application/sdp)
///   • Multipart MIME bodies that contain an application/sdp part
/// </summary>
internal static partial class SdpHelper
{
    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Extracts the SDP text from a SIP body that may be either plain SDP or
    /// multipart MIME.
    /// </summary>
    public static string? ExtractSdp(string contentType, string body)
    {
        var ct = contentType.Trim().ToLowerInvariant();

        if (ct.StartsWith("application/sdp"))
            return body;

        if (ct.StartsWith("multipart/mixed") || ct.StartsWith("multipart/"))
            return ExtractSdpFromMultipart(ct, body);

        return null;
    }

    /// <summary>
    /// Parses an SDP string and returns a <see cref="SdpSession"/> with all
    /// media sections populated.
    /// </summary>
    public static SdpSession Parse(string sdp)
    {
        var session   = new SdpSession();
        SdpMediaSection? currentMedia = null;

        foreach (var rawLine in sdp.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r', '\n', ' ');
            if (line.Length < 2 || line[1] != '=') continue;

            char type  = line[0];
            string val = line[2..];

            switch (type)
            {
                case 'c' when currentMedia == null:
                    session.SessionLevelConnection = ParseConnectionAddress(val);
                    break;

                case 'c' when currentMedia != null:
                    currentMedia.ConnectionAddress = ParseConnectionAddress(val);
                    break;

                case 'm':
                    currentMedia = ParseMediaLine(val);
                    if (currentMedia != null) session.Media.Add(currentMedia);
                    break;

                case 'a' when currentMedia != null:
                    currentMedia.Attributes.Add(val);
                    break;
            }
        }

        return session;
    }

    /// <summary>
    /// Builds the SDP for the 200 OK response.
    /// Active mode: <c>a=sendrecv</c> — we receive caller audio and send AI agent TTS back.
    /// Inactive streams (port 0, mono mode) echo the SBC's offer port with <c>a=inactive</c>.
    /// </summary>
    public static string BuildResponseSdp(
        SdpSession         parsed,
        string             ourIp,
        IReadOnlyList<int> ourPorts)
    {
        var sb = new StringBuilder();
        long sessionId  = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long sessionVer = sessionId;

        sb.AppendLine("v=0");
        sb.AppendLine($"o=- {sessionId} {sessionVer} IN IP4 {ourIp}");
        sb.AppendLine("s=-");
        sb.AppendLine($"c=IN IP4 {ourIp}");
        sb.AppendLine("t=0 0");

        for (int i = 0; i < parsed.Media.Count; i++)
        {
            var m = parsed.Media[i];

            // ourPorts[i] > 0 → we allocated a port → sendrecv
            // ourPorts[i] == 0 → inactive stream → echo SBC's original offer port unchanged
            int  allocatedPort = i < ourPorts.Count ? ourPorts[i] : 0;
            bool inactive      = allocatedPort == 0;
            int  answerPort    = inactive ? m.Port : allocatedPort;

            sb.AppendLine($"m={m.MediaType} {answerPort} {m.Transport} {m.PayloadType}");

            foreach (var attr in m.Attributes)
            {
                if (attr is "sendonly" or "sendrecv" or "inactive" or "recvonly")
                    continue;
                sb.AppendLine($"a={attr}");
            }

            sb.AppendLine(inactive ? "a=inactive" : "a=sendrecv");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Builds the SDP answer for a re-INVITE, reusing the originally allocated ports
    /// and deriving the answer direction from the offered direction per RFC 3264.
    ///
    /// Direction mapping (offered → answer):
    ///   sendrecv → sendrecv
    ///   sendonly → recvonly (SBC sends to us, we receive)
    ///   recvonly → sendonly
    ///   inactive → inactive
    ///   port 0   → inactive
    /// </summary>
    public static string BuildReInviteResponseSdp(
        SdpSession         offered,
        string             ourIp,
        IReadOnlyList<int> ourPorts)
    {
        var sb = new StringBuilder();
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        sb.AppendLine("v=0");
        sb.AppendLine($"o=- {ts} {ts} IN IP4 {ourIp}");
        sb.AppendLine("s=-");
        sb.AppendLine($"c=IN IP4 {ourIp}");
        sb.AppendLine("t=0 0");

        for (int i = 0; i < offered.Media.Count; i++)
        {
            var m       = offered.Media[i];
            int ourPort = i < ourPorts.Count ? ourPorts[i] : 0;
            string dir  = m.GetDirection();

            string answerDir;
            int    answerPort;

            if (m.Port == 0 || dir == "inactive")
            {
                answerDir  = "inactive";
                answerPort = ourPort > 0 ? ourPort : m.Port;
            }
            else if (dir == "sendonly")
            {
                // SBC sends to us — we receive
                answerDir  = "recvonly";
                answerPort = ourPort > 0 ? ourPort : m.Port;
            }
            else if (dir == "recvonly")
            {
                // SBC wants to receive from us
                answerDir  = "sendonly";
                answerPort = ourPort > 0 ? ourPort : m.Port;
            }
            else // sendrecv / default
            {
                answerDir  = "sendrecv";
                answerPort = ourPort > 0 ? ourPort : m.Port;
            }

            sb.AppendLine($"m={m.MediaType} {answerPort} {m.Transport} {m.PayloadType}");
            foreach (var attr in m.Attributes)
            {
                if (attr is "sendonly" or "sendrecv" or "recvonly" or "inactive") continue;
                sb.AppendLine($"a={attr}");
            }
            sb.AppendLine($"a={answerDir}");
        }

        return sb.ToString();
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    private static string? ParseConnectionAddress(string val)
    {
        // c=IN IP4 <address>  (or IN IP6 …)
        var parts = val.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? parts[2] : null;
    }

    private static SdpMediaSection? ParseMediaLine(string val)
    {
        // m=audio <port> RTP/AVP 0 [8 …]
        var parts = val.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4) return null;

        if (!int.TryParse(parts[1], out int port)) return null;
        if (!int.TryParse(parts[3], out int pt))   return null;

        return new SdpMediaSection
        {
            MediaType   = parts[0],
            Port        = port,
            Transport   = parts[2],
            PayloadType = pt,
        };
    }

    private static string? ExtractSdpFromMultipart(string contentType, string body)
        => ExtractPartFromMultipart(contentType, body, "application/sdp");

    private static string? ExtractPartFromMultipart(string contentType, string body,
                                                      string targetContentType)
    {
        var boundaryMatch = BoundaryRegex().Match(contentType);
        if (!boundaryMatch.Success) return null;

        string boundary = "--" + boundaryMatch.Groups[1].Value.Trim('"');
        string[] parts  = body.Split(boundary, StringSplitOptions.RemoveEmptyEntries);

        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part) || part.TrimStart().StartsWith("--"))
                continue;

            int blankLine = part.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (blankLine < 0) blankLine = part.IndexOf("\n\n", StringComparison.Ordinal);
            if (blankLine < 0) continue;

            string partHeaders = part[..blankLine];
            string partBody    = part[(blankLine + (part.Contains("\r\n\r\n") ? 4 : 2))..];

            if (partHeaders.Contains(targetContentType, StringComparison.OrdinalIgnoreCase))
                return partBody.Trim();
        }

        return null;
    }

    [GeneratedRegex(@"boundary=([^\s;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex BoundaryRegex();
}
