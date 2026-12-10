using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

// A token's spelling and surrounding trivia remain slices of the original text.
// Utf8JsonReader offsets refer to the transcoded UTF-8 buffer, including for UTF-16 source documents.
internal sealed class JsonSyntax
{
    internal const int MaximumNodes = 100_000;
    internal sealed record Member(string Name, string Before, string KeyAndColon, Node Value);
    internal sealed class Node(string source, int start, int line, JsonTokenType kind)
    {
        public string Source { get; } = source;
        public int Start { get; } = start;
        public int Line { get; } = line;
        public int End { get; set; }
        public int LastLine { get; set; }
        public int SubtreeNodes { get; set; }
        public JsonTokenType Kind { get; } = kind;
        public string Raw => Source[Start..End];
        public List<Member> Members { get; } = [];
        public Dictionary<string, Member> ByKey { get; } = new(StringComparer.Ordinal);
        public string Tail { get; set; } = "";
    }

    public Node Root { get; }
    private readonly string _text;
    private readonly int[] _characters;
    private readonly int[] _lineStarts;
    private int _nodes;
    private JsonSyntax(string text, CancellationToken token)
    {
        _text = text;
        var bytes = Encoding.UTF8.GetBytes(text);
        _characters = new int[bytes.Length + 1];
        int pos = 0, index = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            _characters[pos] = index; pos += rune.Utf8SequenceLength; index += rune.Utf16SequenceLength;
        }
        _characters[pos] = text.Length;
        var lines = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            if (text[i] is '\n' or '\r') lines.Add(i + 1);
        }
        _lineStarts = lines.ToArray();
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read()) throw new JsonException("Empty JSON.");
        Root = ReadNode(ref reader, token);
        if (reader.Read()) throw new JsonException("Additional JSON value.");
    }
    public static JsonSyntax? TryParse(string text, CancellationToken token)
    {
        try { return new(text, token); }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private Node ReadNode(ref Utf8JsonReader reader, CancellationToken token)
    {
        int firstNode = ++_nodes;
        if (firstNode > MaximumNodes) throw new JsonException("JSON node limit exceeded.");
        token.ThrowIfCancellationRequested();
        var start = _characters[(int)reader.TokenStartIndex]; var line = Array.BinarySearch(_lineStarts, start);
        var node = new Node(_text, start, line >= 0 ? line + 1 : ~line, reader.TokenType);
        if (node.Kind == JsonTokenType.StartObject)
        {
            int previous = start + 1;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
                var key = reader.GetString() ?? throw new JsonException();
                var keyStart = _characters[(int)reader.TokenStartIndex];
                if (!reader.Read()) throw new JsonException();
                var value = ReadNode(ref reader, token);
                var member = new Member(key, _text[previous..keyStart], _text[keyStart..value.Start], value);
                if (!node.ByKey.TryAdd(key, member)) throw new JsonException("Duplicate object key.");
                node.Members.Add(member); previous = value.End;
            }
            if (reader.TokenType != JsonTokenType.EndObject) throw new JsonException();
            node.Tail = _text[previous.._characters[(int)reader.TokenStartIndex]];
        }
        else if (node.Kind == JsonTokenType.StartArray)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) ReadNode(ref reader, token);
            if (reader.TokenType != JsonTokenType.EndArray) throw new JsonException();
        }
        else if (node.Kind == JsonTokenType.String) _ = reader.GetString();
        node.End = _characters[(int)reader.BytesConsumed];
        var last = Array.BinarySearch(_lineStarts, node.End - 1);
        node.LastLine = last >= 0 ? last + 1 : ~last;
        node.SubtreeNodes = _nodes - firstNode + 1;
        return node;
    }
}

internal static class JsonMerge
{
    private sealed record Selection(string Raw, JsonNode? Expected);
    private sealed class Unrepresentable : Exception;
    private static bool Equal(JsonSyntax.Node? a, JsonSyntax.Node? b) =>
        a is null || b is null ? a == b : a.Source.AsSpan(a.Start, a.End - a.Start).SequenceEqual(b.Source.AsSpan(b.Start, b.End - b.Start));
    private static string Escape(string key) => key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    private static Selection? Selected(JsonSyntax.Node? x) => x is null ? null : new(x.Raw, JsonNode.Parse(x.Raw));

    public static string? Compose(TextDocument b, TextDocument o, TextDocument t,
        MergeChoices choices, bool normalizeLineEndings, CancellationToken token)
    {
        JsonSyntax.Node? Parse(TextDocument document)
        {
            // Only CR and LF are JSON whitespace. U+2028 and U+2029 may be literal string contents.
            var text = normalizeLineEndings
                ? document.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
                : document.Text;
            return JsonSyntax.TryParse(text, token)?.Root;
        }
        var bs = Parse(b); var os = Parse(o); var ts = Parse(t);
        if (bs is null || os is null || ts is null) return null;
        int potentialNodes = 0;
        try
        {
            var result = Merge(bs, os, ts, "") ?? throw new Unrepresentable();
            var before = Spelling(bs.Source[..bs.Start], os.Source[..os.Start], ts.Source[..ts.Start]);
            var after = Spelling(bs.Source[bs.End..], os.Source[os.End..], ts.Source[ts.End..]);
            var text = before + result.Raw + after;
            if (JsonSyntax.TryParse(text, token) is null || !JsonNode.DeepEquals(result.Expected, JsonNode.Parse(text))) return null;
            return text;
        }
        catch (Unrepresentable) { return null; }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }

        Selection? Merge(JsonSyntax.Node? baseline, JsonSyntax.Node? ours, JsonSyntax.Node? theirs, string pointer)
        {
            token.ThrowIfCancellationRequested();
            if (pointer.Length > 8192) throw new Unrepresentable();
            if (Equal(ours, theirs)) return Fixed(ours);
            if (Equal(baseline, ours)) return Fixed(theirs);
            if (Equal(baseline, theirs)) return Fixed(ours);
            if (baseline?.Kind != JsonTokenType.StartObject || ours?.Kind != JsonTokenType.StartObject || theirs?.Kind != JsonTokenType.StartObject)
            {
                if (ours is not null && theirs is not null && JsonNode.DeepEquals(Selected(ours)!.Expected, Selected(theirs)!.Expected))
                    return Fixed(ours);
                CountPossible(Math.Max(baseline?.SubtreeNodes ?? 0, Math.Max(ours?.SubtreeNodes ?? 0, theirs?.SubtreeNodes ?? 0)));
                static int? Count(JsonSyntax.Node? node) => node is null ? null : node.LastLine - node.Line + 1;
                var region = new ConflictRegion(pointer, baseline?.Line, Count(baseline), ours?.Line, Count(ours), theirs?.Line, Count(theirs));
                var selection = choices.Pick(new("json", region));
                return Selected(selection == MergeDecisionKind.Ours ? ours : selection == MergeDecisionKind.Theirs ? theirs : baseline);
            }
            CountPossible(1);
            var names = new LinkedList<string>();
            var positions = new Dictionary<string, LinkedListNode<string>>(StringComparer.Ordinal);
            foreach (var member in baseline.Members) positions.Add(member.Name, names.AddLast(member.Name));
            foreach (var side in new[] { ours, theirs })
            {
                var matches = side.Members.Where(m => baseline.ByKey.ContainsKey(m.Name)).Select(m => m.Name).ToArray();
                if (!matches.SequenceEqual(baseline.Members.Where(m => side.ByKey.ContainsKey(m.Name)).Select(m => m.Name))) throw new Unrepresentable();
                // Insert added members at their original neighbour, preserving the order of all surviving base members.
                LinkedListNode<string>? next = null;
                for (int k = side.Members.Count - 1; k >= 0; k--)
                {
                    string name = side.Members[k].Name;
                    if (!positions.TryGetValue(name, out var current))
                    {
                        current = next is null ? names.AddLast(name) : names.AddBefore(next, name);
                        positions.Add(name, current);
                    }
                    next = current;
                }
            }
            var rendered = new StringBuilder("{"); var expected = new JsonObject();
            foreach (var name in names)
            {
                baseline.ByKey.TryGetValue(name, out var bm); ours.ByKey.TryGetValue(name, out var om); theirs.ByKey.TryGetValue(name, out var tm);
                var value = Merge(bm?.Value, om?.Value, tm?.Value, pointer + "/" + Escape(name));
                if (value is null) continue;
                var donor = bm ?? om ?? tm!;
                var gap = donor.Before;
                var key = donor.KeyAndColon;
                if (bm is not null && om is not null && tm is not null)
                {
                    key = Spelling(bm.KeyAndColon, om.KeyAndColon, tm.KeyAndColon);
                    // Structural edits can move the comma. Retain trivia, then supply exactly one separator.
                    gap = Spelling(bm.Before.Replace(",", ""), om.Before.Replace(",", ""), tm.Before.Replace(",", ""));
                    if (expected.Count > 0 && donor.Before.Contains(',') && gap == donor.Before.Replace(",", "")) gap = donor.Before;
                }
                if (expected.Count == 0) gap = gap.Replace(",", "");
                else if (!gap.Contains(',')) gap = "," + gap;
                rendered.Append(gap).Append(key).Append(value.Raw);
                expected.Add(name, value.Expected);
            }
            rendered.Append(Spelling(baseline.Tail, ours.Tail, theirs.Tail)).Append('}');
            return new(rendered.ToString(), expected);
        }

        Selection? Fixed(JsonSyntax.Node? node)
        {
            CountPossible(node?.SubtreeNodes ?? 0);
            return Selected(node);
        }

        // Different choices at disjoint pointers may combine larger subtrees than any one
        // complete input. Every advertised combination must still pass the strict output parser.
        void CountPossible(int count)
        {
            if (count > JsonSyntax.MaximumNodes - potentialNodes) throw new Unrepresentable();
            potentialNodes += count;
        }
    }

    private static string Spelling(string b, string o, string t) =>
        o == t ? o : b == o ? t : b == t ? o : throw new Unrepresentable();

    public static IEnumerable<FileFieldChange> Changes(JsonSyntax.Node? left, JsonSyntax.Node? right, string pointer = "")
    {
        if (Equal(left, right)) yield break;
        if (left?.Kind == JsonTokenType.StartObject && right?.Kind == JsonTokenType.StartObject)
        {
            foreach (var key in left.ByKey.Keys.Union(right.ByKey.Keys, StringComparer.Ordinal))
            {
                left.ByKey.TryGetValue(key, out var l); right.ByKey.TryGetValue(key, out var r);
                foreach (var item in Changes(l?.Value, r?.Value, pointer + "/" + Escape(key))) yield return item;
            }
        }
        else yield return new(pointer, left?.Line, right?.Line);
    }
}
