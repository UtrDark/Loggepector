using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using DuckDB.NET.Data;
using Loggepector.Models;
using Loggepector.Utils;
using Loggepector.ViewModels;
using ModelContextProtocol;

namespace Loggepector.Services;

[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class TagJsonContext : JsonSerializerContext;

internal sealed class McpDatabase(ILogService logs, MainWindowViewModel window) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1);
    private DuckDBConnection? _connection;
    private string? _round;
    private string? _scope;
    private string? _snapshot;
    private IReadOnlyList<LogEntryViewModel>? _visible;
    private LogEntryViewModel[] _selected = [];

    internal async Task<string> QueryAsync(string round, string scope, string? snapshot, string sql, CancellationToken cancellation)
    {
        if (scope is not ("round" or "filtered" or "selected")) throw new McpException("scope: round, filtered или selected.");
        if (string.IsNullOrWhiteSpace(sql) || sql.Length > 16000) throw new McpException("Ожидается SQL длиной до 16000 символов.");
        await _gate.WaitAsync(cancellation);
        try
        {
            var current = logs.CurrentRound;
            if (current.Entries.Count == 0 || current.Id.ToString("N") != round)
                throw new McpException("Вызовите get_round для открытого раунда.");
            if (snapshot is not null)
            {
                if (_snapshot != snapshot || _scope != scope || _round != round)
                    throw new McpException("Снимок устарел или относится к другой области.");
            }
            else
            {
                var state = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (window.IsLoading) throw new McpException("Дождитесь завершения загрузки.");
                    return (window.Logs, Selected: window.SelectedLogs.ToArray());
                }, DispatcherPriority.Normal, cancellation);
                if (_scope != scope || _round != round || !ReferenceEquals(_visible, state.Logs) ||
                    !_selected.SequenceEqual(state.Selected))
                {
                    _connection?.Dispose();
                    _connection = null;
                    _snapshot = null;
                    _connection = Build(current.Entries, scope, state.Logs, state.Selected, cancellation);
                    _visible = state.Logs;
                    _selected = state.Selected;
                    _round = round;
                    _scope = scope;
                    _snapshot = Guid.NewGuid().ToString("N");
                }
            }
            var result = Execute(_connection!, sql, cancellation);
            if (logs.CurrentRound.Id != current.Id) throw new McpException("Раунд изменился.");
            return $"scope={scope} snapshot={_snapshot}\n{result}";
        }
        catch (DuckDBException error)
        {
            throw new McpException($"DuckDB: {error.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static DuckDBConnection Build(IReadOnlyList<ILogEntry> entries, string scope,
        IReadOnlyList<LogEntryViewModel> visible, LogEntryViewModel[] selected, CancellationToken cancellation)
    {
        var db = new DuckDBConnection("Data Source=:memory:");
        try
        {
            db.Open();
            using var setup = db.CreateCommand();
            setup.CommandText = """
                SET threads = 2;
                SET memory_limit = '512MB';
                SET temp_directory = '';
                SET autoinstall_known_extensions = false;
                SET autoload_known_extensions = false;
                SET enable_external_access = false;
                SET lock_configuration = true;
                CREATE TABLE events(id INTEGER, "timestamp" TIMESTAMP, "type" VARCHAR, message VARCHAR,
                    x INTEGER, y INTEGER, z INTEGER, channel VARCHAR, rule VARCHAR, tag_data VARCHAR,
                    in_filter BOOLEAN, in_selection BOOLEAN);
                CREATE TABLE players(ckey VARCHAR, character_name VARCHAR, job VARCHAR, antagonist VARCHAR);
                """;
            setup.ExecuteNonQuery();
            var filtered = visible.Select(row => row.Entry).ToHashSet(ReferenceEqualityComparer.Instance);
            var selection = selected.Select(row => row.Entry).ToHashSet(ReferenceEqualityComparer.Instance);
            var misc = new List<ILogEntry>();
            var tags = new Dictionary<string, string>();
            using (var appender = db.CreateAppender("events"))
            {
                for (var id = 0; id < entries.Count; id++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var entry = (LogEntry)entries[id];
                    var shown = filtered.Contains(entry);
                    var marked = selection.Contains(entry);
                    if (scope == "filtered" && !shown || scope == "selected" && !marked) continue;
                    if (entry.Type == "MISC") misc.Add(entry);
                    var location = entry.GetCoordinates();
                    tags.Clear();
                    if (entry.FormatTags is not null)
                        foreach (var (name, part) in entry.FormatTags)
                            if (part.Text.Length > 0)
                                tags[name] = part.Kind == LogMessagePartKind.CKey ? CKey.Normalize(part.Text)
                                    : LogMessageSanitizer.Clear(part.Text, entry.SensitiveKeys);
                    appender.CreateRow().AppendValue(id).AppendValue(entry.Timestamp).AppendValue(entry.Type)
                        .AppendValue(entry.GetClearLogMessage()).AppendValue(location?.X).AppendValue(location?.Y)
                        .AppendValue(location?.Z).AppendValue(entry.Channel).AppendValue(entry.FormatRuleId)
                        .AppendValue(JsonSerializer.Serialize(tags, TagJsonContext.Default.DictionaryStringString))
                        .AppendValue(shown).AppendValue(marked).EndRow();
                }
            }
            var players = new PlayerJoinService();
            players.Process(misc);
            using (var appender = db.CreateAppender("players"))
            {
                foreach (var (key, joins) in players.PlayerJoins)
                    foreach (var join in joins)
                    {
                        var roles = players.PlayerAntagonists.GetValueOrDefault(key, Array.Empty<PlayerAntagonist>())
                            .Where(role => role.CharName == join.CharName).Select(role => role.Role);
                        appender.CreateRow().AppendValue(key).AppendValue(join.CharName).AppendValue(join.Job)
                            .AppendValue(string.Join(", ", roles)).EndRow();
                    }
            }
            setup.CommandText = """
                CREATE VIEW logs AS
                    SELECT * EXCLUDE(tag_data), tag_data::JSON::MAP(VARCHAR,VARCHAR) AS tags,
                        tags['Actor'] AS actor, tags['Target'] AS target, tags['Action'] AS action,
                        tags['Item'] AS item, tags['Area'] AS area, tags['Damage'] AS damage,
                        try_cast(replace(tags['HP'], 'HP: ', '') AS DOUBLE) AS hp
                    FROM events;
                CREATE VIEW filtered AS FROM logs WHERE in_filter;
                CREATE VIEW selected AS FROM logs WHERE in_selection;
                CREATE VIEW attack AS FROM logs WHERE type = 'ATTACK';
                CREATE VIEW positions AS
                    SELECT id, "timestamp", actor, x, y, z, area, type FROM logs
                    WHERE x IS NOT NULL AND actor IS NOT NULL;
                """;
            setup.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static string Execute(DuckDBConnection db, string sql, CancellationToken cancellation)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT to_json(r)::VARCHAR FROM query(?) AS r LIMIT 201";
        command.Parameters.Add(new DuckDBParameter { Value = sql });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var registration = timeout.Token.Register(command.Cancel);
        using var reader = command.ExecuteReader();
        var output = new StringBuilder();
        var count = 0;
        while (reader.Read())
        {
            var row = reader.GetString(0);
            if (count == 200 || output.Length + row.Length > 48000)
                return $"rows={count} truncated=true; use LIMIT/OFFSET or fewer columns\n{output}";
            output.AppendLine(row);
            count++;
        }
        return $"rows={count} truncated=false\n{output}";
    }

    public void Dispose() => _connection?.Dispose();
}
