using System.Globalization;

namespace ProvingLine.Contracts.Plc;

/// <summary>
/// How an address of a PlcMap reads as a MELSEC device (docs/plc-map.md): a bit is link relay B + hex address (B10), a word is link register W + hex
/// start address, and a field longer than one word is the range W5E~WED. Hex is upper case without leading zeros, as MELSEC writes B and W numbers.
/// Every map counts from B0 and W0, one station per machine [가정: the real B/W layout of a battery line is not public]. The addresses stay the virtual ones of PlcMap.
/// </summary>
public static class MelsecNotation
{
    public const char BitDevice = 'B';
    public const char WordDevice = 'W';

    public static string Of(PlcEntry e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Area is PlcArea.EquipmentBits or PlcArea.HostBits) return Device(BitDevice, e.Address);
        return e.Length == 1 ? Device(WordDevice, e.Address) : $"{Device(WordDevice, e.Address)}~{Device(WordDevice, e.End)}";
    }

    static string Device(char device, int address) => device + address.ToString("X", CultureInfo.InvariantCulture);
}
