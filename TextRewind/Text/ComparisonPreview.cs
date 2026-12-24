using System.Text.Json;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

internal static class ComparisonPreview
{
    private const int MaxCharacters = 4096;
    private const int Context = 3;

    internal static FileComparisonResult? Create(FileDiffLine[] lines, List<FileFieldChange> fields,
        FileTextFormat? left, FileTextFormat? right, bool partial, FileComparisonLimits limits, CancellationToken token)
    {
        var maxRows = Math.Clamp(limits.MaximumLines, 0, 10_000);
        var rows = new List<FileDiffLine>();
        var pointers = new List<FileFieldChange>();
        // The host measures the serialized result, including escaped characters and commas.
        var envelope = new FileComparisonResult(1, rows, pointers, left, right, false);
        long remaining = (long)limits.MaximumResultBytes - JsonSerializer.SerializeToUtf8Bytes(envelope).Length;
        if (remaining < 0) return null;
        var selected = new FileDiffLine?[lines.Length];
        int count = 0;
        bool Changed(int i) => lines[i].Kind != FileDiffKind.Unchanged;
        void Include(int index)
        {
            if (index < 0 || index >= lines.Length || selected[index] is not null ||
                count >= maxRows || remaining < 1) return;
            var line = lines[index];
            for (int width = MaxCharacters; width >= 16; width /= 2)
            {
                var display = Excerpt(line, width);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(display).Length + (count == 0 ? 0 : 1);
                if (bytes <= remaining)
                {
                    selected[index] = display;
                    count++;
                    remaining -= bytes;
                    if (display != line) partial = true;
                    return;
                }
                if (!Changed(index) || (line.LeftText?.Length ?? 0) <= 16 && (line.RightText?.Length ?? 0) <= 16) return;
            }
        }

        // Keep at least one row per hunk before spending space on long runs of changes.
        var starts = new List<int>();
        var ends = new List<int>();
        for (int i = 0; i < lines.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!Changed(i)) continue;
            if (i == 0 || !Changed(i - 1)) { starts.Add(i); Include(i); }
            if (i == lines.Length - 1 || !Changed(i + 1)) ends.Add(i);
        }
        for (int i = 0; i < lines.Length && count < maxRows; i++)
        {
            token.ThrowIfCancellationRequested();
            if (Changed(i)) Include(i);
        }
        foreach (var field in fields)
        {
            token.ThrowIfCancellationRequested();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(field).Length + (pointers.Count == 0 ? 0 : 1);
            if (bytes > remaining) { partial = true; continue; }
            remaining -= bytes;
            pointers.Add(field);
        }
        for (int distance = 1; distance <= Context; distance++)
        {
            for (int i = 0; i < starts.Count && count < maxRows; i++)
            {
                token.ThrowIfCancellationRequested();
                Include(starts[i] - distance);
                Include(ends[i] + distance);
            }
        }
        // Keep complete previews when possible. For oversized views delimit omitted
        // ranges with their real line numbers, including any trailing unchanged run.
        if (lines.Length <= maxRows || starts.Count == 0)
        {
            for (int i = 0; i < lines.Length && count < maxRows; i++)
            {
                token.ThrowIfCancellationRequested();
                Include(i);
            }
        }
        else
        {
            Include(0);
            Include(lines.Length - 1);
        }
        foreach (var row in selected)
            if (row is not null) rows.Add(row);
        return envelope with { IsTruncated = partial || count < lines.Length };
    }

    private static FileDiffLine Excerpt(FileDiffLine row, int width)
    {
        var a = row.LeftText;
        var b = row.RightText;
        if ((a?.Length ?? 0) <= width && (b?.Length ?? 0) <= width) return row;
        int prefix = 0;
        if (row.Kind == FileDiffKind.Modified && a is not null && b is not null)
        {
            while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix]) prefix++;
            if (prefix > 0 && char.IsHighSurrogate(a[prefix - 1])) prefix--;
        }
        int start = Math.Max(0, prefix - Math.Min(24, width / 3));
        if (start > 0 && char.IsLowSurrogate(a![start])) start--;
        string? Slice(string? text)
        {
            if (text is null) return null;
            int end = Math.Min(text.Length, start + width - (start == 0 ? 0 : 1));
            if (end < text.Length)
            {
                end--;
                if (char.IsHighSurrogate(text[end - 1])) end--;
            }
            return (start == 0 ? "" : "…") + text[start..end] + (end == text.Length ? "" : "…");
        }
        return row with { LeftText = Slice(a), RightText = Slice(b) };
    }
}
