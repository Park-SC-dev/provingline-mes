using System.Globalization;
using System.Text;

namespace ProvingLine.Contracts;

/// <summary>
/// The checksum of a recipe's parameters: the equipment sends it with the version it holds at Track-in (PLC head word 23,
/// TrackInRequest.RecipeChecksum) and MES works it out from mdm.recipe_parameters of the version it grants; a difference is RECIPE_MISMATCH.
/// The text is "{parameter}={target:R};" for every parameter in ordinal name order, ASCII; the checksum is CRC-16/CCITT-FALSE of that text (poly 0x1021,
/// init 0xFFFF, no reflection, no final xor) [가정: the real recipe-body checksum of a plant is not public]. The empty set is 0xFFFF. The number is .NET's "R"
/// (shortest round-trip) in the invariant culture: 60 is "60", 0.75 "0.75", and very small or large values take an exponent, 1E-07 or 1E+21 (another
/// implementation must write them the same way). -0 is written as 0 (and mdm.recipe_parameters refuses -0 and non-finite values). 16 bits tell a changed
/// setpoint from the right one with a 1 in 65,536 chance of a miss; it guards against a stale or edited recipe, not against someone forging one.
/// </summary>
public static class RecipeChecksum
{
    public static ushort Of(IEnumerable<(string Parameter, double Target)> parameters) => Crc16(Encoding.ASCII.GetBytes(Text(parameters)));

    /// <summary>The text the checksum is taken over. One value per parameter, ASCII names, finite targets; anything else is refused.</summary>
    public static string Text(IEnumerable<(string Parameter, double Target)> parameters)
    {
        var list = parameters.OrderBy(p => p.Parameter, StringComparer.Ordinal).ToList();
        var sb = new StringBuilder();
        for (var i = 0; i < list.Count; i++)
        {
            var (name, target) = list[i];
            if (name.Length == 0 || !Ascii.IsValid(name) || name.Contains('=') || name.Contains(';'))
                throw new ArgumentException($"레시피 파라미터 이름 '{name}' 은(는) '=' 와 ';' 가 없는 ASCII 여야 합니다.", nameof(parameters));
            if (i > 0 && list[i - 1].Parameter == name) throw new ArgumentException($"레시피 파라미터 '{name}' 이(가) 두 번 있습니다.", nameof(parameters));
            if (!double.IsFinite(target)) throw new ArgumentException($"레시피 파라미터 '{name}' 의 값이 유한한 숫자가 아닙니다.", nameof(parameters));
            if (target == 0) target = 0; // -0 → 0: the same setpoint
            sb.Append(name).Append('=').Append(target.ToString("R", CultureInfo.InvariantCulture)).Append(';');
        }
        return sb.ToString();
    }

    /// <summary>CRC-16/CCITT-FALSE: "123456789" gives 0x29B1.</summary>
    public static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (var k = 0; k < 8; k++) crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        }
        return crc;
    }
}
