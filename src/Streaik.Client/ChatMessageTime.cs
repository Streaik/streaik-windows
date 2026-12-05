using System.Globalization;
using Streaik.Vercel.Models;

namespace Streaik.Client;

public static class ChatMessageTime
{
    public static DateTimeOffset? Read(UIMessage message) => DateTimeOffset.TryParseExact(
        PortableConversations.MetadataString(message, "timestamp"), "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp : null;

    public static string Relative(DateTimeOffset timestamp, DateTimeOffset now)
    {
        var age = now - timestamp;
        if (age.TotalMinutes < 1) return "Just now";
        if (age.TotalHours < 1) return $"{(int)age.TotalMinutes} min ago";
        if (age.TotalDays < 1) return $"{(int)age.TotalHours} hr ago";
        var days = (int)age.TotalDays;
        if (days < 7) return Units(days, "day");
        if (days < 30) return Units(days / 7, "week");
        if (days < 365) return Units(Math.Min(days / 30, 11), "month");
        return Units(days / 365, "year");
    }

    private static string Units(int count, string unit) => $"{count} {unit}{(count == 1 ? "" : "s")} ago";
}
