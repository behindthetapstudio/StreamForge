using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Azure.Identity;
using Azure.Messaging.WebPubSub;
using StreamForge.Contracts;

namespace StreamForge.Api.Services;

// Episode 13: live chat. Azure Web PubSub holds every viewer's WebSocket, so our API holds none.
// Locally (no Web PubSub), a tiny in-process WebSocket relay speaks the same JSON protocol.
public class LiveChat(IConfiguration config)
{
    private readonly WebPubSubServiceClient? _hub = string.IsNullOrEmpty(config["WebPubSub:Endpoint"]) ? null
        : new WebPubSubServiceClient(new Uri(config["WebPubSub:Endpoint"]!), "chat", new DefaultAzureCredential());

    public async Task<ChatTicket> TicketAsync(string channelId, string userName, string localBaseUrl)
    {
        var group = $"live-{channelId}";
        if (_hub is null)
        {
            // Chat:LocalUrl = "/chat/ws" in Codespaces (the web app relays it); otherwise straight to this API.
            var local = config["Chat:LocalUrl"] ?? $"{localBaseUrl.Replace("http", "ws")}/chat/ws";
            return new ChatTicket($"{local}?group={group}&user={Uri.EscapeDataString(userName)}", group);
        }

        // A signed, short-lived URL: this viewer may join this one group and send to it. Nothing else.
        var url = await _hub.GetClientAccessUriAsync(TimeSpan.FromHours(2), userId: userName,
            roles: [$"webpubsub.joinLeaveGroup.{group}", $"webpubsub.sendToGroup.{group}"]);
        return new ChatTicket(url.ToString(), group);
    }

    // ---------- local stand-in ----------
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, WebSocket>> Rooms = new();

    public static async Task RelayAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        var group = ctx.Request.Query["group"].ToString();
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync("json.webpubsub.azure.v1");
        var id = Guid.NewGuid();
        var room = Rooms.GetOrAdd(group, _ => new());
        room[id] = ws;
        var buffer = new byte[8192];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buffer, ctx.RequestAborted);
                if (r.MessageType == WebSocketMessageType.Close) break;
                using var doc = System.Text.Json.JsonDocument.Parse(buffer.AsMemory(0, r.Count));
                if (doc.RootElement.GetProperty("type").GetString() != "sendToGroup") continue;
                // Same envelope Web PubSub delivers to group members.
                var outMsg = Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "message", from = "group", group,
                    dataType = "json", data = doc.RootElement.GetProperty("data")
                }));
                foreach (var peer in room.Values.Where(p => p.State == WebSocketState.Open))
                    await peer.SendAsync(outMsg, WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        finally { room.TryRemove(id, out _); }
    }
}
