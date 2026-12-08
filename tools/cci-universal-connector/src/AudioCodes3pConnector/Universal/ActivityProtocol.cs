using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioCodes3pConnector.Universal;

// ──────────────────────────────────────────────────────────────────────────────
//  Envelope & constants
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Top-level wrapper for every message exchanged over the Universal Connector WebSocket.
/// </summary>
internal sealed class ActivityEnvelope
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("from")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ActivityFrom? From { get; init; }

    [JsonPropertyName("value")]
    public JsonElement Value { get; init; }
}

internal sealed class ActivityFrom
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("role")]
    public string Role { get; init; } = string.Empty;
}

internal static class ActivityTypes
{
    public const string Event = "event";
    public const string Command = "command";
}


internal static class MessageNames
{
    public const string SessionOpen   = "session.open";
    public const string SessionOpened = "session.opened";
    public const string MediaChunk    = "media.chunk";
    public const string Dtmf          = "dtmf";
    public const string SessionClose  = "session.close";
    public const string SessionClosed = "session.closed";
    public const string RequestUpdate = "request.update";
    public const string CallTransfer  = "call.transfer";
    public const string CallEnd       = "call.end";
    public const string DialogFailed  = "dialog.failed";
    public const string Error         = "error";
    public const string SpeechTranscript = "speech.transcript";
    public const string TextMessage   = "text.message";
}

// ──────────────────────────────────────────────────────────────────────────────
//  Audio format enum (must match server-side Universal Connector serialisation)
// ──────────────────────────────────────────────────────────────────────────────

[JsonConverter(typeof(JsonStringEnumConverter))]
internal enum AudioFormat
{
    [JsonStringEnumMemberName("pcm16k")] Pcm16k,
    [JsonStringEnumMemberName("pcm24k")] Pcm24k,
    [JsonStringEnumMemberName("pcmu")]   Pcmu,
    [JsonStringEnumMemberName("pcma")]   Pcma,
}

// ──────────────────────────────────────────────────────────────────────────────
//  Shared value models (used in both directions)
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>Payload for media.chunk messages (sent by us and received as TTS).</summary>
internal sealed class MediaChunkValue
{
    [JsonPropertyName("contentType")]
    public string ContentType { get; init; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; init; } = string.Empty;
}

// ──────────────────────────────────────────────────────────────────────────────
//  Events received FROM the Universal Connector
// ──────────────────────────────────────────────────────────────────────────────

internal sealed class SessionOpenedValue
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string RequestId { get; init; } = string.Empty;
}

internal sealed class RequestUpdateValue
{
    [JsonPropertyName("state")]
    public string State { get; init; } = string.Empty;   // "detected" | "processing"

    [JsonPropertyName("message")]
    public string? Message { get; init; }
}

internal sealed class DialogFailedValue
{
    [JsonPropertyName("reason")]
    public string Reason { get; init; } = string.Empty;

    [JsonPropertyName("message")]
    public string? Message { get; init; }
}

internal sealed class ErrorValue
{
    [JsonPropertyName("code")]
    public int Code { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }
}

internal sealed class SpeechTranscriptValue
{
    [JsonPropertyName("origin")]
    public string Origin { get; init; } = string.Empty;   // "user" (caller STT) | "agent" (bot TTS)

    [JsonPropertyName("text")]
    public string Text { get; init; } = string.Empty;
}

/// <summary>Value payload for call.transfer and call.end events (spec §9.2).</summary>
internal sealed class CallVariablesValue
{
    /// <summary>Output variables nested under contextVariables per protocol spec §9.2.</summary>
    [JsonPropertyName("contextVariables")]
    public Dictionary<string, string>? ContextVariables { get; init; }

    public Dictionary<string, string> ToFlatDictionary() =>
        ContextVariables != null
            ? new Dictionary<string, string>(ContextVariables, StringComparer.OrdinalIgnoreCase)
            : [];
}
