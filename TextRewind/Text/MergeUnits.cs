using System.Globalization;
using System.Security.Cryptography;
using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

internal sealed record ConflictRegion(string? Pointer = null, int? BaseStart = null, int? BaseCount = null,
    int? OursStart = null, int? OursCount = null, int? TheirsStart = null, int? TheirsCount = null);

internal sealed record MergeUnit(string Kind, ConflictRegion? Region = null)
{
    internal static readonly MergeUnit Encoding = new("encoding");
    internal static readonly MergeUnit Endings = new("lineEndings");
    internal static readonly MergeUnit FinalNewline = new("finalNewline");
    internal static readonly MergeUnit Whole = new("whole-file");
    internal static readonly MergeUnit Automatic = new("automatic");
    internal bool IsFormat => Kind is "encoding" or "lineEndings" or "finalNewline";

    // An index in a result page is never an identity. A JSON pointer names the field even
    // when it contains escaped slashes; a text interval includes the coordinates in each fixed input.
    internal string SubjectId(string groupId)
    {
        string coordinate = Region?.Pointer ?? (Region is { } r
            ? string.Create(CultureInfo.InvariantCulture, $"{r.BaseStart}:{r.BaseCount}:{r.OursStart}:{r.OursCount}:{r.TheirsStart}:{r.TheirsCount}") : "");
        return Hash(groupId + "\0" + Kind + "\0" + coordinate);
    }
    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
}

internal sealed record MergeContent(string Mode, IReadOnlyList<MergeUnit> Units, byte[] Bytes)
{
    internal bool IsAutomatic => Units.Count == 1 && Units[0] == MergeUnit.Automatic;
    internal bool FormatConflict => Units.Any(unit => unit.IsFormat);
    internal IReadOnlyList<ConflictRegion> Conflicts => Units.Where(unit => unit.Region is not null).Select(unit => unit.Region!).ToArray();
}

internal sealed class MergeChoices(Func<MergeUnit, MergeDecisionKind> decision)
{
    internal const int MaximumUnits = 4096;
    internal sealed class LimitExceeded : Exception;
    private readonly Dictionary<MergeUnit, MergeDecisionKind> _choices = [];
    private readonly List<MergeUnit> _discovered = [];

    internal MergeDecisionKind Pick(MergeUnit unit)
    {
        if (_choices.TryGetValue(unit, out var previous)) return previous;
        if (_choices.Count == MaximumUnits) throw new LimitExceeded();
        var selection = decision(unit);
        if (selection is not (MergeDecisionKind.Ours or MergeDecisionKind.Theirs or MergeDecisionKind.Base))
            throw new InvalidDataException("A merge unit requires a side.");
        _choices.Add(unit, selection);
        _discovered.Add(unit);
        return selection;
    }

    internal MergeContent Result(string mode, byte[] bytes)
    {
        var units = _discovered.OrderBy(unit => unit.Kind switch
        {
            "encoding" => 1,
            "lineEndings" => 2,
            "finalNewline" => 3,
            _ => 0
        }).ToArray();
        return new(mode, units.Length == 0 ? [MergeUnit.Automatic] : units, bytes);
    }
}
