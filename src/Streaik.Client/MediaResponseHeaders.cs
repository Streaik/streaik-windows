using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public static partial class MediaResponseHeaders
{
    public static bool IsSafe(string name) => !CredentialHeader().IsMatch(name);

    internal static void RetainSafe(JsonObject response)
    {
        if (response["headers"] is not JsonObject headers) return;
        foreach (var name in headers.Select(field => field.Key).Where(name => !IsSafe(name)).ToArray()) headers.Remove(name);
    }

    [GeneratedRegex("(?:authorization|(?:^|[-_])cookies?$|(?:^|[-_])(?:key|token|secret|credential|password)s?$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialHeader();
}
