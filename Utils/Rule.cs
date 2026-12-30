using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Loggepector.Models;

namespace Loggepector.Utils;

internal sealed record Rule(string Id, Regex Match, Rule.Extractor[] Extractors, Rule.Fragment[] Format, Regex? Coordinates, string? ResultType, string? FastMatch, bool Html, (Regex Pattern, LogMessagePartKind Kind)[] HtmlTags)
{
    private static readonly Regex Placeholder = new(@"\{(?<tag>[A-Za-z_][A-Za-z0-9_]*)\}");
    internal sealed record Extractor(string Tag, Regex? Pattern, string? Group, LogMessagePartKind Kind, Dictionary<string, string>? Values, bool RequiresKnownCharacter);
    internal sealed record Fragment(string Text, bool IsTag);

    internal static Rule GetFromJSON(string id, JsonElement root)
    {
        var kinds = root.TryGetProperty("tagKinds", out var configuredKinds) ? configuredKinds : default;
        var mappings = root.TryGetProperty("tagValues", out var configuredMappings) ? configuredMappings : default;
        var matcher = Compile(root.GetProperty("match").GetString()!);
        var knownTags = root.TryGetProperty("knownCharacterTags", out var knownCharacters)
            ? knownCharacters.EnumerateArray().Select(tag => tag.GetString()).ToHashSet(StringComparer.Ordinal)
            : null;
        var extractors = root.GetProperty("extractTags").EnumerateObject().Select(field =>
        {
            var tag = field.Name;
            var pattern = field.Value.GetString()!;
            var kind = LogMessagePartKind.Item;
            if (kinds.ValueKind != JsonValueKind.Undefined && kinds.TryGetProperty(tag, out var value))
                kind = Enum.Parse<LogMessagePartKind>(value.GetString()!, ignoreCase: true);
            Dictionary<string, string>? values = null;
            if (mappings.ValueKind != JsonValueKind.Undefined && mappings.TryGetProperty(tag, out var mapping))
                values = mapping.EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value.GetString()!, StringComparer.Ordinal);
            if (!pattern.StartsWith('@')) return new Extractor(tag, Compile(pattern), null, kind, values, knownTags?.Contains(tag) == true);
            var group = pattern[1..];
            return new Extractor(tag, null, group, kind, values, knownTags?.Contains(tag) == true);
        }).ToArray();
        var format = root.TryGetProperty("formatString", out var template) ? template.GetString() : null;
        var fragments = new List<Fragment>();
        var position = 0;
        foreach (Match placeholder in Placeholder.Matches(format ?? string.Empty))
        {
            var tag = placeholder.Groups["tag"].Value;
            fragments.Add(new Fragment(format![position..placeholder.Index], false));
            fragments.Add(new Fragment(tag, true));
            position = placeholder.Index + placeholder.Length;
        }
        if (format is not null) fragments.Add(new Fragment(format[position..], false));
        var coordinates = root.TryGetProperty("extractCoord", out var coordinatePattern)
            ? Compile(coordinatePattern.GetString()!) : null;
        return new Rule(id, matcher, extractors, fragments.ToArray(), coordinates,
            root.TryGetProperty("resultType", out var resultType) ? resultType.GetString()?.ToUpperInvariant() : null,
            root.TryGetProperty("fastMatch", out var prefix) ? prefix.GetString() : null,
            root.TryGetProperty("html", out var html) && html.GetBoolean(),
            root.TryGetProperty("htmlTags", out var htmlTags)
                ? htmlTags.EnumerateObject().Select(tag =>
                    (Compile(tag.Name), Enum.Parse<LogMessagePartKind>(tag.Value.GetString()!, true))).ToArray()
                : Array.Empty<(Regex, LogMessagePartKind)>());
    }

    internal static Regex Compile(string pattern) =>
        new(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
}
