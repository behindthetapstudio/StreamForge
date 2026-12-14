using System.Net.WebSockets;

namespace StreamForge.Web.Services;

/// <summary>
/// Codespaces / dev containers only. The browser can reach just one forwarded port (the web app), so the web app
/// relays the local stand-ins on its own origin:
///   /blob/**     → Azurite (uploads + media)       /live-hls/** → MediaMTX HLS       /chat/ws → the API's chat relay
/// Turned on with Dev:Proxy=true (scripts/dev.sh does this automatically inside GitHub Codespaces).
/// </summary>
public static class DevProxy
{
    public static void MapDevProxy(this WebApplication app)
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(30) };
        var blob = app.Configuration["Dev:BlobTarget"] ?? "http://127.0.0.1:10000/devstoreaccount1";
        var hls = app.Configuration["Dev:HlsTarget"] ?? "http://127.0.0.1:8888";
        var api = (app.Configuration["Services:Api"] ?? "http://localhost:5301").TrimEnd('/');

        app.Map("/blob/{**rest}", (HttpContext ctx, string rest) => Forward(ctx, http, $"{blob}/{rest}{ctx.Request.QueryString}"));
        app.Map("/live-hls/{**rest}", (HttpContext ctx, string rest) => Forward(ctx, http, $"{hls}/{rest}{ctx.Request.QueryString}"));
        app.Map("/chat/ws", async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            using var upstream = new ClientWebSocket();
            upstream.Options.AddSubProtocol("json.webpubsub.azure.v1");
            await upstream.ConnectAsync(new Uri(api.Replace("http", "ws") + "/chat/ws" + ctx.Request.QueryString), ctx.RequestAborted);
            using var client = await ctx.WebSockets.AcceptWebSocketAsync("json.webpubsub.azure.v1");
            await Task.WhenAny(Pump(client, upstream), Pump(upstream, client));
        });
    }

    private static async Task Forward(HttpContext ctx, HttpClient http, string target)
    {
        // Uploads can be big: lift Kestrel's 30 MB request limit for the relay only.
        if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = null;
        var req = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), target);
        if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
        {
            req.Content = new StreamContent(ctx.Request.Body);
            if (ctx.Request.ContentType is { } ct) req.Content.Headers.TryAddWithoutValidation("Content-Type", ct);
            if (ctx.Request.ContentLength is { } len) req.Content.Headers.ContentLength = len;
        }
        foreach (var h in ctx.Request.Headers.Where(h => h.Key.StartsWith("x-ms-", StringComparison.OrdinalIgnoreCase) || h.Key is "Range"))
            req.Headers.TryAddWithoutValidation(h.Key, h.Value.ToArray());

        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
        ctx.Response.StatusCode = (int)res.StatusCode;
        foreach (var h in res.Headers.Concat(res.Content.Headers))
            if (h.Key is not ("Transfer-Encoding" or "Connection")) ctx.Response.Headers[h.Key] = h.Value.ToArray();
        await res.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }

    private static async Task Pump(WebSocket from, WebSocket to)
    {
        var buf = new byte[8192];
        while (from.State == WebSocketState.Open && to.State == WebSocketState.Open)
        {
            var r = await from.ReceiveAsync(buf, CancellationToken.None);
            if (r.MessageType == WebSocketMessageType.Close) break;
            await to.SendAsync(buf.AsMemory(0, r.Count), r.MessageType, r.EndOfMessage, CancellationToken.None);
        }
    }
}
