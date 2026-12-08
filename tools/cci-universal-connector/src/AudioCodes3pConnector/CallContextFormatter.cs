using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace AudioCodes3pConnector;

/// <summary>
/// Custom console log formatter that places MDC-style call-context properties
/// (SipCallId, CcaiSessionId) between the log level and the category name:
///
///   2026-05-22 13:34:07.016 dbug: SipCallId=885e22f5 CcaiSessionId=f2c7c99e AudioCodes3pConnector.CallSession[0] Starting call session...
///
/// When no scope is active the format is:
///
///   2026-05-22 13:34:09.974 info: AudioCodes3pConnector.ConnectorService[0] Universal on-prem connector started
/// </summary>
internal sealed class CallContextFormatter : ConsoleFormatter
{
    public const string FormatterName = "callContext";

    public CallContextFormatter() : base(FormatterName) { }

    public override void Write<TState>(
        in LogEntry<TState> logEntry,
        IExternalScopeProvider? scopeProvider,
        TextWriter textWriter)
    {
        textWriter.Write(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff "));
        textWriter.Write(LevelToString(logEntry.LogLevel));
        textWriter.Write(": ");

        WriteScopeProperties(scopeProvider, textWriter);

        textWriter.Write(logEntry.Category);
        textWriter.Write('[');
        textWriter.Write(logEntry.EventId.Id);
        textWriter.Write("] ");

        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (!string.IsNullOrEmpty(message))
            textWriter.Write(message);

        if (logEntry.Exception != null)
        {
            textWriter.Write(" -- ");
            textWriter.Write(logEntry.Exception);
        }

        textWriter.WriteLine();
    }

    // Collects key=value pairs from all active scopes, deduplicating by key so that
    // nested scopes (e.g. CallSession opening a scope inside a ConnectorService scope)
    // don't repeat the same key twice. The innermost scope wins on collision.
    private static void WriteScopeProperties(IExternalScopeProvider? scopeProvider, TextWriter writer)
    {
        if (scopeProvider == null) return;

        var props = new Dictionary<string, object?>(StringComparer.Ordinal);
        scopeProvider.ForEachScope((scope, dict) =>
        {
            if (scope is not IEnumerable<KeyValuePair<string, object?>> kvps) return;
            foreach (var (key, value) in kvps)
            {
                if (key == "{OriginalFormat}") continue;
                dict[key] = value; // innermost scope overwrites outermost
            }
        }, props);

        foreach (var (key, value) in props)
        {
            writer.Write(key);
            writer.Write('=');
            writer.Write(value);
            writer.Write(' ');
        }
    }

    private static string LevelToString(LogLevel level) => level switch
    {
        LogLevel.Trace       => "trce",
        LogLevel.Debug       => "dbug",
        LogLevel.Information => "info",
        LogLevel.Warning     => "warn",
        LogLevel.Error       => "fail",
        LogLevel.Critical    => "crit",
        _                    => "none"
    };
}
