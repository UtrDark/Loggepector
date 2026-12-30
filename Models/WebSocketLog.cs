using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using Avalonia.Media;

namespace Loggepector.Models;

public sealed record WebSocketLog(long Id, long Connection, DateTimeOffset Received, string Round,
    string Type, string Text, IReadOnlyList<LogMessagePart> Parts, string Raw, string Path,
    TimeSpan? RoundTime, string Location)
{
    private static readonly Regex Unicode = new(@"\\+u(?<code>[0-9a-fA-F]{4})", RegexOptions.Compiled);
    private string? _readableRaw;
    public string ReadableRaw => _readableRaw ??= Unicode.Replace(Raw,
        match => ((char)int.Parse(match.Groups["code"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
    public string TimeLabel => Received.ToString("HH:mm:ss.fff");
    public string RoundTimeLabel => RoundTime is { } time ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}" : "—";
    public IBrush TypeColor => LogDisplayConfig.GetType(Type).Foreground;
    public IBrush Background => LogDisplayConfig.GetType(Type).Background;
    public string SourceLabel => $"Клиент #{Connection} · {Round} · Получено {Received:HH:mm:ss.fff} · Время раунда ≈ {RoundTimeLabel} {Location}";
}
