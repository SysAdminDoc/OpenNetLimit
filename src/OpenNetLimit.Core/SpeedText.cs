using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenNetLimit.Core;

/// <summary>A speed somebody typed.</summary>
/// <param name="Unit">Whether it was meant in bytes or in bits.</param>
/// <param name="HasUnit">It said its unit, so the one shown beside the box doesn't apply.</param>
/// <param name="EitherUnit">
/// The unit has a "b" that could be bits or bytes ("mb/s", "MBPS"), and was read as what the box
/// is in. Somewhere with no box, and nothing that shows the speed back, that's worth asking about.
/// </param>
public readonly record struct TypedSpeed(long BytesPerSecond, RateDisplayUnit Unit, bool HasUnit, bool EitherUnit = false);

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
    /// Decimals take a point or a comma, whatever the app's language, except where that could be
    /// thousands. Anything that isn't clearly a speed is refused, since a limit a thousand times
    /// off looks like a broken connection.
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
        bool either = false;
        if (suffix.Length == 0)
        {
            if (!decimal.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out value))
                return false;
            unitBytes = unit == RateDisplayUnit.BitsPerSecond ? Kilobit : Kilobyte;
        }
        else
        {
            if (!TryUnit(suffix, ref unit, out unitBytes, out either) || !TryDecimal(number, out value))
                return false;
        }

        if (value > long.MaxValue / unitBytes)
            return false;
        // A speed too small for a whole byte still isn't 0, which would mean no limit.
        var bytes = value == 0 ? 0 : Math.Max(1, (long)Math.Floor(value * unitBytes));
        speed = new TypedSpeed(bytes, unit, suffix.Length > 0, either);
        return true;
    }

    /// <summary>
    /// How many bytes a second one of the unit in <paramref name="suffix"/> is. An upper-case B is
    /// bytes and a lower-case b is bits. Where the case says nothing ("mb/s", "MBPS"), or there's
    /// no b at all ("800k"), it's what the box is in, so <paramref name="unit"/> stays as it is.
    /// </summary>
    private static bool TryUnit(string suffix, ref RateDisplayUnit unit, out decimal unitBytes, out bool either)
    {
        unitBytes = 0;
        either = false;
        var match = UnitPattern().Match(suffix);
        if (!match.Success)
            return false;

        var prefix = match.Groups["prefix"].Value;
        var kind = match.Groups["kind"].Value;
        var per = match.Groups["per"].Value;
        // "800k" and "800k/s" are a speed. "20 Mps" lost the letter that says bits or bytes.
        if (kind.Length == 0 && (prefix.Length == 0 || per is "ps" or "PS"))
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
        else
        {
            either = kind.Length > 0;
        }
        // "5 b" is a letter short of "5 kb" or "5 Mb", and 5 bytes a second is as good as a block.
        // Without a prefix it takes the whole unit: "500 B/s", "800 bps".
        if (prefix.Length == 0 && (per.Length == 0 || either))
            return false;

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

    /// <summary>
    /// Reads a number of 0 or more with a point or a comma for decimals, whatever the app's
    /// language, and refuses one where that could be thousands ("1.500").
    /// </summary>
    public static bool TryDecimal(string number, out decimal value)
    {
        value = 0;
        var at = number.IndexOfAny(['.', ',']);
        if (at < 0)
            return decimal.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out value);

        // "1.500" is one and a half in English and fifteen hundred in German, and a German PC runs
        // this in English. Only "0.500" can't be thousands.
        if (number.Length - at - 1 == 3 && number[..at].Trim('0').Length > 0)
            return false;
        // A second separator is left in, which makes the parse fail.
        return decimal.TryParse($"{number[..at]}.{number[(at + 1)..]}", NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out value);
    }

    [GeneratedRegex("^(?<prefix>[kKmMgG])?(?<binary>i)?(?<kind>[bB]its?|[bB])?(?<per>/s|/S|/sec|ps|PS)?$", RegexOptions.CultureInvariant)]
    private static partial Regex UnitPattern();
}
