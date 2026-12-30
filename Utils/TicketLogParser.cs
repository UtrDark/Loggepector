using System;
using System.Globalization;
using System.Text.Json;
using Loggepector.Models;

namespace Loggepector.Utils;

internal sealed class TicketLogParser
{
    private int _nextNumber = 1;
    private string? _lastCreator;
    public ILogEntry? Parse(ILogEntry entry)
    {
        var source = (LogEntry)entry;
        if (entry.Type == "MISC" && source.Message.Contains("create_ticket", StringComparison.Ordinal) &&
            LogFormatRules.Current.MatchInput("ticketCreate", entry.Type, source.Message) is { Success: true } create)
        {
            var actor = LogFormatRules.Current.MatchInput("ticketActor", entry.Type, source.Message);
            if (!actor.Success)
                throw new JsonException("В записи create_ticket отсутствует автор тикета.");
            var creator = CKey.Normalize(actor.Groups["key"].Value);
            if (_lastCreator == creator)
                return null;

            using var document = JsonDocument.Parse(create.Groups["json"].Value);
            var message = document.RootElement.GetProperty("message").GetString();
            var type = document.RootElement.GetProperty("ticketType").GetString();
            _lastCreator = creator;
            var identity = actor.Groups["key"].Value + " " + actor.Groups["name"].Value;
            var number = _nextNumber++;
            var text = $"Ticket #{number.ToString(CultureInfo.InvariantCulture)}: {identity} created ({type}): {message}";
            return source with
            {
                Type = "TICKETS", Message = text,
                FormatRuleId = null, FormatRules = null, FormatTags = null
            };
        }
        if (LogFormatRules.Current.MatchInput("ticketNumber", entry.Type, source.Message).Success)
        {
            _lastCreator = null;
            return source with { Type = "TICKETS", FormatRuleId = null, FormatTags = null };
        }
        if (entry.Type == "TICKETS")
            _lastCreator = null;
        return entry;
    }
}
