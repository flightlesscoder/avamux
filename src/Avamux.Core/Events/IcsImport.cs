using System.Globalization;
using System.Text;

namespace Avamux.Core.Events;

/// <summary>An event read from an iCalendar file, with what could not be carried over.</summary>
public sealed record IcsEvent(EventItem Item, IReadOnlyList<string> Notes);

/// <summary>
/// Reads the events (VEVENT) of an iCalendar (.ics) file into avamux's events: title, notes, place, start and end
/// (converted to local time), all-day days, and repeats that avamux can express (daily, weekly on given days,
/// monthly on the same date, yearly, every N minutes or hours; until a date or a number of times; skipped dates).
/// Anything else (a repeat on "the second Tuesday", changed single occurrences, reminders) is described in the
/// event's notes so nothing is dropped without a word.
/// </summary>
public static class IcsImport
{
    public static IReadOnlyList<IcsEvent> Read(string text)
    {
        var events = new List<IcsEvent>();
        List<(string Name, Dictionary<string, string> Params, string Value)>? current = null;
        var depth = 0; // components nested inside the event (alarms)
        foreach (var line in Unfold(text))
        {
            var (name, ps, value) = Parse(line);
            if (name == "BEGIN")
            {
                if (current is not null) depth++;
                else if (value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)) { current = []; depth = 0; }
                continue;
            }
            if (name == "END")
            {
                if (current is null) continue;
                if (depth > 0) { depth--; continue; }
                if (value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    if (Convert(current) is { } e) events.Add(e);
                    current = null;
                }
                continue;
            }
            if (current is not null && depth == 0) current.Add((name, ps, value));
        }
        return events;
    }

    /// <summary>The logical lines: a line that starts with a space or tab continues the one before it.</summary>
    private static IEnumerable<string> Unfold(string text)
    {
        var sb = new StringBuilder();
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length > 0 && raw[0] is ' ' or '\t') { sb.Append(raw, 1, raw.Length - 1); continue; }
            if (sb.Length > 0) yield return sb.ToString();
            sb.Clear().Append(raw);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    /// <summary>NAME;PARAM=value;PARAM="quoted:value":VALUE.</summary>
    private static (string Name, Dictionary<string, string> Params, string Value) Parse(string line)
    {
        var ps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var quoted = false;
        var colon = -1;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ':' && !quoted) { colon = i; break; }
        }
        if (colon < 0) return (line.Trim().ToUpperInvariant(), ps, "");
        var head = line[..colon];
        var parts = new List<string>();
        var start = 0;
        quoted = false;
        for (var i = 0; i < head.Length; i++)
        {
            if (head[i] == '"') quoted = !quoted;
            else if (head[i] == ';' && !quoted) { parts.Add(head[start..i]); start = i + 1; }
        }
        parts.Add(head[start..]);
        foreach (var p in parts.Skip(1))
        {
            var eq = p.IndexOf('=');
            if (eq > 0) ps[p[..eq]] = p[(eq + 1)..].Trim('"');
        }
        return (parts[0].Trim().ToUpperInvariant(), ps, line[(colon + 1)..]);
    }

    private static string Unescape(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                var c = s[++i];
                sb.Append(c is 'n' or 'N' ? '\n' : c);
            }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static IcsEvent? Convert(List<(string Name, Dictionary<string, string> Params, string Value)> props)
    {
        (string Name, Dictionary<string, string> Params, string Value)? Get(string name) =>
            props.FirstOrDefault(p => p.Name == name) is { Name: not null } p ? p : null;
        var notes = new List<string>();
        if (Get("RECURRENCE-ID") is not null) return null; // a changed single occurrence of another event: its series is imported instead
        if (Get("DTSTART") is not { } dtstart) return null;
        var start = When(dtstart.Value, dtstart.Params, out var allDay, notes);
        if (start is null) return null;

        var item = new EventItem
        {
            Kind = EventKind.Calendar,
            Title = Get("SUMMARY") is { } summary && Unescape(summary.Value).Trim() is { Length: > 0 } t ? t : "(no title)",
            Location = Get("LOCATION") is { } loc && Unescape(loc.Value).Trim() is { Length: > 0 } l ? l : null,
            Uid = Get("UID")?.Value.Trim() is { Length: > 0 } uid ? uid : null,
            Start = start.Value,
            AllDay = allDay,
        };
        var description = Get("DESCRIPTION") is { } d ? Unescape(d.Value).Trim() : "";
        if (Get("URL") is { } url && url.Value.Trim().Length > 0 && !description.Contains(url.Value.Trim(), StringComparison.Ordinal))
            description = (description + "\n\n" + url.Value.Trim()).Trim();

        if (Get("DTEND") is { } dtend && When(dtend.Value, dtend.Params, out _, notes) is { } end)
            item.End = allDay ? end.Date.AddSeconds(-1) : end; // an all-day end is the day after the last one
        else if (Get("DURATION") is { } dur && Duration(dur.Value) is { } length)
            item.End = allDay ? item.Start.Add(length).Date.AddSeconds(-1) : item.Start.Add(length);
        else if (allDay) item.End = item.Start.Date.AddDays(1).AddSeconds(-1);
        if (item.End is { } e2 && e2 < item.Start) item.End = null;

        if (Get("RRULE") is { } rrule) Repeat(item, rrule.Value, notes);
        foreach (var ex in props.Where(p => p.Name == "EXDATE"))
            foreach (var v in ex.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (When(v, ex.Params, out _, notes) is { } skipped) item.SkippedDates.Add(DateOnly.FromDateTime(skipped));
        if (props.Any(p => p.Name == "RDATE")) notes.Add("It also happens on extra dates (RDATE), which were not imported.");
        if (Get("STATUS")?.Value.Trim().Equals("CANCELLED", StringComparison.OrdinalIgnoreCase) == true)
        {
            notes.Add("The calendar marks it as cancelled.");
            item.Enabled = false;
        }
        if (notes.Count > 0) description = (description + "\n\n" + string.Join("\n", notes.Select(n => "- Imported: " + n))).Trim();
        item.Notes = description.Length > 0 ? description : null;
        return new IcsEvent(item, notes);
    }

    /// <summary>A DATE or DATE-TIME value as local time: UTC (…Z), in a named time zone (TZID), or floating (local already).</summary>
    private static DateTime? When(string value, Dictionary<string, string> ps, out bool dateOnly, List<string> notes)
    {
        value = value.Trim();
        dateOnly = false;
        if (value.Length == 8 || ps.TryGetValue("VALUE", out var kind) && kind.Equals("DATE", StringComparison.OrdinalIgnoreCase))
        {
            dateOnly = true;
            return DateTime.TryParseExact(value[..Math.Min(8, value.Length)], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? Plain(day) : null;
        }
        var utc = value.EndsWith('Z');
        if (!DateTime.TryParseExact(value.TrimEnd('Z'), ["yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return null;
        if (utc) return Plain(DateTime.SpecifyKind(t, DateTimeKind.Utc).ToLocalTime());
        if (ps.TryGetValue("TZID", out var tzid) && Zone(tzid) is { } zone)
            return Plain(TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), zone, TimeZoneInfo.Local));
        if (ps.TryGetValue("TZID", out var unknown) && !notes.Any(n => n.Contains(unknown, StringComparison.Ordinal)))
            notes.Add($"The time zone \"{unknown}\" is not one this computer knows, so its times were read as local time.");
        return Plain(t);
    }

    /// <summary>Local wall-clock time, kept as events made in avamux keep it (no kind, so it is saved without an offset).</summary>
    private static DateTime Plain(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Unspecified);

    private static TimeZoneInfo? Zone(string id)
    {
        id = id.Trim().Trim('/');
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception) { }
        // Some calendars put a prefix before the IANA name ("/mozilla.org/20050126_1/Europe/Paris").
        var slash = id.Split('/');
        for (var i = 1; i < slash.Length - 1; i++)
            try { return TimeZoneInfo.FindSystemTimeZoneById(string.Join('/', slash[i..])); }
            catch (Exception) { }
        return null;
    }

    /// <summary>An iCalendar duration: P1D, PT1H30M, P2W, -PT15M.</summary>
    public static TimeSpan? Duration(string value)
    {
        value = value.Trim().ToUpperInvariant();
        var negative = value.StartsWith('-');
        value = value.TrimStart('+', '-');
        if (!value.StartsWith('P')) return null;
        var total = TimeSpan.Zero;
        var number = 0;
        var inTime = false;
        foreach (var c in value[1..])
        {
            if (char.IsAsciiDigit(c)) { number = number * 10 + (c - '0'); continue; }
            switch (c)
            {
                case 'T': inTime = true; continue;
                case 'W': total += TimeSpan.FromDays(7 * number); break;
                case 'D': total += TimeSpan.FromDays(number); break;
                case 'H' when inTime: total += TimeSpan.FromHours(number); break;
                case 'M' when inTime: total += TimeSpan.FromMinutes(number); break;
                case 'S' when inTime: total += TimeSpan.FromSeconds(number); break;
                default: return null;
            }
            number = 0;
        }
        return negative ? -total : total;
    }

    private static readonly Dictionary<string, DayOfWeek> Days = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MO"] = DayOfWeek.Monday, ["TU"] = DayOfWeek.Tuesday, ["WE"] = DayOfWeek.Wednesday, ["TH"] = DayOfWeek.Thursday,
        ["FR"] = DayOfWeek.Friday, ["SA"] = DayOfWeek.Saturday, ["SU"] = DayOfWeek.Sunday,
    };

    /// <summary>An RRULE as avamux's repeat, as near as it goes; what it cannot say goes into <paramref name="notes"/>.</summary>
    private static void Repeat(EventItem item, string rule, List<string> notes)
    {
        var parts = rule.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0].ToUpperInvariant(), p => p[1], StringComparer.OrdinalIgnoreCase);
        var r = item.Recurrence;
        var interval = parts.TryGetValue("INTERVAL", out var iv) && int.TryParse(iv, out var n) && n > 0 ? n : 1;
        r.Interval = interval;
        switch (parts.GetValueOrDefault("FREQ")?.ToUpperInvariant())
        {
            case "MINUTELY": r.Freq = RecurrenceFreq.Interval; r.IntervalMinutes = interval; r.Interval = 1; break;
            case "HOURLY": r.Freq = RecurrenceFreq.Interval; r.IntervalMinutes = interval * 60; r.Interval = 1; break;
            case "DAILY": r.Freq = RecurrenceFreq.Daily; break;
            case "WEEKLY": r.Freq = RecurrenceFreq.Weekly; break;
            case "MONTHLY": r.Freq = RecurrenceFreq.Monthly; break;
            case "YEARLY": r.Freq = RecurrenceFreq.Yearly; break;
            default: notes.Add($"Its repeat rule ({rule}) is not one avamux understands, so only the first occurrence was imported."); return;
        }
        if (parts.TryGetValue("COUNT", out var count) && int.TryParse(count, out var c) && c > 0) r.Count = c;
        if (parts.TryGetValue("UNTIL", out var until) && When(until, new Dictionary<string, string>(), out var untilIsDate, notes) is { } u)
            r.Until = untilIsDate ? u.Date.AddDays(1).AddSeconds(-1) : u;

        var simplified = new List<string>();
        if (parts.TryGetValue("BYDAY", out var byDay))
        {
            var days = byDay.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var plain = days.All(d => Days.ContainsKey(d));
            if (r.Freq == RecurrenceFreq.Weekly && plain) r.Days = days.Select(d => Days[d]).Distinct().ToList();
            else if (r.Freq == RecurrenceFreq.Daily && plain && interval == 1)
            {
                // "Every weekday" is a daily rule narrowed to some days: as weekly on those days it is the same.
                r.Freq = RecurrenceFreq.Weekly;
                r.Days = days.Select(d => Days[d]).Distinct().ToList();
            }
            else simplified.Add("on " + byDay);
        }
        foreach (var key in new[] { "BYMONTHDAY", "BYMONTH", "BYSETPOS", "BYYEARDAY", "BYWEEKNO", "BYHOUR", "BYMINUTE" })
        {
            if (!parts.TryGetValue(key, out var v)) continue;
            // The same day (or month) as the start is what avamux does anyway.
            if (key == "BYMONTHDAY" && v == item.Start.Day.ToString(CultureInfo.InvariantCulture)) continue;
            if (key == "BYMONTH" && r.Freq == RecurrenceFreq.Yearly && v == item.Start.Month.ToString(CultureInfo.InvariantCulture)) continue;
            simplified.Add($"{key}={v}");
        }
        if (simplified.Count > 0)
            notes.Add($"The calendar repeats it {rule}; avamux repeats it {RecurrenceCalculator.Describe(r).ToLowerInvariant()} from the first date instead ({string.Join(", ", simplified)} left out).");
    }
}
