using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Options;
using ProvingLine.Contracts;

namespace Plant.Api.Ops;

/// <summary>
/// Curves section: Root is the folder FactorySim writes the P15 charge curves under (FactorySim:Curves:Root, the same folder; ~ is the home folder).
/// Empty (the default): curves are off and none is ever read.
/// </summary>
public sealed class CurveOptions
{
    public const string Section = "Curves";

    public string Root { get; set; } = "";
}

/// <summary>
/// Reads charge curve files under Curves:Root by their curve:// name (CurveFiles). Only a name in exactly CurveFiles' form becomes a path, so request text never
/// reaches the file system as such. A file that is not a curve (another header, a line that does not parse, too many lines) is reported, never half read.
/// </summary>
public sealed class CurveReader(IOptions<CurveOptions> options)
{
    /// <summary>More lines than a P15 charge can have at the recording rule (a few hundred): a file this long is not one of ours [가정].</summary>
    public const int MaxLines = 200_000;

    /// <summary>
    /// A curve line is about 30 characters (t_s,v,i_a,t_c at their fixed decimals); a longer line is not one of ours [가정] (carry note C12). The check runs after
    /// the line is read, so it rejects the file, not the memory: what bounds memory is MaxBytes, the most a line (or the file) can unzip to (carry note C16).
    /// </summary>
    public const int MaxLineChars = 128;

    /// <summary>
    /// The most text a file may unzip to: well above MaxLines short lines (about 6 MB), so only a file that is not a curve (a gzip bomb, one endless line) reaches
    /// it, and reading stops there instead of filling memory [가정] (carry note C12). This is the real memory bound of a read, a single endless line included.
    /// </summary>
    public const int MaxBytes = 16 * 1024 * 1024;

    public string? Root { get; } = options.Value.Root is { Length: > 0 } r ? Path.GetFullPath(HostSettings.ExpandHome(r)) : null;

    /// <summary>The file a well-formed name points to exists now under the root; false with no root or a malformed name.</summary>
    public bool Exists(string uri) => Root is { } root && CurveFiles.TryParse(uri, out var id) && File.Exists(CurveFiles.PathOf(root, id));

    public sealed class NotACurveException(string message) : Exception(message);

    /// <summary>Every point of the file, in order.</summary>
    public async Task<List<CurvePointDto>> ReadAsync(string path, CancellationToken ct)
    {
        await using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var reader = new StreamReader(new CappedStream(gz, MaxBytes), Encoding.UTF8);
        var header = await reader.ReadLineAsync(ct);
        if (header != CurveFiles.Header) throw new NotACurveException($"첫 줄이 '{CurveFiles.Header}' 가 아닙니다.");
        var points = new List<CurvePointDto>();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (points.Count == MaxLines) throw new NotACurveException($"점이 {MaxLines:N0}개를 넘습니다.");
            if (line.Length > MaxLineChars) throw new NotACurveException($"{points.Count + 2}번째 줄이 {MaxLineChars}자를 넘습니다.");
            var f = line.Split(',');
            if (f.Length != 4 || !Num(f[0], out var t) || !Num(f[1], out var v) || !Num(f[2], out var i) || !Num(f[3], out var tc))
                throw new NotACurveException($"{points.Count + 2}번째 줄을 읽지 못했습니다.");
            points.Add(new CurvePointDto(t, v, i, tc));
        }
        return points;
    }

    /// <summary>A read-only view of a stream that throws NotACurveException once more than max bytes have come through it.</summary>
    sealed class CappedStream(Stream inner, long max) : Stream
    {
        long _read;

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Count(await inner.ReadAsync(buffer, ct));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        int Count(int n)
        {
            _read += n;
            if (_read > max) throw new NotACurveException($"풀었을 때 {max / (1024 * 1024)} MB 를 넘습니다.");
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    static bool Num(string s, out double v) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v);
}

/// <summary>
/// GET /api/v1/ops/curves?uri=curve://{equipment}/{seq:D6}/{pos:D2}: the P15 charge curve file a cell reading's curve_uri names, as
/// points for the trace page. At most MaxPoints, evenly thinned with the first and last kept. 400 for a malformed name, 404 with a sentence when curves are off or
/// the file is not there or cannot be read (curves are optional: the reading itself stays in MES), 422 for a file that is not a curve (including a line past
/// MaxLineChars or more than MaxBytes unzipped). No answer names the server's folder (carry note C12).
/// </summary>
public static class CurveEndpoints
{
    public const int MaxPoints = 2_000;

    public static IServiceCollection AddCurves(this IServiceCollection services)
    {
        services.AddCheckedOptions<CurveOptions>(CurveOptions.Section);
        services.AddSingleton<CurveReader>();
        return services;
    }

    public static IEndpointRouteBuilder MapCurves(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/ops/curves", async (string? uri, CurveReader curves, CancellationToken ct) =>
        {
            if (!CurveFiles.TryParse(uri, out var id))
                return Results.BadRequest("uri 는 셀 측정값의 곡선 이름입니다. 예: /api/v1/ops/curves?uri=curve://RACK-05/000123/07");
            if (curves.Root is not { } root)
                return Results.NotFound($"곡선 파일 저장이 꺼져 있습니다(Curves:Root 가 비어 있음). {uri} 를 읽을 폴더가 없습니다. docs/configuration.md 의 곡선 설정을 보세요.");
            var path = CurveFiles.PathOf(root, id);
            if (!File.Exists(path)) return Results.NotFound($"{uri} 의 곡선 파일이 곡선 폴더(Curves:Root)에 없습니다. 지워졌거나 다른 폴더에 쓰였습니다. 측정값은 MES에 그대로 있습니다.");
            List<CurvePointDto> points;
            try { points = await curves.ReadAsync(path, ct); }
            catch (CurveReader.NotACurveException e) { return Results.UnprocessableEntity($"{uri} 는 곡선 파일 형식이 아닙니다: {e.Message}"); }
            catch (InvalidDataException) { return Results.UnprocessableEntity($"{uri} 는 gzip 파일이 아닙니다."); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) // gone meanwhile, a folder removed, no permission: all "not readable now"
            {
                return Results.NotFound($"{uri} 의 곡선 파일을 지금 읽을 수 없습니다(없거나 권한이 없음). 측정값은 MES에 그대로 있습니다.");
            }
            return Results.Ok(new CurveAnswer(uri!, points.Count, Thin(points)));
        });
        return app;
    }

    /// <summary>MaxPoints of points spread evenly over the file, the first and the last always among them; a shorter file whole.</summary>
    public static IReadOnlyList<CurvePointDto> Thin(IReadOnlyList<CurvePointDto> points) =>
        points.Count <= MaxPoints ? points
        : [.. Enumerable.Range(0, MaxPoints).Select(k => points[(int)Math.Round(k * (points.Count - 1) / (double)(MaxPoints - 1), MidpointRounding.AwayFromZero)])];
}
