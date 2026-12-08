// V4A parser adapted from OpenAI Agents SDK (9b33d73a3ad696f0c43689d1428e901bfdc37fa0).
// MIT License
// Copyright (c) 2025 OpenAI
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

namespace Streaik.Client;

internal static class EditorDiff
{
    private const string End = "*** End Patch";
    private const string EndFile = "*** End of File";
    private sealed record Change(int Offset, int Removed, string[] Added);

    // Responses supplies one headerless diff and the exact file name separately.
    internal static string Apply(string input, string diff, bool create = false)
    {
        var patch = EditorFiles.SplitLines(diff).ToList();
        if (patch[^1].Length == 0) patch.RemoveAt(patch.Count - 1);
        if (patch.Count > 0 && patch[^1] == End) patch.RemoveAt(patch.Count - 1);
        if (create)
        {
            if (patch.Any(line => !line.StartsWith('+'))) throw new ClientFailure("Invalid create-file diff.");
            return string.Join('\n', patch.Select(line => line[1..]));
        }

        var newline = EditorFiles.LineEnding(input);
        var source = (newline == "\r\n" ? input.Replace("\r\n", "\n", StringComparison.Ordinal) : input).Split('\n');
        var changes = new List<Change>();
        var cursor = 0;
        for (var i = 0; i < patch.Count;)
        {
            var tags = 0;
            var anchors = new List<string>();
            while (i < patch.Count && (patch[i] == "@@" || patch[i].StartsWith("@@ ", StringComparison.Ordinal)))
            {
                var tag = patch[i++];
                tags++;
                if (tag.Length > 3 && !string.IsNullOrWhiteSpace(tag[3..])) anchors.Add(tag[3..]);
            }
            if (tags == 0 && cursor != 0) throw new ClientFailure("Missing patch section marker.");
            for (var a = 0; a < anchors.Count; a++)
            {
                var anchor = anchors[a];
                var found = -1;
                foreach (var trim in new[] { false, true })
                {
                    for (var line = a == 0 ? 0 : cursor; line < source.Length; line++)
                        if ((trim ? source[line].Trim() == anchor.Trim() : source[line] == anchor)) { found = line; break; }
                    if (found >= 0) break;
                }
                if (found >= 0) cursor = Math.Max(cursor, found + 1);
                else if (tags > 1) throw new ClientFailure("Patch anchor was not found.");
            }

            var before = new List<string>();
            var added = new List<string>();
            var section = new List<Change>();
            var removed = 0;
            var start = i;
            while (i < patch.Count && !patch[i].StartsWith("@@", StringComparison.Ordinal) && patch[i] != EndFile)
            {
                var raw = patch[i++];
                if (raw.Length == 0) raw = " ";
                switch (raw[0])
                {
                    case '+': added.Add(raw[1..]); break;
                    case '-': removed++; before.Add(raw[1..]); break;
                    case ' ': Flush(); before.Add(raw[1..]); break;
                    default: throw new ClientFailure("Invalid patch line. Use space, + or - as a prefix.");
                }
            }
            Flush();
            var eof = i < patch.Count && patch[i] == EndFile;
            if (eof) i++;
            if (i == start) throw new ClientFailure("Empty patch section.");
            var length = eof && source.Length > 1 && source[^1] == "" ? source.Length - 1 : source.Length;
            var tail = eof ? Math.Max(cursor, length - before.Count) : cursor;
            var at = FindContext(source, before, tail, length);
            if (at < 0 && eof) at = FindContext(source, before, cursor, length);
            if (at < 0) throw new ClientFailure("Patch context was not found.");
            changes.AddRange(section.Select(change => change with { Offset = change.Offset + at }));
            cursor = at + before.Count;

            void Flush()
            {
                if (removed == 0 && added.Count == 0) return;
                section.Add(new(before.Count - removed, removed, added.ToArray()));
                removed = 0;
                added.Clear();
            }
        }

        var output = new List<string>();
        cursor = 0;
        foreach (var change in changes)
        {
            if (change.Offset < cursor || change.Offset + change.Removed > source.Length) throw new ClientFailure("Overlapping or invalid patch sections.");
            for (; cursor < change.Offset; cursor++) output.Add(source[cursor]);
            output.AddRange(change.Added);
            cursor += change.Removed;
        }
        for (; cursor < source.Length; cursor++) output.Add(source[cursor]);
        return string.Join(newline, output);
    }

    private static int FindContext(string[] source, List<string> context, int start, int length)
    {
        if (context.Count == 0) return Math.Min(start, length);
        for (var mode = 0; mode < 3; mode++)
        {
            var expected = context.Select(Normalize).ToArray();
            for (var i = start; i <= length - expected.Length; i++)
            {
                var matched = 0;
                while (matched < expected.Length && Normalize(source[i + matched]).Equals(expected[matched], StringComparison.Ordinal)) matched++;
                if (matched == expected.Length) return i;
            }

            ReadOnlySpan<char> Span(string content) => content.AsSpan();
            string Normalize(string value) => mode switch
            {
                1 => Span(value).TrimEnd().Length == value.Length ? value : value.TrimEnd(),
                2 => Span(value).Trim().Length == value.Length ? value : value.Trim(),
                _ => value
            };
        }
        return -1;
    }
}
