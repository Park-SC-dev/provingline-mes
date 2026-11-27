using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace FactorySim.Equipment;

/// <summary>
/// The retained memory of the live PLC: the equipment seq and the tray count, in one small file. The numbers survive a stop or a kill of FactorySim, so a new request never reuses a used seq.
/// Every value is written with one write call before it is used. It goes to the operating system at once and survives a process kill. There is no fsync: a power loss may cost the last numbers,
/// the same limit as the independent ledger, and power loss is not tested.
/// </summary>
public sealed class RetainedFile : IRetainedNumbers, IDisposable
{
    const int Length = 28;
    static ReadOnlySpan<byte> Magic => "VGFR"u8;

    readonly string _path;
    readonly SafeFileHandle _file;
    readonly byte[] _record = new byte[Length];

    public RetainedFile(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _file = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var size = RandomAccess.GetLength(_file);
        if (size == 0)
        {
            Write();
            return;
        }
        if (size != Length || RandomAccess.Read(_file, _record, 0) != Length || !_record.AsSpan(0, 4).SequenceEqual(Magic)
            || BinaryPrimitives.ReadUInt32LittleEndian(_record.AsSpan(24)) != Sum(_record))
        {
            _file.Dispose();
            throw new InvalidDataException($"유지 메모리 파일 {path} 을 읽지 못했습니다. 번호를 짐작해 이어 가면 이미 쓴 번호를 다시 쓸 수 있어 시작하지 않습니다. 체크포인트로 복원하거나 './demo reset --yes' 로 전체를 지우세요.");
        }
        Seq = BinaryPrimitives.ReadInt64LittleEndian(_record.AsSpan(8));
        Fed = BinaryPrimitives.ReadInt64LittleEndian(_record.AsSpan(16));
    }

    public long Seq { get; private set; }
    public long Fed { get; private set; }

    public void KeepSeq(long seq)
    {
        Seq = seq;
        Write();
    }

    public void KeepFed(long fed)
    {
        Fed = fed;
        Write();
    }

    /// <summary>One write of the whole record, so a kill leaves the old record or the new one.</summary>
    void Write()
    {
        Magic.CopyTo(_record);
        BinaryPrimitives.WriteInt64LittleEndian(_record.AsSpan(8), Seq);
        BinaryPrimitives.WriteInt64LittleEndian(_record.AsSpan(16), Fed);
        BinaryPrimitives.WriteUInt32LittleEndian(_record.AsSpan(24), Sum(_record));
        RandomAccess.Write(_file, _record, 0);
    }

    static uint Sum(ReadOnlySpan<byte> record)
    {
        var sum = 2166136261u; // FNV-1a over everything before the sum: a check against a damaged file, not against tampering
        foreach (var b in record[..24]) sum = (sum ^ b) * 16777619;
        return sum;
    }

    public void Dispose() => _file.Dispose();
}
