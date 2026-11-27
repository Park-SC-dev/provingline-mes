using System.Globalization;
using System.Text.RegularExpressions;

namespace ProvingLine.Contracts;

/// <summary>A curve file's identity: the equipment that wrote it, the seq of the Track-out it belongs to, the tray position of the cell.</summary>
public readonly record struct CurveId(string Equipment, long Seq, int Pos);

/// <summary>
/// Formation charge curves outside PostgreSQL: one gzip CSV per cell, named by IDs alone, so FactorySim (which writes it), MES (which
/// links it in wip.cell_results.curve_uri) and the operations API (which reads it) find the same file by the same rule without sharing a database row.
/// File: {root}/{equipment}/{seq:D6}/{pos:D2}.csv.gz, first line t_s,v,i_a,t_c. URI: curve://{equipment}/{seq:D6}/{pos:D2}; it holds no root, so the same string
/// names the file on another machine or after a checkpoint restore, under whatever root that host is given.
/// SECURITY: a path is only ever built from a CurveId whose parts passed the checks below (an equipment code of capitals, digits and hyphens, a non-negative
/// seq, a position 1..99), never from request text as such, so no "..", separator or absolute path can reach the file system.
/// </summary>
public static partial class CurveFiles
{
    public const string Scheme = "curve://";
    public const string Header = "t_s,v,i_a,t_c";
    public const string Extension = ".csv.gz";

    /// <summary>The equipment codes the rule accepts: what mdm.equipment uses (RACK-05, STK-1).</summary>
    [GeneratedRegex("^[A-Z0-9][A-Z0-9-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex EquipmentCode();

    /// <summary>curve://{equipment}/{seq, six to twelve digits}/{pos, two digits}: nothing before, nothing after.</summary>
    [GeneratedRegex(@"^curve://([A-Z0-9][A-Z0-9-]{0,31})/([0-9]{6,12})/([0-9]{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex UriPattern();

    static CurveId Checked(string equipment, long seq, int pos)
    {
        if (equipment is null || !EquipmentCode().IsMatch(equipment)) throw new ArgumentException($"곡선 파일 이름에 쓸 수 없는 설비 코드입니다: '{equipment}'.", nameof(equipment));
        ArgumentOutOfRangeException.ThrowIfNegative(seq);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(seq, 999_999_999_999L);
        if (pos is < 1 or > 99) throw new ArgumentOutOfRangeException(nameof(pos), pos, "트레이 자리는 1~99 입니다.");
        return new CurveId(equipment, seq, pos);
    }

    public static string Uri(string equipment, long seq, int pos) => Uri(Checked(equipment, seq, pos));

    /// <summary>
    /// The URI when the parts make a name the rule accepts, else false and null: MES's way to link a reading (carry note C10), so an equipment code or seq the
    /// rule refuses leaves the reading without a curve instead of failing the Track-out.
    /// </summary>
    public static bool TryUri(string? equipment, long seq, int pos, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? uri)
    {
        uri = equipment is not null && EquipmentCode().IsMatch(equipment) && seq is >= 0 and <= 999_999_999_999L && pos is >= 1 and <= 99
            ? Uri(new CurveId(equipment, seq, pos)) : null;
        return uri is not null;
    }

    public static string Uri(CurveId id) => string.Create(CultureInfo.InvariantCulture, $"{Scheme}{id.Equipment}/{id.Seq:D6}/{id.Pos:D2}");

    /// <summary>The file under any root: {equipment}/{seq:D6}/{pos:D2}.csv.gz.</summary>
    public static string RelativePath(string equipment, long seq, int pos) => RelativePath(Checked(equipment, seq, pos));

    public static string RelativePath(CurveId id) =>
        Path.Combine(id.Equipment, id.Seq.ToString("D6", CultureInfo.InvariantCulture), id.Pos.ToString("D2", CultureInfo.InvariantCulture) + Extension);

    public static string PathOf(string root, CurveId id)
    {
        Checked(id.Equipment, id.Seq, id.Pos);
        return Path.Combine(Path.GetFullPath(root), RelativePath(id));
    }

    /// <summary>A URI in exactly the form Uri writes (so one file has one URI); false for anything else, including a malformed or padded one.</summary>
    public static bool TryParse(string? uri, out CurveId id)
    {
        id = default;
        if (uri is null || UriPattern().Match(uri) is not { Success: true } m) return false;
        var pos = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        var seq = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        if (pos < 1) return false;
        var candidate = new CurveId(m.Groups[1].Value, seq, pos);
        if (Uri(candidate) != uri) return false; // a seq written with more leading zeros than D6 gives is another spelling of the same file
        id = candidate;
        return true;
    }
}
