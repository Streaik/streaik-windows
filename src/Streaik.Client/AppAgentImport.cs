using System.Text.Json;

namespace Streaik.Client;

public static class AppAgentImport
{
    public const int CountLimit = 64;
    public const int BatchByteLimit = 80 * 1024 * 1024;

    // One raw, UTF-8 agent definition per file. This is not a catalog or API response.
    public static async Task<(AppAgentDefinition Definition, int Bytes)> ReadAsync(Stream stream, long byteBudget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var length = stream.Length - stream.Position;
        if (length > Math.Min(byteBudget, BatchByteLimit)) throw new InvalidDataException("The agent import exceeds the size limit.");
        if (length <= 0) throw new JsonException("The agent file is empty.");

        var data = new byte[(int)length];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        if (stream.Position != stream.Length) throw new IOException("The agent file changed while being read.");
        ct.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> json = data;
        if (json.StartsWith("\uFEFF"u8)) json = json[3..];
        var definition = JsonSerializer.Deserialize<AppAgentDefinition>(json, ChatWire.Json);
        if (!AppAgentLibrary.ValidDefinition(definition)) throw new JsonException("Invalid agent definition.");
        return (AgentFields.MigrateMcpCapabilities(definition!), data.Length);
    }
}
