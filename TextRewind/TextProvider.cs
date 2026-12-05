using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

internal sealed class TextProvider : IFileComparisonCapability, IMergeProviderCapability
{
    public string ProviderId => "text";
    MergeProviderId IMergeProviderCapability.ProviderId => new(Plugin.Id, ProviderId);
    public int ContractVersion => 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly ConfigKindRef Kind = new(new("folderrewind.core"), "default");
    private sealed record Plan(string Path, string Mode);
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

    public async ValueTask<MergeProviderResult> AnalyzeAsync(MergeAnalysisRequest request, IMergePlanWriter plan, PluginInvocationContext context)
    {
        var token = context.OperationCancellation;
        if (request.Kind != Kind || request.PolicyId != "safe" || request.PolicyVersion != "1") throw new InvalidDataException("Unknown TextRewind merge policy.");
        var views = new[] { request.Base, request.Ours, request.Theirs };
        var inventory = new List<Dictionary<string, MergeInputEntry>>();
        foreach (var view in views)
        {
            var paths = new Dictionary<string, MergeInputEntry>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                token.ThrowIfCancellationRequested();
                var page = await view.Files.ReadPageAsync(cursor, Math.Min(request.Limits.MaximumBatchSize, 500), token);
                foreach (var file in page.Entries)
                    if (!file.IsDirectory && TextDocument.Classify(file.RelativePath) != TextProfile.Unknown) paths.Add(file.RelativePath, file);
                cursor = page.NextCursor;
            } while (cursor is not null);
            inventory.Add(paths);
        }
        // Host generic file merge owns adds, deletes, renames, directory/file collisions and unrecognized data.
        foreach (var path in inventory[0].Keys.Order(StringComparer.Ordinal))
        {
            if (!inventory[1].TryGetValue(path, out var ours) || !inventory[2].TryGetValue(path, out var theirs)) continue;
            var baseline = inventory[0][path];
            if (ours.Digest == theirs.Digest || ours.Digest == baseline.Digest || theirs.Digest == baseline.Digest) continue;
            var lengths = new[] { baseline.Length, ours.Length, theirs.Length };
            if (lengths.Any(n => n > TextDocument.MergeBytes || n < 0)) continue;
            var docs = await ReadInputs(views, path, lengths, token);
            if (docs is null) continue;
            var merged = TextMerge.Compute(path, docs[0], docs[1], docs[2], MergeDecisionKind.Ours, token);
            // A mixed format can require a bounded alignment to the selected version. All offered
            // choices must be constructible under the plan's declared decision mode.
            if (merged.Mode == "json" && merged.FormatConflict && docs.Any(doc => doc.UniformEnding is null))
            {
                foreach (var choice in new[] { MergeDecisionKind.Theirs, MergeDecisionKind.Base })
                {
                    var alternative = TextMerge.Compute(path, docs[0], docs[1], docs[2], choice, token);
                    if (alternative.Mode == "whole-file") { merged = alternative; break; }
                }
            }
            var groupId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
            var state = JsonSerializer.SerializeToElement(new Plan(path, merged.Mode), Json);
            await plan.AddGroupAsync(new(groupId, Label(path, path), state), token);
            await plan.ClaimPathsAsync(groupId, [path], [path], token);
            var data = MakePresentation(merged, Math.Min(32768, request.Limits.MaximumRecordBytes / 2));
            var subject = new MergeSubject(groupId, groupId, groupId, Label(path, path), merged.Mode == "whole-file"
                ? Label("Choose the complete file from one version or import a file.", "选择一个版本的完整文件，或导入手动解决的文件。")
                : Label("Independent edits are retained when resolving conflicts.", "选择冲突一侧时，保留双方可自动合并的修改。"),
                merged.IsAutomatic ? [] : [MergeDecisionKind.Ours, MergeDecisionKind.Theirs, MergeDecisionKind.Base, MergeDecisionKind.Manual],
                merged.IsAutomatic, state)
            {
                Presentation = new("text-diff/v1", 1, [new(MergeInputSide.Base, path), new(MergeInputSide.Ours, path), new(MergeInputSide.Theirs, path)], path, data)
            };
            await plan.AddSubjectsAsync([subject], token);
        }
        return Success;
    }

    private static JsonElement MakePresentation(MergeContent content, int limit)
    {
        var conflicts = content.Conflicts.Take(128).ToArray();
        for (; ; )
        {
            var element = JsonSerializer.SerializeToElement(new
            {
                content.Mode,
                content.FormatConflict,
                conflicts,
                truncated = conflicts.Length != content.Conflicts.Count
            }, Json);
            if (Encoding.UTF8.GetByteCount(element.GetRawText()) <= limit || conflicts.Length == 0) return element;
            Array.Resize(ref conflicts, conflicts.Length / 2);
        }
    }

    public async ValueTask<MergeProviderResult> BuildAsync(MergeBuildRequest request, IMergeOutputWorkspace output, PluginInvocationContext context)
    {
        var token = context.OperationCancellation;
        var plan = request.Group.State.Deserialize<Plan>(Json) ?? throw new InvalidDataException("Invalid merge plan.");
        var decisions = await request.Decisions.ReadPageAsync(null, 1, token);
        var decision = decisions.Decisions.Single();
        if (decision.Choice == MergeDecisionKind.Manual)
        {
            await using var input = await request.Decisions.OpenManualReadAsync(decision.ManualContentId ?? throw new InvalidDataException(), token);
            await using var target = await output.OpenWriteAsync(plan.Path, token);
            await input.CopyToAsync(target, token);
            return Success;
        }
        if (plan.Mode == "whole-file")
        {
            var side = decision.Choice switch
            {
                MergeDecisionKind.Ours => MergeInputSide.Ours,
                MergeDecisionKind.Theirs => MergeInputSide.Theirs,
                MergeDecisionKind.Base => MergeInputSide.Base,
                _ => throw new InvalidDataException("Whole file selection required.")
            };
            await output.ReuseAsync(plan.Path, side, plan.Path, token);
            return Success;
        }
        var views = new[] { request.Analysis.Base, request.Analysis.Ours, request.Analysis.Theirs };
        var lengths = new long[3];
        for (int i = 0; i < 3; i++)
        {
            var item = await views[i].Files.InspectPathAsync(plan.Path, token);
            lengths[i] = item.Entry?.Length ?? throw new InvalidDataException("A fixed input is missing.");
        }
        var docs = await ReadInputs(views, plan.Path, lengths, token) ?? throw new InvalidDataException("Fixed text could not be decoded.");
        var merged = TextMerge.Compute(plan.Path, docs[0], docs[1], docs[2], decision.Choice, token);
        if (merged.Mode != plan.Mode || decision.Choice == MergeDecisionKind.Automatic && !merged.IsAutomatic)
            throw new InvalidDataException("Fixed merge plan no longer matches the inputs.");
        await using (var target = await output.OpenWriteAsync(plan.Path, token)) await target.WriteAsync(merged.Bytes, token);
        return Success;
    }

    private static async Task<TextDocument[]?> ReadInputs(MergeVersionInput[] views, string path, long[] lengths, CancellationToken token)
    {
        var docs = new TextDocument[3];
        for (int i = 0; i < 3; i++)
        {
            await using var input = await views[i].Files.OpenReadAsync(path, token);
            var doc = TextDocument.Decode(await TextDocument.ReadAsync(input, lengths[i], TextDocument.MergeBytes, token));
            if (doc is null) return null;
            docs[i] = doc;
        }
        return docs;
    }
}
