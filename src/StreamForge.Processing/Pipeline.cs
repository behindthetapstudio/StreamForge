using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.AI.ContentSafety;
using Azure.Core;
using Azure.Messaging.EventGrid;
using Azure.Messaging.ServiceBus;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StreamForge.Contracts;
using StreamForge.Data;

namespace StreamForge.Processing;

public record StatusUpdate(string VideoId, VideoStatus Status, string? Note);
public record CaptionsInput(string VideoId, string AudioPath);
public record CaptionsResult(string CaptionsPath, string Transcript);
public record ModerationInput(string VideoId, string? ThumbnailPath, string? Transcript);
public record ModerationVerdict(bool Blocked, string? Reason);
public record PublishInput(string VideoId, TranscodeResult Transcode, CaptionsResult? Captions);

// Episode 5: the whole life of an upload, written as ordinary C#.
// Durable Functions saves progress after every step, so a crash or a deploy resumes where it stopped,
// and the 'wait for the transcoder' step costs nothing while it waits (the function isn't running).
public class Pipeline(StreamForgeDb db, BlobServiceClient blobs, ServiceBusClient bus, IHttpClientFactory http,
                      Pipeline.Settings settings, IServiceProvider services, Microsoft.Extensions.Configuration.IConfiguration config,
                      ILogger<Pipeline> log)
{
    public record Settings(string? SpeechEndpoint, TokenCredential Credential);

    // ------------------------------------------------------------------ starters

    [Function(nameof(StartOnUpload))]
    public static Task StartOnUpload(
        [ServiceBusTrigger(Queues.VideoUploaded, Connection = "ServiceBus")] VideoUploaded msg,
        [DurableClient] DurableTaskClient client) => StartOnce(client, msg.VideoId);

    // Episode 14: Event Grid tells us the moment a file lands in the "uploads" container,
    // even if the browser closed before calling /uploaded. Same instance id → never processed twice.
    [Function(nameof(StartOnBlobCreated))]
    public static Task StartOnBlobCreated([EventGridTrigger] EventGridEvent e, [DurableClient] DurableTaskClient client)
    {
        // subject: /blobServices/default/containers/uploads/blobs/{videoId}/source
        var parts = e.Subject.Split('/');
        if (e.EventType != "Microsoft.Storage.BlobCreated" || parts.Length < 2 || parts[^1] != "source") return Task.CompletedTask;
        return StartOnce(client, parts[^2]);
    }

    private static async Task StartOnce(DurableTaskClient client, string videoId)
    {
        var existing = await client.GetInstanceAsync(videoId);
        if (existing is { RuntimeStatus: OrchestrationRuntimeStatus.Running or OrchestrationRuntimeStatus.Pending or OrchestrationRuntimeStatus.Completed })
            return;
        await client.ScheduleNewOrchestrationInstanceAsync(nameof(ProcessVideo), videoId, new StartOrchestrationOptions { InstanceId = videoId });
    }

    // The transcoder (a Container Apps Job) reports back; wake the orchestration that is waiting for it.
    [Function(nameof(OnTranscoded))]
    public static Task OnTranscoded(
        [ServiceBusTrigger(Queues.TranscodeDone, Connection = "ServiceBus")] TranscodeResult result,
        [DurableClient] DurableTaskClient client) => client.RaiseEventAsync(result.VideoId, "Transcoded", result);

    // ------------------------------------------------------------------ the orchestration

    [Function(nameof(ProcessVideo))]
    public static async Task ProcessVideo([OrchestrationTrigger] TaskOrchestrationContext ctx)
    {
        var id = ctx.GetInput<string>()!;
        var retry = TaskOptions.FromRetryPolicy(new RetryPolicy(3, TimeSpan.FromSeconds(10), 2));
        try
        {
            await ctx.CallActivityAsync(nameof(SetStatus), new StatusUpdate(id, VideoStatus.Processing, "Transcoding"));
            await ctx.CallActivityAsync(nameof(RequestTranscode), id, retry);

            TranscodeResult t;
            try { t = await ctx.WaitForExternalEvent<TranscodeResult>("Transcoded", TimeSpan.FromMinutes(45)); }
            catch (TaskCanceledException) { throw new InvalidOperationException("Transcoding timed out"); }
            if (!t.Succeeded) throw new InvalidOperationException(t.Error ?? "Transcoding failed");

            CaptionsResult? captions = null;
            if (t.AudioPath is not null)
            {
                await ctx.CallActivityAsync(nameof(SetStatus), new StatusUpdate(id, VideoStatus.Processing, "Adding captions"));
                captions = await ctx.CallActivityAsync<CaptionsResult?>(nameof(MakeCaptions), new CaptionsInput(id, t.AudioPath), retry);
            }

            await ctx.CallActivityAsync(nameof(SetStatus), new StatusUpdate(id, VideoStatus.Processing, "Safety check"));
            var verdict = await ctx.CallActivityAsync<ModerationVerdict>(nameof(Moderate), new ModerationInput(id, t.ThumbnailPath, captions?.Transcript), retry);
            if (verdict.Blocked)
            {
                await ctx.CallActivityAsync(nameof(SetStatus), new StatusUpdate(id, VideoStatus.Blocked, verdict.Reason));
                return;
            }

            await ctx.CallActivityAsync(nameof(Publish), new PublishInput(id, t, captions), retry);
            await ctx.CallActivityAsync(nameof(IndexVideo), id, retry);
        }
        catch (Exception ex)
        {
            await ctx.CallActivityAsync(nameof(SetStatus), new StatusUpdate(id, VideoStatus.Failed, ex.InnerException?.Message ?? ex.Message));
        }
    }

    // ------------------------------------------------------------------ the steps

    [Function(nameof(SetStatus))]
    public async Task SetStatus([ActivityTrigger] StatusUpdate u)
    {
        var v = await db.Videos.FindAsync(u.VideoId) ?? throw new InvalidOperationException($"Video {u.VideoId} not found");
        v.Status = u.Status; v.StatusNote = u.Note;
        await db.SaveChangesAsync();
        log.LogInformation("Video {Id}: {Status} {Note}", u.VideoId, u.Status, u.Note);
    }

    [Function(nameof(RequestTranscode))]
    public async Task RequestTranscode([ActivityTrigger] string videoId)
    {
        await using var sender = bus.CreateSender(Queues.Transcode);
        await sender.SendMessageAsync(new ServiceBusMessage(BinaryData.FromObjectAsJson(
            new TranscodeRequest(videoId, $"{videoId}/source"))) { ContentType = "application/json" });
    }

    // Episode 8: captions with Azure AI Speech fast transcription (free tier: 5 audio hours a month).
    [Function(nameof(MakeCaptions))]
    public async Task<CaptionsResult?> MakeCaptions([ActivityTrigger] CaptionsInput input)
    {
        if (string.IsNullOrEmpty(settings.SpeechEndpoint)) { log.LogInformation("Speech not configured: no captions"); return null; }

        var audio = await blobs.GetBlobContainerClient(Containers.Uploads).GetBlobClient(input.AudioPath).DownloadContentAsync();
        var token = await settings.Credential.GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), default);

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(audio.Value.Content.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "audio", "audio.wav");
        form.Add(new StringContent("""{"locales":["en-US"],"profanityFilterMode":"Masked"}"""), "definition");

        var req = new HttpRequestMessage(HttpMethod.Post,
            $"{settings.SpeechEndpoint.TrimEnd('/')}/speechtotext/transcriptions:transcribe?api-version=2024-11-15") { Content = form };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        using var res = await http.CreateClient("speech").SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Speech {(int)res.StatusCode}: {body}");

        using var json = JsonDocument.Parse(body);
        var vtt = new StringBuilder("WEBVTT\n\n");
        var transcript = new StringBuilder();
        foreach (var p in json.RootElement.GetProperty("phrases").EnumerateArray())
        {
            var start = p.GetProperty("offsetMilliseconds").GetInt64();
            var end = start + p.GetProperty("durationMilliseconds").GetInt64();
            var text = p.GetProperty("text").GetString() ?? "";
            vtt.Append($"{Ts(start)} --> {Ts(end)}\n{text}\n\n");
            transcript.Append(text).Append(' ');
        }

        var path = $"videos/{input.VideoId}/captions.vtt";
        await blobs.GetBlobContainerClient(Containers.Media).GetBlobClient(path).UploadAsync(
            BinaryData.FromString(vtt.ToString()), new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = "text/vtt" } });
        return new CaptionsResult(path, transcript.ToString().Trim());

        static string Ts(long ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\.fff");
    }

    // Episode 9: Azure AI Content Safety checks the thumbnail and every word (free tier: 5,000 calls a month).
    [Function(nameof(Moderate))]
    public async Task<ModerationVerdict> Moderate([ActivityTrigger] ModerationInput input)
    {
        var safety = services.GetService<ContentSafetyClient>();
        if (safety is null) return new ModerationVerdict(false, null);
        var v = await db.Videos.FindAsync(input.VideoId);

        if (input.ThumbnailPath is not null)
        {
            var img = await blobs.GetBlobContainerClient(Containers.Media).GetBlobClient(input.ThumbnailPath).DownloadContentAsync();
            var r = await safety.AnalyzeImageAsync(new AnalyzeImageOptions(new ContentSafetyImageData(img.Value.Content)));
            var worst = r.Value.CategoriesAnalysis.MaxBy(c => c.Severity ?? 0);
            if (worst?.Severity >= 4) return new ModerationVerdict(true, $"Thumbnail: {worst.Category} (severity {worst.Severity})");
        }

        var text = $"{v?.Title}\n{v?.Description}\n{input.Transcript}";
        if (text.Length > 10_000) text = text[..10_000];     // the API's limit per call
        if (!string.IsNullOrWhiteSpace(text))
        {
            var r = await safety.AnalyzeTextAsync(new Azure.AI.ContentSafety.AnalyzeTextOptions(text));
            var worst = r.Value.CategoriesAnalysis.MaxBy(c => c.Severity ?? 0);
            if (worst?.Severity >= 4) return new ModerationVerdict(true, $"Text: {worst.Category} (severity {worst.Severity})");
        }
        return new ModerationVerdict(false, null);
    }

    [Function(nameof(Publish))]
    public async Task Publish([ActivityTrigger] PublishInput input)
    {
        // Media:PublicBaseUrl lets viewers fetch media from somewhere else: a CDN in production, the web app's relay in Codespaces.
        var media = (config["Media:PublicBaseUrl"] ?? blobs.GetBlobContainerClient(Containers.Media).Uri.ToString()).TrimEnd('/');
        var v = await db.Videos.FindAsync(input.VideoId) ?? throw new InvalidOperationException("Video vanished");
        v.ManifestUrl = $"{media}/{input.Transcode.ManifestPath}";
        v.ThumbnailUrl = input.Transcode.ThumbnailPath is { } th ? $"{media}/{th}" : null;
        v.CaptionsUrl = input.Captions is { } c ? $"{media}/{c.CaptionsPath}" : null;
        v.Transcript = input.Captions?.Transcript;
        v.DurationSeconds = input.Transcode.DurationSeconds;
        v.Status = VideoStatus.Ready; v.StatusNote = null;
        await db.SaveChangesAsync();
    }

    // Episode 11: put the video (and its transcript) into the Azure AI Search index.
    [Function(nameof(IndexVideo))]
    public async Task IndexVideo([ActivityTrigger] string videoId)
    {
        var indexes = services.GetService<SearchIndexClient>();
        if (indexes is null) return;
        var v = await db.Videos.FindAsync(videoId);
        if (v is null) return;

        try { await indexes.GetIndexAsync("videos"); }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            await indexes.CreateIndexAsync(new SearchIndex("videos", [
                new SimpleField("id", SearchFieldDataType.String) { IsKey = true },
                new SearchableField("title") { AnalyzerName = LexicalAnalyzerName.EnMicrosoft },
                new SearchableField("description") { AnalyzerName = LexicalAnalyzerName.EnMicrosoft },
                new SearchableField("transcript") { AnalyzerName = LexicalAnalyzerName.EnMicrosoft },
                new SimpleField("ownerName", SearchFieldDataType.String) { IsFilterable = true },
            ]));
        }
        await indexes.GetSearchClient("videos").MergeOrUploadDocumentsAsync([new
        {
            id = v.Id, title = v.Title, description = v.Description, transcript = v.Transcript ?? "", ownerName = v.OwnerName
        }]);
    }
}
