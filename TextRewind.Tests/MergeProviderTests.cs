using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FolderRewind.Plugin.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TextRewind.Tests;

[TestClass]
public sealed partial class MergeProviderTests
{
    private sealed class Source(Dictionary<string, byte[]> files) : IMergeSourceView
    {
        private MergeInputEntry Entry(string path) => new(path, false, files[path].Length, Convert.ToHexString(SHA256.HashData(files[path])));
        public ValueTask<MergeInputPage> ReadPageAsync(string? cursor, int count, CancellationToken token)
            => ValueTask.FromResult(new MergeInputPage(files.Keys.Select(Entry).ToArray(), null));
        public ValueTask<Stream> OpenReadAsync(string path, CancellationToken token) => ValueTask.FromResult<Stream>(new MemoryStream(files[path]));
        public ValueTask<MergePathCoverage> InspectPathAsync(string path, CancellationToken token) =>
            ValueTask.FromResult(new MergePathCoverage(path, MergePathPresence.Present, Entry(path), []));
    }

    private sealed class Plan : IMergePlanWriter
    {
        public Dictionary<string, MergeOutputGroup> Groups { get; } = [];
        public Dictionary<string, MergeSubject> Subjects { get; } = [];
        public Dictionary<string, string> Paths { get; } = [];
        public List<int> BatchSizes { get; } = [];
        public ValueTask AddGroupAsync(MergeOutputGroup group, CancellationToken token) { Groups.Add(group.GroupId, group); return ValueTask.CompletedTask; }
        public ValueTask ClaimPathsAsync(string id, IReadOnlyList<string> inputs, IReadOnlyList<string> outputs, CancellationToken token)
        { CollectionAssert.AreEqual(inputs.ToArray(), outputs.ToArray()); Paths.Add(inputs.Single(), id); return ValueTask.CompletedTask; }
        public ValueTask AddSubjectsAsync(IReadOnlyList<MergeSubject> subjects, CancellationToken token)
        {
            BatchSizes.Add(subjects.Count);
            foreach (var s in subjects) Subjects.Add(s.SubjectId, s);
            return ValueTask.CompletedTask;
        }
        public MergeSubject[] FileSubjects(string path) => Subjects.Values.Where(s => s.GroupId == Paths[path]).ToArray();
        public ValueTask<Stream> OpenDataWriteAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<Stream> OpenDataReadAsync(string key, CancellationToken token) => throw new NotSupportedException();
    }
    private sealed class Decisions(IReadOnlyList<MergeSubjectDecision> decisions, int maximumPage = 500) : IMergeDecisionReader
    {
        public int Pages { get; private set; }
        public ValueTask<MergeDecisionPage> ReadPageAsync(string? cursor, int count, CancellationToken token)
        {
            Pages++;
            int index = cursor is null ? 0 : int.Parse(cursor);
            var page = decisions.Skip(index).Take(Math.Min(count, maximumPage)).ToArray();
            int next = index + page.Length;
            return ValueTask.FromResult(new MergeDecisionPage(page, next == decisions.Count ? null : next.ToString()));
        }
        public ValueTask<Stream> OpenManualReadAsync(string id, CancellationToken token) => throw new AssertFailedException("Host owns full-file overrides.");
        public ValueTask<Stream> OpenDataReadAsync(string key, CancellationToken token) => throw new NotSupportedException();
    }
    private sealed class Workspace(MergeAnalysisRequest request) : IMergeOutputWorkspace
    {
        public MemoryStream Content { get; } = new();
        public int Writes { get; private set; }
        public async ValueTask ReuseAsync(string path, MergeInputSide side, string source, CancellationToken token)
        { await using var stream = await new[] { request.Base, request.Ours, request.Theirs }[(int)side].Files.OpenReadAsync(source, token); await stream.CopyToAsync(Content, token); }
        public ValueTask<Stream> OpenWriteAsync(string path, CancellationToken token)
        { Writes++; return ValueTask.FromResult<Stream>(Content); }
        public ValueTask<Stream> OpenReadAsync(string path, CancellationToken token) => throw new NotSupportedException();
        public ValueTask DeleteAsync(string path, CancellationToken token) => throw new NotSupportedException();
    }
    [TestMethod]
    public async Task OneProviderComposesFilesUsesWholeFileAndHandsOffUnrecognizedPaths()
    {
        MergeVersionInput Version(string json, string text, string yaml, byte binary) => new("version", "rep", "digest",
            new(1, MergeBoundaryScope.All, [], MergeBoundaryFilter.Blacklist, [], false, "bound"),
            new Source(new()
            {
                ["a.json"] = Encoding.UTF8.GetBytes(json),
                ["a.txt"] = Encoding.UTF8.GetBytes(text),
                ["a.yml"] = Encoding.UTF8.GetBytes(yaml),
                ["bad.txt"] = [0, binary],
                ["picture.png"] = [binary]
            }));
        var request = new MergeAnalysisRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new(new("folderrewind.core"), "default"), "safe", "2",
            Version("{\"a\":1,  \"b\":1}", "x\nc\nz", "a: 1", 1),
            Version("{\"a\":2,  \"b\":1}", "x\ny\nz", "a: 2", 2),
            Version("{\"a\":1,  \"b\":2}", "x\nw\nz", "a: 3", 3), MergeLimits.Default);
        var provider = new TextProvider(); var plan = new Plan(); var ctx = new PluginInvocationContext(Plugin.Id, null!, default, default);
        await provider.AnalyzeAsync(request, plan, ctx);
        CollectionAssert.AreEquivalent(new[] { "a.json", "a.txt", "a.yml" }, plan.Paths.Keys.ToArray());
        Assert.IsTrue(plan.FileSubjects("a.json").Single().IsAutomatic);
        Assert.AreEqual("whole-file", plan.FileSubjects("a.yml").Single().Presentation!.Data.GetProperty("mode").GetString());
        async Task<byte[]> Build(string path, MergeDecisionKind kind)
        {
            var id = plan.Paths[path]; var workspace = new Workspace(request);
            var subject = plan.FileSubjects(path).Single();
            await provider.BuildAsync(new(request, plan.Groups[id], new Decisions([new(subject, kind, null)])), workspace, ctx);
            return workspace.Content.ToArray();
        }
        Assert.AreEqual("{\"a\":2,  \"b\":2}", Encoding.UTF8.GetString(await Build("a.json", MergeDecisionKind.Automatic)));
        Assert.AreEqual("x\nw\nz", Encoding.UTF8.GetString(await Build("a.txt", MergeDecisionKind.Theirs)));
        Assert.AreEqual("a: 2", Encoding.UTF8.GetString(await Build("a.yml", MergeDecisionKind.Ours)));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Build("a.txt", MergeDecisionKind.Manual));
    }
}
