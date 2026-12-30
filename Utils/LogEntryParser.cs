using System;
using System.Globalization;
using Loggepector.Models;

namespace Loggepector.Utils;

public static class LogEntryParser
{
    private const string TimestampFormat = "yyyy-MM-dd HH:mm:ss.fff";
    public static ILogEntry? Parse(string text, int lineNumber)
    {
        if (!LogHeader.HasTimestampHeader(text.AsSpan()) ||
            !DateTime.TryParseExact(text.AsSpan(1, LogHeader.TimestampLength),
                TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
            return null;

        var type = ReadType(text, out var start);
        var message = text.AsSpan(start).TrimStart(' ').ToString();
        return LogFormatRules.Current.PrepareInput(new LogEntry(timestamp, type, message, lineNumber)
        {
            RawMessage = text,
            RawBodyOffset = start
        });
    }

    private static string ReadType(string text, out int start)
    {
        start = LogHeader.ClosingBracketIndex + 1;
        var payload = text.AsSpan(start);
        var separator = payload.IndexOf(':');
        if (separator <= 0) return string.Empty;

        var type = payload[..separator].Trim(' ');

        start += separator + 1;
        return type.ToString();
    }
}
