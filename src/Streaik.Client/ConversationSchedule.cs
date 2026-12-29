using System.Globalization;
using System.Text.Json.Serialization;

namespace Streaik.Client;

public enum ScheduleFrequency { Once, Hourly, Daily, Weekly }

public sealed record ScheduleRoute([property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("endpoint")] string Endpoint, [property: JsonPropertyName("agent")] string? Agent = null);

public sealed record ConversationSchedule(ScheduleFrequency Frequency, DateTime Start, TimeZoneInfo Zone)
{
    private const string Format = "yyyy-MM-dd'T'HH:mm";

    public override string ToString()
    {
        var id = TimeZoneInfo.TryConvertWindowsIdToIanaId(Zone.Id, out var iana) ? iana : Zone.Id;
        return $"{Frequency}|{Start.ToString(Format, CultureInfo.InvariantCulture)}|{id}";
    }

    public static ConversationSchedule? Parse(string? value)
    {
        if (value?.Split('|') is not [var repeat, var start, var zone] ||
            !Enum.TryParse<ScheduleFrequency>(repeat, out var frequency) || Enum.GetName(frequency) != repeat ||
            !DateTime.TryParseExact(start, Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var info)) return null;
        return new(frequency, date, info);
    }

    private DateTimeOffset Resolve(DateTime local)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        // Earlier instant for folds; the pre-transition offset shifts gaps forward.
        var offset = Zone.IsAmbiguousTime(local) ? Zone.GetAmbiguousTimeOffsets(local).Max()
            : Zone.GetUtcOffset(Zone.IsInvalidTime(local) ? local.AddDays(-1) : local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    public long? Occurrence(long? last, DateTimeOffset now)
    {
        try
        {
            var at = Resolve(Start);
            var cursor = last is { } stamp && stamp > now.ToUnixTimeMilliseconds() ? DateTimeOffset.FromUnixTimeMilliseconds(stamp) : now;
            if (Frequency == ScheduleFrequency.Hourly)
            {
                at = at.AddHours(Math.Max(0, (cursor - at).Ticks / TimeSpan.TicksPerHour));
                if (at.ToUnixTimeMilliseconds() <= last) at = at.AddHours(1);
            }
            else if (Frequency != ScheduleFrequency.Once)
            {
                var days = Frequency == ScheduleFrequency.Daily ? 1 : 7;
                var local = TimeZoneInfo.ConvertTime(cursor, Zone).DateTime;
                var index = Math.Max(0, (local - Start).Days / days);
                at = Resolve(Start.AddDays(index * days));
                if (at > cursor && index > 0) at = Resolve(Start.AddDays(--index * days));
                var next = Resolve(Start.AddDays((index + 1) * days));
                if (next <= cursor || at.ToUnixTimeMilliseconds() <= last) at = next;
            }
            return at.ToUnixTimeMilliseconds() <= last ? null : at.ToUnixTimeMilliseconds();
        }
        catch (ArgumentException) { return null; }
    }
}
