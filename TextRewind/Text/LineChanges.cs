using DiffPlex;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

internal sealed record Edit(int Base, int Removed, int Side, int Added)
{
    public int End => Base + Removed;
}

internal static class LineChanges
{
    internal const long MaximumAlignmentWork = 8_000_000;
    private sealed class BodyChunker : IChunker
    {
        public IReadOnlyList<string> Chunk(string text) => text.Length == 0 ? [] : text.Split('\n');
    }

    // Exclude common edges before admitting the two-way differ's worst-case work.
    public static List<Edit>? Diff(IReadOnlyList<SourceLine> left, IReadOnlyList<SourceLine> right, CancellationToken token)
    {
        int prefix = 0, oldEnd = left.Count, newEnd = right.Count;
        while (prefix < oldEnd && prefix < newEnd && left[prefix].Body == right[prefix].Body) prefix++;
        while (oldEnd > prefix && newEnd > prefix && left[oldEnd - 1].Body == right[newEnd - 1].Body) { oldEnd--; newEnd--; }
        var n = oldEnd - prefix; var m = newEnd - prefix;
        if (n == 0 || m == 0) return n + m == 0 ? [] : [new(prefix, n, prefix, m)];
        if ((long)n * m > MaximumAlignmentWork) return null;
        token.ThrowIfCancellationRequested();
        // An explicit marker distinguishes a single empty line from an empty document.
        string Join(IReadOnlyList<SourceLine> lines, int count) =>
            string.Join('\n', Enumerable.Range(prefix, count).Select(i => "|" + lines[i].Body));
        var blocks = new Differ().CreateDiffs(Join(left, n), Join(right, m), false, false, new BodyChunker()).DiffBlocks;
        token.ThrowIfCancellationRequested();
        return blocks.Select(b => new Edit(prefix + b.DeleteStartA, b.DeleteCountA, prefix + b.InsertStartB, b.InsertCountB)).ToList();
    }

    public static int[] Alignment(int count, IReadOnlyList<Edit> edits)
    {
        var map = new int[count]; Array.Fill(map, -1);
        int a = 0, b = 0;
        foreach (var edit in edits)
        {
            while (a < edit.Base) map[a++] = b++;
            a = edit.End; b = edit.Side + edit.Added;
        }
        while (a < count) map[a++] = b++;
        return map;
    }

    // A run of identical lines can admit multiple equally valid insert/delete locations.
    // Include that range when the other branch edits it, so it becomes one selectable conflict.
    public static List<Edit> ExpandAmbiguous(IReadOnlyList<SourceLine> baseline, IReadOnlyList<SourceLine> side,
        List<Edit> edits, List<Edit> opposite)
    {
        var result = new List<Edit>();
        int oppositeIndex = 0;
        for (int i = 0; i < edits.Count; i++)
        {
            var edit = edits[i];
            int left = 0, right = 0;
            if (edit.Added == 0 || edit.Removed == 0)
            {
                int lower = i == 0 ? 0 : edits[i - 1].End;
                int upper = i + 1 == edits.Count ? baseline.Count : edits[i + 1].Base;
                while (edit.Base - left > lower && (edit.Added == 0
                    ? baseline[edit.Base - left - 1].Body == baseline[edit.End - left - 1].Body
                    : baseline[edit.Base - left - 1].Body == side[edit.Side + edit.Added - left - 1].Body)) left++;
                while (edit.End + right < upper && (edit.Added == 0
                    ? baseline[edit.Base + right].Body == baseline[edit.End + right].Body
                    : baseline[edit.Base + right].Body == side[edit.Side + right].Body)) right++;
            }
            var expanded = new Edit(edit.Base - left, edit.Removed + left + right, edit.Side - left, edit.Added + left + right);
            while (oppositeIndex < opposite.Count && opposite[oppositeIndex].End < expanded.Base) oppositeIndex++;
            if (oppositeIndex >= opposite.Count || opposite[oppositeIndex].Base > expanded.End) expanded = edit;
            if (result.Count > 0 && expanded.Base < result[^1].End)
            {
                var prev = result[^1];
                result[^1] = new(prev.Base, Math.Max(prev.End, expanded.End) - prev.Base, prev.Side,
                    Math.Max(prev.Side + prev.Added, expanded.Side + expanded.Added) - prev.Side);
            }
            else result.Add(expanded);
        }
        return result;
    }

    public static IEnumerable<FileDiffLine> Rows(IReadOnlyList<SourceLine> a, IReadOnlyList<SourceLine> b, IReadOnlyList<Edit> edits)
    {
        int left = 0, right = 0;
        foreach (var e in edits)
        {
            while (left < e.Base) yield return new(left + 1, a[left++].Body, right + 1, b[right++].Body, FileDiffKind.Unchanged);
            for (int i = 0; i < Math.Max(e.Removed, e.Added); i++)
            {
                int? x = i < e.Removed ? left++ : null, y = i < e.Added ? right++ : null;
                yield return new(x + 1, x is null ? null : a[x.Value].Body, y + 1, y is null ? null : b[y.Value].Body,
                    x is null ? FileDiffKind.Added : y is null ? FileDiffKind.Deleted : FileDiffKind.Modified);
            }
        }
        while (left < a.Count) yield return new(left + 1, a[left++].Body, right + 1, b[right++].Body, FileDiffKind.Unchanged);
    }
}
