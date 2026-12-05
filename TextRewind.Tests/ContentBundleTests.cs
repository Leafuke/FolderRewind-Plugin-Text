using System.Security.Cryptography;
using System.Text.Json;
using FolderRewind.Plugin.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TextRewind.Tests;

[TestClass]
public sealed class ContentBundleTests
{
    private sealed class Store : IArtifactReadService, IArtifactTransformStaging
    {
        public readonly Dictionary<string, Dictionary<string, MemoryStream>> Contents = [];
        public ValueTask<ArtifactStagingAllocation> CreateArtifactAsync(CancellationToken token)
        {
            var id = Guid.NewGuid();
            Contents[id.ToString()] = [];
            return ValueTask.FromResult(new ArtifactStagingAllocation(new(id), new(id.ToString())));
        }
        public ValueTask<Stream> OpenWriteAsync(ArtifactStagingHandle handle, string path, CancellationToken token)
        {
            var stream = new MemoryStream();
            Contents[handle.Value].Add(path, stream);
            return ValueTask.FromResult<Stream>(stream);
        }
        public ValueTask<Stream> OpenReadAsync(ArtifactContentHandle handle, string path, CancellationToken token)
            => ValueTask.FromResult<Stream>(new MemoryStream(Contents[handle.Value][path].ToArray()));
        public ValueTask<IReadOnlyList<ArtifactFileEntry>> ListFilesAsync(ArtifactContentHandle handle, CancellationToken token)
            => ValueTask.FromResult<IReadOnlyList<ArtifactFileEntry>>(Contents[handle.Value].Select(p =>
                new ArtifactFileEntry(p.Key, p.Value.ToArray().Length, Convert.ToHexString(SHA256.HashData(p.Value.ToArray())))).ToArray());
    }
    private sealed record Capture(string Version, ArtifactId Root, BackupArtifactSnapshot[] Nodes, ArtifactTransformResult Result);
    private sealed class Fixture
    {
        public Store Store { get; } = new();
        public ContentBundle Bundle { get; } = new(4);
        public readonly FolderSnapshot Folder = new(Guid.NewGuid(), "unused", "test", new Dictionary<StateOwnerId, ProviderStateSnapshot>());
        public ConfigSnapshot Config => new("cfg", new("1"), new(new("folderrewind.core"), "default"), "sample", [Folder], Folder.ProviderStates);
        public readonly PluginInvocationContext Context = new(Plugin.Id, null!, default, default);

        public async Task<Capture> MakeAsync(Dictionary<string, byte[]> bytes, Capture? previous = null, bool checkpoint = false,
            string[]? modify = null, string[]? delete = null)
        {
            string version = Guid.NewGuid().ToString(), handle = Guid.NewGuid().ToString();
            Store.Contents.Add(handle, bytes.ToDictionary(p => p.Key, p => new MemoryStream(p.Value)));
            var mode = previous is null ? CoreCaptureMode.Full : CoreCaptureMode.Smart;
            var primary = new BackupArtifactSnapshot(new(Guid.NewGuid()), ContentBundle.Format, 1, Bundle.RestoreStrategyId,
                new(handle), "", bytes.Sum(p => p.Value.Length), ArtifactCompleteness.Complete, mode, Config.ConfigId, Folder.FolderId, []);
            var input = new ArtifactIncrementalInput(Guid.NewGuid(), previous is null ? ArtifactCaptureInputKind.Full : ArtifactCaptureInputKind.ChangesOnly,
                "boundary", "size-mtime-v1", previous?.Version, previous?.Version, previous?.Root, bytes.Keys.Except(modify ?? []).ToArray(),
                modify ?? [], delete ?? [], checkpoint || previous is null);
            var result = await Bundle.TransformAsync(new(Config, Folder, version, new("rev"), primary, [], new Dictionary<string, JsonElement>(),
                Store, Store, null!)
            { ReadableArtifacts = previous?.Nodes ?? [], IncrementalInput = input }, Context);
            var patch = result.Patch!;
            var added = patch.AddedArtifacts.Select(n => new BackupArtifactSnapshot(n.ArtifactId, n.Format, 1, n.RestoreStrategyId,
                new(n.Staging.Value), "", Store.Contents[n.Staging.Value].Sum(p => p.Value.ToArray().LongLength), n.Completeness,
                mode, Config.ConfigId, Folder.FolderId, n.Dependencies)).ToArray();
            var root = added.Single(n => n.ArtifactId == patch.ResultRootArtifactId);
            var nodes = added.Concat(previous?.Nodes ?? []).Where(n => n.ArtifactId == root.ArtifactId || root.Dependencies.Contains(n.ArtifactId)).ToArray();
            return new(version, root.ArtifactId, nodes, result);
        }
        public ValueTask<IArtifactFileView> View(Capture c) => Bundle.OpenFileViewAsync(new(Config, Folder, c.Version, c.Root, c.Nodes, Store), Context);
    }

    [TestMethod]
    public async Task CapturesFullFilesAndRetainsImmutableRecipesThroughBranchesAndCheckpoint()
    {
        var fixture = new Fixture();
        var initial = await fixture.MakeAsync(new() { ["a"] = [1], ["binary"] = [0, 255, 128, 10, 20, 0], ["empty"] = [], ["gone"] = [2] });
        var smart = await fixture.MakeAsync(new() { ["a"] = [5], ["added"] = [5] }, initial, modify: ["a"], delete: ["gone"]);
        await using var oldView = await fixture.View(initial);
        await using var smartView = await fixture.View(smart);
        Assert.AreEqual(oldView.Files.Single(f => f.RelativePath == "binary"), smartView.Files.Single(f => f.RelativePath == "binary"));
        Assert.AreEqual(oldView.Files.Single(f => f.RelativePath == "empty"), smartView.Files.Single(f => f.RelativePath == "empty"));
        Assert.IsFalse(smart.Nodes.Any(n => n.ArtifactId == initial.Root));
        Assert.IsFalse(smart.Result.RequiresFullVerification);
        Assert.IsFalse(smartView.Files.Any(f => f.RelativePath == "gone"));
        var checkpoint = await fixture.MakeAsync([], smart, checkpoint: true);
        Assert.IsTrue(checkpoint.Result.RequiresFullVerification);
        Assert.IsFalse(checkpoint.Nodes.Select(n => n.ArtifactId).Intersect(smart.Nodes.Select(n => n.ArtifactId)).Any());
        foreach (var node in initial.Nodes.Concat(smart.Nodes)) fixture.Store.Contents.Remove(node.Content.Value);
        await using var view = await fixture.View(checkpoint);
        foreach (var file in view.Files)
        {
            await using var input = await view.OpenReadAsync(file.RelativePath, default);
            using var output = new MemoryStream();
            await input.CopyToAsync(output);
            CollectionAssert.AreEqual(file.RelativePath switch { "binary" => new byte[] { 0, 255, 128, 10, 20, 0 }, "empty" => [], _ => [5] }, output.ToArray());
        }
    }

    [TestMethod]
    public async Task EmptyTreeAndCorruptPackAreHandled()
    {
        var fixture = new Fixture();
        var empty = await fixture.MakeAsync([]);
        await using var emptyView = await fixture.View(empty);
        Assert.IsEmpty(emptyView.Files);
        var capture = await fixture.MakeAsync(new() { ["sample"] = [1, 2] });
        var pack = capture.Nodes.Single(n => n.Completeness == ArtifactCompleteness.Partial);
        fixture.Store.Contents[pack.Content.Value][ContentBundle.PackPath] = new MemoryStream([3, 4]);
        await using var view = await fixture.View(capture);
        await using var input = await view.OpenReadAsync("sample", default);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => input.CopyToAsync(Stream.Null));
    }

    [TestMethod]
    public async Task RestoreBudgetIsCheckedBeforeWritingAndMalformedRecipesAreRejected()
    {
        var fixture = new Fixture();
        var capture = await fixture.MakeAsync(new() { ["raw"] = [99, 0, 255] });
        var restore = new RestoreMaterializationRequest(fixture.Config, fixture.Folder, capture.Version, capture.Root, capture.Nodes,
            RestoreMode.Clean, RestoreMode.Clean, fixture.Store, null!, null!)
        { MaximumOutputBytes = 2 };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => fixture.Bundle.MaterializeAsync(restore, fixture.Context).AsTask());
        var root = capture.Nodes.Single(n => n.ArtifactId == capture.Root);
        var contents = fixture.Store.Contents[root.Content.Value];
        var json = System.Text.Json.Nodes.JsonNode.Parse(contents[ContentBundle.ManifestPath].ToArray())!;
        json["files"]![0]!["recipe"] = null;
        contents[ContentBundle.ManifestPath] = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(json));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => fixture.View(capture).AsTask());
        json["files"]![0] = null;
        contents[ContentBundle.ManifestPath] = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(json));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => fixture.View(capture).AsTask());
    }
}
