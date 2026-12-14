using Azure.Identity;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.EntityFrameworkCore;
using StreamForge.Api.Services;
using StreamForge.Contracts;
using StreamForge.Data;

var builder = WebApplication.CreateBuilder(args);

// Episode 15: secrets from Key Vault, read with the app's managed identity. Nothing secret in config.
if (builder.Configuration["KeyVault:Uri"] is { Length: > 0 } kv)
    builder.Configuration.AddAzureKeyVault(new Uri(kv), new DefaultAzureCredential());

// Episode 16: traces, logs and metrics to Application Insights with one line.
if (!string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    builder.Services.AddOpenTelemetry().UseAzureMonitor();

builder.Services.AddStreamForgeData(builder.Configuration);
builder.Services.AddSingleton<MediaStorage>();
builder.Services.AddSingleton<Messaging>();
builder.Services.AddSingleton<VideoSearch>();
builder.Services.AddSingleton<LiveChat>();

var app = builder.Build();
await app.Services.EnsureStreamForgeDbAsync();
await app.Services.GetRequiredService<MediaStorage>().EnsureContainersAsync();
app.UseWebSockets();

// This API is internal: only the web front end (and the live server) can reach it, inside the
// Container Apps environment. The web app signs users in and passes who they are in two headers.
static (string Id, string Name) Caller(HttpRequest r) =>
    (r.Headers["X-User-Id"].ToString() is { Length: > 0 } id ? id : "anonymous",
     r.Headers["X-User-Name"].ToString() is { Length: > 0 } n ? n : "Guest");

app.MapGet("/", () => "StreamForge API");
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// ---------------- Videos ----------------
var videos = app.MapGroup("/videos");

videos.MapGet("/", async (StreamForgeDb db) =>
    (await db.Videos.Where(v => v.Status == VideoStatus.Ready).ToListAsync())
        .OrderByDescending(v => v.CreatedAt).Select(v => v.ToDto()));

videos.MapGet("/{id}", async (string id, StreamForgeDb db) =>
    await db.Videos.FindAsync(id) is { } v ? Results.Ok(v.ToDto()) : Results.NotFound());

// Episode 2: step 1 of an upload. Save the video record, hand back a 30-minute SAS URL.
videos.MapPost("/", async (CreateVideoRequest req, HttpRequest http, StreamForgeDb db, MediaStorage storage) =>
{
    if (string.IsNullOrWhiteSpace(req.Title)) return Results.BadRequest("Title is required");
    var (uid, name) = Caller(http);
    var v = new Video { Title = req.Title.Trim(), Description = req.Description?.Trim() ?? "", OwnerId = uid, OwnerName = name };
    db.Videos.Add(v);
    await db.SaveChangesAsync();
    return Results.Ok(await storage.CreateUploadTicketAsync(v.Id));
});

// Step 2: the browser finished the PUT. Check the file is really there, then start the pipeline.
videos.MapPost("/{id}/uploaded", async (string id, HttpRequest http, StreamForgeDb db, MediaStorage storage, Messaging bus) =>
{
    var v = await db.Videos.FindAsync(id);
    if (v is null) return Results.NotFound();
    if (v.OwnerId != Caller(http).Id) return Results.Forbid();
    if (!await storage.SourceExistsAsync(id)) return Results.BadRequest("Upload not found");
    v.Status = VideoStatus.Processing; v.StatusNote = "Queued";
    await db.SaveChangesAsync();
    await bus.VideoUploadedAsync(id);
    return Results.Accepted($"/videos/{id}", v.ToDto());
});

videos.MapPost("/{id}/views", async (string id, StreamForgeDb db) =>
{
    var v = await db.Videos.FindAsync(id);
    if (v is null) return Results.NotFound();
    v.Views++;                                   // fine for a demo; see Episode 7 for counters at scale
    await db.SaveChangesAsync();
    return Results.Ok(v.Views);
});

videos.MapGet("/{id}/comments", async (string id, StreamForgeDb db) =>
    (await db.Comments.Where(c => c.VideoId == id).ToListAsync())
        .OrderByDescending(c => c.CreatedAt).Take(100).Select(c => c.ToDto()));

videos.MapPost("/{id}/comments", async (string id, NewComment body, HttpRequest http, StreamForgeDb db) =>
{
    if (string.IsNullOrWhiteSpace(body.Text) || body.Text.Length > 1000) return Results.BadRequest();
    var c = new Comment { VideoId = id, Author = Caller(http).Name, Text = body.Text.Trim() };
    db.Comments.Add(c);
    await db.SaveChangesAsync();
    return Results.Ok(c.ToDto());
});

app.MapGet("/studio/videos", async (HttpRequest http, StreamForgeDb db) =>
{
    var uid = Caller(http).Id;
    return (await db.Videos.Where(v => v.OwnerId == uid).ToListAsync())
        .OrderByDescending(v => v.CreatedAt).Select(v => v.ToDto());
});

app.MapGet("/search", async (string q, StreamForgeDb db, VideoSearch search) =>
    string.IsNullOrWhiteSpace(q) ? Results.Ok(Array.Empty<SearchHit>()) : Results.Ok(await search.SearchAsync(q.Trim(), db)));

// ---------------- Live ----------------
string Playback(string id) => $"{app.Configuration["Live:PlaybackBase"]}/{id}/index.m3u8";

app.MapGet("/live", async (StreamForgeDb db) =>
    (await db.LiveChannels.Where(l => l.IsLive).ToListAsync())
        .Select(l => new LiveChannelDto(l.Id, l.Title, l.OwnerName, l.IsLive, l.StartedAt, Playback(l.Id))));

app.MapGet("/live/{id}", async (string id, StreamForgeDb db) =>
    await db.LiveChannels.FindAsync(id) is { } l
        ? Results.Ok(new LiveChannelDto(l.Id, l.Title, l.OwnerName, l.IsLive, l.StartedAt, Playback(l.Id)))
        : Results.NotFound());

// Episode 12: a creator makes a channel and gets an RTMP URL + secret stream key for OBS.
app.MapPost("/live", async (NewLiveChannel body, HttpRequest http, StreamForgeDb db) =>
{
    var (uid, name) = Caller(http);
    var l = new LiveChannel { Title = string.IsNullOrWhiteSpace(body.Title) ? "Live now" : body.Title.Trim(), OwnerId = uid, OwnerName = name };
    db.LiveChannels.Add(l);
    await db.SaveChangesAsync();
    return Results.Ok(new LiveChannelSecret(l.Id, l.Title, app.Configuration["Live:RtmpUrl"]!, $"{l.Id}?key={l.StreamKey}", Playback(l.Id)));
});

// MediaMTX calls this for every publish/read (authMethod: http). Publishing needs the right key.
app.MapPost("/live/auth", async (MediaMtxAuth a, StreamForgeDb db, ILogger<Program> log) =>
{
    if (a.Action != "publish") return Results.Ok();                 // anyone may watch
    var id = a.Path.Split('/').Last();
    var l = await db.LiveChannels.FindAsync(id);
    var key = System.Web.HttpUtility.ParseQueryString(a.Query ?? "")["key"];
    if (l is null || key != l.StreamKey) { log.LogWarning("Rejected publish to {Path}", a.Path); return Results.Unauthorized(); }
    l.IsLive = true; l.StartedAt = DateTimeOffset.UtcNow;
    await db.SaveChangesAsync();
    return Results.Ok();
});

// MediaMTX runOnNotReady hook calls this when the stream stops.
app.MapPost("/live/{id}/ended", async (string id, StreamForgeDb db) =>
{
    if (await db.LiveChannels.FindAsync(id) is { } l) { l.IsLive = false; await db.SaveChangesAsync(); }
    return Results.Ok();
});

app.MapGet("/live/{id}/chat", async (string id, HttpRequest http, LiveChat chat) =>
    Results.Ok(await chat.TicketAsync(id, Caller(http).Name, $"{http.Scheme}://{http.Host}")));

app.Map("/chat/ws", LiveChat.RelayAsync);   // local stand-in for Web PubSub

app.Run();

public record MediaMtxAuth(string User, string Password, string Ip, string Action, string Path, string Protocol, string? Id, string? Query);
