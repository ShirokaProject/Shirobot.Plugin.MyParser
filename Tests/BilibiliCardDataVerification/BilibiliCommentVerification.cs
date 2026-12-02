using System.Net;
using System.Security.Cryptography;
using System.Text;
using MyParser.Provider.BiliBili.Infrastructure;

internal static class BilibiliCommentVerification
{
    private const string MixinKey = "0123456789abcdef0123456789abcdef";

    public static async Task RunAsync()
    {
        using var handler = new CommentHandler();
        using var http = new HttpClient(handler);
        var serviceType = typeof(BilibiliWbiSigner).Assembly.GetType(
            "MyParser.Provider.BiliBili.Services.BilibiliCommentService", throwOnError: true)!;
        var service = Activator.CreateInstance(serviceType, http, (CancellationToken _) => Task.FromResult(MixinKey))!;
        var fetch = (Task)serviceType.GetMethod("FetchAsync")!.Invoke(service,
            [170001L, null, "https://www.bilibili.com/video/BV1ZZZZZZZZZ/", 2, CancellationToken.None, 0, false])!;
        await fetch;
        if (handler.Pages != 2) throw new InvalidOperationException("The comment cursor did not advance to page two.");
        Console.WriteLine("Bilibili comment signature and pagination checks passed.");
    }

    private sealed class CommentHandler : HttpMessageHandler
    {
        public int Pages { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var firstPage = ++Pages == 1;
            var pagination = firstPage
                ? "%7B%22offset%22%3A%22%22%7D"
                : "%7B%22offset%22%3A%22next%2B%20cursor%5C%22%22%7D";
            var prefix = $"mode=3&oid=170001&pagination_str={pagination}&plat=1"
                         + (firstPage ? "&seek_rpid=" : "") + "&type=1&web_location=1315875&wts=";
            var query = request.RequestUri!.Query[1..];
            var parts = query.Split("&w_rid=", StringSplitOptions.None);
            if (request.RequestUri.AbsolutePath != "/x/v2/reply/wbi/main" || parts.Length != 2
                || !parts[0].StartsWith(prefix, StringComparison.Ordinal) || !long.TryParse(parts[0][prefix.Length..], out _))
                throw new InvalidOperationException("Unexpected comment request query.");
            var expectedHash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(parts[0] + MixinKey)));
            if (parts[1] != expectedHash)
                throw new InvalidOperationException("Comment signature does not match the transmitted query.");

            var json = firstPage
                ? """{"code":0,"data":{"replies":[{"rpid":1,"content":{"message":"first"}}],"cursor":{"is_end":false,"pagination_reply":{"next_offset":"next+ cursor\""}}}}"""
                : """{"code":0,"data":{"replies":[{"rpid":2,"content":{"message":"second"}}],"cursor":{"is_end":true}}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
