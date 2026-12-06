using System.Buffers.Binary;

namespace Streaik.Client;

public readonly record struct SpeechPreviewFormat(int Rate, int Channels, int BitRate = 0)
{
    public bool Mp3 => BitRate > 0;
}

// MediaStreamSource needs timestamped samples, not arbitrary HTTP chunk boundaries.
// Keep only the undecoded tail. Falling back leaves the original audio stream untouched.
public sealed class SpeechPreviewDecoder(Action<SpeechPreviewFormat, byte[], int> emit)
{
    private const int HeaderLimit = 128 * 1024;
    private static readonly int[] Rates = [44100, 48000, 32000];
    private static readonly int[] Mpeg1Rates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2Rates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private byte[] _tail = [];
    private SpeechPreviewFormat _format;
    private int _mode; // 0: probe, 1: wave header, 2: PCM, 3: MP3
    private long _pcmRemaining = long.MaxValue;
    private bool _firstMp3 = true;

    public bool Append(SpeechChunk chunk)
    {
        byte[]? buffered = null;
        ReadOnlySpan<byte> bytes = chunk.Bytes;
        if (_tail.Length > 0)
        {
            buffered = new byte[_tail.Length + bytes.Length];
            _tail.CopyTo(buffered, 0);
            bytes.CopyTo(buffered.AsSpan(_tail.Length));
            _tail = [];
            bytes = buffered;
        }

        if (_mode == 0)
        {
            if (chunk.PcmRate is { } rate)
            {
                if (rate is < 8000 or > 192000) return false;
                _format = new(rate, 1);
                _mode = 2;
            }
            else
            {
                if (chunk.MediaType is not ("audio/wav" or "audio/wave" or "audio/x-wav" or "audio/mpeg" or "audio/mp3" or "application/octet-stream")) return false;
                if (bytes.Length < 4) return Keep(bytes);
                _mode = bytes.StartsWith("RIFF"u8) ? 1 : 3;
            }
        }

        if (_mode == 1)
        {
            if (bytes.Length < 12) return Keep(bytes);
            if (!bytes.Slice(8, 4).SequenceEqual("WAVE"u8)) return false;
            var position = 12;
            while (true)
            {
                if (bytes.Length - position < 8) return Keep(bytes);
                var tag = bytes.Slice(position, 4);
                var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(position + 4)..]);
                var start = position + 8;
                if (tag.SequenceEqual("data"u8))
                {
                    if (_format.Rate == 0) return false;
                    _mode = 2;
                    _pcmRemaining = size is 0 or uint.MaxValue ? long.MaxValue : size; // Some streams use placeholder lengths.
                    bytes = bytes[start..];
                    break;
                }
                if (size > HeaderLimit || start + size > HeaderLimit) return false;
                position = start + (int)size + ((int)size & 1);
                if (position > bytes.Length) return Keep(bytes);
                if (tag.SequenceEqual("fmt "u8))
                {
                    if (size < 16) return false;
                    var fmt = bytes[start..];
                    var channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..]);
                    var hz = BinaryPrimitives.ReadInt32LittleEndian(fmt[4..]);
                    if (BinaryPrimitives.ReadUInt16LittleEndian(fmt) != 1 || BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..]) != 16
                        || channels is < 1 or > 2 || hz is < 8000 or > 192000 || BinaryPrimitives.ReadUInt16LittleEndian(fmt[12..]) != channels * 2) return false;
                    _format = new(hz, channels);
                }
            }
        }

        if (_mode == 2)
        {
            var stride = _format.Channels * 2;
            var count = (int)Math.Min(bytes.Length, _pcmRemaining);
            var usable = count - count % stride;
            if (usable > 0)
            {
                emit(_format, bytes[..usable].ToArray(), usable / stride);
                _pcmRemaining -= usable;
            }
            return count == usable || _pcmRemaining < stride || Keep(bytes[usable..count]);
        }

        if (_firstMp3)
        {
            if (bytes.StartsWith("ID3"u8))
            {
                if (bytes.Length < 10) return Keep(bytes);
                if (((bytes[6] | bytes[7] | bytes[8] | bytes[9]) & 0x80) != 0) return false;
                var offset = 10 + (bytes[6] << 21 | bytes[7] << 14 | bytes[8] << 7 | bytes[9]) + ((bytes[5] & 0x10) != 0 ? 10 : 0);
                if (offset > HeaderLimit) return false;
                if (bytes.Length < offset) return Keep(bytes);
                bytes = bytes[offset..];
            }
            _firstMp3 = false;
        }

        while (bytes.Length >= 4)
        {
            var header = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            var version = (int)(header >> 19 & 3);
            var rateIndex = (int)(header >> 10 & 3);
            var bitRateIndex = (int)(header >> 12 & 15);
            // Only MPEG layer III with a declared bitrate. Unsupported streams still save and play normally.
            if ((header & 0xffe00000) != 0xffe00000 || (header >> 17 & 3) != 1 || version == 1 || rateIndex == 3 || bitRateIndex is 0 or 15) return false;
            var rate = Rates[rateIndex] / (version == 3 ? 1 : version == 2 ? 2 : 4);
            var bitRate = (version == 3 ? Mpeg1Rates : Mpeg2Rates)[bitRateIndex] * 1000;
            var count = (version == 3 ? 144 : 72) * bitRate / rate + (int)(header >> 9 & 1);
            var channels = (header >> 6 & 3) == 3 ? 1 : 2;
            if (_format.Rate != 0 && (_format.Rate != rate || _format.Channels != channels)) return false;
            if (bytes.Length < count) break;
            if (_format.Rate == 0) _format = new(rate, channels, bitRate);
            emit(_format, bytes[..count].ToArray(), version == 3 ? 1152 : 576);
            bytes = bytes[count..];
        }
        return Keep(bytes);
    }

    private bool Keep(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > HeaderLimit) return false;
        _tail = bytes.ToArray();
        return true;
    }
}
