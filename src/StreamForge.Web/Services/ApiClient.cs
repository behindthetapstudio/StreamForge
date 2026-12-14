using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using StreamForge.Contracts;

namespace StreamForge.Web.Services;

// Every call to the internal API carries who the signed-in user is (Episode 10).
public class ApiClient(HttpClient http, AuthenticationStateProvider auth)
{
    private async Task<HttpRequestMessage> Req(HttpMethod m, string url, object? body = null)
    {
        var r = new HttpRequestMessage(m, url);
        var user = (await auth.GetAuthenticationStateAsync()).User;
        if (user.Identity?.IsAuthenticated == true)
        {
            r.Headers.Add("X-User-Id", user.FindFirstValue("oid") ?? user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown");
            r.Headers.Add("X-User-Name", user.FindFirstValue("name") ?? user.Identity.Name ?? "Creator");
        }
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    private async Task<T?> Send<T>(HttpMethod m, string url, object? body = null)
    {
        using var res = await http.SendAsync(await Req(m, url, body));
        if (!res.IsSuccessStatusCode) return default;
        return await res.Content.ReadFromJsonAsync<T>();
    }

    public async Task<List<VideoDto>> VideosAsync() => await Send<List<VideoDto>>(HttpMethod.Get, "videos") ?? [];
    public Task<VideoDto?> VideoAsync(string id) => Send<VideoDto>(HttpMethod.Get, $"videos/{id}");
    public Task<UploadTicket?> StartUploadAsync(string title, string description) =>
        Send<UploadTicket>(HttpMethod.Post, "videos", new CreateVideoRequest(title, description));
    public async Task<bool> FinishUploadAsync(string id)
    {
        using var res = await http.SendAsync(await Req(HttpMethod.Post, $"videos/{id}/uploaded"));
        return res.IsSuccessStatusCode;
    }
    public async Task CountViewAsync(string id) { using var _ = await http.SendAsync(await Req(HttpMethod.Post, $"videos/{id}/views")); }
    public async Task<List<CommentDto>> CommentsAsync(string id) => await Send<List<CommentDto>>(HttpMethod.Get, $"videos/{id}/comments") ?? [];
    public Task<CommentDto?> AddCommentAsync(string id, string text) => Send<CommentDto>(HttpMethod.Post, $"videos/{id}/comments", new NewComment(text));
    public async Task<List<VideoDto>> MyVideosAsync() => await Send<List<VideoDto>>(HttpMethod.Get, "studio/videos") ?? [];
    public async Task<List<SearchHit>> SearchAsync(string q) => await Send<List<SearchHit>>(HttpMethod.Get, $"search?q={Uri.EscapeDataString(q)}") ?? [];
    public async Task<List<LiveChannelDto>> LiveNowAsync() => await Send<List<LiveChannelDto>>(HttpMethod.Get, "live") ?? [];
    public Task<LiveChannelDto?> LiveAsync(string id) => Send<LiveChannelDto>(HttpMethod.Get, $"live/{id}");
    public Task<LiveChannelSecret?> CreateChannelAsync(string title) => Send<LiveChannelSecret>(HttpMethod.Post, "live", new NewLiveChannel(title));
    public Task<ChatTicket?> ChatTicketAsync(string id) => Send<ChatTicket>(HttpMethod.Get, $"live/{id}/chat");
}

public static class Format
{
    public static string Duration(double s) => s <= 0 ? "" : TimeSpan.FromSeconds(s).ToString(s >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
    public static string Views(int n) => n switch { 1 => "1 view", < 1000 => $"{n} views", < 1_000_000 => $"{n / 1000.0:0.#}K views", _ => $"{n / 1_000_000.0:0.#}M views" };
    public static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.UtcNow - t;
        return d.TotalMinutes < 1 ? "just now" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes} min ago"
             : d.TotalDays < 1 ? $"{(int)d.TotalHours} h ago" : $"{(int)d.TotalDays} days ago";
    }
}
