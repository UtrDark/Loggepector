using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Loggepector.Models;
using Loggepector.Utils;

namespace Loggepector.Services;

public sealed class WebSocketLogParser : IWebSocketLogParser
{
    private readonly Dictionary<long, (string Round, DateTimeOffset Start)> _rounds = new();
    private readonly HashSet<(long Connection, string Round, long Sequence)> _seen = new();
    private readonly Dictionary<long, HashSet<string>> _characterNames = new();
    private static readonly IReadOnlyDictionary<string, string> RadioClasses =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["radio"] = "145.9",
            ["sciradio"] = "135.1",
            ["comradio"] = "135.3",
            ["secradio"] = "135.9",
            ["medradio"] = "135.5",
            ["engradio"] = "135.7",
            ["suppradio"] = "134.7",
            ["servradio"] = "134.9",
            ["enteradio"] = "141.5",
            ["syndradio"] = "121.3",
            ["centcomradio"] = "133.7",
            ["aiprivradio"] = "144.7",
            ["redteamradio"] = "121.5",
            ["blueteamradio"] = "121.7",
            ["greenteamradio"] = "121.9",
            ["yellowteamradio"] = "122.1",
            ["justiceradio"] = "136.1"
        };

    private static readonly Regex Unicode = new(@"\\u(?<code>[0-9a-fA-F]{4})", RegexOptions.Compiled);
    private static readonly Regex Tags = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Attributes = new("""(?<name>[\w-]+)\s*=\s*(?:'(?<value>[^']*)'|"(?<value>[^"]*)"|(?<value>[^\s>]+))""", RegexOptions.Compiled);
    private static readonly Regex Ticket = new(@"(?:Ticket|Тикет)\s*#\d+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Coordinates = new(@"[?;&]x=(?<x>-?\d+);y=(?<y>-?\d+);z=(?<z>-?\d+)", RegexOptions.Compiled);
    private static readonly Regex Ignored = new(@"<(style|script)\b[^>]*>[\s\S]*?</\1>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public WebSocketLog? Parse(WebSocketCapture capture, long connection, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var type = root.GetProperty("type").GetString();
        var payload = root.GetProperty("payload");
        if (type is "ping/soft" or "ping/reply" or "verbs/init" or "verbs/add" or "verbs/remove") return null;
        if (type == "metadata")
        {
            var round = payload.GetProperty("round_id").ToString();
            var start = capture.Timestamp - TimeSpan.FromSeconds(payload.GetProperty("round_duration").GetDouble());
            if (!_rounds.TryGetValue(connection, out var previous) || previous.Round != round)
                _characterNames[connection] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _rounds[connection] = (round, start);
            return Create("SESSION", $"Сервер: {payload.GetProperty("server_name").GetString()} · Раунд {round} · Карта: {payload.GetProperty("map_name").GetString()}");
        }
        if (type == "roundrestart")
        {
            var result = Create("SESSION", "Перезапуск раунда");
            _rounds.Remove(connection);
            _characterNames.Remove(connection);
            _seen.RemoveWhere(key => key.Connection == connection);
            return result;
        }
        if (type == "player/set")
            return Create("PLAYER", $"Персонаж: {payload.GetProperty("character").GetString()} · Профессия: {payload.GetProperty("job").GetString()}");
        if (type != "chat/message") return Create("PROTOCOL", $"Неизвестное событие: {type}");
        using var message = JsonDocument.Parse(payload.GetString()!);
        var sequence = message.RootElement.GetProperty("sequence").GetInt64();
        var roundId = _rounds.TryGetValue(connection, out var current) ? current.Round : string.Empty;
        if (_seen.Contains((connection, roundId, sequence))) return null;
        var content = message.RootElement.GetProperty("content");
        var html = content.GetProperty("html").GetString()!;
        var explicitType = content.TryGetProperty("type", out var value) ? value.GetString() : null;
        var classes = Tags.Matches(html).Cast<Match>().SelectMany(tag => ReadAttributes(tag.Value)
            .Where(pair => pair.Key == "class").SelectMany(pair => pair.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var logType = Classify(explicitType, classes, Decode(Tags.Replace(html, " ")));
        var parts = ParseParts(html).ToList();
        var plainText = string.Concat(parts.Select(part => part.Text)).Trim();
        var ttvLocation = string.Empty;
        if (logType == "TTV" && FormatTtv(parts, plainText, out ttvLocation) is { } ttvParts) parts = ttvParts;
        var explosion = ExplosionLogEntry.TryCreate(new LogEntry(capture.Timestamp.LocalDateTime, logType, plainText, 0));
        if (explosion is not null)
        {
            logType = "EXPLOSION";
            parts = explosion.GetMessageParts(true).ToList();
        }
        if (!_characterNames.TryGetValue(connection, out var names))
            _characterNames[connection] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts.Where(part => part.Kind == LogMessagePartKind.CharacterName))
        {
            var name = part.Text.Trim();
            if (name.Length == 0) continue;
            names.Add(name);
            names.Add(Regex.Replace(name, @"\s+\([^()]+\)$", string.Empty));
        }
        if (logType is "NOTICE" or "EMOTE")
            for (var index = 0; index < parts.Count; index++)
            {
                var part = parts[index];
                if (part.Kind != LogMessagePartKind.Text) continue;
                var text = part.Text.TrimStart();
                var name = names.Where(name => text.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                    && (text.Length == name.Length || !char.IsLetterOrDigit(text[name.Length])))
                    .OrderByDescending(name => name.Length).FirstOrDefault();
                if (name is null) continue;
                parts.RemoveAt(index);
                var prefix = part.Text.Length - text.Length;
                if (prefix > 0) parts.Insert(index++, new LogMessagePart(part.Text[..prefix], LogMessagePartKind.Text));
                parts.Insert(index++, new LogMessagePart(text[..name.Length], LogMessagePartKind.CharacterName));
                if (text.Length > name.Length) parts.Insert(index, new LogMessagePart(text[name.Length..], LogMessagePartKind.Text));
            }
        var outerClasses = Tags.Matches(html).Cast<Match>().Select(tag => ReadAttributes(tag.Value))
            .FirstOrDefault(attributes => attributes.ContainsKey("class"));
        if (outerClasses is not null)
            foreach (var css in outerClasses["class"].Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct())
            {
                parts.Add(new LogMessagePart(" ", LogMessagePartKind.Text));
                parts.Add(new LogMessagePart(css, LogMessagePartKind.Class));
            }
        var coords = Coordinates.Match(html);
        var location = coords.Success ? $"· XYZ: {coords.Groups["x"]},{coords.Groups["y"]},{coords.Groups["z"]}" : string.Empty;
        if (explosion is not null && !coords.Success)
        {
            var explosionCoords = Regex.Match(plainText, @"\(\s*(?<x>-?\d+)\s*,\s*(?<y>-?\d+)\s*,\s*(?<z>-?\d+)\s*\)");
            if (explosionCoords.Success)
                location = $"· XYZ: {explosionCoords.Groups["x"]},{explosionCoords.Groups["y"]},{explosionCoords.Groups["z"]}";
        }
        if (ttvLocation.Length > 0) location = ttvLocation;
        _seen.Add((connection, roundId, sequence));
        return Create(logType, string.Concat(parts.Select(part => part.Text)), parts, location);

        WebSocketLog Create(string kind, string text, IReadOnlyList<LogMessagePart>? parts = null, string location = "")
        {
            var known = _rounds.TryGetValue(connection, out var round);
            return new WebSocketLog(capture.Sequence, connection, capture.Timestamp, known ? round.Round : "Без метаданных",
                kind, text, parts ?? new[] { new LogMessagePart(text, LogMessagePartKind.Text) }, json, capture.Path,
                known ? capture.Timestamp - round.Start : null, location);
        }
    }

    private static string Classify(string? type, HashSet<string> classes, string text)
    {
        if (Ticket.IsMatch(text) || classes.Contains("adminhelp") || classes.Contains("mentorhelp")) return "TICKETS";
        if (text.Contains("assembled a ttv bomb", StringComparison.OrdinalIgnoreCase)) return "TTV";
        if (type == "adminlog") return "ADMIN";
        if (type == "adminchat") return "ADMINSAY";
        if (type == "mentorchat") return "MENTOR";
        if (type == "prayer") return "PRAY";
        if (type == "adminpm") return "ADMINPRIVATE";
        if (classes.Any(c => c.Contains("announcement", StringComparison.OrdinalIgnoreCase)) || classes.Contains("boldannounce")) return "ANOUNCE";
        if (text.Contains("PDA Message -->", StringComparison.OrdinalIgnoreCase) || classes.Contains("pda")) return "PDA";
        if (classes.Contains("deadsay")) return "DEADCHAT";
        if (classes.Contains("emote")) return "EMOTE";
        if (classes.Contains("looc")) return "LOOC";
        if (classes.Contains("ooc") && text.Contains("OOC:", StringComparison.OrdinalIgnoreCase)) return "OOC";
        if (classes.Any(c => c.EndsWith("radio", StringComparison.OrdinalIgnoreCase))) return "RADIO";
        if (classes.Contains("whisper")) return "WHISPER";
        if (classes.Contains("say")) return "SAY";
        return "NOTICE";
    }

    private static List<LogMessagePart>? FormatTtv(IReadOnlyList<LogMessagePart> source, string text, out string location)
    {
        location = string.Empty;
        var match = Regex.Match(text,
            @"assembled a ttv bomb\s+(?<valve>.*?)\s+at\s+(?<area>.*?)\s*\(\s*(?<x>-?\d+)\s*,\s*(?<y>-?\d+)\s*,\s*(?<z>-?\d+)\s*\)\s*(?:\(\)\s*)*Tanks:\s*(?<tanks>.*?)\.?$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!match.Success) return null;
        var tanks = Regex.Matches(match.Groups["tanks"].Value,
            @"(?<name>[^()+]+?)\s*\(P:\s*(?<pressure>[^,]+?)\s*kPa,\s*T:\s*(?<temperature>[0-9.eE+-]+)\s*K\]?\)",
            RegexOptions.IgnoreCase);
        if (tanks.Count != 2) return null;
        var parts = new List<LogMessagePart>();
        foreach (var actor in source.TakeWhile(part => !part.Text.Contains("assembled a ttv bomb", StringComparison.OrdinalIgnoreCase))
                     .Where(part => part.Kind is LogMessagePartKind.CKey or LogMessagePartKind.CharacterName))
            Add(actor.Text, actor.Kind);
        Add("Assemble TTV", LogMessagePartKind.Action);
        Add(match.Groups["valve"].Value.Trim(), LogMessagePartKind.Item);
        Add(match.Groups["area"].Value.Trim(), LogMessagePartKind.Area);
        for (var index = 0; index < tanks.Count; index++)
        {
            if (index > 0) Add("+", LogMessagePartKind.Text);
            var tank = tanks[index];
            Add(tank.Groups["name"].Value.Trim(), LogMessagePartKind.Item);
            Add($"P: {tank.Groups["pressure"].Value.Trim()} kPa", LogMessagePartKind.Pressure);
            Add($"T: {tank.Groups["temperature"].Value.Trim()} K", LogMessagePartKind.Temperature);
        }
        var actorLocation = Regex.Match(text, @"\bat\s+(?<area>.*?)\s*\(\s*(?<x>-?\d+)\s*,\s*(?<y>-?\d+)\s*,\s*(?<z>-?\d+)\s*\)\s*(?:\(\)\s*)*assembled", RegexOptions.IgnoreCase);
        location = $"· TTV XYZ: {match.Groups["x"]},{match.Groups["y"]},{match.Groups["z"]}";
        if (actorLocation.Success)
        {
            location += $" · Персонаж: {actorLocation.Groups["area"].Value.Trim()} ({actorLocation.Groups["x"]},{actorLocation.Groups["y"]},{actorLocation.Groups["z"]})";
            if (!actorLocation.Groups["area"].Value.Trim().Equals(match.Groups["area"].Value.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                Add("from", LogMessagePartKind.Text);
                Add(actorLocation.Groups["area"].Value.Trim(), LogMessagePartKind.Area);
            }
        }
        return parts;

        void Add(string value, LogMessagePartKind kind)
        {
            if (parts.Count > 0) parts.Add(new LogMessagePart(" ", LogMessagePartKind.Text));
            parts.Add(new LogMessagePart(value, kind));
        }
    }

    private static IReadOnlyList<LogMessagePart> ParseParts(string html)
    {
        html = Ignored.Replace(EmojiMarkup.Replace(html), string.Empty);
        var parts = new List<LogMessagePart>();
        var radioClass = Tags.Matches(html).Cast<Match>().SelectMany(tag => ReadAttributes(tag.Value)
            .Where(pair => pair.Key == "class").SelectMany(pair => pair.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .FirstOrDefault(css => RadioClasses.ContainsKey(css));
        var stack = new List<(string Tag, LogMessagePartKind Kind, bool Skip)>();
        var position = 0;
        foreach (Match tag in Tags.Matches(html))
        {
            Add(html[position..tag.Index]);
            var source = tag.Value;
            var name = Regex.Match(source, @"^</?([\w]+)").Groups[1].Value.ToLowerInvariant();
            if (source.StartsWith("</", StringComparison.Ordinal))
            {
                var index = stack.FindLastIndex(item => item.Tag == name);
                if (index >= 0) stack.RemoveRange(index, stack.Count - index);
            }
            else if (name is "br" or "hr") Add("\n");
            else if (name is not ("img" or "input" or "meta" or "link"))
            {
                var attributes = ReadAttributes(source);
                var kind = stack.Count > 0 ? stack[^1].Kind : LogMessagePartKind.Text;
                var skip = stack.Count > 0 && stack[^1].Skip;
                if (attributes.TryGetValue("class", out var css) && css.Split(' ').Contains("name")) kind = LogMessagePartKind.CharacterName;
                if ((name is "b" or "strong") && kind == LogMessagePartKind.Text && html.Contains("deadsay", StringComparison.Ordinal)) kind = LogMessagePartKind.CharacterName;
                if (attributes.TryGetValue("href", out var href))
                {
                    if (href.Contains("priv_msg=", StringComparison.OrdinalIgnoreCase)) kind = LogMessagePartKind.CKey;
                    else if (href.Contains("follow=", StringComparison.OrdinalIgnoreCase) || href.Contains("admin_token=", StringComparison.OrdinalIgnoreCase)) skip = true;
                }
                stack.Add((name, kind, skip));
            }
            position = tag.Index + tag.Length;
        }
        Add(html[position..]);
        return parts;

        void Add(string source)
        {
            if (stack.Count > 0 && stack[^1].Skip) return;
            var text = Decode(source);
            var kind = stack.Count > 0 ? stack[^1].Kind : LogMessagePartKind.Text;
            foreach (var token in Regex.Split(text, @"(:emoji-[A-Za-z0-9_-]+:|(?:Ticket|Тикет)\s*#\d+|\[[^\]\r\n]+\])"))
            {
                if (token.Length == 0) continue;
                var emoji = EmojiMarkup.Token.Match(token);
                if (emoji.Success) parts.Add(new LogMessagePart(token, LogMessagePartKind.Emoji, emoji.Groups["name"].Value));
                else if (Ticket.IsMatch(token)) parts.Add(new LogMessagePart(token, LogMessagePartKind.Ticket));
                else if (kind == LogMessagePartKind.CharacterName && token.StartsWith('[') && token.EndsWith(']')) parts.Add(new LogMessagePart(token[1..^1], LogMessagePartKind.Channel, radioClass is null ? token[1..^1] : RadioClasses[radioClass]));
                else
                {
                    var actor = Regex.Match(token, @"^(?<key>[^\s/()]+)/\((?<name>[^)]+)\)$");
                    var name = Regex.Match(token, @"^/\((?<name>[^)]+)\)(?<rest>[\s\S]*)$");
                    if (actor.Success)
                    {
                        parts.Add(new LogMessagePart(actor.Groups["key"].Value, LogMessagePartKind.CKey));
                        parts.Add(new LogMessagePart(" ", LogMessagePartKind.Text));
                        parts.Add(new LogMessagePart(actor.Groups["name"].Value, LogMessagePartKind.CharacterName));
                    }
                    else if (name.Success)
                    {
                        parts.Add(new LogMessagePart(" ", LogMessagePartKind.Text));
                        parts.Add(new LogMessagePart(name.Groups["name"].Value, LogMessagePartKind.CharacterName));
                        parts.Add(new LogMessagePart(name.Groups["rest"].Value, string.IsNullOrWhiteSpace(name.Groups["rest"].Value) ? LogMessagePartKind.Text : kind));
                    }
                    else parts.Add(new LogMessagePart(token, string.IsNullOrWhiteSpace(token) ? LogMessagePartKind.Text : kind));
                }
            }
        }
    }

    private static Dictionary<string, string> ReadAttributes(string tag) => Attributes.Matches(tag).Cast<Match>()
        .GroupBy(match => match.Groups["name"].Value.ToLowerInvariant())
        .ToDictionary(group => group.Key, group => group.Last().Groups["value"].Value);

    private static string Decode(string text) => WebUtility.HtmlDecode(Unicode.Replace(text,
        match => ((char)int.Parse(match.Groups["code"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString())).Replace("\\\"", "\"");
}
