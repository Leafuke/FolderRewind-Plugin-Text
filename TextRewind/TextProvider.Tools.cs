using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

internal sealed partial class TextProvider : IStandaloneTextTools
{
    private static TextDocument? ReadToolFile(TextToolFile file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return file.Content.Length > TextDocument.MergeBytes ? null : TextDocument.Decode(file.Content.ToArray());
    }

    public TextToolComparison? Compare(TextToolFile left, TextToolFile right, TextCompareOptions options,
        FileComparisonLimits limits, CancellationToken token)
    {
        if (left.Content.Length > limits.MaximumReadBytesPerSide || right.Content.Length > limits.MaximumReadBytesPerSide ||
            ReadToolFile(left, token) is not { } a || ReadToolFile(right, token) is not { } b) return null;
        (List<SourceLine> Lines, List<int> Numbers) Normalize(TextDocument doc)
        {
            var lines = new List<SourceLine>();
            var numbers = new List<int>();
            for (int i = 0; i < doc.Lines.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                string body = doc.Lines[i].Body;
                if (options.IgnoreBlankLines && string.IsNullOrWhiteSpace(body)) continue;
                if (options.IgnoreWhitespace) body = string.Concat(body.Where(c => !char.IsWhiteSpace(c)));
                if (options.IgnoreCase) body = body.ToUpperInvariant();
                lines.Add(new(body, ""));
                numbers.Add(i + 1);
            }
            return (lines, numbers);
        }
        var x = Normalize(a);
        var y = Normalize(b);
        var edits = LineChanges.Diff(x.Lines, y.Lines, token);
        var rows = new List<FileDiffLine>();
        int added = 0, deleted = 0, modified = 0;
        foreach (var row in LineChanges.Rows(x.Lines, y.Lines, edits))
        {
            token.ThrowIfCancellationRequested();
            int? l = row.LeftNumber is int i ? x.Numbers[i - 1] : null;
            int? r = row.RightNumber is int j ? y.Numbers[j - 1] : null;
            rows.Add(new(l, l.HasValue ? a.Lines[l.Value - 1].Body : null,
                r, r.HasValue ? b.Lines[r.Value - 1].Body : null, row.Kind));
            switch (row.Kind)
            {
                case FileDiffKind.Added: added++; break;
                case FileDiffKind.Deleted: deleted++; break;
                case FileDiffKind.Modified: modified++; break;
            }
        }
        bool partial = edits.Any(e => e.Coarse);
        var fields = new List<FileFieldChange>();
        // Ignore switches affect the line comparison only. Never present an ignored
        // value as a semantic change by comparing the original JSON behind it.
        if (options == new TextCompareOptions() && (IsJson(left, a) || IsJson(right, b)) &&
            JsonSyntax.TryParse(a.Text, token) is { } oldJson && JsonSyntax.TryParse(b.Text, token) is { } newJson)
        {
            foreach (var field in JsonMerge.Changes(oldJson.Root, newJson.Root))
            {
                token.ThrowIfCancellationRequested();
                if (fields.Count >= limits.MaximumFields) { partial = true; break; }
                if (field.Pointer.Length <= 2048) fields.Add(field); else partial = true;
            }
        }
        var preview = ComparisonPreview.Create(rows.ToArray(), fields, a.Format, b.Format, partial, limits, token);
        return preview is null ? null : new(preview, added, deleted, modified);
    }

    private static bool IsJson(TextToolFile file, TextDocument doc) =>
        TextDocument.Classify(file.Name) == TextProfile.Json ||
        doc.Text.AsSpan().TrimStart() is ['{' or '[', ..];

    public TextToolMerge? Merge(TextToolFile baseline, TextToolFile ours, TextToolFile theirs,
        IReadOnlyDictionary<string, MergeDecisionKind> choices, CancellationToken token)
    {
        TextToolFile[] files = [baseline, ours, theirs];
        if (ReadToolFile(baseline, token) is not { } b || ReadToolFile(ours, token) is not { } o ||
            ReadToolFile(theirs, token) is not { } t) return null;
        TextDocument[] docs = [b, o, t];
        if (o.Bytes.AsSpan().SequenceEqual(t.Bytes) || b.Bytes.AsSpan().SequenceEqual(t.Bytes) || b.Bytes.AsSpan().SequenceEqual(o.Bytes))
        {
            if (choices.Count != 0) throw new InvalidDataException();
            return new([], b.Bytes.AsSpan().SequenceEqual(o.Bytes) ? t.Bytes : o.Bytes);
        }
        var profile = files.Select(file => TextDocument.Classify(file.Name)).ToArray();
        var path = profile.Contains(TextProfile.Whole) ? "merge.yml" :
            profile.Contains(TextProfile.Json) || files.Zip(docs, IsJson).All(v => v) ? "merge.json" : "merge.txt";
        var group = path + string.Concat(docs.Select(d => Convert.ToHexString(SHA256.HashData(d.Bytes))));
        string Key(MergeUnit unit) => unit.SubjectId(group);
        MergeDecisionKind Pick(MergeUnit unit) => choices.TryGetValue(Key(unit), out var choice) ? choice : MergeDecisionKind.Ours;
        var result = TextMerge.Compute(path, b, o, t, Pick, token);
        if (UseWholeFileForLayout(docs, result.Units))
        {
            var selected = Pick(MergeUnit.Whole);
            result = new("whole-file", [MergeUnit.Whole], selected switch
            {
                MergeDecisionKind.Base => b.Bytes, MergeDecisionKind.Ours => o.Bytes,
                MergeDecisionKind.Theirs => t.Bytes, _ => throw new InvalidDataException()
            });
        }
        var conflicts = new List<TextToolConflict>();
        int accepted = 0;
        var roots = new JsonSyntax.Node?[3];
        if (result.Mode == "json" && !result.IsAutomatic)
            for (int i = 0; i < 3; i++) roots[i] = JsonSyntax.TryParse(docs[i].Text, token)?.Root;
        int previewBudget = 2 << 20;
        foreach (var unit in result.Units)
        {
            token.ThrowIfCancellationRequested();
            if (unit == MergeUnit.Automatic) continue;
            string id = Key(unit);
            if (choices.ContainsKey(id)) accepted++;
            string? Sample(int index)
            {
                var doc = docs[index];
                if (unit == MergeUnit.Encoding) return doc.Encoding.Name + (doc.Encoding.Bom ? " + BOM" : "");
                if (unit == MergeUnit.Endings) return doc.Format.LineEndings;
                if (unit == MergeUnit.FinalNewline) return doc.Format.HasFinalNewline ? "↵" : "∅";
                if (unit.Region?.Pointer is string pointer)
                {
                    var node = roots[index];
                    if (pointer.Length != 0)
                        foreach (var part in pointer.Split('/').Skip(1))
                            node = node?.ByKey.GetValueOrDefault(part.Replace("~1", "/").Replace("~0", "~"))?.Value;
                    return node is null ? null : Excerpt(node.Raw);
                }
                if (unit.Region is not { } region) return Excerpt(doc.Text);
                var (line, count) = index switch
                {
                    0 => (region.BaseStart, region.BaseCount), 1 => (region.OursStart, region.OursCount),
                    _ => (region.TheirsStart, region.TheirsCount)
                };
                if (count == 0) return null;
                return Excerpt(string.Join('\n', doc.Lines.Skip(line!.Value - 1).Take(count!.Value).Select(l => l.Body)));
            }
            conflicts.Add(new(id, UnitName(unit), Sample(0), Sample(1), Sample(2)));
        }
        if (accepted != choices.Count) throw new InvalidDataException("Stale merge choices.");
        return new(conflicts, accepted == conflicts.Count ? result.Bytes : null);

        string Excerpt(string text)
        {
            int limit = Math.Min(2048, previewBudget);
            int length = Math.Min(text.Length, limit);
            if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
            previewBudget -= length;
            return length < text.Length ? text[..length] + "…" : text;
        }
    }

    public TextToolInspection? Inspect(TextToolFile file, TextConversion? conversion, CancellationToken token)
    {
        var doc = ReadToolFile(file, token);
        if (doc is null) return null;
        int crlf = 0, lf = 0, cr = 0, longest = 0, blank = 0, trailing = 0, tabs = 0, invisible = 0, characters = 0;
        foreach (var rune in doc.Text.EnumerateRunes())
        {
            characters++;
            if (rune.Value == '\t') tabs++;
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format || rune.Value is '\f' or 0xA0) invisible++;
        }
        var output = conversion is null ? null : new StringBuilder();
        for (int i = 0; i < doc.Lines.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var line = doc.Lines[i];
            switch (line.End) { case "\r\n": crlf++; break; case "\n": lf++; break; case "\r": cr++; break; }
            longest = Math.Max(longest, line.Body.EnumerateRunes().Count());
            if (string.IsNullOrWhiteSpace(line.Body)) blank++;
            if (line.Body.EndsWith(' ') || line.Body.EndsWith('\t')) trailing++;
            if (conversion is null) continue;
            output!.Append(conversion.TrimTrailingWhitespace ? line.Body.TrimEnd(' ', '\t') : line.Body);
            var ending = line.End;
            if (i == doc.Lines.Count - 1 && conversion.FinalNewline is bool final)
                ending = !final ? "" : ending.Length > 0 ? ending : doc.UniformEnding ?? "\n";
            if (ending.Length != 0) output.Append(conversion.Endings switch
            {
                TextOutputEnding.Preserve => ending, TextOutputEnding.Lf => "\n",
                TextOutputEnding.CrLf => "\r\n", TextOutputEnding.Cr => "\r", _ => throw new InvalidDataException()
            });
        }
        byte[]? candidate = null;
        if (conversion is not null)
        {
            TextEncoding encoding = conversion.Encoding switch
            {
                TextOutputEncoding.Preserve => doc.Encoding,
                TextOutputEncoding.Utf8 => new("UTF-8", false, new UTF8Encoding(false, true)),
                TextOutputEncoding.Utf8Bom => new("UTF-8", true, new UTF8Encoding(true, true)),
                TextOutputEncoding.Utf16LeBom => new("UTF-16 LE", true, new UnicodeEncoding(false, true, true)),
                TextOutputEncoding.Utf16BeBom => new("UTF-16 BE", true, new UnicodeEncoding(true, true, true)),
                _ => throw new InvalidDataException()
            };
            candidate = TextDocument.Encode(output!.ToString(), encoding);
        }
        return new(doc.Format, characters, doc.Lines.Count, blank, longest, crlf, lf, cr, tabs, trailing, invisible, candidate);
    }
}
