using DiffPlex;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

internal sealed record Edit(int Base, int Removed, int Side, int Added, bool Coarse = false)
{
    public int End => Base + Removed;
}

internal static class LineChanges
{
    internal const long MaximumAlignmentWork = 8_000_000;
    internal static long AlignmentWork(long n, long m) => (n + m) * (n + m) / 4;
    private sealed class BodyChunker : IChunker
    {
        public IReadOnlyList<string> Chunk(string text) => text.Length == 0 ? [] : text.Split('\n');
    }

    public static List<Edit> Diff(IReadOnlyList<SourceLine> left, IReadOnlyList<SourceLine> right, CancellationToken token)
    {
        var result = new List<Edit>();
        long remaining = MaximumAlignmentWork;
        Align(0, left.Count, 0, right.Count, split: true);
        return result;

        void Align(int a, int endA, int b, int endB, bool split)
        {
            token.ThrowIfCancellationRequested();
            while (a < endA && b < endB && left[a].Body == right[b].Body) { a++; b++; }
            while (a < endA && b < endB && left[endA - 1].Body == right[endB - 1].Body) { endA--; endB--; }
            int n = endA - a, m = endB - b;
            if (n == 0 || m == 0 || n == 1 && m == 1)
            {
                if (n + m > 0) result.Add(new(a, n, b, m));
                return;
            }
            // Charge all gaps to one budget. Very uneven replacements can also be expensive.
            long work = AlignmentWork(n, m);
            if (work > remaining)
            {
                if (split)
                {
                    foreach (var (x, y) in Anchors(left, a, endA, right, b, endB, token))
                    {
                        if (x != a || y != b) Align(a, x, b, y, split: false);
                        a = x + 1; b = y + 1;
                    }
                    Align(a, endA, b, endB, split: false);
                }
                else result.Add(new(a, n, b, m, Coarse: true));
                return;
            }
            remaining -= work;
            // An explicit marker distinguishes a single empty line from an empty document.
            static string Join(IReadOnlyList<SourceLine> lines, int start, int count) =>
                string.Join('\n', Enumerable.Range(start, count).Select(i => "|" + lines[i].Body));
            var blocks = new Differ().CreateDiffs(Join(left, a, n), Join(right, b, m), false, false, new BodyChunker()).DiffBlocks;
            token.ThrowIfCancellationRequested();
            foreach (var e in blocks) result.Add(new(a + e.DeleteStartA, e.DeleteCountA, b + e.InsertStartB, e.InsertCountB));
        }
    }

    // Patience anchors are unique in both windows. The longest increasing subsequence
    // excludes crossing matches and preserves coordinates after insertions/deletions.
    private static (int, int)[] Anchors(IReadOnlyList<SourceLine> left, int a, int endA,
        IReadOnlyList<SourceLine> right, int b, int endB, CancellationToken token)
    {
        Dictionary<string, int> Unique(IReadOnlyList<SourceLine> lines, int start, int end)
        {
            var positions = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = start; i < end; i++)
            {
                token.ThrowIfCancellationRequested();
                var key = lines[i].Body;
                if (!positions.TryAdd(key, i)) positions[key] = -1;
            }
            return positions;
        }
        var l = Unique(left, a, endA);
        var r = Unique(right, b, endB);
        var tails = new List<int>();
        var previous = new int[endB - b];
        for (int i = a; i < endA; i++)
        {
            token.ThrowIfCancellationRequested();
            var key = left[i].Body;
            if (l[key] != i || !r.TryGetValue(key, out var j) || j < 0) continue;
            int index = ~tails.BinarySearch(j);
            previous[j - b] = index == 0 ? -1 : tails[index - 1];
            if (index == tails.Count) tails.Add(j);
            else tails[index] = j;
        }
        var pairs = new (int, int)[tails.Count];
        if (tails.Count == 0) return pairs;
        int y = tails[^1];
        for (int i = pairs.Length - 1; i >= 0; i--)
        {
            pairs[i] = (l[right[y].Body], y);
            y = previous[y - b];
        }
        return pairs;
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
                var l = x is null ? null : a[x.Value].Body;
                var r = y is null ? null : b[y.Value].Body;
                yield return new(x + 1, l, y + 1, r, x is null ? FileDiffKind.Added :
                    y is null ? FileDiffKind.Deleted : l == r ? FileDiffKind.Unchanged : FileDiffKind.Modified);
            }
        }
        while (left < a.Count) yield return new(left + 1, a[left++].Body, right + 1, b[right++].Body, FileDiffKind.Unchanged);
    }
}
