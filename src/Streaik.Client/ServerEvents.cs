using System.Runtime.CompilerServices;
using System.Text;

namespace Streaik.Client;

internal static class ServerEvents
{
    private const int EventLimit = 4_000_000;

    internal static async IAsyncEnumerable<(string Name, string Data)> ReadAsync(Stream stream, string limitMessage,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var reader = new StreamReader(stream);
        var buffer = new char[8192];
        var line = new StringBuilder();
        var data = new StringBuilder();
        var name = "";
        var afterCr = false;
        while (await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) is > 0 and var length)
        {
            for (var index = 0; index < length; index++)
            {
                var c = buffer[index];
                if (afterCr && c == '\n') { afterCr = false; continue; }
                afterCr = c == '\r';
                if (c is not ('\r' or '\n'))
                {
                    line.Append(c);
                    if (line.Length + data.Length > EventLimit) throw new ClientFailure(limitMessage);
                    continue;
                }
                if (line.Length == 0)
                {
                    if (data.Length > 0) yield return (name, data.ToString());
                    data.Clear(); name = "";
                    continue;
                }
                var field = line.ToString();
                line.Clear();
                if (field.StartsWith("event:", StringComparison.Ordinal)) name = field[6..].Trim();
                else if (field.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(field.AsSpan(field.Length > 5 && field[5] == ' ' ? 6 : 5));
                }
            }
        }
    }
}
