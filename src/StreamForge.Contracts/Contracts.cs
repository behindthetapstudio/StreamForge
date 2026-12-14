using System.Text.Json.Serialization;

namespace StreamForge.Contracts;

// Shared shapes used by the API, the web front end, the transcoder and the Functions pipeline.

[JsonConverter(typeof(JsonStringEnumConverter<VideoStatus>))]   // "Ready", not 2, in every JSON payload
public enum VideoStatus { Uploading, Processing, Ready, Blocked, Failed }

public record VideoDto(
    string Id, string Title, string Description, string OwnerName, VideoStatus Status,
    DateTimeOffset CreatedAt, double DurationSeconds, int Views,
    string? ThumbnailUrl, string? ManifestUrl, string? CaptionsUrl, string? StatusNote);

public record CreateVideoRequest(string Title, string Description);

/// <summary>Returned when a creator starts an upload: the video id and a short-lived SAS URL to PUT the file to.</summary>
public record UploadTicket(string VideoId, string UploadUrl, DateTimeOffset ExpiresAt);

public record CommentDto(string Id, string Author, string Text, DateTimeOffset CreatedAt);
public record NewComment(string Text);

public record LiveChannelDto(string Id, string Title, string OwnerName, bool IsLive, DateTimeOffset? StartedAt, string PlaybackUrl);

/// <summary>Only the owner ever sees the stream key.</summary>
public record LiveChannelSecret(string Id, string Title, string RtmpUrl, string StreamKey, string PlaybackUrl);
public record NewLiveChannel(string Title);

public record ChatTicket(string Url, string Group);

public record SearchHit(string VideoId, string Title, string? Snippet, double? AtSeconds);

// ---- Messages on Service Bus ----

/// <summary>queue "video-uploaded": the API says a file has arrived; the pipeline starts.</summary>
public record VideoUploaded(string VideoId);

/// <summary>queue "transcode": the pipeline asks the transcoder (a Container Apps Job) to do the heavy work.</summary>
public record TranscodeRequest(string VideoId, string SourceBlob);

/// <summary>queue "transcode-done": the transcoder reports back to the waiting orchestration.</summary>
public record TranscodeResult(string VideoId, bool Succeeded, double DurationSeconds,
                              string? ManifestPath, string? ThumbnailPath, string? AudioPath, string? Error);

public static class Queues
{
    public const string VideoUploaded = "video-uploaded";
    public const string Transcode = "transcode";
    public const string TranscodeDone = "transcode-done";
}

public static class Containers
{
    public const string Uploads = "uploads";   // private: raw files from creators
    public const string Media = "media";       // public read: HLS segments, thumbnails, captions
}
