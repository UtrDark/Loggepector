using System.Collections.Generic;

namespace Loggepector.Models;

public sealed record WebSocketWindowSettings
{
    public int X { get; init; }
    public int Y { get; init; }
    public double Width { get; init; } = 1100;
    public double Height { get; init; } = 750;
    public string State { get; init; } = "Normal";
    public bool FollowTail { get; init; } = true;
    public string Query { get; init; } = string.Empty;
    public string FindText { get; init; } = string.Empty;
    public bool IsFindVisible { get; init; }
    public string? TypePreset { get; init; }
    public Dictionary<string, bool?> TypeFilters { get; init; } = new();
    public LogMessagePart[] Badges { get; init; } = [];
}
