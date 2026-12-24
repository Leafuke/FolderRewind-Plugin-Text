using System.Text;
using FolderRewind.Plugin.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TextRewind.Tests;

[TestClass]
public sealed class TextTests
{
    private static TextDocument Doc(string value) => TextDocument.Decode(Encoding.UTF8.GetBytes(value))!;
    private static MergeContent Merge(string path, string b, string o, string t, MergeDecisionKind side = MergeDecisionKind.Ours)
        => TextMerge.Compute(path, Doc(b), Doc(o), Doc(t), _ => side, default);
    private static string Value(MergeContent output) => TextDocument.Decode(output.Bytes)!.Text;

    private static string Sample(int count, params int[] edits) =>
        string.Join('\n', Enumerable.Range(1, count).Select(i => edits.Contains(i) ? $"edit{i}" : $"row{i}"));

    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n")]
    [DataRow("\r")]
    public void IndependentDeletesLeaveZeroLinesButKeepAnActualBlankLine(string end)
    {
        var empty = Merge("a.txt", "a" + end + "b" + end, "a" + end, "b" + end);
        Assert.IsTrue(empty.IsAutomatic);
        Assert.IsEmpty(empty.Bytes);
        var blank = Merge("a.txt", "a" + end + end + "b" + end, "a" + end + end, end + "b" + end);
        Assert.AreEqual(end, Value(blank));
    }

    [TestMethod]
    public void DistantEditsAreIndependentAndCoordinatesSurviveInsertions()
    {
        var b = Sample(6000);
        var o = "header\n" + Sample(6000, 200, 5800);
        var combined = Merge("a.md", b, o, Sample(6000, 3200));
        Assert.IsTrue(combined.IsAutomatic);
        Assert.AreEqual("header\n" + Sample(6000, 200, 3200, 5800), Value(combined));
        var collision = Merge("a.md", b, o, b.Replace("row5800", "conflict"), MergeDecisionKind.Theirs);
        Assert.AreEqual(new ConflictRegion(null, 5800, 1, 5801, 1, 5800, 1), collision.Conflicts.Single());
        Assert.AreEqual(o.Replace("edit5800", "conflict"), Value(collision));
    }

    [TestMethod]
    public void UnalignableBlockDoesNotSwallowDistantIndependentEdits()
    {
        string Body(string head, string middle, string tail) =>
            head + "\nanchor\n" + string.Concat(Enumerable.Repeat(middle + "\n", 4000)) + "end\n" + tail;
        var result = Merge("a.txt", Body("a", "x", "b"), Body("A", "y", "b"), Body("a", "z", "B"), MergeDecisionKind.Theirs);
        Assert.AreEqual(4000, result.Conflicts.Single().BaseCount);
        Assert.AreEqual(Body("A", "z", "B"), Value(result));
    }

    [TestMethod]
    public void CrossingAnchorsAndRepeatedLinesPreserveBothDocumentsInOrder()
    {
        var a = Enumerable.Range(1, 6000).Select(i => i % 4 == 0 ? "repeat" : $"r{i}").ToList();
        var b = a.Skip(3200).Concat(a.Take(3200)).ToList();
        b.Insert(457, "added");
        b.RemoveRange(5655, 10);
        var left = Doc(string.Join('\n', a)).Lines;
        var right = Doc(string.Join('\n', b)).Lines;
        var rows = LineChanges.Rows(left, right, LineChanges.Diff(left, right, default)).ToArray();
        CollectionAssert.AreEqual(a, rows.Where(r => r.LeftNumber.HasValue).Select(r => r.LeftText).ToList());
        CollectionAssert.AreEqual(b, rows.Where(r => r.RightNumber.HasValue).Select(r => r.RightText).ToList());
        Assert.IsTrue(rows.Where(r => r.Kind == FileDiffKind.Unchanged).All(r => r.LeftText == r.RightText));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => LineChanges.Diff(left, right, canceled.Token));
    }

    [TestMethod]
    public async Task PreviewPrioritizesHunksBeforeContextAndKeepsRealLineNumbers()
    {
        async Task<FileComparisonResult?> Preview(int count, FileComparisonLimits limits, params int[] edits) =>
            await Compare("a.md", Encoding.UTF8.GetBytes(Sample(count)), Encoding.UTF8.GetBytes(Sample(count, edits)), limits);
        var late = await Preview(6000, FileComparisonLimits.Default, 5900);
        Assert.IsTrue(late!.IsTruncated);
        Assert.IsTrue(late.Lines.Any(l => l.RightNumber == 5900 && l.RightText == "edit5900"));
        Assert.IsTrue(late.Lines.Any(l => l.RightNumber == 5897));
        var sparse = await Preview(4000, FileComparisonLimits.Default, 200, 3800);
        Assert.IsFalse(sparse!.IsTruncated);
        CollectionAssert.AreEqual(new int?[] { 200, 3800 }, sparse.Lines
            .Where(l => l.Kind == FileDiffKind.Modified).Select(l => l.LeftNumber).ToArray());
        var tiny = await Preview(4000, new(512 * 1024, 2, 0, 600), 200, 3800);
        CollectionAssert.AreEqual(new int?[] { 200, 3800 }, tiny!.Lines.Select(l => l.LeftNumber).ToArray());
        Assert.IsTrue(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(tiny).Length <= 600);
    }

    [TestMethod]
    public async Task ClippedLineShowsTheChangedScalarAndKeepsJsonPointer()
    {
        byte[] Content(string value) => Encoding.UTF8.GetBytes("{\"key\":\"" + new string('x', 5000) + value + new string('y', 5000) + "\"}");
        var result = await Compare("a.json", Content("😀"), Content("😃"));
        Assert.IsTrue(result!.IsTruncated);
        Assert.AreEqual("/key", result.Fields.Single().Pointer);
        var row = result.Lines.Single();
        Assert.Contains("😀", row.LeftText!);
        Assert.Contains("😃", row.RightText!);
        Assert.IsTrue(row.RightText!.Length <= 4096);
        Assert.DoesNotContain("�", row.RightText!);
    }

    [TestMethod]
    public async Task EscapedByteBudgetAndLongFirstHunkDoNotHideLastHunk()
    {
        string Text(string value) => string.Join('\n', Enumerable.Repeat(value, 30)) + "\nanchor\n" + value;
        var result = await Compare("a.txt", Encoding.UTF8.GetBytes(Text("中文")), Encoding.UTF8.GetBytes(Text("改动")),
            new(4096, 32, 0, 650));
        Assert.IsTrue(result!.IsTruncated);
        Assert.IsTrue(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result).Length <= 650);
        Assert.AreEqual(1, result.Lines.First().LeftNumber);
        Assert.AreEqual(32, result.Lines.Last().RightNumber);
    }

    [TestMethod]
    public void IndependentJsonValuesPreserveSpellingAndSurroundingTrivia()
    {
        const string b = "{\"theme\":\"light\",  \"fontSize\":12, \"scale\":1.0, \"orig\":\"\\u0061\"}";
        var result = Merge("settings.json", b, b.Replace("light", "dark"), b.Replace("12", "14"));
        Assert.IsTrue(result.IsAutomatic);
        Assert.AreEqual(b.Replace("light", "dark").Replace("12", "14"), Value(result));
    }

    [TestMethod]
    public void ArrayAndParentChildConflictsKeepIndependentFields()
    {
        const string b = "{\"a\":0,\"plugins\":[1],\"rules\":{\"p\":1},\"z\":0}";
        var o = "{\"a\":1,\"plugins\":[1,2],\"z\":0}";
        var t = "{\"a\":0,\"plugins\":[3],\"rules\":{\"p\":2},\"z\":2}";
        var result = Merge("a.json", b, o, t, MergeDecisionKind.Base);
        CollectionAssert.AreEquivalent(new[] { "/plugins", "/rules" }, result.Conflicts.Select(r => r.Pointer).ToArray());
        Assert.AreEqual("{\"a\":1,\"plugins\":[1],\"rules\":{\"p\":1},\"z\":2}", Value(result));
        Assert.AreEqual("{\"a\":1,\"plugins\":[1,2],\"z\":2}", Value(Merge("a.json", b, o, t)));
    }

    [TestMethod]
    public void ObjectAddsDeletesAndEscapedKeysUseStablePaths()
    {
        var b = "{ \"a\":1, \"keep\":2, \"gone\":0 }";
        var o = "{ \"a\":1, \"keep\":2, \"new/one\":3, \"gone\":0 }";
        var t = "{ \"a\":1, \"keep\":2, \"new~two\":4 }";
        var result = Merge("a.json", b, o, t);
        Assert.IsTrue(result.IsAutomatic);
        using var parsed = System.Text.Json.JsonDocument.Parse(result.Bytes);
        CollectionAssert.AreEquivalent(new[] { "a", "keep", "new/one", "new~two" }, parsed.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        var pointers = JsonMerge.Changes(JsonSyntax.TryParse(o, default)!.Root, JsonSyntax.TryParse(t, default)!.Root).Select(x => x.Pointer).ToArray();
        CollectionAssert.AreEquivalent(new[] { "/new~1one", "/new~0two", "/gone" }, pointers);
    }

    [TestMethod]
    [DataRow("{\"a\":1,\"\\u0061\":2}")]
    [DataRow("{\"list\":[{\"dup\":1,\"dup\":1}]}")]
    [DataRow("{\"a\":}")]
    public void AmbiguousOrInvalidJsonRequiresWholeFile(string b)
    {
        var result = Merge("a.json", b, "{\"x\":1}", "{\"y\":2}", MergeDecisionKind.Theirs);
        Assert.IsFalse(result.IsAutomatic); Assert.AreEqual("whole-file", result.Mode); Assert.AreEqual("{\"y\":2}", Value(result));
    }

    [TestMethod]
    public void TwoConflictsKeepIndependentEditsForAllChoices()
    {
        var b = "a\nanchor\nc1\nb\nmiddle\nz\nc2\nend\nt";
        var o = "A\nanchor\nO1\nb\nmiddle\nz\nO2\nend\nt";
        var t = "a\nanchor\nT1\nb\nmiddle\nz\nT2\nend\nT";
        foreach (var side in new[] { MergeDecisionKind.Ours, MergeDecisionKind.Theirs, MergeDecisionKind.Base })
        {
            var result = Merge("README", b, o, t, side);
            Assert.AreEqual(2, result.Conflicts.Count);
            var first = side == MergeDecisionKind.Ours ? "O1" : side == MergeDecisionKind.Theirs ? "T1" : "c1";
            var second = side == MergeDecisionKind.Ours ? "O2" : side == MergeDecisionKind.Theirs ? "T2" : "c2";
            Assert.AreEqual($"A\nanchor\n{first}\nb\nmiddle\nz\n{second}\nend\nT", Value(result));
        }
    }

    [TestMethod]
    public void AdjacentReplacementsInsertionsAndMixedLineEnds()
    {
        var merged = Merge(".gitignore", "a\r\nb\nc\r\nd", "a\r\nB\nc\r\nd", "a\r\nb\nC\r\nd");
        Assert.IsTrue(merged.IsAutomatic);
        Assert.AreEqual("a\r\nB\nC\r\nd", Value(merged));
        var insert = Merge("a.txt", "a\nb", "a\nx\nb", "a\ny\nb", MergeDecisionKind.Theirs);
        Assert.IsFalse(insert.IsAutomatic); Assert.AreEqual("a\ny\nb", Value(insert));
        var adjacent = Merge("a.cs", "a\nb\nc", "a\nx\nb\nc", "a\nb\ny\nc");
        Assert.IsTrue(adjacent.IsAutomatic); Assert.AreEqual("a\nx\nb\ny\nc", Value(adjacent));
    }

    [TestMethod]
    public void WholeFileFormatSelectionPreservesTheOtherSidesBodyEdit()
    {
        const string b = "abc\r\ndef\r\n";
        var ours = Merge("test.md", b, "abc\ndef\n", "ABC\r\ndef\r\n");
        Assert.IsTrue(ours.FormatConflict); Assert.AreEqual("ABC\ndef\n", Value(ours));
        var theirs = Merge("test.md", b, "abc\ndef\n", "ABC\r\ndef\r\n", MergeDecisionKind.Theirs);
        Assert.AreEqual("ABC\r\ndef\r\n", Value(theirs));
        Assert.AreEqual("whole-file", Merge("test.yml", b, "A\r\ndef\r\n", "abc\r\nB\r\n").Mode);
    }

    [TestMethod]
    public void AmbiguousRepeatedLineAndIndependentLocalLineEnding()
    {
        var repeated = Merge("a.txt", "x\nx\nz", "x\nz", "y\nx\nz");
        Assert.IsFalse(repeated.IsAutomatic);
        Assert.AreEqual("x\nz", Value(repeated));
        var mixed = Merge("a.txt", "a\r\nb\nc\r\nd", "a\nb\nc\r\nd", "A\r\nb\nc\r\nd");
        Assert.IsTrue(mixed.IsAutomatic);
        Assert.AreEqual("A\nb\nc\r\nd", Value(mixed));
        var final = Merge("a.txt", "a", "a\n", "A");
        Assert.IsTrue(final.Units.Contains(MergeUnit.FinalNewline));
        Assert.AreEqual("A\n", Value(final));
    }

    [TestMethod]
    public void JsonFormatChoiceKeepsUnicodeSeparatorsInsideStringValues()
    {
        const string original="{\r\n  \"word\":\"a\u2028b\u2029c\",\r\n  \"n\":1\r\n}";
        string normalized=original.Replace("\r\n","\n");
        var result=Merge("format.json",original,normalized,original.Replace(":1",":2"));
        Assert.IsTrue(result.FormatConflict);
        Assert.AreEqual(normalized.Replace(":1",":2"),Value(result));
        using var parsed=System.Text.Json.JsonDocument.Parse(result.Bytes);
        Assert.AreEqual("a\u2028b\u2029c",parsed.RootElement.GetProperty("word").GetString());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void MixedJsonConflictUsesSelectedEndingsAndKeepsIndependentArrayEdit(bool baseHasFinalNewline, bool reverse)
    {
        var mixed = "{\r\n  \"value\":1,\n  \"raw\":\"a\u2028b\u2029c\",\r\n  \"list\":[\n    2\r\n  ]\n}"
            + (baseHasFinalNewline ? "\r\n" : "");
        var lf = mixed.Replace("\r\n", "\n", StringComparison.Ordinal);
        // The side that converts the whole file also changes its final-newline state.
        lf = baseHasFinalNewline ? lf[..^1] : lf + "\n";
        string UpdateValue(string s) => s.Replace(":1,", ":9,", StringComparison.Ordinal);
        string UpdateArray(string s) => s.Replace("    2", "    3", StringComparison.Ordinal);
        var converted = UpdateValue(lf);
        var other = UpdateArray(mixed);
        foreach (var choice in new[] { MergeDecisionKind.Ours, MergeDecisionKind.Theirs, MergeDecisionKind.Base })
        {
            var result = Merge("a.json", mixed, reverse ? other : converted, reverse ? converted : other, choice);
            Assert.IsTrue(result.FormatConflict);
            Assert.IsEmpty(result.Conflicts, "Changing only array formatting does not conflict with an independent array edit.");
            var selected = choice == MergeDecisionKind.Base ? mixed
                : (choice == MergeDecisionKind.Ours) != reverse ? lf : mixed;
            Assert.AreEqual(UpdateArray(UpdateValue(selected)), Value(result));
        }
    }

    [TestMethod]
    public void StrictEncodingsRoundtripAndRejectUnsupportedSignatures()
    {
        foreach (var enc in new Encoding[] { new UTF8Encoding(false, true), new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true) })
        {
            byte[] bytes = [.. enc.GetPreamble(), .. enc.GetBytes("😀\r\n汉字\nx")];
            var doc = TextDocument.Decode(bytes)!;
            Assert.AreEqual("😀\r\n汉字\nx", doc.Text); Assert.IsFalse(doc.Format.HasFinalNewline);
            CollectionAssert.AreEqual(bytes, TextDocument.Encode(doc.Text, doc.Encoding));
        }
        foreach (byte[] invalid in new byte[][] { [0xff, 0xfe, 0, 0], [0xff, 0xfe, 0xd8], [0xf0, 0x80], [65, 0, 66, 0], [80, 75, 3, 4] })
            Assert.IsNull(TextDocument.Decode(invalid));
        Assert.IsNull(TextDocument.Decode("%PDF-1.7"u8.ToArray()));
        Assert.IsNull(TextDocument.DecodePrefix([65, 0xff]));
        Assert.AreEqual("A", TextDocument.DecodePrefix([65, 0xe4, 0xb8])!.Text);
    }
    private sealed class FileInput(byte[] bytes) : IComparisonFile
    {
        public int Opens { get; private set; }
        public ValueTask<Stream> OpenReadAsync(CancellationToken cancellationToken)
        { Opens++; return ValueTask.FromResult<Stream>(new MemoryStream(bytes)); }
    }
    private static async Task<FileComparisonResult?> Compare(string path, byte[] a, byte[] b, FileComparisonLimits? limits = null)
    {
        FileComparisonSide Side(byte[] bytes) => new("version", "rep", MergePathPresence.Present, bytes.Length, new FileInput(bytes));
        return await new TextProvider().CompareAsync(new(new(new("folderrewind.core"), "default"), Guid.NewGuid(), path, Side(a), Side(b),
            limits ?? FileComparisonLimits.Default), new(Plugin.Id, null!, default, default));
    }
    [TestMethod]
    public async Task ComparisonReportsMetadataFieldsAndPreviewBudget()
    {
        var a = Encoding.UTF8.GetBytes("{\"x\":1}");
        byte[] b = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("{\"x\":2}\n")];
        var result = await Compare("config.json", a, b);
        Assert.IsNotNull(result); Assert.IsFalse(result.LeftFormat!.HasBom); Assert.IsTrue(result.RightFormat!.HasBom);
        Assert.IsTrue(result.RightFormat.HasFinalNewline); Assert.AreEqual("/x", result.Fields.Single().Pointer);
        Assert.AreEqual(FileDiffKind.Modified, result.Lines.Single().Kind);
        var truncated = await Compare("README", "one\ntwo\nthree"u8.ToArray(), "One\ntwo\nthree"u8.ToArray(), new(6, 2, 0, 800));
        Assert.IsNotNull(truncated); Assert.IsTrue(truncated.IsTruncated); Assert.IsNull(truncated.LeftFormat);
        Assert.IsNull(await Compare("photo.png", a, b));
        Assert.IsNull(await Compare("invalid.txt", [0xff, 0xee], b));
    }

    [TestMethod]
    public async Task UnknownCoverageNeverOpensAFileAndConfirmedAddUsesOnlyAvailableSide()
    {
        var content = new FileInput("readme"u8.ToArray());
        var available = new FileComparisonSide("v", "rep", MergePathPresence.Present, 6, content);
        var absent = new FileComparisonSide("v", "rep", MergePathPresence.Absent, null, null);
        var request = new FileComparisonRequest(new(new("folderrewind.core"), "default"), Guid.NewGuid(), "README", absent, available, FileComparisonLimits.Default);
        var provider = new TextProvider();
        var context = new PluginInvocationContext(Plugin.Id, null!, default, default);
        foreach (var presence in new[] { MergePathPresence.Filtered, MergePathPresence.Unknown })
        {
            Assert.IsNull(await provider.CompareAsync(request with { Left = absent with { Presence = presence } }, context));
            Assert.AreEqual(0, content.Opens);
        }
        var result = await provider.CompareAsync(request, context);
        Assert.AreEqual(FileDiffKind.Added, result!.Lines.Single().Kind);
        Assert.IsNull(result.LeftFormat);
        Assert.AreEqual(1, content.Opens);
    }
}
