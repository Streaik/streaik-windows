using System.Buffers.Binary;

namespace Streaik.Client;

// Mistral streams one WAV across events. Do not send headers or half a PCM sample to the player.
internal sealed class RealtimePcmWave
{
    private byte[] header = [];
    private bool riff, data;
    private long? remaining;
    private byte? carry;
    internal int Rate { get; private set; }

    internal void Push(byte[] bytes, Action<byte[]> output)
    {
        if (data) { Pcm(bytes, output); return; }
        var combined = new byte[header.Length + bytes.Length];
        header.CopyTo(combined, 0);
        bytes.CopyTo(combined, header.Length);
        var pending = combined.AsSpan();
        if (!riff && pending.Length >= 12)
        {
            if (!pending[..4].SequenceEqual("RIFF"u8) || !pending.Slice(8, 4).SequenceEqual("WAVE"u8)) throw Invalid();
            riff = true;
            pending = pending[12..];
        }
        while (riff && pending.Length >= 8)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(pending[4..]);
            if (pending[..4].SequenceEqual("data"u8))
            {
                if (Rate == 0 || size != uint.MaxValue && size % 2 != 0) throw Invalid();
                data = true;
                remaining = size is 0 or uint.MaxValue ? null : size;
                header = [];
                Pcm(pending[8..], output);
                return;
            }
            var end = 8L + size + size % 2;
            if (end > 65536) throw Invalid();
            if (pending.Length < end) break;
            if (pending[..4].SequenceEqual("fmt "u8))
            {
                if (Rate != 0 || size < 16 || U16(pending[8..]) != 1 || U16(pending[10..]) != 1
                    || U16(pending[20..]) != 2 || U16(pending[22..]) != 16) throw Invalid();
                var rate = BinaryPrimitives.ReadUInt32LittleEndian(pending[12..]);
                if (rate is < 8000 or > 96000 || BinaryPrimitives.ReadUInt32LittleEndian(pending[16..]) != rate * 2) throw Invalid();
                Rate = (int)rate;
            }
            pending = pending[(int)end..];
        }
        header = pending.ToArray();
    }

    private void Pcm(ReadOnlySpan<byte> bytes, Action<byte[]> output)
    {
        if (remaining is { } count)
        {
            if (bytes.Length > count) throw Invalid();
            remaining = count - bytes.Length;
        }
        if (bytes.IsEmpty) return;
        var prefix = carry is null ? 0 : 1;
        var countAligned = (bytes.Length + prefix) & ~1;
        var aligned = new byte[countAligned];
        if (carry is { } previous) aligned[0] = previous;
        bytes[..(countAligned - prefix)].CopyTo(aligned.AsSpan(prefix));
        carry = countAligned < bytes.Length + prefix ? bytes[^1] : null;
        if (aligned.Length > 0) output(aligned);
    }

    internal void Finish()
    {
        if (!data || remaining is > 0 || carry is not null) throw Invalid();
    }

    private static ushort U16(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt16LittleEndian(value);
    private static ClientFailure Invalid() => new("The provider returned invalid or incomplete WAV speech.");
}
