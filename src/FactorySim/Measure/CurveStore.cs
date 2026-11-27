using System.Globalization;
using System.IO.Compression;
using System.Text;
using FactorySim.Physics;
using ProvingLine.Contracts;

namespace FactorySim.Measure;

/// <summary>
/// Where FactorySim writes the P15 charge curves: gzip CSV files under Root, one per cell, at CurveFiles.RelativePath (IDs only),
/// outside PostgreSQL. Off unless FactorySim:Curves:Root is set (the line then has no store at all). 2.6 to 3.0 KB per cell [exact, a 24-cell sample on
/// 2026-11-20], so demo-busy's 20 days (142,633 cells) take about 392 MB [E 계산 from that sample's mean]; docs/configuration.md.
/// Curves never stop the line (carry note C10): anything that goes wrong while a Track-out's curves are built or written (a full disk, a folder without
/// permission, a value missing for the curve, any other exception) makes the whole Track-out's count 0, so MES links none of its cells, and logs one warning
/// line when writing starts failing; the next success logs one line again. A curve is written to a temporary file beside its target, flushed to the disk and
/// renamed over it, so a reader never sees half a file, and the same Track-out written again (the same seq) replaces it with the same bytes. A temporary file a
/// killed process left behind is removed when the store is made (C11).
/// </summary>
public sealed class CurveStore
{
    readonly Action<string> _warn;
    bool _failing;

    public CurveStore(string root, Action<string> warn)
    {
        Root = Path.GetFullPath(root);
        _warn = warn;
        RemoveStaleTemporaryFiles();
    }

    /// <summary>The folder curves go under, as the setting gave it (made absolute).</summary>
    public string Root { get; }

    /// <summary>Track-outs whose curves could not all be written since the store was made.</summary>
    public int FailedTrackOuts { get; private set; }

    /// <summary>
    /// Builds (build) and writes every curve of one Track-out (equipment, its seq, a cell per tray position). Returns how many were written: all of them, or 0
    /// when building or any write failed for any reason (the equipment cannot say "some" over the PLC, so a partial set is reported as none [가정]; files already
    /// written for it stay, unlinked). Never throws: a curve is a record beside the reading, never a reason to stop the Track-out.
    /// </summary>
    public int WriteTrackOut(string equipment, long seq, Func<IReadOnlyList<(int Pos, IReadOnlyList<CurvePoint> Points)>> build)
    {
        int count;
        try
        {
            var curves = build();
            foreach (var (pos, points) in curves) Write(CurveFiles.PathOf(Root, new CurveId(equipment, seq, pos)), points);
            count = curves.Count;
        }
        catch (Exception e)
        {
            FailedTrackOuts++;
            if (!_failing) _warn($"[경고] 화성 곡선 파일을 쓰지 못했습니다({Root}, {equipment} seq {seq}): {e.Message} 곡선 없이 계속합니다. 다시 써지면 한 줄 더 남깁니다.");
            _failing = true;
            return 0;
        }
        if (_failing) _warn($"[정보] 화성 곡선 파일을 다시 씁니다({Root}). 쓰지 못한 Track-out {FailedTrackOuts}건은 곡선이 없습니다.");
        _failing = false;
        return count;
    }

    /// <summary>
    /// Deletes every *.tmp under Root (a write a killed process never renamed); one that cannot be deleted is left, with a warning line. Any failure here, of any
    /// kind, is that warning line: cleaning up never stops the store from being made (carry note C17).
    /// </summary>
    void RemoveStaleTemporaryFiles()
    {
        if (!Directory.Exists(Root)) return;
        try
        {
            foreach (var tmp in Directory.EnumerateFiles(Root, "*" + CurveFiles.Extension + ".tmp", SearchOption.AllDirectories)) File.Delete(tmp);
        }
        catch (Exception e)
        {
            _warn($"[경고] 화성 곡선 폴더({Root})의 남은 임시 파일을 지우지 못했습니다: {e.Message} 곡선 쓰기는 그대로 합니다.");
        }
    }

    /// <summary>One file, atomically: the gzip CSV into {path}.tmp, flushed to the disk, then renamed over path.</summary>
    static void Write(string path, IReadOnlyList<CurvePoint> points)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var gz = new GZipStream(fs, CompressionLevel.Optimal, leaveOpen: true))
                using (var w = new StreamWriter(gz, new UTF8Encoding(false)))
                {
                    w.Write(CurveFiles.Header);
                    w.Write('\n');
                    foreach (var x in points) w.Write(Line(x));
                }
                fs.Flush(flushToDisk: true); // the bytes are on the disk before the name is: a crash after the rename cannot leave an empty curve
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// One CSV line: seconds to 0.1 s, volts to 0.1 mV (the charger's resolution [V MDL/Chroma]), amperes to 1 mA, degC to 0.01. The line's end voltage is on
    /// the 1 mV PLC grid already, so the last line's v is the end_v MES stored.
    /// </summary>
    public static string Line(CurvePoint x) => string.Create(CultureInfo.InvariantCulture, $"{x.TS:F1},{x.V:F4},{x.I:F3},{x.TC:F2}\n");

    /// <summary>The lines of a curve file, header first (a test's and a reader's way in).</summary>
    public static IReadOnlyList<string> ReadLines(string path)
    {
        using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var r = new StreamReader(gz, Encoding.UTF8);
        var lines = new List<string>();
        while (r.ReadLine() is { } line) lines.Add(line);
        return lines;
    }
}
