using System;

namespace Loggepector.Models;

public sealed record WebSocketCapture(long Sequence, DateTimeOffset Timestamp, string Kind, long Bytes, string Path, string Preview)
{
    public string Label => $"{Sequence} · {Timestamp:HH:mm:ss.fff} · {Kind} · {Bytes:N0} байт";
}
