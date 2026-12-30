using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Loggepector.Models;
using Loggepector.Filters;
using Loggepector.Utils;

namespace Loggepector.Services;

public sealed class LogService(IPlayerJoinService playerJoinService) : ILogService
{
    private static readonly Regex LoadingMap = new(
        @"^\[[^\]\r\n]+\] DEBUG: ?Loading (?<map>[^\r\n]+?)\.{3}[ \t]*$", RegexOptions.Compiled);
    private Snapshot? _snapshot;

    public (Guid Id, IReadOnlyList<ILogEntry> Entries) CurrentRound
    {
        get
        {
            var snapshot = Volatile.Read(ref _snapshot);
            return snapshot is null ? (Guid.Empty, Array.Empty<ILogEntry>()) : (snapshot.Id, snapshot.Entries);
        }
    }

    public int Count => Volatile.Read(ref _snapshot)?.Count ?? 0;

    public DateTime StartTime => (Volatile.Read(ref _snapshot)
        ?? throw new InvalidOperationException("Лог ещё не загружен.")).StartTime;

    public TimeSpan Duration => Volatile.Read(ref _snapshot)?.Duration ?? TimeSpan.Zero;

    public string? MapName => Volatile.Read(ref _snapshot)?.MapName;
    public string? RoundEndHtml => Volatile.Read(ref _snapshot)?.RoundEndHtml;

    public void Replace(BigLogData data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var snapshot = CreateSnapshot(data.Entries, data.MapName, data.PlayerKeys, data.RoundEndHtml);
        token.ThrowIfCancellationRequested();
        playerJoinService.Process(snapshot.Entries.Where(entry => entry.Type == "MISC"));
        Volatile.Write(ref _snapshot, snapshot);
    }

    public void AttachRoundEnd(string html)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        Volatile.Write(ref _snapshot, snapshot is null
            ? new Snapshot(default, TimeSpan.Zero, 0, Array.Empty<ILogEntry>(), new Dictionary<string, Regex>(), null, html)
            : snapshot with { RoundEndHtml = html });
    }

    public IReadOnlyList<string> GetTypes() =>
        Volatile.Read(ref _snapshot)!.Entries.Select(entry => entry.Type).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(type => type, StringComparer.Ordinal).ToArray();

    public IReadOnlyList<string> GetCKeys() =>
        Volatile.Read(ref _snapshot)!.Players.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray();

    public IReadOnlyDictionary<string, IReadOnlyList<PlayerJoin>> GetPlayerJoins() =>
        playerJoinService.PlayerJoins;

    public IReadOnlyDictionary<string, IReadOnlyList<PlayerAntagonist>> GetPlayerAntagonists() =>
        playerJoinService.PlayerAntagonists;

    public IReadOnlyList<ILogEntry> GetLogs(TimeSpan from, TimeSpan to, params string[] types) =>
        GetLogs(from, to, types, Array.Empty<string>());

    public IReadOnlyList<ILogEntry> GetLogs(TimeSpan from, TimeSpan to, IReadOnlyList<string> types,
        IReadOnlyList<string> ckeys, string searchText = "", bool fuzzy = false, IReadOnlyList<LogMessagePart>? badges = null, CancellationToken cancellationToken = default)
    {
        var snapshot = Volatile.Read(ref _snapshot)!;
        ILogFilter[] filters =
        [
            new TimeLogFilter(snapshot.StartTime, from, to),
            new TypeLogFilter(types),
            new PlayerLogFilter(ckeys, snapshot.Players),
            new TextLogFilter(searchText, fuzzy, badges)
        ];
        IEnumerable<ILogEntry> entries = snapshot.Entries;
        for (var index = 0; index < filters.Length; index++)
        {
            entries = filters[index].Apply(entries);
            if (index == 0 && cancellationToken.CanBeCanceled)
                entries = entries.Where(entry =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return true;
                });
        }
        return entries.ToArray();
    }

    private static Snapshot CreateSnapshot(IReadOnlyList<ILogEntry> entries, string? detectedMap = null, IReadOnlyList<string>? playerKeys = null, string? roundEndHtml = null)
    {
        Regex? sensitiveKeys = null;
        IReadOnlySet<string>? characterNames = null;
        Parallel.Invoke(
            () => sensitiveKeys = LogMessageSanitizer.CreateKeyPattern(entries),
            () => characterNames = LogMessageHighlights.GetCharacterNames(entries));
        var rules = LogFormatRules.Current;
        var sorted = entries.Select(entry => rules.Apply(((LogEntry)entry) with { SensitiveKeys = sensitiveKeys, CharacterNames = characterNames }))
            .OrderBy(entry => entry.Timestamp).ThenBy(entry => entry.LineNumber)
            .ToArray();
        var startTime = sorted.Length == 0 ? default : sorted[0].Timestamp;
        var tickets = new TicketLogParser();
        sorted = sorted.Select(entry =>
        {
            var ticket = (LogEntry?)tickets.Parse(entry);
            return ticket is null || ReferenceEquals(ticket, entry) ? ticket : rules.Apply(ticket);
        }).OfType<LogEntry>().ToArray();
        var duration = sorted.Length == 0 ? TimeSpan.Zero : sorted[^1].Timestamp - startTime;
        var players = entries.Where(entry => entry.Type == "ACCESS")
            .Select(entry => Regex.Match(entry.GetRawMessage(), @"^\[[^\]\r\n]+\] ACCESS: ?Mob Login: (?<key>.+?)/\("))
            .Where(match => match.Success)
            .Select(match => match.Groups["key"].Value)
            .Concat(playerKeys ?? Array.Empty<string>())
            .Where(key => key != "*no key*")
            .GroupBy(CKey.Normalize)
            .Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => new Regex(
                @"(?<![\p{L}\p{N}_-])(?:" +
                string.Join("|", group.Append(group.Key).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(key => key.Length).Select(Regex.Escape)) +
                @")(?![\p{L}\p{N}_-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        var mapName = sorted.Where(entry => entry.Type == "DEBUG")
            .Select(entry => LoadingMap.Match(entry.GetRawMessage())).FirstOrDefault(match => match.Success)
            ?.Groups["map"].Value;
        return new Snapshot(startTime, duration, sorted.Length, sorted, players, mapName ?? detectedMap, roundEndHtml);
    }

    private sealed record Snapshot(DateTime StartTime, TimeSpan Duration, int Count, ILogEntry[] Entries,
        Dictionary<string, Regex> Players, string? MapName, string? RoundEndHtml)
    {
        public Guid Id { get; } = Guid.NewGuid();
    }
}
