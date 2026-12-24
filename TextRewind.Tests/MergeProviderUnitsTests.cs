using System.Text;
using System.Text.Json;
using FolderRewind.Plugin.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace TextRewind.Tests;

public sealed partial class MergeProviderTests
{
    private static readonly PluginInvocationContext Context = new(Plugin.Id, null!, default, default);

    private static MergeAnalysisRequest Request(string path, byte[] original, byte[] ours, byte[] theirs, MergeLimits? limits = null)
    {
        MergeVersionInput Version(string id, byte[] bytes) => new(id, id, id, new(1, MergeBoundaryScope.All, [], MergeBoundaryFilter.Blacklist,
            [], false, "boundary"), new Source(new() { [path] = bytes }));
        return new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new(new("folderrewind.core"), "default"), "safe", "2",
            Version("base", original), Version("ours", ours), Version("theirs", theirs), limits ?? MergeLimits.Default);
    }

    private static async Task<Plan> Analyze(MergeAnalysisRequest input)
    {
        var plan = new Plan();
        await new TextProvider().AnalyzeAsync(input, plan, Context);
        return plan;
    }

    private static string KindOf(MergeSubject s) => s.Presentation!.Data.GetProperty("unitKind").GetString()!;
    private static string PointerOf(MergeSubject s) => s.Presentation!.Data.GetProperty("conflicts")[0].GetProperty("pointer").GetString()!;
    private static int OrderOf(MergeSubject s) => s.Presentation!.Data.GetProperty("unitOrder").GetInt32();

    private static async Task<byte[]> BuildFromPersisted(MergeAnalysisRequest input, Plan plan, Func<MergeSubject, MergeDecisionKind> pick,
        int pageSize = 2)
    {
        // Round-trip and reverse the Host records: neither reference identity nor row/page order carries a choice.
        var group = JsonSerializer.Deserialize<MergeOutputGroup>(JsonSerializer.Serialize(plan.Groups.Values.Single()))!;
        var rows = plan.Subjects.Values.Reverse().Select(s =>
            new MergeSubjectDecision(JsonSerializer.Deserialize<MergeSubject>(JsonSerializer.Serialize(s))!, pick(s), null)).ToArray();
        var reader = new Decisions(rows, pageSize);
        var output = new Workspace(input);
        await new TextProvider().BuildAsync(new(input, group, reader), output, Context);
        Assert.IsGreaterThanOrEqualTo((int)Math.Ceiling((double)rows.Length / pageSize), reader.Pages);
        return output.Content.ToArray();
    }

    [TestMethod]
    public async Task PersistedAutomaticDeletionKeepsOnlyTheUtf16Preamble()
    {
        var encoding = new UnicodeEncoding(true, true, true);
        byte[] Encode(string value) => [.. encoding.GetPreamble(), .. encoding.GetBytes(value)];
        var input = Request("notes.txt", Encode("first\r\nlast\r\n"), Encode("last\r\n"), Encode("first\r\n"));
        var plan = await Analyze(input);
        Assert.IsTrue(plan.Subjects.Values.Single().IsAutomatic);
        CollectionAssert.AreEqual(encoding.GetPreamble(), await BuildFromPersisted(input, plan, _ => MergeDecisionKind.Automatic));
    }

    [TestMethod]
    public async Task ResolvesSeparateLineAndFormatUnitsWithOriginalBytesAndStableIdentities()
    {
        const string path = "README.md";
        var utf8 = new UTF8Encoding(true, true);
        var utf16 = new UnicodeEncoding(true, true, true);
        byte[] Encode(Encoding enc, string text) => [.. enc.GetPreamble(), .. enc.GetBytes(text)];
        var input = Request(path, "first\nanchor\na\nmiddle\nb\nanchor2\nlast\n"u8.ToArray(),
            Encode(utf8, "独立\r\nanchor\r\nO1\r\nmiddle\r\nO2\r\nanchor2\r\nlast"),
            Encode(utf16, "first\ranchor\rT1\rmiddle\rT2\ranchor2\r来源\r"));
        var plan = await Analyze(input);
        var units = plan.FileSubjects(path);
        CollectionAssert.AreEqual(new[] { "line", "line", "encoding", "lineEndings", "finalNewline" }, units.Select(KindOf).ToArray());
        CollectionAssert.AreEqual(Enumerable.Range(0, 5).ToArray(), units.Select(OrderOf).ToArray());
        foreach (var unit in units)
        {
            Assert.AreEqual("text-diff/v2", unit.Presentation!.RendererId);
            Assert.AreEqual(2, unit.Presentation.SchemaVersion);
            Assert.AreEqual(3, unit.Presentation.Sources.Count);
            CollectionAssert.AreEquivalent(new[] { MergeDecisionKind.Ours, MergeDecisionKind.Theirs, MergeDecisionKind.Base }, unit.AllowedDecisions.ToArray());
            var data = unit.Presentation.Data;
            if (KindOf(unit) == "line") Assert.AreEqual(1, data.GetProperty("conflicts").GetArrayLength());
            else
            {
                Assert.IsTrue(data.GetProperty("formatConflict").GetBoolean());
                Assert.AreEqual(0, data.GetProperty("conflicts").GetArrayLength());
                Assert.IsTrue(data.GetProperty("formats").GetProperty("ours").GetProperty("hasBom").GetBoolean());
            }
        }
        var repeat = await Analyze(input with { SessionId = Guid.NewGuid(), PlanRevision = Guid.NewGuid() });
        CollectionAssert.AreEqual(units.Select(s => s.SubjectId).ToArray(), repeat.FileSubjects(path).Select(s => s.SubjectId).ToArray());
        MergeDecisionKind Pick(MergeSubject s) => KindOf(s) switch
        {
            "line" => OrderOf(s) == 0 ? MergeDecisionKind.Ours : MergeDecisionKind.Theirs,
            "encoding" => MergeDecisionKind.Theirs,
            "lineEndings" => MergeDecisionKind.Base,
            _ => MergeDecisionKind.Ours
        };
        var expected = Encode(utf16, "独立\nanchor\nO1\nmiddle\nT2\nanchor2\n来源");
        CollectionAssert.AreEqual(expected, await BuildFromPersisted(input, plan, Pick));
        CollectionAssert.AreEqual(expected, await BuildFromPersisted(input, repeat, Pick, pageSize: 1));
    }

    [TestMethod]
    public async Task JsonPointersSelectValuesArraysAndMissingParentsIndependently()
    {
        const string path = "settings.json";
        string Doc(int x, string rule, string array, int ours, int theirs) =>
            $"{{\"a/b\":{{\"~\":{x}}},{rule}  \"arr\":{array},\"o\":{ours},\"t\":{theirs},\"s\":1.0,\"fixed\":\"\\u0061\"}}";
        var original = Doc(1, "\"rules\":{\"p\":1},", "[1]", 0, 0);
        var local = Doc(2, "", "[2]", 8, 0);
        var incoming = Doc(3, "\"rules\":{\"p\":2},", "[3]", 0, 9);
        var input = Request(path, Encoding.UTF8.GetBytes(original), Encoding.UTF8.GetBytes(local), Encoding.UTF8.GetBytes(incoming));
        var plan = await Analyze(input);
        var units = plan.FileSubjects(path);
        CollectionAssert.AreEqual(new[] { "/a~1b/~0", "/rules", "/arr" }, units.Select(PointerOf).ToArray());
        Assert.IsFalse(units[1].Presentation!.Data.GetProperty("conflicts")[0].TryGetProperty("oursStart", out _));
        Assert.IsFalse(units[1].Presentation!.Data.GetProperty("conflicts")[0].TryGetProperty("oursCount", out _));
        var actual = await BuildFromPersisted(input, plan, s => PointerOf(s) switch
        {
            "/a~1b/~0" => MergeDecisionKind.Base,
            "/rules" => MergeDecisionKind.Ours,
            _ => MergeDecisionKind.Theirs
        });
        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(Doc(1, "", "[3]", 8, 9)), actual);
    }

    private static byte[] Fields(int count, int side) => Encoding.UTF8.GetBytes("{" +
        string.Join(",", Enumerable.Range(0, count).Select(i => $"\"k{i}\":{side}")) + "}");

    [TestMethod]
    public async Task BuildsAcrossMoreThanFiveHundredSubjectsWithoutLosingTheLastPage()
    {
        const int count = 503;
        var input = Request("s.json", Fields(count, 0), Fields(count, 1), Fields(count, 2));
        var plan = await Analyze(input);
        CollectionAssert.AreEqual(new[] { 500, 3 }, plan.BatchSizes.ToArray());
        var output = await BuildFromPersisted(input, plan, s => (OrderOf(s) % 3) switch
        {
            0 => MergeDecisionKind.Theirs,
            1 => MergeDecisionKind.Base,
            _ => MergeDecisionKind.Ours
        }, pageSize: 113);
        using var doc = JsonDocument.Parse(output);
        for (int i = 0; i < count; i++)
            Assert.AreEqual(new[] { 2, 0, 1 }[i % 3], doc.RootElement.GetProperty("k" + i).GetInt32());
    }

    [TestMethod]
    public async Task FileWith501TextConflictsBuildsTheMixedCandidateInDocumentOrder()
    {
        static byte[] Lines(string value) => Encoding.UTF8.GetBytes(string.Concat(
            Enumerable.Range(0, 501).Select(i => $"anchor {i}\n{value}{i}\n")));
        var input = Request("many.md", Lines("b"), Lines("o"), Lines("t"));
        var plan = await Analyze(input);
        CollectionAssert.AreEqual(new[] { 500, 1 }, plan.BatchSizes.ToArray());
        var bytes = await BuildFromPersisted(input, plan, s => OrderOf(s) % 2 == 0 ? MergeDecisionKind.Theirs : MergeDecisionKind.Base, 71);
        var expected = string.Concat(Enumerable.Range(0, 501).Select(i => $"anchor {i}\n{(i % 2 == 0 ? 't' : 'b')}{i}\n"));
        Assert.AreEqual(expected, Encoding.UTF8.GetString(bytes));
    }

    [TestMethod]
    public async Task Exact4096UnitLimitIsAcceptedAndUnsafeJsonNodeCombinationsFallBack()
    {
        var atLimit = Request("settings.json", Fields(4096, 0), Fields(4096, 1), Fields(4096, 2));
        var plan = await Analyze(atLimit);
        Assert.AreEqual(4096, plan.Subjects.Count);
        Assert.AreEqual(4095, OrderOf(plan.Subjects.Values.Last()));

        var large = "[" + string.Join(',', Enumerable.Repeat("0", 51000)) + "]";
        var input = Request("large.json", "{\"a\":true,\"b\":true}"u8.ToArray(),
            Encoding.UTF8.GetBytes("{\"a\":" + large + ",\"b\":null}"), Encoding.UTF8.GetBytes("{\"a\":null,\"b\":" + large + "}"));
        var fallback = await Analyze(input);
        Assert.AreEqual("whole-file", KindOf(fallback.Subjects.Values.Single()));
    }

    [TestMethod]
    public async Task JsonFieldsAndMixedEncodingLayoutAndEofCanComeFromDifferentSides()
    {
        var mixed = "{\r\n  \"x\":1,\n  \"y\":0,\r\n  \"text\":\"A\u2028B\u2029C\",\n  \"n\":1.0\r\n}";
        var ours = mixed.Replace("\r\n", "\n").Replace("\"x\":1", "\"x\":2").Replace("\"y\":0", "\"y\":4") + "\n";
        var theirs = mixed.Replace("\"x\":1", "\"x\":3").Replace("\"y\":0", "\"y\":5");
        var utf16 = new UnicodeEncoding(false, true, true);
        byte[] Encode(string text) => [.. utf16.GetPreamble(), .. utf16.GetBytes(text)];
        var input = Request("a.json", Encoding.UTF8.GetBytes(mixed), Encoding.UTF8.GetBytes(ours), Encode(theirs));
        var plan = await Analyze(input);
        var output = await BuildFromPersisted(input, plan, unit => KindOf(unit) switch
        {
            "json" => PointerOf(unit) == "/x" ? MergeDecisionKind.Ours : MergeDecisionKind.Theirs,
            "lineEndings" => MergeDecisionKind.Base,
            "finalNewline" => MergeDecisionKind.Ours,
            _ => MergeDecisionKind.Theirs
        });
        CollectionAssert.AreEqual(Encode(mixed.Replace("\"x\":1", "\"x\":2").Replace("\"y\":0", "\"y\":5") + "\r\n"), output);
    }

    [TestMethod]
    public async Task WholeFileFallbackIsExplicitForUnitLimitAndHostBudgets()
    {
        foreach (var (count, limits) in new[]{
            (4097,MergeLimits.Default),
            (11,MergeLimits.Default with {MaximumSubjects=10}),
            (11,MergeLimits.Default with {MaximumPlanBytes=3500L}) })
        {
            var incoming = Fields(count, 2);
            var input = Request("settings.json", Fields(count, 0), Fields(count, 1), incoming, limits);
            var plan = await Analyze(input);
            var only = plan.Subjects.Values.Single();
            Assert.AreEqual("whole-file", KindOf(only));
            CollectionAssert.AreEqual(incoming, await BuildFromPersisted(input, plan, _ => MergeDecisionKind.Theirs));
        }
    }

    [TestMethod]
    public async Task InvalidIncompleteDuplicateOrForeignChoicesCannotProduceAnyOutput()
    {
        var input = Request("s.json", Fields(3, 0), Fields(3, 1), Fields(3, 2));
        var plan = await Analyze(input);
        var group = plan.Groups.Values.Single();
        var rows = plan.Subjects.Values.Select(s => new MergeSubjectDecision(s, MergeDecisionKind.Ours, null)).ToArray();
        foreach (var invalid in new[]{rows[..2], [rows[0],rows[0],rows[2]],
            [rows[0],rows[1],rows[2] with {Subject=rows[2].Subject with {InputIdentity="stale"}}],
            [rows[0],rows[1],rows[2] with {Subject=rows[2].Subject with {SubjectId="unknown"}}],
            [rows[0],rows[1],rows[2] with {Choice=MergeDecisionKind.Automatic}] })
        {
            var workspace = new Workspace(input);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new TextProvider().BuildAsync(new(input, group, new Decisions(invalid, 1)), workspace, Context).AsTask());
            Assert.AreEqual(0, workspace.Writes);
        }
        var changed = Request("s.json", Fields(3, 0), Fields(3, 1), Fields(3, 3));
        var staleWorkspace = new Workspace(changed);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new TextProvider().BuildAsync(new(changed, group, new Decisions(rows)), staleWorkspace, Context).AsTask());
        Assert.AreEqual(0, staleWorkspace.Writes);
    }
}
