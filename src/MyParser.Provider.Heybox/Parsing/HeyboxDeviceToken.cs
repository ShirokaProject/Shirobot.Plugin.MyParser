using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyParser.Provider.Heybox.Parsing;

internal static class HeyboxDeviceToken
{
    internal const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/129.0.0.0 Safari/537.36 Edg/129.0.0.0";
    private const string Organization = "0yD85BjYvGFAvHaSQ1mc";
    private const string AppId = "heybox_website";
    private const string PublicKey =
        "MIGfMA0GCSqGSIb3DQEBAQUAA4GNADCBiQKBgQCXj9exmI4nQjmT52iwr+yf7hAQ06bfSZHTAH" +
        "UfRBYiagCf/whhd8es0R79wBigpiHLd28TKA8b8mGR8OiiI1hV+qfynCWihvp3mdj8MiiH6SU3" +
        "lhro2hkfYzImZB0RmWr2zE4Xt1+A6Oyp6bf+W7JSxYUXHw3nNv7Td4jw4jEFKQIDAQAB";

    private static readonly Dictionary<string, (string Name, string Key)> Rules = new()
    {
        ["appId"] = ("xx", "uy7mzc4h"),
        ["canvas"] = ("yk", "snrn887t"),
        ["clientSize"] = ("zx", "cpmjjgsu"),
        ["organization"] = ("dp", "78moqjfc"),
        ["os"] = ("pj", "je6vk6t4"),
        ["platform"] = ("gm", "pakxhcd2"),
        ["plugins"] = ("kq", "v51m3pzl"),
        ["pmf"] = ("vw", "2mdeslu3"),
        ["referer"] = ("ab", "y7bmrjlc"),
        ["res"] = ("hf", "whxqm2a7"),
        ["rtype"] = ("lo", "x8o2h2bl"),
        ["sdkver"] = ("sc", "9q3dcxp2"),
        ["status"] = ("an", "2jbrxxw4"),
        ["subVersion"] = ("ns", "eo3i2puh"),
        ["svm"] = ("qr", "fzj3kaeh"),
        ["time"] = ("nb", "q2t3odsk"),
        ["timezone"] = ("as", "1uv05lj5"),
        ["tn"] = ("py", "x9nzj1bp"),
        ["trees"] = ("pi", "acfs0xo4"),
        ["ua"] = ("bj", "k92crp1t"),
        ["url"] = ("cf", "y95hjkoo"),
        ["vpw"] = ("ca", "r9924ab5"),
    };

    internal static async Task<string> FetchAsync(HttpClient http, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await http.PostAsJsonAsync(
            "https://fp-it.portal101.cn/deviceprofile/v4", CreateRequest(), timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.Number
            || !code.TryGetInt32(out var value) || value != 1100
            || !root.TryGetProperty("detail", out var detail) || detail.ValueKind != JsonValueKind.Object
            || !detail.TryGetProperty("deviceId", out var id) || id.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(id.GetString()))
        {
            throw new HeyboxParseException("小黑盒设备 token 获取失败。");
        }

        return "B" + id.GetString();
    }

    internal static Dictionary<string, object> CreateRequest()
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
        return CreateRequest(rsa);
    }

    internal static Dictionary<string, object> CreateRequest(RSA rsa)
    {
        var uid = Encoding.UTF8.GetBytes(Guid.NewGuid().ToString());
        var key = Encoding.ASCII.GetBytes(Md5(uid)[..16]);
        var ep = Convert.ToBase64String(rsa.Encrypt(uid, RSAEncryptionPadding.Pkcs1));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var payload = new Dictionary<string, object>
        {
            ["plugins"] = "MicrosoftEdgePDFPluginPortableDocumentFormatinternal-pdf-viewer1,MicrosoftEdgePDFViewermhjfbmdgcfjbbpaeojofohoefgiehjai1",
            ["ua"] = UserAgent,
            ["canvas"] = "259ffe69",
            ["timezone"] = -480,
            ["platform"] = "Win32",
            ["url"] = "https://www.skland.com/",
            ["referer"] = "",
            ["res"] = "1920_1080_24_1.25",
            ["clientSize"] = "0_0_1080_1920_1920_1080_1920_1080",
            ["status"] = "0011",
            ["vpw"] = Guid.NewGuid().ToString(),
            ["svm"] = now,
            ["trees"] = Guid.NewGuid().ToString(),
            ["pmf"] = now,
            ["protocol"] = 102,
            ["organization"] = Organization,
            ["appId"] = AppId,
            ["os"] = "web",
            ["version"] = "3.0.0",
            ["sdkver"] = "3.0.0",
            ["box"] = "",
            ["rtype"] = "all",
            ["smid"] = CreateSmid(),
            ["subVersion"] = "1.0.0",
            ["time"] = 0,
        };
        payload["tn"] = Md5(Encoding.UTF8.GetBytes(BuildFingerprint(payload)));

        var obfuscated = new Dictionary<string, object>();
        foreach (var (name, value) in payload)
        {
            if (Rules.TryGetValue(name, out var rule))
                obfuscated[rule.Name] = EncryptField(Format(value), rule.Key);
            else
                obfuscated[name == "box" ? "jf" : name] = value;
        }

        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(JsonSerializer.SerializeToUtf8Bytes(obfuscated));
        var raw = Encoding.ASCII.GetBytes(Convert.ToBase64String(compressed.ToArray()));
        using var aes = Aes.Create();
        aes.Key = key;
        var encrypted = aes.EncryptCbc(PadZeros(raw, 16), "0102030405060708"u8, PaddingMode.None);
        return new Dictionary<string, object>
        {
            ["appId"] = AppId,
            ["compress"] = 2,
            ["data"] = Convert.ToHexString(encrypted).ToLowerInvariant(),
            ["encode"] = 5,
            ["ep"] = ep,
            ["organization"] = Organization,
            ["os"] = "web",
        };
    }

    internal static string BuildFingerprint(IReadOnlyDictionary<string, object> payload) =>
        string.Concat(payload.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => item.Value switch
        {
            int number => ((long)number * 10000).ToString(CultureInfo.InvariantCulture),
            long number => (number * 10000).ToString(CultureInfo.InvariantCulture),
            _ => Format(item.Value),
        }));

    internal static string EncryptField(string value, string key)
    {
        using var des = DES.Create();
        des.Key = Encoding.ASCII.GetBytes(key);
        // The wire format emits a zero block even for aligned input.
        return Convert.ToBase64String(des.EncryptEcb(PadZeros(Encoding.UTF8.GetBytes(value), 8), PaddingMode.None));
    }

    private static byte[] PadZeros(byte[] value, int blockSize)
    {
        var padded = new byte[(value.Length / blockSize + 1) * blockSize];
        value.CopyTo(padded, 0);
        return padded;
    }

    private static string CreateSmid()
    {
        var value = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
                    + Md5(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())) + "00";
        return value + Md5(Encoding.UTF8.GetBytes("smsk_web_" + value))[..14] + "0";
    }

    private static string Format(object value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    private static string Md5(byte[] value) => Convert.ToHexString(MD5.HashData(value)).ToLowerInvariant();
}
