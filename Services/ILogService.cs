using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Loggepector.Models;

namespace Loggepector.Services;

public interface ILogService
{
    (Guid Id, IReadOnlyList<ILogEntry> Entries) CurrentRound { get; }
    int Count { get; }
    TimeSpan Duration { get; }
    DateTime StartTime { get; }
    string? MapName { get; }
    string? RoundEndHtml { get; }
    void Replace(BigLogData data, CancellationToken token);
    void AttachRoundEnd(string html);
    IReadOnlyList<string> GetTypes();
    IReadOnlyList<string> GetCKeys();
    IReadOnlyDictionary<string, IReadOnlyList<PlayerJoin>> GetPlayerJoins();
    IReadOnlyDictionary<string, IReadOnlyList<PlayerAntagonist>> GetPlayerAntagonists();
    IReadOnlyList<ILogEntry> GetLogs(TimeSpan from, TimeSpan to, params string[] types);
    IReadOnlyList<ILogEntry> GetLogs(TimeSpan from, TimeSpan to, IReadOnlyList<string> types, IReadOnlyList<string> ckeys,
        string searchText = "", bool fuzzy = false, IReadOnlyList<LogMessagePart>? badges = null, CancellationToken cancellationToken = default);
}
