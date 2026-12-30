using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Loggepector.Models;

namespace Loggepector.Utils;

internal sealed class LogFormatRules
{
    private static readonly Lazy<LogFormatRules> Shared = new(() => Load(Path.Combine(AppContext.BaseDirectory, "LogRules")));
    internal static LogFormatRules Current => Shared.Value;
    private readonly Dictionary<string, Dictionary<string, List<(Regex Pattern, string? ResultType)>>> _inputRules = new(StringComparer.Ordinal);
    private readonly List<(Regex Pattern, string ResultType)> _tagTypes = new();
    private readonly Dictionary<string, Rule> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Rule>> _byType = new(StringComparer.OrdinalIgnoreCase);

    internal static LogFormatRules Load(string directory)
    {
        var rules = new LogFormatRules();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").OrderBy(path => path, StringComparer.Ordinal))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            rules.AddRule(Path.GetFileNameWithoutExtension(path), json.RootElement);
        }
        return rules;
    }

    private void AddRule(string id, JsonElement root)
    {
        var type = root.GetProperty("type").GetString()!;
        if (root.TryGetProperty("classifyTag", out var classification))
        {
            var pattern = Rule.Compile(classification.GetProperty("match").GetString()!);
            _tagTypes.Add((pattern, classification.GetProperty("resultType").GetString()!.ToUpperInvariant()));
            return;
        }
        if (root.TryGetProperty("stage", out var stage))
        {
            AddInputRules(root, stage, type);
            return;
        }

        var rule = Rule.GetFromJSON(id, root);
        _byId.Add(id, rule);
        if (!_byType.TryGetValue(type, out var typed))
            _byType.Add(type, typed = new());
        typed.Add(rule);
    }

    private void AddInputRules(JsonElement root, JsonElement stageProperty, string type)
    {
        var stage = stageProperty.GetString()!;
        var pattern = Rule.Compile(root.GetProperty("match").GetString()!);
        var types = root.TryGetProperty("types", out var extraTypes)
            ? extraTypes.EnumerateArray().Select(value => value.GetString()!)
            : new[] { type };
        if (!_inputRules.TryGetValue(stage, out var byType))
            _inputRules.Add(stage, byType = new(StringComparer.OrdinalIgnoreCase));
        foreach (var inputType in types)
        {
            if (!byType.TryGetValue(inputType, out var patterns))
                byType.Add(inputType, patterns = new());
            var inputResultType = root.TryGetProperty("resultTypes", out var outputs) &&
                outputs.TryGetProperty(inputType, out var output) ? output.GetString() : null;
            patterns.Add((pattern, inputResultType));
        }
    }

    internal LogEntry PrepareInput(LogEntry entry)
    {
        if (MatchInput("radio", entry.Type, entry.Message, out var resultType) is { Success: true } match)
            entry = entry with
            {
                Type = resultType,
                Channel = match.Groups["channel"].Value,
                Message = match.Groups["speaker"].Value + match.Groups["message"].Value
            };

        return entry;
    }

    internal Regex GetPattern(string stage) =>
        _inputRules.TryGetValue(stage, out var byType) && byType.TryGetValue("*", out var patterns) && patterns.Count == 1
            ? patterns[0].Pattern
            : throw new InvalidDataException($"Ожидалось одно правило LogRules для этапа {stage}.");

    internal Match MatchInput(string stage, string type, string input) =>
        MatchInput(stage, type, input, out _);

    internal Match MatchInput(string stage, string type, string input, out string resultType)
    {
        resultType = type;
        if (_inputRules.TryGetValue(stage, out var byType) &&
            (byType.TryGetValue(type, out var patterns) || byType.TryGetValue("*", out patterns)))
            foreach (var (pattern, output) in patterns)
            {
                var match = pattern.Match(input);
                if (!match.Success) continue;
                resultType = output ?? type;
                return match;
            }
        return Match.Empty;
    }

    internal LogEntry Apply(LogEntry entry)
    {
        var typed = MatchRules(entry, entry.Type);
        if (typed.Type != "FORBIDDEN")
            foreach (var (pattern, resultType) in _tagTypes)
            {
                var tag = pattern.Match(entry.GetRawMessage()).Groups["tag"];
                if (!tag.Success || tag.Length == 0) continue;
                if (resultType != typed.Type)
                {
                    var classified = entry with { Type = resultType };
                    typed = MatchRules(classified, resultType);
                }
                break;
            }

        if (typed.FormatRuleId is null)
            typed = MatchRules(typed, "*");
        var coordinates = typed.RuleCoordinates;
        if (coordinates is null && _byType.TryGetValue("*", out var fallback))
            foreach (var rule in fallback)
            {
                if (rule.Coordinates is null || !HasPrefix(rule, entry.Message) || !rule.Match.IsMatch(entry.Message)) continue;
                coordinates = ReadCoordinates(rule.Coordinates, entry.GetRawMessage());
                if (coordinates is not null) break;
            }
        return typed with { FormatRules = this, RuleCoordinates = coordinates };
    }

    private LogEntry MatchRules(LogEntry entry, string type)
    {
        if (!_byType.TryGetValue(type, out var rules)) return entry;
        foreach (var rule in rules)
        {
            if (rule.Format.Length == 0) continue;
            var input = entry.Message;
            if (!HasPrefix(rule, input)) continue;
            var matched = rule.Match.Match(input);
            if (!matched.Success) continue;
            var values = new Dictionary<string, LogMessagePart>(StringComparer.Ordinal);
            foreach (var extractor in rule.Extractors)
            {
                string text;
                if (extractor.Group is { } group)
                    text = matched.Groups[group].Value;
                else
                {
                    var match = extractor.Pattern!.Match(input);
                    if (!match.Success) continue;
                    var capture = match.Groups["value"];
                    text = capture.Success ? capture.Value : match.Value;
                }
                if (extractor.Kind == LogMessagePartKind.CKey && text == "*no key*") text = string.Empty;
                if (extractor.Values?.TryGetValue(text, out var label) == true) text = label;

                var channel = extractor.Kind is LogMessagePartKind.Channel or LogMessagePartKind.Emoji ? text : null;
                var kind = extractor.RequiresKnownCharacter && entry.CharacterNames?.Contains(text.Trim()) != true
                    ? LogMessagePartKind.Text : extractor.Kind;
                values.Add(extractor.Tag, new LogMessagePart(text, kind, channel));
            }
            if (values.Count == rule.Extractors.Length)
                return entry with
                {
                    Type = rule.ResultType ?? entry.Type,
                    FormatRuleId = rule.Id,
                    FormatTags = values,
                    FormatRules = this,
                    RuleCoordinates = ReadCoordinates(rule.Coordinates, entry.Message)
                };
        }
        return entry;
    }

    private static bool HasPrefix(Rule rule, string text) =>
        rule.FastMatch is null || text.StartsWith(rule.FastMatch, StringComparison.OrdinalIgnoreCase);

    private static (int X, int Y, int Z)? ReadCoordinates(Regex? pattern, string message)
    {
        var match = pattern?.Match(message);
        if (match is not { Success: true }) return null;
        return (Read("x"), Read("y"), Read("z"));

        int Read(string group) => int.Parse(match.Groups[group].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    internal IReadOnlyList<LogMessagePart> Render(string id, IReadOnlyDictionary<string, LogMessagePart> values, bool showArea, string? channel)
    {
        var parts = new List<LogMessagePart>();
        var rule = _byId[id];
        foreach (var fragment in rule.Format)
        {
            var part = fragment.IsTag ? values[fragment.Text] : new LogMessagePart(fragment.Text, LogMessagePartKind.Text);
            if (part.Text.Length > 0 && (showArea || part.Kind != LogMessagePartKind.Area))
            {
                if (fragment.IsTag && rule.Html) AppendHtml(parts, part, rule.HtmlTags);
                else parts.Add(part);
            }
        }
        if (!parts.Any(part => part.Kind == LogMessagePartKind.Channel)) LogMessageHighlights.AddChannel(parts, channel);
        return LogMessageHighlights.ExpandEmoji(parts);
    }

    private static void AppendHtml(List<LogMessagePart> parts, LogMessagePart part,
        (Regex Pattern, LogMessagePartKind Kind)[] tags)
    {
        var matches = tags.SelectMany(tag => tag.Pattern.Matches(part.Text).Cast<Match>()
            .Select(match => (Match: match, Kind: tag.Kind))).OrderBy(tag => tag.Match.Index);
        var offset = 0;
        foreach (var (match, kind) in matches)
        {
            if (match.Index < offset || match.Length == 0) continue;
            Append(part.Text[offset..match.Index], part.Kind);
            var value = match.Groups["value"];
            Append(value.Success ? value.Value : match.Value, kind);
            offset = match.Index + match.Length;
        }
        Append(part.Text[offset..], part.Kind);

        void Append(string html, LogMessagePartKind kind)
        {
            var text = LogHtml.ToText(html);
            if (text.Length > 0) parts.Add(part with { Text = text, Kind = kind });
        }
    }
}
