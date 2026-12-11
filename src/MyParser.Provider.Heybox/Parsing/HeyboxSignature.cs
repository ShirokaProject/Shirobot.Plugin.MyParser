using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MyParser.Provider.Heybox.Parsing;

internal static class HeyboxSignature
{
    private const string Alphabet = "AB45STUVWZEFGJ6CH01D237IXYPQRKLMN89";

    internal static Uri CreateUri(string path, IReadOnlyDictionary<string, string?> parameters)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonceSeed = timestamp.ToString(CultureInfo.InvariantCulture)
                        + Random.Shared.NextDouble().ToString("R", CultureInfo.InvariantCulture);
        var nonce = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(nonceSeed)));
        var signed = new Dictionary<string, string?>(parameters)
        {
            ["hkey"] = Compute(path, timestamp + 1, nonce),
            ["_time"] = timestamp.ToString(CultureInfo.InvariantCulture),
            ["nonce"] = nonce,
        };
        var query = string.Join("&", signed.Where(item => item.Value is not null)
            .Select(item => Uri.EscapeDataString(item.Key) + "=" + Uri.EscapeDataString(item.Value!)));
        return new Uri("https://api.xiaoheihe.cn" + path + "?" + query);
    }

    internal static string Compute(string path, long timestamp, string nonce)
    {
        var normalizedPath = "/" + string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries)) + "/";
        var values = new[]
        {
            Map(timestamp.ToString(CultureInfo.InvariantCulture), 2),
            Map(normalizedPath), Map(nonce),
        };
        var seed = new StringBuilder(20);
        for (var index = 0; seed.Length < 20; index++)
        {
            var added = false;
            foreach (var value in values)
            {
                if (index >= value.Length) continue;
                seed.Append(value[index]);
                added = true;
                if (seed.Length == 20) break;
            }
            if (!added) break;
        }

        var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(seed.ToString()))).ToLowerInvariant();
        var tail = digest[^6..].Select(ch => (int)ch).ToArray();
        var checksum = 0;
        for (var index = 0; index < 4; index++)
            checksum += Mul14(tail[index]) ^ Mul12(tail[(index + 1) % 4])
                        ^ Mul6(tail[(index + 2) % 4]) ^ Mul3(tail[(index + 3) % 4]);
        checksum += tail[4] + tail[5];
        return Map(digest[..5], 4) + (checksum % 100).ToString("D2", CultureInfo.InvariantCulture);
    }

    private static string Map(string value, int cut = 0) =>
        string.Concat(value.Select(ch => Alphabet[ch % (Alphabet.Length - cut)]));

    private static int Xtime(int value) => (value & 128) != 0 ? ((value << 1) ^ 27) & 255 : value << 1;
    private static int Mul3(int value) => Xtime(value) ^ value;
    private static int Mul6(int value) => Mul3(Xtime(value));
    private static int Mul12(int value) => Mul6(Mul3(Xtime(value)));
    private static int Mul14(int value) => Mul12(value) ^ Mul6(value) ^ Mul3(value);
}
