using System.Text;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

internal enum TextProfile { Unknown, Lines, Json, Whole }
internal sealed record SourceLine(string Body, string End);
internal sealed record TextEncoding(string Name, bool Bom, Encoding Codec);
internal sealed class TextDocument
{
    internal const int MergeBytes = 2 << 20;
    internal const int MaximumLines = 100_000;
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
        { "README", "LICENSE", "CHANGELOG", "Makefile", "Dockerfile", ".gitignore", ".editorconfig", ".env", ".gitattributes" };
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt",".log",".md",".mdx",".html",".htm",".css",".c",".h",".cc",".cpp",".cxx",".hh",".hpp",".cs",".py",
          ".js",".jsx",".mjs",".ts",".tsx",".ps1",".psm1",".sh",".bash",".bat",".cmd",".sql",".java",".rs",".go",".rb",".php",".swift",".kt" };
    public static TextProfile Classify(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".json") return TextProfile.Json;
        if (ext is ".yaml" or ".yml" or ".toml" or ".ini" or ".xml") return TextProfile.Whole;
        return Names.Contains(Path.GetFileName(path)) || Extensions.Contains(ext) ? TextProfile.Lines : TextProfile.Unknown;
    }

    private TextDocument(byte[] bytes, string text, TextEncoding encoding, List<SourceLine> lines)
    {
        Bytes = bytes; Text = text; Encoding = encoding; Lines = lines;
        var ends = lines.Select(l => l.End).Where(e => e.Length > 0).Distinct().Order(StringComparer.Ordinal).ToArray();
        UniformEnding = ends.Length == 1 ? ends[0] : null;
        Format = new(encoding.Name, encoding.Bom, ends.Length == 0 ? "None" :
            string.Join("+", ends.Select(e => e switch { "\r\n" => "CRLF", "\r" => "CR", _ => "LF" })), lines.Count > 0 && lines[^1].End.Length > 0);
    }
    public byte[] Bytes { get; }
    public string Text { get; }
    public TextEncoding Encoding { get; }
    public List<SourceLine> Lines { get; }
    public string? UniformEnding { get; }
    public FileTextFormat Format { get; }

    public static TextDocument? Decode(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.StartsWith("%PDF-"u8) || span.StartsWith("GIF87a"u8) || span.StartsWith("GIF89a"u8)
            || span.StartsWith("SQLite format 3\0"u8)) return null;
        if (span.StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe, 0, 0]) || span.StartsWith((ReadOnlySpan<byte>)[0, 0, 0xfe, 0xff])) return null;
        TextEncoding encoding = span.StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe]) ? new("UTF-16 LE", true, new UnicodeEncoding(false, true, true))
            : span.StartsWith((ReadOnlySpan<byte>)[0xfe, 0xff]) ? new("UTF-16 BE", true, new UnicodeEncoding(true, true, true))
            : new("UTF-8", span.StartsWith((ReadOnlySpan<byte>)[0xef, 0xbb, 0xbf]), new UTF8Encoding(true, true));
        string text;
        try { text = encoding.Codec.GetString(span[(encoding.Bom ? encoding.Codec.Preamble.Length : 0)..]); }
        catch (DecoderFallbackException) { return null; }
        if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t' or '\f'))) return null;
        var lines = SplitLines(text, MaximumLines);
        return lines is null ? null : new(bytes, text, encoding, lines);
    }

    internal static List<SourceLine>? SplitLines(string text, int maximumLines)
    {
        var lines = new List<SourceLine>();
        int start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\r' or '\n')) continue;
            var end = i;
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            lines.Add(new(text[start..end], text[end..(i + 1)]));
            start = i + 1;
            if (lines.Count > maximumLines) return null;
        }
        if (start < text.Length) lines.Add(new(text[start..], ""));
        return lines.Count <= maximumLines ? lines : null;
    }

    public static TextDocument? DecodePrefix(byte[] bytes)
    {
        var doc = Decode(bytes);
        if (doc is not null || bytes.Length == 0) return doc;
        // Only a trailing incomplete code unit or scalar may be removed. A malformed
        // sequence elsewhere (including invalid bytes at EOF) still declines the preview.
        ReadOnlySpan<byte> prefix = bytes;
        bool little = prefix.StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe]);
        bool big = prefix.StartsWith((ReadOnlySpan<byte>)[0xfe, 0xff]);
        if (little || big)
        {
            if (prefix.StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe, 0, 0])) return null;
            int count = bytes.Length & ~1;
            if (count > 2)
            {
                int unit = little ? bytes[count - 2] | bytes[count - 1] << 8 : bytes[count - 2] << 8 | bytes[count - 1];
                if (char.IsHighSurrogate((char)unit)) count -= 2;
            }
            return count == bytes.Length ? null : Decode(bytes[..count]);
        }
        for (int cut = 1; cut <= 3 && cut <= bytes.Length; cut++)
        {
            var status = Rune.DecodeFromUtf8(prefix[^cut..], out _, out _);
            if (status == System.Buffers.OperationStatus.NeedMoreData) return Decode(bytes[..^cut]);
        }
        return null;
    }

    public static byte[] Encode(string text, TextEncoding encoding)
    {
        var bytes = encoding.Codec.GetBytes(text);
        return encoding.Bom ? [.. encoding.Codec.Preamble, .. bytes] : bytes;
    }

    public static async Task<byte[]> ReadAsync(Stream stream, long expected, int cap, CancellationToken token)
    {
        if (expected < 0 || expected > cap) throw new InvalidDataException("File exceeds its content budget.");
        var bytes = new byte[(int)expected];
        await stream.ReadExactlyAsync(bytes, token);
        if (await stream.ReadAsync(new byte[1], token) != 0) throw new InvalidDataException("Content length mismatch.");
        return bytes;
    }
}
