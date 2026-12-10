using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

internal sealed partial class TextProvider : IFileComparisonCapability, IMergeProviderCapability
{
    public string ProviderId => "text";
    MergeProviderId IMergeProviderCapability.ProviderId => new(Plugin.Id, ProviderId);
    public int ContractVersion => 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly ConfigKindRef Kind = new(new("folderrewind.core"), "default");
    private static readonly MergeProviderResult Success = new(OperationOutcome.Success, []);
    private static LocalizedText Label(string text, string zh) => new(text, new Dictionary<string, string> { { "en-US", text }, { "zh-CN", zh } });

    public async ValueTask<FileComparisonResult?> CompareAsync(FileComparisonRequest request, PluginInvocationContext context)
    {
        var profile = TextDocument.Classify(request.RelativePath); var token = context.OperationCancellation;
        if (request.Kind != Kind || profile == TextProfile.Unknown || request.Limits.MaximumReadBytesPerSide < 1) return null;
        if (request.Left.Presence is MergePathPresence.Unknown or MergePathPresence.Filtered ||
           request.Right.Presence is MergePathPresence.Unknown or MergePathPresence.Filtered) return null;
        bool partial = false;
        async Task<(TextDocument? Doc, bool Truncated)> Read(FileComparisonSide side)
        {
            if (side.Presence != MergePathPresence.Present || side.Content is null) return (null, false);
            var cap = Math.Min(TextDocument.MergeBytes, request.Limits.MaximumReadBytesPerSide);
            int length = (int)Math.Min(side.Length ?? cap, cap);
            if (length < 0) throw new InvalidDataException("Invalid file length.");
            var truncated = side.Length is null || side.Length > cap;
            var bytes = new byte[length];
            await using var input = await side.Content.OpenReadAsync(token);
            var read = await input.ReadAtLeastAsync(bytes, length, throwOnEndOfStream: false, cancellationToken: token);
            if (read != length && side.Length is not null) throw new EndOfStreamException("Truncated historical file.");
            if (read < length) truncated = false;
            Array.Resize(ref bytes, read);
            var doc = truncated ? TextDocument.DecodePrefix(bytes) : TextDocument.Decode(bytes);
            return (doc, truncated);
        }
        var left = await Read(request.Left); var right = await Read(request.Right);
        if (request.Left.Presence == MergePathPresence.Present && left.Doc is null ||
           request.Right.Presence == MergePathPresence.Present && right.Doc is null) return null;
        var a = left.Doc?.Lines ?? []; var b = right.Doc?.Lines ?? [];
        partial = left.Truncated || right.Truncated;
        var edits = LineChanges.Diff(a, b, token);
        var rows = new List<FileDiffLine>();
        var fields = new List<FileFieldChange>();
        int maxLines = Math.Max(0, Math.Min(request.Limits.MaximumLines, 10_000));
        if (edits is null)
        {
            partial = true;
            a = a.Take(128).ToList(); b = b.Take(128).ToList();
            edits = LineChanges.Diff(a, b, token)!;
        }
        foreach (var line in LineChanges.Rows(a, b, edits))
        {
            if (rows.Count >= maxLines) { partial = true; break; }
            var l = Shorten(line.LeftText); var r = Shorten(line.RightText);
            rows.Add(line with { LeftText = l, RightText = r });
        }
        if (profile == TextProfile.Json && !left.Truncated && !right.Truncated)
        {
            var l = left.Doc is null ? null : JsonSyntax.TryParse(left.Doc.Text, token)?.Root;
            var r = right.Doc is null ? null : JsonSyntax.TryParse(right.Doc.Text, token)?.Root;
            if ((left.Doc is null || l is not null) && (right.Doc is null || r is not null))
                foreach (var field in JsonMerge.Changes(l, r))
                {
                    token.ThrowIfCancellationRequested();
                    if (fields.Count >= request.Limits.MaximumFields) { partial = true; break; }
                    if (field.Pointer.Length <= 2048) fields.Add(field); else partial = true;
                }
        }
        for (; ; )
        {
            var result = new FileComparisonResult(1, rows, fields, left.Truncated ? null : left.Doc?.Format,
                right.Truncated ? null : right.Doc?.Format, partial);
            if (JsonSerializer.SerializeToUtf8Bytes(result).Length <= request.Limits.MaximumResultBytes) return result;
            if (rows.Count == 0 && fields.Count == 0) return null;
            if (rows.Count > 0) rows.RemoveRange(rows.Count / 2, rows.Count - rows.Count / 2);
            else fields.RemoveRange(fields.Count / 2, fields.Count - fields.Count / 2);
            partial = true;
        }
        string? Shorten(string? s)
        {
            if (s is null || s.Length <= 4096) return s;
            partial = true; return s[..(char.IsHighSurrogate(s[4095]) ? 4095 : 4096)];
        }
    }

}
