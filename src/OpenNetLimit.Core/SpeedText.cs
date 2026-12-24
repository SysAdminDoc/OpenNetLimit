using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenNetLimit.Core;

/// <summary>A speed somebody typed.</summary>
/// <param name="Unit">Whether it was meant in bytes or in bits.</param>
/// <param name="HasUnit">It said its unit, so the one shown beside the box doesn't apply.</param>
public readonly record struct TypedSpeed(long BytesPerSecond, RateDisplayUnit Unit, bool HasUnit);

/// <summary>
/// Reads speeds the way people write them: <c>800</c>, <c>800k</c>, <c>2.5 MB/s</c>, <c>20 Mbps</c>.
/// </summary>
public static partial class SpeedText
{
    private const decimal Kilobyte = 1024;
    private const decimal Kilobit = 1000 / 8m;

    /// <summary>
    /// Reads a speed of 0 or more. A bare number is in KB/s, or in Kbps when <paramref name="unit"/>
    /// is bits, and has to be whole: "1.5" in a box for KB/s was more likely meant as MB/s.
    /// Decimals are written the way <see cref="ByteFormatting.Numbers"/> writes them, or the other
    /// way when that can't be mistaken for thousands.
    /// </summary>
    public static bool TryParse(string text, RateDisplayUnit unit, out TypedSpeed speed)
    {
        speed = default;
        var trimmed = text.Trim();
        var end = 0;
        while (end < trimmed.Length && (char.IsAsciiDigit(trimmed[end]) || trimmed[end] is '.' or ','))
            end++;
        var number = trimmed[..end];
        var suffix = trimmed[end..].TrimStart();

        decimal unitBytes;
        decimal value;
        if (suffix.Length == 0)
        {
            if (!decimal.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out value))
                return false;
            unitBytes = unit == RateDisplayUnit.BitsPerSecond ? Kilobit : Kilobyte;
        }
        else
        {
            if (!TryUnit(suffix, ref unit, out unitBytes) || !TryNumber(number, out value))
                return false;
        }

        if (value > long.MaxValue / unitBytes)
            return false;
        // A speed too small for a whole byte still isn't 0, which would mean no limit.
        var bytes = value == 0 ? 0 : Math.Max(1, (long)Math.Floor(value * unitBytes));
        speed = new TypedSpeed(bytes, unit, suffix.Length > 0);
        return true;
    }

    /// <summary>
    /// How many bytes a second one of the unit in <paramref name="suffix"/> is. An upper-case B is
    /// bytes and a lower-case b is bits. Where the case says nothing ("mb/s", "MBPS", "800k"), it's
    /// what the box is in, so <paramref name="unit"/> stays as it is.
    /// </summary>
    private static bool TryUnit(string suffix, ref RateDisplayUnit unit, out decimal unitBytes)
    {
        unitBytes = 0;
        var match = UnitPattern().Match(suffix);
        if (!match.Success)
            return false;

        var prefix = match.Groups["prefix"].Value;
        var kind = match.Groups["kind"].Value;
        var per = match.Groups["per"].Value;
        if (prefix.Length == 0 && kind.Length == 0)
            return false;
        if (match.Groups["binary"].Success)
        {
            // KiB and MiB are bytes. Mib would be bits by the 1024, which nobody types here.
            if (prefix.Length == 0 || kind != "B")
                return false;
            unit = RateDisplayUnit.BytesPerSecond;
        }
        else if (kind.Length > 1)
        {
            unit = RateDisplayUnit.BitsPerSecond;
        }
        else if (kind == "B" && per != "PS")
        {
            unit = RateDisplayUnit.BytesPerSecond;
        }
        else if (kind == "b" && (per == "ps" || prefix is "K" or "M" or "G"))
        {
            unit = RateDisplayUnit.BitsPerSecond;
        }

        int thousands = prefix switch
        {
            "k" or "K" => 1,
            "m" or "M" => 2,
            "g" or "G" => 3,
            _ => 0
        };
        bool bits = unit == RateDisplayUnit.BitsPerSecond;
        unitBytes = bits ? 1 / 8m : 1;
        for (int i = 0; i < thousands; i++)
            unitBytes *= bits ? 1000 : 1024;
        return true;
    }

    private static bool TryNumber(string number, out decimal value)
    {
        value = 0;
        var at = number.IndexOfAny(['.', ',']);
        if (at < 0)
            return decimal.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out value);

        var own = NumberFormatInfo.GetInstance(ByteFormatting.Numbers).NumberDecimalSeparator;
        // "2.500" is two and a half in English and two and a half thousand in Spanish.
        if (number[at].ToString() != own && number.Length - at - 1 == 3)
            return false;
        // A second separator is left in, which makes the parse fail.
        return decimal.TryParse($"{number[..at]}.{number[(at + 1)..]}", NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out value);
    }

    [GeneratedRegex("^(?<prefix>[kKmMgG])?(?<binary>i)?(?<kind>[bB]its?|[bB])?(?<per>/s|/S|/sec|ps|PS)?$", RegexOptions.CultureInvariant)]
    private static partial Regex UnitPattern();
}
