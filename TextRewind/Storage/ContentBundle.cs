using System.Security.Cryptography;
using System.Text.Json;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

internal sealed class ContentBundle(long targetPackBytes = 64L * 1024 * 1024)
    : IBackupArtifactTransformerCapability, IRestoreMaterializerCapability, IArtifactFileViewProvider
{
    internal const string FormatName = "content-bundle";
    internal const string PackPath = "pack.bin";
    internal const string ManifestPath = "manifest.json";
    internal const int MaximumEntries = 100_000;
    internal const long MaximumBytes = 16L << 30;
    internal const int MaximumManifestBytes = 64 << 20;
    internal static readonly ArtifactFormatRef Format = new(new OwnerId(Plugin.Identity), FormatName);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public ArtifactTransformerId TransformerId => new(Plugin.Id, FormatName);
    public RestoreStrategyId RestoreStrategyId => new(Plugin.Id, "content-materializer");

    internal sealed record Manifest(int SchemaVersion, string ConfigId, Guid SourceId, string VersionId,
        string BoundaryFingerprint, ArtifactMaterializedFile[] Files);

    public async ValueTask<ArtifactTransformResult> TransformAsync(ArtifactTransformRequest request, PluginInvocationContext context)
    {
        var token = context.OperationCancellation;
        var capture = request.IncrementalInput ?? throw new InvalidDataException("A fixed capture input is required.");
        var primary = await request.ArtifactRead.ListFilesAsync(request.Primary.Content, token);
        var changed = capture.AddedFiles.Concat(capture.ModifiedFiles).ToHashSet(StringComparer.Ordinal);
        if (changed.Count != capture.AddedFiles.Count + capture.ModifiedFiles.Count || !changed.SetEquals(primary.Select(f => f.RelativePath)))
            throw new InvalidDataException("Primary inventory differs from the fixed change set.");
        var files = new SortedDictionary<string, ArtifactMaterializedFile>(StringComparer.Ordinal);
        BundleView? baseline = null;
        if (capture.Kind == ArtifactCaptureInputKind.ChangesOnly)
        {
            if (capture.BaseRootArtifactId is not { } root || capture.BaseVersionId is null) throw new InvalidDataException("Missing baseline.");
            baseline = await BundleView.OpenAsync(new(request.Config, request.Folder, capture.BaseVersionId,
                root, request.ReadableArtifacts, request.ArtifactRead), token);
        }
        await using var prior = baseline;
        if (prior is not null)
        {
            if (prior.BoundaryFingerprint != capture.BoundaryFingerprint) throw new InvalidDataException("Different capture boundaries.");
            foreach (var file in prior.Files) files.Add(file.RelativePath, file);
        }
        foreach (var path in capture.DeletedFiles)
            if (changed.Contains(path) || !files.Remove(path)) throw new InvalidDataException("Invalid deletion.");
        var added = capture.AddedFiles.ToHashSet(StringComparer.Ordinal);
        await using var writer = new PackWriter(request.Staging, request.Primary.CoreCaptureMode, RestoreStrategyId, targetPackBytes);
        foreach (var file in primary.OrderBy(f => f.RelativePath, StringComparer.Ordinal))
        {
            CheckPath(file.RelativePath);
            if (files.ContainsKey(file.RelativePath) == added.Contains(file.RelativePath))
                throw new InvalidDataException("Invalid addition or modification.");
            await using var input = await request.ArtifactRead.OpenReadAsync(request.Primary.Content, file.RelativePath, token);
            files[file.RelativePath] = await writer.AddAsync(file, input, token);
        }
        if (capture.Checkpoint && baseline is not null)
            foreach (var file in baseline.Files)
            {
                if (changed.Contains(file.RelativePath) || !files.ContainsKey(file.RelativePath)) continue;
                await using var input = await baseline.OpenReadAsync(file.RelativePath, token);
                files[file.RelativePath] = await writer.AddAsync(new(file.RelativePath, file.Length, file.Sha256), input, token);
            }
        await writer.FinishAsync();
        var rootAllocation = await request.Staging.CreateArtifactAsync(token);
        var manifest = new Manifest(1, request.Config.ConfigId, request.Folder.FolderId, request.VersionId,
            capture.BoundaryFingerprint, files.Values.ToArray());
        ValidateInventory(manifest.Files);
        await using (var stream = await request.Staging.OpenWriteAsync(rootAllocation.Staging, ManifestPath, token))
        {
            using var bounded = new LimitedWriteStream(stream, MaximumManifestBytes);
            await JsonSerializer.SerializeAsync(bounded, manifest, Json, token);
        }
        var dependencies = files.Values.Select(f => f.Recipe.ArtifactId).Distinct().OrderBy(id => id.Value).ToArray();
        writer.Nodes.Add(new(rootAllocation.ArtifactId, rootAllocation.Staging, Format, 1, RestoreStrategyId,
            ArtifactCompleteness.Complete, request.Primary.CoreCaptureMode, dependencies));
        return new(OperationOutcome.Success, new(request.ExpectedGraphRevision, writer.Nodes, rootAllocation.ArtifactId), [])
        { RequiresFullVerification = capture.Checkpoint || capture.Kind == ArtifactCaptureInputKind.Full };
    }

    internal static void CheckPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.IndexOf('\\') >= 0 || Path.IsPathRooted(path) ||
            path.Split('/').Any(p => p is "" or "." or ".." || p.EndsWith('.') || p.EndsWith(' ') ||
              p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidDataException("Invalid relative file path.");
    }

    internal static void ValidateInventory(ArtifactMaterializedFile[] files)
    {
        if (files.Length > MaximumEntries) throw new InvalidDataException("Too many source files.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var file in files)
        {
            if (file is null || file.Recipe is null || file.Sha256 is null) throw new InvalidDataException("Missing file recipe.");
            CheckPath(file.RelativePath);
            var recipe = file.Recipe;
            if (!paths.Add(file.RelativePath) || file.Length < 0 || file.Length > MaximumBytes - bytes ||
                recipe.ArtifactId.Value == Guid.Empty || recipe.RelativePath != PackPath || recipe.Format != FormatName ||
                recipe.FormatVersion != 1 || recipe.Offset < 0 || recipe.Offset > MaximumBytes - file.Length ||
                recipe.Length != file.Length || recipe.Sha256 != file.Sha256 ||
                file.Sha256.Length != 64 || !file.Sha256.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Invalid file recipe.");
            bytes += file.Length;
        }
        foreach (var path in paths)
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                if (paths.Contains(path[..slash])) throw new InvalidDataException("File and directory path collision.");
    }

    public async ValueTask<IArtifactFileView> OpenFileViewAsync(ArtifactFileViewRequest request, PluginInvocationContext context)
        => await BundleView.OpenAsync(request, context.OperationCancellation);

    public async ValueTask<RestoreMaterializationResult> MaterializeAsync(RestoreMaterializationRequest request, PluginInvocationContext context)
    {
        var token = context.OperationCancellation;
        await using var view = await BundleView.OpenAsync(new(request.Config, request.Folder, request.VersionId, request.RootArtifactId,
            request.ArtifactsTopologicallySorted, request.ArtifactRead), token);
        if (view.Files.Sum(f => f.Length) > request.MaximumOutputBytes) throw new InvalidDataException("Restore budget exceeded.");
        foreach (var file in view.Files)
        {
            await using var input = await view.OpenReadAsync(file.RelativePath, token);
            await using var output = await request.Workspace.OpenWriteAsync(file.RelativePath, token);
            await input.CopyToAsync(output, token);
        }
        return new(OperationOutcome.Success, []);
    }
}

internal sealed class PackWriter(IArtifactTransformStaging staging, CoreCaptureMode mode, RestoreStrategyId strategy,
    long targetBytes) : IAsyncDisposable
{
    private ArtifactStagingAllocation? _allocation;
    private Stream? _output;
    private long _length;
    private readonly byte[] _buffer = new byte[65536];
    public List<StagedArtifactNode> Nodes { get; } = [];

    public async Task<ArtifactMaterializedFile> AddAsync(ArtifactFileEntry file, Stream source, CancellationToken token)
    {
        if (file.Length < 0 || file.Length > ContentBundle.MaximumBytes) throw new InvalidDataException("Invalid input length.");
        if (_output is not null && file.Length > targetBytes - _length) await FinishAsync();
        if (_allocation is null)
        {
            _allocation = await staging.CreateArtifactAsync(token);
            _output = await staging.OpenWriteAsync(_allocation.Staging, ContentBundle.PackPath, token);
        }
        var offset = _length;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long copied = 0;
        int count;
        while ((count = await source.ReadAsync(_buffer, token)) != 0)
        {
            if (count > file.Length - copied) throw new InvalidDataException("Oversized file.");
            hash.AppendData(_buffer, 0, count);
            await _output!.WriteAsync(_buffer.AsMemory(0, count), token);
            copied += count;
        }
        var digest = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (copied != file.Length || !StringComparer.OrdinalIgnoreCase.Equals(digest, file.Sha256))
            throw new InvalidDataException("Source content differs from evidence.");
        _length += copied;
        return new(file.RelativePath, copied, digest, new(_allocation.ArtifactId, ContentBundle.PackPath, offset,
            copied, digest, ContentBundle.FormatName, 1));
    }

    public async ValueTask FinishAsync()
    {
        if (_output is null) return;
        await _output.DisposeAsync();
        Nodes.Add(new(_allocation!.ArtifactId, _allocation.Staging, ContentBundle.Format, 1, strategy, ArtifactCompleteness.Partial, mode, []));
        _output = null;
        _allocation = null;
        _length = 0;
    }
    public ValueTask DisposeAsync() => _output?.DisposeAsync() ?? ValueTask.CompletedTask;
}
