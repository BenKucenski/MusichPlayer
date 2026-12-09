using System.Text;

namespace Musich.Core.Age;

/// <summary>Plain Bech32 (not Bech32m), without the 90 character limit, as age uses it.</summary>
public static class Bech32
{
    private const string Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    private static readonly uint[] Generator = [0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3];

    private static uint Polymod(IEnumerable<byte> values)
    {
        uint chk = 1;
        foreach (var v in values)
        {
            var top = chk >> 25;
            chk = ((chk & 0x1ffffff) << 5) ^ v;
            for (var i = 0; i < 5; i++)
            {
                if (((top >> i) & 1) != 0) chk ^= Generator[i];
            }
        }
        return chk;
    }

    private static IEnumerable<byte> ExpandHrp(string hrp) =>
        hrp.Select(c => (byte)(c >> 5)).Append((byte)0).Concat(hrp.Select(c => (byte)(c & 31)));

    private static byte[] ConvertBits(IEnumerable<byte> data, int from, int to, bool pad)
    {
        var acc = 0;
        var bits = 0;
        var result = new List<byte>();
        var max = (1 << to) - 1;
        foreach (var value in data)
        {
            acc = (acc << from) | value;
            bits += from;
            while (bits >= to)
            {
                bits -= to;
                result.Add((byte)((acc >> bits) & max));
            }
            acc &= (1 << bits) - 1;
        }
        if (pad)
        {
            if (bits > 0) result.Add((byte)((acc << (to - bits)) & max));
        }
        else if (bits >= from || ((acc << (to - bits)) & max) != 0)
        {
            throw new FormatException("Invalid Bech32 padding.");
        }
        return [.. result];
    }

    public static (string Hrp, byte[] Data) Decode(string text)
    {
        if (text != text.ToLowerInvariant() && text != text.ToUpperInvariant())
        {
            throw new FormatException("Bech32 text must not mix cases.");
        }
        text = text.ToLowerInvariant();
        var separator = text.LastIndexOf('1');
        if (separator < 1 || separator + 7 > text.Length)
        {
            throw new FormatException("Invalid Bech32 text.");
        }
        var hrp = text[..separator];
        var values = new List<byte>();
        foreach (var c in text[(separator + 1)..])
        {
            var index = Charset.IndexOf(c);
            if (index < 0) throw new FormatException("Invalid Bech32 character.");
            values.Add((byte)index);
        }
        if (Polymod(ExpandHrp(hrp).Concat(values)) != 1)
        {
            throw new FormatException("Bech32 checksum failed.");
        }
        return (hrp, ConvertBits(values.Take(values.Count - 6), 5, 8, false));
    }

    public static string Encode(string hrp, byte[] data)
    {
        var values = ConvertBits(data, 8, 5, true);
        var all = ExpandHrp(hrp).Concat(values).Concat(new byte[6]);
        var mod = Polymod(all) ^ 1;
        var checksum = Enumerable.Range(0, 6).Select(i => (byte)((mod >> (5 * (5 - i))) & 31));
        var text = new StringBuilder(hrp).Append('1');
        foreach (var v in values.Concat(checksum)) text.Append(Charset[v]);
        return text.ToString();
    }
}
