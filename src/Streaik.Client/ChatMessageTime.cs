using System.Globalization;
using Streaik.Vercel.Models;

namespace Streaik.Client;

public enum MessageAgeUnit { Minute, Hour, Day, Week, Month, Year }

public static class ChatMessageTime
{
    public static DateTimeOffset? Read(UIMessage message) => DateTimeOffset.TryParseExact(
        PortableConversations.MetadataString(message, "timestamp"), "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp : null;

    public static string Relative(DateTimeOffset timestamp, DateTimeOffset now)
    {
        if (Age(timestamp, now) is not { } age) return "Just now";
        return age.Unit switch
        {
            MessageAgeUnit.Minute => $"{age.Count} min ago",
            MessageAgeUnit.Hour => $"{age.Count} hr ago",
            _ => $"{age.Count} {age.Unit.ToString().ToLowerInvariant()}{(age.Count == 1 ? "" : "s")} ago"
        };
    }

    public static (MessageAgeUnit Unit, int Count)? Age(DateTimeOffset timestamp, DateTimeOffset now)
    {
        var age = now - timestamp;
        if (age.TotalMinutes < 1) return null;
        if (age.TotalHours < 1) return (MessageAgeUnit.Minute, (int)age.TotalMinutes);
        if (age.TotalDays < 1) return (MessageAgeUnit.Hour, (int)age.TotalHours);
        var days = (int)age.TotalDays;
        if (days < 7) return (MessageAgeUnit.Day, days);
        if (days < 30) return (MessageAgeUnit.Week, days / 7);
        if (days < 365) return (MessageAgeUnit.Month, Math.Min(days / 30, 11));
        return (MessageAgeUnit.Year, days / 365);
    }
}
