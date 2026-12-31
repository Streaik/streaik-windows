using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;

namespace Streaik.Client;

public static partial class CatalogExport
{
    public static IEnumerable<JsonElement> ModelRows(params IReadOnlyList<CatalogItem>[] sources) =>
        sources.OfType<ModelCatalog>().SelectMany(source => source.Rows);

    public static byte[] ProvidersCsv()
    {
        using var stream = ProviderDirectory.OpenSnapshot();
        using var snapshot = JsonDocument.Parse(stream);
        return Csv(snapshot.RootElement.GetProperty("providers").EnumerateArray());
    }

    public static byte[] Csv(IEnumerable<JsonElement> records)
    {
        var rows = records.Select(row => Portable(row).AsObject()).ToArray();
        var columns = rows.SelectMany(row => row.Select(pair => pair.Key)).Distinct(StringComparer.Ordinal).ToArray();
        var csv = new StringBuilder();
        csv.AppendJoin(',', columns.Select(Escape)).Append("\r\n");
        foreach (var row in rows)
        {
            for (var i = 0; i < columns.Length; i++)
            {
                if (i > 0) csv.Append(',');
                if (row.TryGetPropertyValue(columns[i], out var value))
                    csv.Append(Escape(value?.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value?.ToJsonString() ?? "null"));
            }
            csv.Append("\r\n");
        }
        return Encoding.UTF8.GetBytes(csv.ToString());

        static string Escape(string text) => text.IndexOfAny([',', '"', '\r', '\n']) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    [GeneratedRegex(@"(?:^|[-_])(?:authorization|cookie|credentials?|password|secret|token|api[-_]?keys?|private[-_]?key|client[-_]?secret|(?:access|refresh|auth|bearer|session|id)[-_]?token)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Credential();

    // Work on a copy. Do not remove token counts, pricing, or public headers.
    internal static JsonNode Portable(JsonElement record)
    {
        var root = JsonNode.Parse(record.GetRawText())!;
        Clean(root);
        return root;

        static void Clean(JsonNode? node, bool headers = false)
        {
            if (node is JsonArray array)
            {
                foreach (var item in array.ToArray()) Clean(item);
            }
            else if (node is JsonObject obj)
            {
                foreach (var (key, value) in obj.ToArray())
                {
                    var name = JsonNamingPolicy.SnakeCaseLower.ConvertName(key);
                    var authValue = headers && value is JsonValue field && field.TryGetValue<string>(out var header) &&
                        (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase));
                    if (authValue || Credential().IsMatch(name) && (headers || value?.GetValueKind() == JsonValueKind.String ||
                        name.Contains("credential") || name.Contains("api_key") || name.Contains("apikey")))
                        obj.Remove(key);
                    else Clean(value, name is "headers" or "provider_headers" or "env");
                }
            }
            else if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
            {
                var query = HttpUtility.ParseQueryString(url.Query);
                var keys = query.AllKeys.OfType<string>().Where(k => Credential().IsMatch(JsonNamingPolicy.SnakeCaseLower.ConvertName(k)) || k.ToLowerInvariant() is "key" or "sig" or "signature" or "x-amz-signature").ToArray();
                if (keys.Length == 0 && url.UserInfo.Length == 0) return;
                foreach (var key in keys) query.Remove(key);
                scalar.ReplaceWith(new UriBuilder(url) { UserName = "", Password = "", Query = query.ToString() }.Uri.AbsoluteUri);
            }
        }
    }
}
