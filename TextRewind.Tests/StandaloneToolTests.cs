using System.Text;
using FolderRewind.Plugin.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TextRewind.Tests;

[TestClass]
public sealed class StandaloneToolTests
{
    private static readonly IStandaloneTextTools Tools = new TextProvider();
    private static TextToolFile Input(string value, string name = "a.txt") => new(name, Encoding.UTF8.GetBytes(value));

    [TestMethod]
    public void IgnoreOptionsPreserveOriginalTextAndPhysicalPositions()
    {
        var result = Tools.Compare(Input(" Name \r\n\r\nold"), Input("name\nnew\nend"), new(true, true, true),
            FileComparisonLimits.Default, default)!;
        Assert.AreEqual(1, result.Added);
        Assert.AreEqual(1, result.Modified);
        Assert.AreEqual(0, result.Deleted);
        Assert.AreEqual(" Name ", result.Preview.Lines[0].LeftText);
        Assert.AreEqual(3, result.Preview.Lines[1].LeftNumber);
        Assert.AreEqual(2, result.Preview.Lines[1].RightNumber);
        Assert.AreEqual("CRLF", result.Preview.LeftFormat!.LineEndings);
    }

    [TestMethod]
    public void JsonSnippetsReportPointersAndKeepFullCountsWhenClipped()
    {
        var json = Tools.Compare(Input("{\"x\":1}"), Input("{\"x\":2}"), new(), FileComparisonLimits.Default, default)!;
        Assert.AreEqual("/x", json.Preview.Fields.Single().Pointer);
        var result = Tools.Compare(Input("a\nb\nc"), Input("x\ny\nz"), new(),
            FileComparisonLimits.Default with { MaximumLines = 1 }, default)!;
        Assert.AreEqual(3, result.Modified);
        Assert.IsTrue(result.Preview.IsTruncated);
        Assert.HasCount(1, result.Preview.Lines);
    }

    [TestMethod]
    public void OldDecisionsCannotApplyToChangedSnapshots()
    {
        var b = Input("one\nanchor\ntwo");
        var o = Input("A\nanchor\nB");
        var t = Input("X\nanchor\nY");
        var choices = new Dictionary<string, MergeDecisionKind>();
        var plan = Tools.Merge(b, o, t, choices, default)!;
        Assert.HasCount(2, plan.Conflicts);
        Assert.IsNull(plan.Candidate);
        choices.Add(plan.Conflicts[0].Id, MergeDecisionKind.Ours);
        Assert.IsNull(Tools.Merge(b, o, t, choices, default)!.Candidate);
        choices.Add(plan.Conflicts[1].Id, MergeDecisionKind.Theirs);
        Assert.AreEqual("A\nanchor\nY", Encoding.UTF8.GetString(Tools.Merge(b, o, t, choices, default)!.Candidate!));
        Assert.ThrowsExactly<InvalidDataException>(() => Tools.Merge(b, o, Input("Q\nanchor\nY"), choices, default));
    }

    [TestMethod]
    public void JsonChoiceShowsJustTheValueAndKeepsIndependentChanges()
    {
        var b = Input("{\"name\":1,\"other\":true}");
        var o = Input("{\"name\":2,\"other\":false}");
        var t = Input("{\"name\":3,\"other\":true}");
        var unit = Tools.Merge(b, o, t, new Dictionary<string, MergeDecisionKind>(), default)!.Conflicts.Single();
        Assert.AreEqual("3", unit.Theirs);
        Assert.AreEqual("/name", unit.Label.Default);
        var result = Tools.Merge(b, o, t, new Dictionary<string, MergeDecisionKind> { [unit.Id] = MergeDecisionKind.Theirs }, default);
        Assert.AreEqual("{\"name\":3,\"other\":false}", Encoding.UTF8.GetString(result!.Candidate!));
    }

    [TestMethod]
    public void ConversionReportsOriginalStatisticsAndPreservesUnselectedBytes()
    {
        var encoding = new UnicodeEncoding(false, true, true);
        byte[] input = [.. encoding.GetPreamble(), .. encoding.GetBytes("汉😀 \t\r\n\nx\ry")];
        var file = new TextToolFile("input", input);
        var stats = Tools.Inspect(file, null, default)!;
        Assert.IsNull(stats.Candidate);
        Assert.AreEqual(4, stats.Lines);
        Assert.AreEqual(1, stats.BlankLines);
        Assert.AreEqual(1, stats.CrLf);
        Assert.AreEqual(1, stats.Lf);
        Assert.AreEqual(1, stats.Cr);
        Assert.AreEqual(1, stats.Tabs);
        Assert.AreEqual(4, stats.LongestLine);
        Assert.AreEqual(1, stats.TrailingWhitespaceLines);
        var copy = Tools.Inspect(file, new(TextOutputEncoding.Preserve, TextOutputEnding.Preserve), default);
        CollectionAssert.AreEqual(input, copy!.Candidate);
        var result = Tools.Inspect(file, new(TextOutputEncoding.Utf8, TextOutputEnding.Lf, true, true), default);
        CollectionAssert.AreEqual("汉😀\n\nx\ny\n"u8.ToArray(), result!.Candidate);
    }

    [TestMethod]
    public void UnsupportedTextNeverProducesACandidate()
    {
        Assert.IsNull(Tools.Inspect(new("bad.txt", new byte[] { 0xFF, 0x00 }), new(TextOutputEncoding.Utf8, TextOutputEnding.Lf), default));
        Assert.IsNull(Tools.Inspect(new("big.txt", new byte[TextDocument.MergeBytes + 1]), null, default));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => Tools.Inspect(Input("a"), null, canceled.Token));
    }
}
