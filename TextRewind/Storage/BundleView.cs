using System.Security.Cryptography;
using System.Text.Json;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

internal sealed class BundleView : IArtifactFileView
{
    private readonly IArtifactReadService _reader;
    private readonly Dictionary<ArtifactId, BackupArtifactSnapshot> _packs;
    private readonly Dictionary<string, ArtifactMaterializedFile> _files;
    private bool _disposed;
    public string BoundaryFingerprint { get; }
    public IReadOnlyList<ArtifactMaterializedFile> Files { get; }

    private BundleView(ContentBundle.Manifest manifest, IArtifactReadService reader, Dictionary<ArtifactId, BackupArtifactSnapshot> packs)
    {
        _reader = reader;
        _packs = packs;
        _files = manifest.Files.ToDictionary(f => f.RelativePath, StringComparer.Ordinal);
        Files = Array.AsReadOnly(manifest.Files);
        BoundaryFingerprint = manifest.BoundaryFingerprint;
    }

    public static async Task<BundleView> OpenAsync(ArtifactFileViewRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var nodes = request.ArtifactsTopologicallySorted.ToDictionary(n => n.ArtifactId);
        var root = nodes[request.RootArtifactId];
        var strategy = new RestoreStrategyId(Plugin.Id, "content-materializer");
        if (root.Completeness != ArtifactCompleteness.Complete || nodes.Values.Any(n => n.ConfigId != request.Config.ConfigId ||
            n.FolderId != request.Folder.FolderId || n.Format != ContentBundle.Format || n.FormatVersion != 1 || n.RestoreStrategyId != strategy))
            throw new InvalidDataException("Unsupported Content Bundle identity or version.");
        var inventory = await request.ArtifactRead.ListFilesAsync(root.Content, token);
        var metadata = inventory.Single(f => f.RelativePath == ContentBundle.ManifestPath);
        if (metadata.Length is < 0 or > ContentBundle.MaximumManifestBytes) throw new InvalidDataException("Invalid manifest size.");
        await using var input = await request.ArtifactRead.OpenReadAsync(root.Content, metadata.RelativePath, token);
        var bytes = new byte[(int)metadata.Length];
        await input.ReadExactlyAsync(bytes, token);
        if (await input.ReadAsync(new byte[1], token) != 0) throw new InvalidDataException("Oversized manifest.");
        ContentBundle.Manifest? state;
        try { state = JsonSerializer.Deserialize<ContentBundle.Manifest>(bytes, ContentBundle.Json); }
        catch (Exception error) when (error is JsonException or ArgumentException)
        { throw new InvalidDataException("Invalid bundle manifest encoding.", error); }
        if (state is null || state.SchemaVersion != 1 || state.ConfigId != root.ConfigId || state.SourceId != root.FolderId ||
            state.VersionId != request.VersionId || string.IsNullOrEmpty(state.BoundaryFingerprint) || state.Files is null)
            throw new InvalidDataException("Invalid bundle manifest.");
        ContentBundle.ValidateInventory(state.Files);
        var ids = state.Files.Select(f => f.Recipe.ArtifactId).ToHashSet();
        if (!ids.SetEquals(root.Dependencies) || root.Dependencies.Count != ids.Count ||
            ids.Any(id => !nodes.TryGetValue(id, out var pack) || pack.Dependencies.Count != 0 ||
                pack.Completeness != ArtifactCompleteness.Partial))
            throw new InvalidDataException("Invalid data package dependencies.");
        foreach (var file in state.Files)
            if (file.Recipe.Offset > nodes[file.Recipe.ArtifactId].LogicalSize - file.Length)
                throw new InvalidDataException("Recipe extends past the data package.");
        return new(state, request.ArtifactRead, nodes);
    }

    public async ValueTask<Stream> OpenReadAsync(string relativePath, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var recipe = _files[relativePath].Recipe;
        var input = await _reader.OpenReadAsync(_packs[recipe.ArtifactId].Content, recipe.RelativePath, token);
        try
        {
            if (input.CanSeek) input.Seek(recipe.Offset, SeekOrigin.Begin);
            else
            {
                var buffer = new byte[65536];
                for (var remaining = recipe.Offset; remaining > 0;)
                {
                    var count = (int)Math.Min(buffer.Length, remaining);
                    await input.ReadExactlyAsync(buffer.AsMemory(0, count), token);
                    remaining -= count;
                }
            }
            return new VerifiedSlice(input, recipe);
        }
        catch { await input.DisposeAsync(); throw; }
    }
    public ValueTask DisposeAsync() { _disposed = true; return ValueTask.CompletedTask; }
}

internal sealed class VerifiedSlice(Stream input, ArtifactRecipeReference recipe) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _position;
    private bool _verified;
    public override bool CanRead => true;
    public override bool CanWrite => false;
    public override bool CanSeek => false;
    public override long Length => recipe.Length;
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var limit = (int)Math.Min(buffer.Length, Length - _position);
        var count = limit == 0 ? 0 : await input.ReadAsync(buffer[..limit], token);
        if (limit != 0 && count == 0) throw new EndOfStreamException("Truncated bundle file.");
        _hash.AppendData(buffer.Span[..count]);
        _position += count;
        if (_position == Length && !_verified)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(_hash.GetHashAndReset()), recipe.Sha256))
                throw new InvalidDataException("Bundle file digest mismatch.");
            _verified = true;
        }
        return count;
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { input.Dispose(); _hash.Dispose(); }
        base.Dispose(disposing);
    }
}

internal sealed class LimitedWriteStream(Stream output, long limit) : Stream
{
    private long _written;
    public override bool CanRead => false;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => _written;
    public override long Position { get => _written; set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => output.Flush();
    public override void Write(byte[] buffer, int offset, int count)
    {
        Reserve(count);
        output.Write(buffer, offset, count);
    }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        Reserve(buffer.Length);
        return output.WriteAsync(buffer, token);
    }
    private void Reserve(int length)
    {
        if (length > limit - _written) throw new InvalidDataException("Bundle metadata exceeds its limit.");
        _written += length;
    }
}
