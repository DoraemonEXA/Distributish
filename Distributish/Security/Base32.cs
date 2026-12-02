namespace Distributish.Security;

internal static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        var output = new char[(bytes.Length * 8 + 4) / 5];
        var buffer = 0;
        var bits = 0;
        var outputIndex = 0;
        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                output[outputIndex++] = Alphabet[(buffer >> (bits - 5)) & 31];
                bits -= 5;
                buffer &= (1 << bits) - 1;
            }
        }

        if (bits > 0)
        {
            output[outputIndex] = Alphabet[(buffer << (5 - bits)) & 31];
        }

        return new string(output);
    }

    public static bool TryDecode(string? value, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Replace(" ", string.Empty, StringComparison.Ordinal)
            .TrimEnd('=')
            .ToUpperInvariant();
        var output = new List<byte>((normalized.Length * 5) / 8);
        var buffer = 0;
        var bits = 0;

        foreach (var character in normalized)
        {
            var digit = character switch
            {
                >= 'A' and <= 'Z' => character - 'A',
                >= '2' and <= '7' => character - '2' + 26,
                _ => -1
            };

            if (digit < 0)
            {
                return false;
            }

            buffer = (buffer << 5) | digit;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
                buffer &= (1 << bits) - 1;
            }
        }

        bytes = output.ToArray();
        return bytes.Length >= 10;
    }
}
