using FolderRewind.Plugin.Abstractions;
using System.Text.Json;

namespace TextRewind;

internal static class TextMerge
{
    public static MergeContent Compute(string path, TextDocument b, TextDocument o, TextDocument t,
        Func<MergeUnit, MergeDecisionKind> decide, CancellationToken token)
    {
        TextDocument Side(MergeDecisionKind choice) => choice switch
        {
            MergeDecisionKind.Ours => o,
            MergeDecisionKind.Theirs => t,
            MergeDecisionKind.Base => b,
            _ => throw new InvalidDataException("A fixed input side is required.")
        };
        MergeContent Whole() => new("whole-file", [MergeUnit.Whole], Side(decide(MergeUnit.Whole)).Bytes);
        try
        {
            return Compose(path, b, o, t, new MergeChoices(decide), Side, Whole, token);
        }
        catch (MergeChoices.LimitExceeded) { return Whole(); }
    }

    private static MergeContent Compose(string path, TextDocument b, TextDocument o, TextDocument t, MergeChoices choices,
        Func<MergeDecisionKind, TextDocument> side, Func<MergeContent> Whole, CancellationToken token)
    {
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
        var layout = globalConflict ? side(choices.Pick(MergeUnit.Endings)) : convertedO ? o : convertedT ? t : b;
        var uniform = globalConflict || convertedO || convertedT ? layout.UniformEnding : null;
        var encoding = encodingChanged ? side(choices.Pick(MergeUnit.Encoding)).Encoding : o.Encoding;
        bool distinctFinal = o.Format.HasFinalNewline != t.Format.HasFinalNewline;
        var finalNewline = distinctFinal ? side(choices.Pick(MergeUnit.FinalNewline)).Format.HasFinalNewline : o.Format.HasFinalNewline;
        if (profile == TextProfile.Json)
        {
            var resolveEndings = convertedO || convertedT;
            var merged = JsonMerge.Compose(b, o, t, choices, resolveEndings, token);
            if (merged is null) return Whole();
            var text = merged;
            if (resolveEndings || distinctFinal)
            {
                var formattedText = resolveEndings
                    ? ApplySelectedLineEndings(text, layout, finalNewline, token)
                    : SetFinalNewline(text, finalNewline, layout.UniformEnding ?? "\n");
                if (formattedText is null) return Whole();
                text = formattedText;
                using var composed = JsonDocument.Parse(merged);
                using var formatted = JsonDocument.Parse(text);
                if (!JsonElement.DeepEquals(composed.RootElement, formatted.RootElement)) return Whole();
            }
            return choices.Result("json", TextDocument.Encode(text, encoding));
        }

        var left = LineChanges.Diff(b.Lines, o.Lines, token);
        var right = LineChanges.Diff(b.Lines, t.Lines, token);
        var lm = LineChanges.Alignment(b.Lines.Count, left); var rm = LineChanges.Alignment(b.Lines.Count, right);
        var originalLeft = left;
        left = LineChanges.ExpandAmbiguous(b.Lines, o.Lines, left, right);
        right = LineChanges.ExpandAmbiguous(b.Lines, t.Lines, right, originalLeft);
        var output = new List<SourceLine>();
        int cursor = 0, i = 0, j = 0;
        SourceLine Common(int k)
        {
            var line = b.Lines[k]; var le = lm[k] >= 0 ? o.Lines[lm[k]].End : line.End; var re = rm[k] >= 0 ? t.Lines[rm[k]].End : line.End;
            return new(line.Body, MergeEnd(line.End, le, re));
        }
        string MergeEnd(string original, string ours, string theirs)
        {
            if (globalConflict) return layout == o ? ours : layout == t ? theirs : original;
            if (ours == theirs) return ours;
            if (ours == original) return theirs;
            if (theirs == original) return ours;
            return choices.Pick(MergeUnit.Endings) switch
            {
                MergeDecisionKind.Ours => ours,
                MergeDecisionKind.Theirs => theirs,
                _ => original
            };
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
            var baseline = b.Lines.GetRange(start, end - start);
            var chosen = ours;
            bool sameBodies = ours.Select(l => l.Body).SequenceEqual(theirs.Select(l => l.Body));
            if (!sameBodies)
            {
                var region = new ConflictRegion(null, start + 1, end - start, os + 1, oc, ts + 1, tc);
                chosen = choices.Pick(new("line", region)) switch
                {
                    MergeDecisionKind.Ours => ours,
                    MergeDecisionKind.Theirs => theirs,
                    _ => baseline
                };
            }
            if (oc == tc && oc == baseline.Count)
                for (int k = 0; k < chosen.Count; k++)
                    output.Add(chosen[k] with { End = MergeEnd(baseline[k].End, ours[k].End, theirs[k].End) });
            else if (sameBodies)
            {
                // The two sides can insert identical lines with different terminators. Those
                // lines have no base counterpart, so the choice concerns their format only.
                string original = b.UniformEnding ?? (start > 0 ? b.Lines[start - 1].End : "");
                for (int k = 0; k < chosen.Count; k++)
                    output.Add(chosen[k] with { End = MergeEnd(original, ours[k].End, theirs[k].End) });
            }
            else
                output.AddRange(chosen);
            cursor = end;
        }
        AppendBefore(b.Lines.Count);
        // Terminators belong to surviving lines. Encoding may still require a BOM.
        if (output.Count == 0) return choices.Result("line", TextDocument.Encode("", encoding));
        var fallback = uniform ?? documents.SelectMany(d => d.Lines).FirstOrDefault(l => l.End.Length != 0)?.End ?? "\n";
        var result = new System.Text.StringBuilder();
        for (int k = 0; k < output.Count; k++)
        {
            var line = output[k]; result.Append(line.Body);
            if (k < output.Count - 1 || finalNewline) result.Append(uniform ?? (line.End.Length != 0 ? line.End : fallback));
        }
        var mergedText = globalConflict && layout.UniformEnding is null
            ? ApplySelectedLineEndings(result.ToString(), layout, finalNewline, token)
            : SetFinalNewline(result.ToString(), finalNewline, fallback);
        return mergedText is null ? Whole() : choices.Result("line", TextDocument.Encode(mergedText, encoding));
    }

    private static string SetFinalNewline(string text, bool finalNewline, string ending)
        => finalNewline ? (text.EndsWith('\r') || text.EndsWith('\n') ? text : text + ending) : text.TrimEnd('\r', '\n');

    // Keep independent field edits while applying the selected side's ordered line endings.
    // Equal-count substitutions have corresponding lines. New lines in a mixed document use
    // the nearest preceding mapped ending; unchanged rows always use their exact source ending.
    private static string? ApplySelectedLineEndings(string text, TextDocument selected, bool finalNewline, CancellationToken token)
    {
        var lines = TextDocument.SplitLines(text, 3 * TextDocument.MaximumLines);
        if (lines is null) return null;
        if (lines.Count == 0) return finalNewline ? selected.UniformEnding ?? "\n" : "";
        var endings = new string?[lines.Count];
        if (selected.UniformEnding is null)
        {
            var edits = LineChanges.Diff(selected.Lines, lines, token);
            if (edits.Any(edit => edit.Coarse)) return null;
            var mapping = LineChanges.Alignment(selected.Lines.Count, edits);
            foreach (var edit in edits.Where(e => e.Added == e.Removed))
                for (int k = 0; k < edit.Added; k++) mapping[edit.Base + k] = edit.Side + k;
            for (int i = 0; i < mapping.Length; i++)
                if (mapping[i] >= 0) endings[mapping[i]] = selected.Lines[i].End;
        }
        var fallback = selected.Lines.FirstOrDefault(l => l.End.Length > 0)?.End ?? "\n";
        var result = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < lines.Count; i++)
        {
            result.Append(lines[i].Body);
            if (i == lines.Count - 1 && !finalNewline) break;
            var ending = selected.UniformEnding ?? endings[i];
            if (!string.IsNullOrEmpty(ending)) fallback = ending;
            result.Append(fallback);
        }
        return SetFinalNewline(result.ToString(), finalNewline, fallback);
    }

    // Insertion at a replacement boundary has an unambiguous order; two insertions at the same anchor do not.
    private static bool Before(Edit a, Edit b) => a.End < b.Base || a.End == b.Base && (a.Removed != 0 || b.Removed != 0);
}
