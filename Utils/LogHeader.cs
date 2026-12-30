using System;

namespace Loggepector.Utils;

internal static class LogHeader
{
    internal const int TimestampLength = 23;
    internal const int ClosingBracketIndex = TimestampLength + 1;

    internal static bool HasTimestampHeader(ReadOnlySpan<char> line) =>
        line.Length > ClosingBracketIndex && line[0] == '[' && line[ClosingBracketIndex] == ']';
}
