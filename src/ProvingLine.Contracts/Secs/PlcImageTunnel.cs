namespace ProvingLine.Contracts.Secs;

/// <summary>A remote command as the equipment reads it from S2F41: RCMD, the ADDR parameter and the DATA parameter.</summary>
public sealed record SecsWriteCommand(string Rcmd, int Address, byte[] Data);

/// <summary>
/// The SECS-II messages of the PLC image tunnel: the four PLC areas and the handshake are the same as over OPC UA and SLMP; S1F3 and S6F11 carry
/// the bit and word image to the host, S2F41 carries the host's writes. Both sides build and read the bodies here.
/// Honest scope: not GEM. No collection event or report definitions (S2F33/35/37), no communication or control state model, no alarms (S5), traces (S2F23)
/// or spooling. CEID 1001 and RPTID 1 are fixed. There is no evidence that a real formation-process rack's HSMS reports look like this [미확인; 공개 자료 없음].
/// </summary>
public static class PlcImageTunnel
{
    /// <summary>MDLN and SOFTREV the equipment names in S1F14.</summary>
    public const string Mdln = "PL-RACK", SoftRev = "1.0";
    /// <summary>Status variables of S1F3: 1 the bit image, 2 the word image.</summary>
    public const uint SvidBits = 1, SvidWords = 2;
    /// <summary>The one collection event, "PlcImageChanged", and its one report.</summary>
    public const uint CeidPlcImageChanged = 1001, RptidImage = 1;
    public const string WriteBits = "WRITE_B", WriteWords = "WRITE_W";
    /// <summary>HCACK: 0 done, 1 no such command, 3 a parameter is wrong (an address the host does not own included).</summary>
    public const byte HcackOk = 0, HcackNoSuchCommand = 1, HcackBadParameter = 3;
    public const byte CommackOk = 0, Ackc6Ok = 0;

    /// <summary>S1F13 from the host: an empty list (E5).</summary>
    public static SecsItem EstablishRequest() => new SecsList([]);

    public static SecsItem EstablishAnswer() =>
        new SecsList([new SecsBinary([CommackOk]), new SecsList([new SecsAscii(Mdln), new SecsAscii(SoftRev)])]);

    /// <summary>COMMACK of S1F14; anything not shaped like EstablishAnswer throws FormatException.</summary>
    public static byte Commack(SecsItem? body) =>
        body is SecsList { Count: 2 } l && l[0] is SecsBinary { Value.Length: 1 } b && l[1] is SecsList ? b.Value[0] : throw Bad("S1F14", body);

    public static SecsItem StatusRequest() => new SecsList([new SecsU4([SvidBits]), new SecsU4([SvidWords])]);

    /// <summary>S1F4: one value per SVID asked, in order; an SVID this equipment does not have answers a zero-length list (E5).</summary>
    public static SecsItem StatusAnswer(SecsItem? request, bool[] bits, ushort[] words)
    {
        if (request is not SecsList asked) throw Bad("S1F3", request);
        return new SecsList(asked.Items.Select(i => i switch
        {
            SecsU4 { Values: [SvidBits] } => new SecsBinary(Hsms.PackBits(bits)),
            SecsU4 { Values: [SvidWords] } => (SecsItem)new SecsBinary(Hsms.PackWords(words)),
            _ => new SecsList([]),
        }).ToList());
    }

    /// <summary>The image of S1F4 (asked as StatusRequest) or of S6F11's report, checked against the map's size.</summary>
    public static (bool[] Bits, ushort[] Words) Image(SecsItem bits, SecsItem words, int bitCount, int wordCount, string what)
    {
        if (bits is not SecsBinary b || words is not SecsBinary w) throw new FormatException($"{what}: 이미지가 B 두 개가 아닙니다.");
        var image = (Hsms.UnpackBits(b.Value, bitCount), Hsms.UnpackWords(w.Value));
        if (image.Item2.Length != wordCount) throw new FormatException($"{what}: 워드 {wordCount}개를 기대했는데 {image.Item2.Length}개가 왔습니다.");
        return image;
    }

    public static (bool[] Bits, ushort[] Words) StatusImage(SecsItem? body, int bitCount, int wordCount) =>
        body is SecsList { Count: 2 } l ? Image(l[0], l[1], bitCount, wordCount, "S1F4") : throw Bad("S1F4", body);

    public static SecsItem Report(uint dataId, bool[] bits, ushort[] words) => new SecsList(
    [
        new SecsU4([dataId]),
        new SecsU4([CeidPlcImageChanged]),
        new SecsList([new SecsList([new SecsU4([RptidImage]), new SecsList([new SecsBinary(Hsms.PackBits(bits)), new SecsBinary(Hsms.PackWords(words))])])]),
    ]);

    public static (bool[] Bits, ushort[] Words) ReportImage(SecsItem? body, int bitCount, int wordCount) =>
        body is SecsList { Count: 3 } l && l[1] is SecsU4 { Values: [CeidPlcImageChanged] }
            && l[2] is SecsList { Count: 1 } reports && reports[0] is SecsList { Count: 2 } report
            && report[0] is SecsU4 { Values: [RptidImage] } && report[1] is SecsList { Count: 2 } values
            ? Image(values[0], values[1], bitCount, wordCount, "S6F11")
            : throw Bad("S6F11", body);

    public static SecsItem ReportAck() => new SecsBinary([Ackc6Ok]);

    public static SecsItem WriteBitsCommand(int address, ReadOnlySpan<bool> bits) =>
        Command(WriteBits, address, bits.ToArray().Select(v => v ? (byte)1 : (byte)0).ToArray());

    public static SecsItem WriteWordsCommand(int address, ReadOnlySpan<ushort> words) => Command(WriteWords, address, Hsms.PackWords(words));

    static SecsItem Command(string rcmd, int address, byte[] data) => new SecsList(
    [
        new SecsAscii(rcmd),
        new SecsList(
        [
            new SecsList([new SecsAscii("ADDR"), new SecsU2([checked((ushort)address)])]),
            new SecsList([new SecsAscii("DATA"), new SecsBinary(data)]),
        ]),
    ]);

    /// <summary>The command of S2F41, or null if the body is not shaped as one (the equipment answers HCACK 3). WRITE_B data is one byte per bit, 0 or 1.</summary>
    public static SecsWriteCommand? ReadCommand(SecsItem? body) =>
        body is SecsList { Count: 2 } l && l[0] is SecsAscii rcmd && l[1] is SecsList { Count: 2 } ps
            && ps[0] is SecsList { Count: 2 } addr && addr[0] is SecsAscii { Value: "ADDR" } && addr[1] is SecsU2 { Values: [var a] }
            && ps[1] is SecsList { Count: 2 } data && data[0] is SecsAscii { Value: "DATA" } && data[1] is SecsBinary d
            ? new SecsWriteCommand(rcmd.Value, a, d.Value)
            : body is SecsList { Count: > 0 } named && named[0] is SecsAscii name ? new SecsWriteCommand(name.Value, -1, []) : null;

    public static SecsItem CommandAnswer(byte hcack) => new SecsList([new SecsBinary([hcack]), new SecsList([])]);

    public static byte Hcack(SecsItem? body) =>
        body is SecsList { Count: 2 } l && l[0] is SecsBinary { Value.Length: 1 } b ? b.Value[0] : throw Bad("S2F42", body);

    static FormatException Bad(string what, SecsItem? body) => new($"{what} 본문 모양이 이 저장소의 정의와 다릅니다: {body?.GetType().Name ?? "없음"}");
}
