namespace ProvingLine.Contracts.Plc;

/// <summary>One side's window on PlcMemory. Reads are free; writing the other side's area throws.</summary>
public class PlcView
{
    readonly PlcMemory _memory;
    readonly PlcMap _map;

    public PlcView(PlcMemory memory, PlcWriter writer, PlcMap? map = null)
    {
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        Writer = writer;
        _map = map ?? PlcMap.StackerV1;
    }

    public PlcWriter Writer { get; }
    public PlcMemory Memory => _memory;

    public bool GetBit(int address) => _memory.GetBit(address);
    public ushort GetWord(int address) => _memory.GetWord(address);
    public ushort[] GetWords(int address, int length) => _memory.GetWords(address, length);

    public virtual void SetBit(int address, bool value)
    {
        var owner = _map.OwnerOfBit(address);
        if (owner != Writer)
            throw new InvalidOperationException($"{Writer} cannot write bit {address} (owner: {owner?.ToString() ?? "none"})");
        _memory.SetBit(address, value);
    }

    public virtual void SetWords(int address, ReadOnlySpan<ushort> values)
    {
        var owner = _map.OwnerOfWords(address, values.Length);
        if (owner != Writer)
            throw new InvalidOperationException($"{Writer} cannot write words {address}+{values.Length} (owner: {owner?.ToString() ?? "none or mixed"})");
        _memory.SetWords(address, values);
    }
}
