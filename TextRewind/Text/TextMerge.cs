using FolderRewind.Plugin.Abstractions;
using System.Text.Json;

namespace TextRewind;

internal sealed record ConflictRegion(string? Pointer = null, int? BaseStart = null, int? BaseCount = null,
    int? OursStart = null, int? OursCount = null, int? TheirsStart = null, int? TheirsCount = null);
internal sealed record MergeContent(string Mode, bool FormatConflict, List<ConflictRegion> Conflicts, byte[] Bytes)
{
    public bool IsAutomatic => Mode != "whole-file" && !FormatConflict && Conflicts.Count == 0;
}

internal static class TextMerge
{
    public static MergeContent Compute(string path, TextDocument b, TextDocument o, TextDocument t, MergeDecisionKind choice, CancellationToken token)
    {
        var selected = choice == MergeDecisionKind.Theirs ? t : choice == MergeDecisionKind.Base ? b : o;
        MergeContent Whole() => new("whole-file", false, [], selected.Bytes);
        var profile = TextDocument.Classify(path);
        if (profile == TextProfile.Whole) return Whole();
        var documents = new[] { b, o, t };
        var encodingChanged = o.Encoding.Name != t.Encoding.Name || o.Encoding.Bom != t.Encoding.Bom;
        var bodyO = !b.Lines.Select(x => x.Body).SequenceEqual(o.Lines.Select(x => x.Body));
        var bodyT = !b.Lines.Select(x => x.Body).SequenceEqual(t.Lines.Select(x => x.Body));
        bool baseHasLineEnds = b.Lines.Any(l => l.End.Length > 0);
        bool convertedO = baseHasLineEnds && o.UniformEnding is not null && b.UniformEnding != o.UniformEnding;
        bool convertedT = baseHasLineEnds && t.UniformEnding is not null && b.UniformEnding != t.UniformEnding;
        bool globalConflict = o.UniformEnding != t.UniformEnding && (convertedO && bodyT || convertedT && bodyO || convertedO && convertedT);
        var uniform = globalConflict ? selected.UniformEnding : convertedO ? o.UniformEnding : convertedT ? t.UniformEnding : null;
        var encoding = encodingChanged ? selected.Encoding : o.Encoding;
        bool formatConflict = encodingChanged || globalConflict;
        if (profile == TextProfile.Json)
        {
            var resolveEndings = convertedO || convertedT;
            var merged = JsonMerge.Compose(b, o, t, selected, resolveEndings, token);
            if (merged is null) return Whole();
            var text = merged.Value.Text;
            if (resolveEndings)
            {
                var selectedLayout = globalConflict ? selected : convertedO ? o : t;
                var formattedText = ApplyJsonLineEndings(text, selectedLayout, globalConflict, token);
                if (formattedText is null) return Whole();
                text = formattedText;
                using var composed = JsonDocument.Parse(merged.Value.Text);
                using var formatted = JsonDocument.Parse(text);
                if (!JsonElement.DeepEquals(composed.RootElement, formatted.RootElement)) return Whole();
            }
            return new("json", formatConflict, merged.Value.Conflicts, TextDocument.Encode(text, encoding));
        }

        var left = LineChanges.Diff(b.Lines, o.Lines, token);
        var right = LineChanges.Diff(b.Lines, t.Lines, token);
        if (left is null || right is null) return Whole();
        var lm = LineChanges.Alignment(b.Lines.Count, left); var rm = LineChanges.Alignment(b.Lines.Count, right);
        var originalLeft = left;
        left = LineChanges.ExpandAmbiguous(b.Lines, o.Lines, left, right);
        right = LineChanges.ExpandAmbiguous(b.Lines, t.Lines, right, originalLeft);
        var output = new List<SourceLine>();
        var conflicts = new List<ConflictRegion>();
        int cursor = 0, i = 0, j = 0;
        SourceLine Common(int k)
        {
            var line = b.Lines[k]; var le = lm[k] >= 0 ? o.Lines[lm[k]].End : line.End; var re = rm[k] >= 0 ? t.Lines[rm[k]].End : line.End;
            return new(line.Body, MergeEnd(line.End, le, re));
        }
        string MergeEnd(string original, string ours, string theirs)
        {
            if (globalConflict) return selected == o ? ours : selected == t ? theirs : original;
            if (ours == theirs) return ours;
            if (ours == original) return theirs;
            if (theirs == original) return ours;
            formatConflict = true;
            return selected == o ? ours : selected == t ? theirs : original;
        }
        void AppendChange(Edit edit, bool fromOurs)
        {
            var side = fromOurs ? o : t;
            for (int k = 0; k < edit.Added; k++)
            {
                var line = side.Lines[edit.Side + k];
                if (edit.Added == edit.Removed)
                {
                    int idx = edit.Base + k;
                    var other = (fromOurs ? rm : lm)[idx];
                    if (other >= 0)
                    {
                        var end = (fromOurs ? t : o).Lines[other].End;
                        line = line with { End = MergeEnd(b.Lines[idx].End, fromOurs ? line.End : end, fromOurs ? end : line.End) };
                    }
                }
                output.Add(line);
            }
        }
        void AppendBefore(int end) { while (cursor < end) output.Add(Common(cursor++)); }
        while (i < left.Count || j < right.Count)
        {
            token.ThrowIfCancellationRequested();
            Edit? a = i < left.Count ? left[i] : null, c = j < right.Count ? right[j] : null;
            if (a is not null && (c is null || Before(a, c)))
            {
                AppendBefore(a.Base); AppendChange(a, true); cursor = a.End; i++; continue;
            }
            if (c is not null && (a is null || Before(c, a)))
            {
                AppendBefore(c.Base); AppendChange(c, false); cursor = c.End; j++; continue;
            }
            var start = Math.Min(a!.Base, c!.Base); var end = Math.Max(a.End, c.End);
            i++; j++;
            while (i < left.Count && left[i].Base < end || j < right.Count && right[j].Base < end)
            {
                if (i < left.Count && left[i].Base < end) end = Math.Max(end, left[i++].End);
                if (j < right.Count && right[j].Base < end) end = Math.Max(end, right[j++].End);
            }
            var os = a.Side - (a.Base - start); var ts = c.Side - (c.Base - start);
            var oc = left[i - 1].Side + left[i - 1].Added + end - left[i - 1].End - os;
            var tc = right[j - 1].Side + right[j - 1].Added + end - right[j - 1].End - ts;
            var ours = o.Lines.GetRange(os, oc); var theirs = t.Lines.GetRange(ts, tc);
            AppendBefore(start);
            if (ours.SequenceEqual(theirs)) output.AddRange(ours);
            else
            {
                conflicts.Add(new(null, start + 1, end - start, os + 1, oc, ts + 1, tc));
                output.AddRange(selected == o ? ours : selected == t ? theirs : b.Lines.GetRange(start, end - start));
            }
            cursor = end;
        }
        AppendBefore(b.Lines.Count);
        var fallback = uniform ?? selected.UniformEnding ?? documents.SelectMany(d => d.Lines).FirstOrDefault(l => l.End.Length != 0)?.End ?? "\n";
        var finalNewline = o.Format.HasFinalNewline == t.Format.HasFinalNewline ? o.Format.HasFinalNewline
            : o.Format.HasFinalNewline == b.Format.HasFinalNewline ? t.Format.HasFinalNewline : o.Format.HasFinalNewline;
        var result = new System.Text.StringBuilder();
        for (int k = 0; k < output.Count; k++)
        {
            var line = output[k]; result.Append(line.Body);
            if (k < output.Count - 1 || finalNewline) result.Append(uniform ?? (line.End.Length != 0 ? line.End : fallback));
        }
        return new("line", formatConflict, conflicts, TextDocument.Encode(result.ToString(), encoding));
    }

    // Keep independent field edits while applying the selected side's ordered line endings.
    // Equal-count substitutions have corresponding lines. New lines in a mixed document use
    // the nearest preceding mapped ending; unchanged rows always use their exact source ending.
    private static string? ApplyJsonLineEndings(string text, TextDocument selected, bool selectFinalNewline, CancellationToken token)
    {
        var lines = TextDocument.SplitLines(text, 3 * TextDocument.MaximumLines);
        if (lines is null || lines.Count == 0) return null;
        var endings = new string?[lines.Count];
        if (selected.UniformEnding is null)
        {
            var edits = LineChanges.Diff(selected.Lines, lines, token);
            if (edits is null) return null;
            var mapping = LineChanges.Alignment(selected.Lines.Count, edits);
            foreach (var edit in edits.Where(e => e.Added == e.Removed))
                for (int k = 0; k < edit.Added; k++) mapping[edit.Base + k] = edit.Side + k;
            for (int i = 0; i < mapping.Length; i++)
                if (mapping[i] >= 0) endings[mapping[i]] = selected.Lines[i].End;
        }
        var fallback = selected.Lines.FirstOrDefault(l => l.End.Length > 0)?.End ?? "\n";
        var finalNewline = selectFinalNewline ? selected.Format.HasFinalNewline : lines[^1].End.Length > 0;
        var result = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < lines.Count; i++)
        {
            result.Append(lines[i].Body);
            if (i == lines.Count - 1 && !finalNewline) break;
            var ending = selected.UniformEnding ?? endings[i];
            if (!string.IsNullOrEmpty(ending)) fallback = ending;
            result.Append(fallback);
        }
        return result.ToString();
    }

    // Insertion at a replacement boundary has an unambiguous order; two insertions at the same anchor do not.
    private static bool Before(Edit a, Edit b) => a.End < b.Base || a.End == b.Base && (a.Removed != 0 || b.Removed != 0);
}
