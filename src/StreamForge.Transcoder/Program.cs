using System.Diagnostics;
using System.Globalization;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using StreamForge.Contracts;

// Episodes 3 and 4: the transcoder. It takes one uploaded video and turns it into adaptive HLS streams
// (360p + 720p), a thumbnail, and a small audio file for captions.
//
// In Azure it is a Container Apps Job: Service Bus has a message → KEDA starts one job execution →
// the job handles one message and exits. No message, no container, no cost.
// Locally (TRANSCODER_MODE=loop) it simply keeps listening.

string? Get(string k) => Environment.GetEnvironmentVariable(k) is { Length: > 0 } v ? v : null;
var loop = Get("TRANSCODER_MODE") == "loop";

var blobs = Get("Storage__BlobUrl") is { } blobUrl
    ? new BlobServiceClient(new Uri(blobUrl), new DefaultAzureCredential())
    : new BlobServiceClient(Get("ConnectionStrings__Storage") ?? "UseDevelopmentStorage=true");
await using var bus = Get("ServiceBus__Namespace") is { } ns
    ? new ServiceBusClient(ns, new DefaultAzureCredential())
    : new ServiceBusClient(Get("ConnectionStrings__ServiceBus")
        ?? "Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;");
await using var receiver = bus.CreateReceiver(Queues.Transcode);
await using var done = bus.CreateSender(Queues.TranscodeDone);

Console.WriteLine($"StreamForge transcoder started ({(loop ? "loop" : "single job")}). ffmpeg: {Tool("ffmpeg", "-version").Split('\n')[0]}");

do
{
    var msg = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(loop ? 30 : 20));
    if (msg is null) { if (!loop) Console.WriteLine("No message waiting. Exiting."); continue; }

    var req = msg.Body.ToObjectFromJson<TranscodeRequest>(new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
    Console.WriteLine($"Transcoding {req.VideoId}…");
    TranscodeResult result;
    try { result = await TranscodeAsync(req); }
    catch (Exception ex)
    {
        Console.WriteLine($"FAILED {req.VideoId}: {ex.Message}");
        result = new TranscodeResult(req.VideoId, false, 0, null, null, null, ex.Message);
    }
    await done.SendMessageAsync(new ServiceBusMessage(BinaryData.FromObjectAsJson(result)) { ContentType = "application/json" });
    await receiver.CompleteMessageAsync(msg);
    Console.WriteLine($"Done {req.VideoId}: {(result.Succeeded ? "ok" : result.Error)}");
} while (loop);

async Task<TranscodeResult> TranscodeAsync(TranscodeRequest req)
{
    var work = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sf", req.VideoId)).FullName;
    var src = Path.Combine(work, "source");
    try
    {
        await blobs.GetBlobContainerClient(Containers.Uploads).GetBlobClient(req.SourceBlob).DownloadToAsync(src);

        // 1. What did we get? Duration, height, and whether there is any sound.
        var duration = double.Parse(Tool("ffprobe", $"-v error -show_entries format=duration -of csv=p=0 \"{src}\"").Trim(), CultureInfo.InvariantCulture);
        var height = int.Parse(Tool("ffprobe", $"-v error -select_streams v:0 -show_entries stream=height -of csv=p=0 \"{src}\"").Trim());
        var hasAudio = Tool("ffprobe", $"-v error -select_streams a -show_entries stream=index -of csv=p=0 \"{src}\"").Trim().Length > 0;

        // 2. The ladder: 360p always, 720p only if the source is at least that tall. Never upscale.
        var ladder = new List<(int H, string Bitrate, string Max)> { (360, "800k", "900k") };
        if (height >= 720) ladder.Add((720, "2800k", "3000k"));

        var outDir = Directory.CreateDirectory(Path.Combine(work, "hls")).FullName;
        var n = ladder.Count;
        var split = $"[0:v]split={n}" + string.Concat(Enumerable.Range(0, n).Select(i => $"[s{i}]")) + ";"
                  + string.Join(";", ladder.Select((r, i) => $"[s{i}]scale=w=-2:h={r.H}[v{i}]"));
        var maps = string.Concat(ladder.Select((r, i) =>
            $" -map \"[v{i}]\" -c:v:{i} libx264 -b:v:{i} {r.Bitrate} -maxrate:v:{i} {r.Max} -bufsize:v:{i} {r.Max}"
            + (hasAudio ? $" -map a:0 -c:a:{i} aac -b:a:{i} 96k -ac 2" : "")));
        var streamMap = string.Join(' ', ladder.Select((_, i) => hasAudio ? $"v:{i},a:{i}" : $"v:{i}"));

        // Keyframe every 2 s (48 frames at 24 fps) so every 4-second segment starts cleanly → smooth quality switches.
        Tool("ffmpeg", $"-y -hide_banner -loglevel error -i \"{src}\" -filter_complex \"{split}\"{maps}"
            + " -preset veryfast -profile:v main -g 48 -keyint_min 48 -sc_threshold 0"
            + " -f hls -hls_time 4 -hls_playlist_type vod"
            + $" -hls_segment_filename \"{outDir}/v%v/seg_%03d.ts\" -master_pl_name master.m3u8"
            + $" -var_stream_map \"{streamMap}\" \"{outDir}/v%v/index.m3u8\"", timeoutMinutes: 30);

        // 3. A thumbnail from 3 seconds in (or the middle of very short clips).
        var at = Math.Min(3, duration / 2).ToString("0.##", CultureInfo.InvariantCulture);
        Tool("ffmpeg", $"-y -hide_banner -loglevel error -ss {at} -i \"{src}\" -frames:v 1 -vf scale=640:-2 \"{outDir}/thumb.jpg\"");

        // 4. Upload everything under media/videos/{id}/ with the right content types.
        var media = blobs.GetBlobContainerClient(Containers.Media);
        foreach (var file in Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(outDir, file).Replace('\\', '/');
            await media.GetBlobClient($"videos/{req.VideoId}/{rel}").UploadAsync(file, new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = ContentType(rel), CacheControl = "public, max-age=31536000" }
            });
        }

        // 5. Mono 16 kHz audio for the captions step (first 10 minutes keeps us inside the free tier). Stays private.
        string? audioPath = null;
        if (hasAudio)
        {
            var wav = Path.Combine(work, "audio.wav");
            Tool("ffmpeg", $"-y -hide_banner -loglevel error -i \"{src}\" -vn -ac 1 -ar 16000 -t 600 \"{wav}\"");
            audioPath = $"{req.VideoId}/audio.wav";
            await blobs.GetBlobContainerClient(Containers.Uploads).GetBlobClient(audioPath).UploadAsync(wav, overwrite: true);
        }

        return new TranscodeResult(req.VideoId, true, Math.Round(duration, 1),
            $"videos/{req.VideoId}/master.m3u8", $"videos/{req.VideoId}/thumb.jpg", audioPath, null);
    }
    finally { try { Directory.Delete(work, true); } catch { } }
}

static string ContentType(string path) => Path.GetExtension(path) switch
{
    ".m3u8" => "application/vnd.apple.mpegurl",
    ".ts" => "video/mp2t",
    ".jpg" => "image/jpeg",
    _ => "application/octet-stream"
};

static string Tool(string exe, string args, int timeoutMinutes = 5)
{
    var psi = new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true };
    using var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEndAsync();
    var stderr = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(TimeSpan.FromMinutes(timeoutMinutes))) { p.Kill(true); throw new TimeoutException($"{exe} took too long"); }
    if (p.ExitCode != 0) throw new InvalidOperationException($"{exe} failed: {stderr.Result.Trim()}");
    return stdout.Result;
}
