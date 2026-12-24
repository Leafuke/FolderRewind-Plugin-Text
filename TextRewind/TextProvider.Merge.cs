using System.Text;
using System.Text.Json;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

internal sealed partial class TextProvider
{
    private sealed record FilePlan(int Version, string Path, string Mode, string Inputs, int UnitCount);
    private sealed record Proposal(MergeOutputGroup Group, MergeSubject[] Subjects, long Bytes);
    private static readonly JsonElement EmptyState = JsonSerializer.SerializeToElement(new { });
    private static readonly MergeDecisionKind[] Sides = [MergeDecisionKind.Base, MergeDecisionKind.Ours, MergeDecisionKind.Theirs];

    public async ValueTask<MergeProviderResult> AnalyzeAsync(MergeAnalysisRequest request, IMergePlanWriter writer, PluginInvocationContext context)
    {
        var token = context.OperationCancellation;
        ValidatePolicy(request);
        var views = new[] { request.Base, request.Ours, request.Theirs };
        var inventory = new List<Dictionary<string, MergeInputEntry>>();
        foreach (var view in views)
        {
            var files = new Dictionary<string, MergeInputEntry>(StringComparer.Ordinal);
            string? cursor = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                token.ThrowIfCancellationRequested();
                var page = await view.Files.ReadPageAsync(cursor, Math.Min(500, request.Limits.MaximumBatchSize), token);
                foreach (var entry in page.Entries)
                    if (!entry.IsDirectory && TextDocument.Classify(entry.RelativePath) != TextProfile.Unknown)
                        files.Add(entry.RelativePath, entry);
                cursor = page.NextCursor;
                if (cursor is not null && !seen.Add(cursor)) throw new InvalidDataException("Repeated file inventory cursor.");
            } while (cursor is not null);
            inventory.Add(files);
        }

        long remainingBytes = request.Limits.MaximumPlanBytes;
        int remainingSubjects = request.Limits.MaximumSubjects;
        foreach (var path in inventory[0].Keys.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (!inventory[1].TryGetValue(path, out var ours) || !inventory[2].TryGetValue(path, out var theirs)) continue;
            var baseline = inventory[0][path];
            if (ours.Digest == theirs.Digest || ours.Digest == baseline.Digest || theirs.Digest == baseline.Digest) continue;
            MergeInputEntry[] inputs = [baseline, ours, theirs];
            if (inputs.Any(entry => entry.Length is < 0 or > TextDocument.MergeBytes)) continue;
            var docs = await ReadInputs(views, path, inputs, token);
            if (docs is null) continue;
            var result = TextMerge.Compute(path, docs[0], docs[1], docs[2], _ => MergeDecisionKind.Ours, token);
            var signature = InputSignature(request, path, inputs);
            var groupId = MergeUnit.Hash(path);
            var units = result.Units;
            string mode = result.Mode;
            // All combinations of field/section choices must fit the selected mixed layout's
            // alignment budget, even when their unchanged common prefix and suffix are short.
            if (UseWholeFileForLayout(docs, units)) mode = "whole-file";
            var proposal = mode == "whole-file" ? null : Propose(groupId, path, mode, signature, docs, units,
                request.Limits.MaximumRecordBytes, remainingBytes, remainingSubjects, token);
            proposal ??= Propose(groupId, path, "whole-file", signature, docs, [MergeUnit.Whole],
                request.Limits.MaximumRecordBytes, remainingBytes, remainingSubjects, token);
            if (proposal is null)
                throw new InvalidDataException("The merge plan has insufficient space for a whole-file decision.");

            await writer.AddGroupAsync(proposal.Group, token);
            if (request.Limits.MaximumBatchSize == 1)
            {
                await writer.ClaimPathsAsync(groupId, [path], [], token);
                await writer.ClaimPathsAsync(groupId, [], [path], token);
            }
            else await writer.ClaimPathsAsync(groupId, [path], [path], token);
            foreach (var batch in proposal.Subjects.Chunk(Math.Min(500, request.Limits.MaximumBatchSize)))
                await writer.AddSubjectsAsync(batch, token);
            remainingBytes -= proposal.Bytes;
            remainingSubjects -= proposal.Subjects.Length;
        }
        return Success;
    }

    private static Proposal? Propose(string groupId, string path, string mode, string signature, TextDocument[] docs,
        IReadOnlyList<MergeUnit> units, int recordLimit, long byteLimit, int subjectLimit, CancellationToken token)
    {
        if (units.Count > subjectLimit || units.Count > MergeChoices.MaximumUnits) return null;
        var plan = new FilePlan(2, path, mode, signature, units.Count);
        var group = new MergeOutputGroup(groupId, Label(path, path), JsonSerializer.SerializeToElement(plan, Json));
        int groupSize = JsonSerializer.SerializeToUtf8Bytes(group).Length;
        long bytes = groupSize + 2L * (Encoding.UTF8.GetByteCount(path) + 32);
        if (groupSize > recordLimit || bytes > byteLimit) return null;

        MergePreviewSource[] sources = [new(MergeInputSide.Base, path), new(MergeInputSide.Ours, path), new(MergeInputSide.Theirs, path)];
        var subjectList = new List<MergeSubject>(units.Count);
        var formats = new { @base = docs[0].Format, ours = docs[1].Format, theirs = docs[2].Format };
        for (int order = 0; order < units.Count; order++)
        {
            token.ThrowIfCancellationRequested();
            var unit = units[order];
            if (unit.Region?.Pointer?.Length > 8192) return null;
            var id = unit.SubjectId(groupId);
            var data = JsonSerializer.SerializeToElement(new
            {
                mode,
                unitKind = unit.Kind,
                unitOrder = order,
                formatConflict = unit.IsFormat,
                conflicts = unit.Region is { } region ? new[] { region } : [],
                formats = unit.IsFormat ? formats : null,
                truncated = false
            }, Json);
            bool automatic = unit == MergeUnit.Automatic;
            var subject = new MergeSubject(id, groupId, signature, UnitName(unit), Label(path, path),
                automatic ? [] : Sides, automatic, EmptyState)
            { Presentation = new("text-diff/v2", 2, sources, path, data) };
            int size = JsonSerializer.SerializeToUtf8Bytes(subject).Length;
            if (size > recordLimit || size > byteLimit - bytes) return null;
            bytes += size;
            subjectList.Add(subject);
        }
        return new(group, subjectList.ToArray(), bytes);
    }

    private static bool UseWholeFileForLayout(TextDocument[] docs, IReadOnlyList<MergeUnit> units)
    {
        long possibleLines = docs.Sum(doc => (long)doc.Lines.Count);
        return units.Contains(MergeUnit.Endings) && docs.Any(doc => doc.UniformEnding is null &&
            LineChanges.AlignmentWork(doc.Lines.Count, possibleLines) > LineChanges.MaximumAlignmentWork);
    }

    private static LocalizedText UnitName(MergeUnit unit) => unit.Kind switch
    {
        "line" when unit.Region is { BaseCount: 0 } r => Label($"Insertion at base line {r.BaseStart}", $"基线第 {r.BaseStart} 行处插入"),
        "line" when unit.Region is { BaseCount: > 1 } r => Label($"Base lines {r.BaseStart}–{r.BaseStart + r.BaseCount - 1}",
            $"基线第 {r.BaseStart} 至 {r.BaseStart + r.BaseCount - 1} 行"),
        "line" when unit.Region is { } r => Label($"Base line {r.BaseStart}", $"基线第 {r.BaseStart} 行"),
        "json" when unit.Region?.Pointer is { Length: > 0 } ptr => Label(ptr, ptr),
        "json" => Label("JSON root", "JSON 根值"),
        "encoding" => Label("Encoding and BOM", "编码与 BOM"),
        "lineEndings" => Label("Line endings", "行尾格式"),
        "finalNewline" => Label("Final newline", "末尾换行"),
        "whole-file" => Label("Whole file", "整份文件"),
        "automatic" => Label("Automatic merge", "自动合并"),
        _ => throw new InvalidDataException("Unknown merge unit.")
    };

    private static void ValidatePolicy(MergeAnalysisRequest request)
    {
        if (request.Kind != Kind || request.PolicyId != "safe" || request.PolicyVersion != "2")
            throw new InvalidDataException("Unknown TextRewind merge policy.");
        if (request.Limits.MaximumBatchSize < 1) throw new InvalidDataException("No merge batch budget.");
    }

    public async ValueTask<MergeProviderResult> BuildAsync(MergeBuildRequest request, IMergeOutputWorkspace output, PluginInvocationContext context)
    {
        var token = context.OperationCancellation;
        ValidatePolicy(request.Analysis);
        var plan = request.Group.State.Deserialize<FilePlan>(Json) ?? throw new InvalidDataException("Invalid merge plan.");
        var groupId = request.Group.GroupId;
        if (plan.Version != 2 || plan.UnitCount is < 1 or > MergeChoices.MaximumUnits || groupId != MergeUnit.Hash(plan.Path))
            throw new InvalidDataException("Invalid TextRewind group.");
        var views = new[] { request.Analysis.Base, request.Analysis.Ours, request.Analysis.Theirs };
        var inputs = new MergeInputEntry[3];
        for (int i = 0; i < views.Length; i++)
        {
            var item = await views[i].Files.InspectPathAsync(plan.Path, token);
            if (item.Presence != MergePathPresence.Present || item.Entry is not { IsDirectory: false } file || file.RelativePath != plan.Path)
                throw new InvalidDataException("The fixed file is unavailable.");
            inputs[i] = file;
        }
        if (InputSignature(request.Analysis, plan.Path, inputs) != plan.Inputs) throw new InvalidDataException("Fixed file identity changed.");
        var decisions = await ReadDecisions(request, plan, token);
        MergeDecisionKind Choose(MergeUnit unit)
        {
            if (!decisions.TryGetValue(unit.SubjectId(groupId), out var choice) ||
                (unit == MergeUnit.Automatic ? choice != MergeDecisionKind.Automatic : !Sides.Contains(choice)))
                throw new InvalidDataException("Missing or incompatible merge decision.");
            return choice;
        }
        if (plan.Mode == "whole-file")
        {
            if (decisions.Count != 1) throw new InvalidDataException("Unexpected whole-file decisions.");
            var side = Choose(MergeUnit.Whole) switch
            {
                MergeDecisionKind.Ours => MergeInputSide.Ours,
                MergeDecisionKind.Theirs => MergeInputSide.Theirs,
                _ => MergeInputSide.Base
            };
            await output.ReuseAsync(plan.Path, side, plan.Path, token);
            return Success;
        }
        var docs = await ReadInputs(views, plan.Path, inputs, token) ?? throw new InvalidDataException("Fixed file is no longer text.");
        var content = TextMerge.Compute(plan.Path, docs[0], docs[1], docs[2], Choose, token);
        if (content.Mode != plan.Mode || content.Units.Count != decisions.Count)
            throw new InvalidDataException("File decisions do not match the recomputed plan.");
        foreach (var unit in content.Units) Choose(unit);
        token.ThrowIfCancellationRequested();
        await using var target = await output.OpenWriteAsync(plan.Path, token);
        await target.WriteAsync(content.Bytes, token);
        return Success;
    }

    private static async Task<Dictionary<string, MergeDecisionKind>> ReadDecisions(MergeBuildRequest request, FilePlan plan, CancellationToken token)
    {
        var decisions = new Dictionary<string, MergeDecisionKind>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        int count = Math.Min(500, request.Analysis.Limits.MaximumBatchSize);
        string? cursor = null;
        do
        {
            token.ThrowIfCancellationRequested();
            var page = await request.Decisions.ReadPageAsync(cursor, count, token);
            if (page.Decisions.Count > count || page.Decisions.Count > plan.UnitCount - decisions.Count)
                throw new InvalidDataException("Excess decisions in the fixed group.");
            foreach (var d in page.Decisions)
                if (d.Subject.GroupId != request.Group.GroupId || d.Subject.InputIdentity != plan.Inputs ||
                    d.ManualContentId is not null || !decisions.TryAdd(d.Subject.SubjectId, d.Choice))
                    throw new InvalidDataException("Invalid decision identity or duplicate decision.");
            cursor = page.NextCursor;
            if (cursor is not null && (!cursors.Add(cursor) || page.Decisions.Count == 0))
                throw new InvalidDataException("Invalid decision pagination.");
        } while (cursor is not null);
        if (decisions.Count != plan.UnitCount) throw new InvalidDataException("Incomplete merge decisions.");
        return decisions;
    }

    private static string InputSignature(MergeAnalysisRequest request, string path, IReadOnlyList<MergeInputEntry> inputs)
    {
        var versions = new[] { request.Base, request.Ours, request.Theirs }
            .Select(v => new { v.VersionId, v.RepresentationId, v.TreeDigest, v.Boundary.Fingerprint });
        return MergeUnit.Hash(JsonSerializer.Serialize(new { request.PolicyVersion, request.SourceId, path, versions, inputs }));
    }

    private static async Task<TextDocument[]?> ReadInputs(MergeVersionInput[] views, string path, MergeInputEntry[] inputs, CancellationToken token)
    {
        var docs = new TextDocument[3];
        for (int i = 0; i < docs.Length; i++)
        {
            await using var input = await views[i].Files.OpenReadAsync(path, token);
            var doc = TextDocument.Decode(await TextDocument.ReadAsync(input, inputs[i].Length, TextDocument.MergeBytes, token));
            if (doc is null) return null;
            docs[i] = doc;
        }
        return docs;
    }
}
