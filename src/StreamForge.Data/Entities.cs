using StreamForge.Contracts;

namespace StreamForge.Data;

public class Video
{
    public string Id { get; set; } = NewId();
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string OwnerId { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public VideoStatus Status { get; set; } = VideoStatus.Uploading;
    public string? StatusNote { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public double DurationSeconds { get; set; }
    public int Views { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? ManifestUrl { get; set; }
    public string? CaptionsUrl { get; set; }
    public string? Transcript { get; set; }

    public VideoDto ToDto() => new(Id, Title, Description, OwnerName, Status, CreatedAt, DurationSeconds, Views,
                                   ThumbnailUrl, ManifestUrl, CaptionsUrl, StatusNote);

    /// <summary>Short, URL-friendly ids like "3fa9c01b7e" (10 hex chars).</summary>
    public static string NewId() => Convert.ToHexString(Guid.NewGuid().ToByteArray())[..10].ToLowerInvariant();
}

public class Comment
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n");
    public string VideoId { get; set; } = "";
    public string Author { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public CommentDto ToDto() => new(Id, Author, Text, CreatedAt);
}

public class LiveChannel
{
    public string Id { get; set; } = Video.NewId();
    public string Title { get; set; } = "";
    public string OwnerId { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public string StreamKey { get; set; } = "sk_" + Guid.NewGuid().ToString("n");
    public bool IsLive { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
}
