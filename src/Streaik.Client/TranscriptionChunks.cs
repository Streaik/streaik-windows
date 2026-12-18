using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public sealed class SplitAudioTooLongException : IOException { }

public static partial class TranscriptionChunks
{
    public const int SampleRate = 16000;
    private const int BytesPerFrame = sizeof(short);
    internal const int HeaderSize = 44;

    /// <summary>Upload bounded, overlapping WAV chunks from a seekable 16 kHz mono PCM16 WAV stream.</summary>
    public static async Task<Transcript> TranscribeAsync(Stream wave, int maxBytes, int overlapSeconds,
        Func<ReadOnlyMemory<byte>, IProgress<string>?, CancellationToken, Task<Transcript>> send,
        CancellationToken token, IProgress<string>? preview = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, HeaderSize + BytesPerFrame);
        var (start, length) = await ReadAudioAsync(wave, token).ConfigureAwait(false);
        var total = length / BytesPerFrame;
        var framesPerChunk = (maxBytes - HeaderSize) / BytesPerFrame;
        var overlap = Math.Min(framesPerChunk / 2, Math.Clamp(overlapSeconds, 0, TranscriptionSplitPreferences.MaxOverlap) * SampleRate);
        var merged = new Merge();
        for (var offset = 0; offset < total; offset += framesPerChunk - overlap)
        {
            token.ThrowIfCancellationRequested();
            var frames = Math.Min(framesPerChunk, total - offset);
            var end = offset + frames;
            var wav = new byte[HeaderSize + frames * BytesPerFrame];
            WriteHeader(wav, wav.Length - HeaderSize);
            wave.Position = start + (long)offset * BytesPerFrame;
            await wave.ReadExactlyAsync(wav.AsMemory(HeaderSize), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var currentPreview = preview is null ? null : new ChunkProgress(preview, merged.Text);
            var result = await send(wav, currentPreview, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            merged.Append(result, (double)offset / SampleRate, (double)end / SampleRate);
            if (end >= total) break;
        }
        return merged.Result();
    }

    private static async Task<(long Position, int Length)> ReadAudioAsync(Stream wave, CancellationToken token)
    {
        wave.Position = 0;
        var header = new byte[40];
        await wave.ReadExactlyAsync(header.AsMemory(0, 12), token).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !header.AsSpan(8, 4).SequenceEqual("WAVE"u8)) throw InvalidWave();
        var end = Math.Min(wave.Length, (long)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)) + 8);
        var format = false;
        while (wave.Position + 8 <= end)
        {
            await wave.ReadExactlyAsync(header.AsMemory(0, 8), token).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            var position = wave.Position;
            if (size > end - position) throw InvalidWave();
            if (header.AsSpan(0, 4).SequenceEqual("fmt "u8))
            {
                if (size < 16) throw InvalidWave();
                await wave.ReadExactlyAsync(header.AsMemory(0, (int)Math.Min(size, 40)), token).ConfigureAwait(false);
                var tag = BinaryPrimitives.ReadUInt16LittleEndian(header);
                var pcm = tag == 1 || tag == 0xfffe && size >= 40 && new Guid(header.AsSpan(24, 16)) == new Guid("00000001-0000-0010-8000-00aa00389b71");
                if (!pcm || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2)) != 1
                    || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)) != SampleRate
                    || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(12)) != BytesPerFrame
                    || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14)) != BytesPerFrame * 8) throw InvalidWave();
                format = true;
            }
            else if (header.AsSpan(0, 4).SequenceEqual("data"u8))
            {
                if (!format || size == 0 || size % BytesPerFrame != 0) throw InvalidWave();
                if (size > TranscriptionSplitPreferences.MaxDurationSeconds * SampleRate * BytesPerFrame) throw new SplitAudioTooLongException();
                return (position, (int)size);
            }
            wave.Position = position + size + (size & 1);
        }
        throw InvalidWave();
    }

    private static InvalidDataException InvalidWave() => new("The decoded audio is not a valid 16 kHz mono PCM16 WAV.");

    internal static void WriteHeader(Span<byte> wav, int pcmBytes)
    {
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav[4..], HeaderSize + pcmBytes - 8);
        "WAVEfmt "u8.CopyTo(wav[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(wav[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav[24..], SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav[28..], SampleRate * BytesPerFrame);
        BinaryPrimitives.WriteInt16LittleEndian(wav[32..], BytesPerFrame);
        BinaryPrimitives.WriteInt16LittleEndian(wav[34..], BytesPerFrame * 8);
        "data"u8.CopyTo(wav[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(wav[40..], pcmBytes);
    }

    private sealed class ChunkProgress(IProgress<string> preview, string before) : IProgress<string>
    {
        public void Report(string value) => preview.Report(before.Length == 0 || value.Length == 0 ? before + value : $"{before} {value}");
    }

    internal sealed class Merge
    {
        private readonly StringBuilder text = new();
        private readonly List<string> tail = [];
        private readonly List<TranscriptSegment> segments = [];
        private readonly List<TranscriptionSource> sources = [];
        private double previousEnd, coveredUntil;
        private string? language, subtitles;
        private decimal? cost = 0m;
        internal string Text => text.ToString();

        internal void Append(Transcript transcript, double offset, double end)
        {
            if (transcript.TranscriptionResponse is { } result) sources.Add(new(offset, end, result));
            try { cost += transcript.GatewayCost; }
            catch (OverflowException) { cost = null; }
            var trimmed = transcript.Text.Trim();
            var next = trimmed.Length == 0 ? [] : Space().Split(trimmed);
            var hasOverlap = offset < previousEnd;
            var skip = 0;
            if (hasOverlap && tail.Count > 0 && next.Length > 0)
            {
                var upcoming = next.Take(120).Select(Normalize).ToArray();
                for (var count = Math.Min(tail.Count, upcoming.Length); count >= 2; count--)
                {
                    var i = 0;
                    while (i < count && upcoming[i].Length > 0 && tail[tail.Count - count + i] == upcoming[i]) i++;
                    if (i == count) { skip = count; break; }
                }
            }
            if (skip < next.Length)
            {
                if (text.Length > 0) text.Append(' ');
                text.Append(string.Join(" ", next, skip, next.Length - skip));
                tail.AddRange(next.Skip(Math.Max(skip, next.Length - 120)).Select(Normalize));
                if (tail.Count > 120) tail.RemoveRange(0, tail.Count - 120);
            }
            var cutoff = Math.Min(coveredUntil, previousEnd) + .15;
            foreach (var segment in transcript.Segments)
            {
                var shifted = segment with { StartSecond = segment.StartSecond + offset, EndSecond = segment.EndSecond + offset };
                if (!hasOverlap || shifted.EndSecond > cutoff) segments.Add(shifted);
                coveredUntil = Math.Max(coveredUntil, shifted.EndSecond);
            }
            language ??= transcript.Language;
            subtitles ??= transcript.SubtitleFormat;
            previousEnd = end;
        }

        internal Transcript Result()
        {
            var ordered = segments.OrderBy(segment => segment.StartSecond).ToArray();
            var result = new Transcript(Text, ordered, previousEnd, language)
            {
                ProviderMetadata = previousEnd > 0 ? TranscriptionWire.CostMetadata(cost) : null,
                SourceResponses = sources.Count > 0 ? sources : null
            };
            if (subtitles is not ("srt" or "vtt")) return result;
            var output = new StringBuilder(subtitles == "vtt" ? "WEBVTT\n\n" : "");
            for (var i = 0; i < ordered.Length; i++)
            {
                if (subtitles == "srt") output.Append(i + 1).Append('\n');
                var segment = ordered[i];
                output.Append(Timestamp(segment.StartSecond)).Append(" --> ").Append(Timestamp(segment.EndSecond)).Append('\n');
                output.Append(segment.Text).Append("\n\n");
            }
            return result with { SubtitleFormat = subtitles, SubtitleText = output.ToString() };

            string Timestamp(double value)
            {
                var time = TimeSpan.FromSeconds(Math.Clamp(value, 0, previousEnd));
                var stamp = time.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);
                return subtitles == "srt" ? stamp.Replace('.', ',') : stamp;
            }
        }
    }

    private static string Normalize(string word) => EdgePunctuation().Replace(word.ToLowerInvariant(), "");

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
    [GeneratedRegex(@"^\p{P}+|\p{P}+$")]
    private static partial Regex EdgePunctuation();
}
