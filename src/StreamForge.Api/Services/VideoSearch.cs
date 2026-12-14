using Azure;
using Azure.Identity;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;
using Microsoft.EntityFrameworkCore;
using StreamForge.Contracts;
using StreamForge.Data;

namespace StreamForge.Api.Services;

// Episode 11: search titles, descriptions AND what was said in the video (the captions).
// Azure AI Search (free tier) when configured, a simple database query otherwise.
public class VideoSearch(IConfiguration config, ILogger<VideoSearch> log)
{
    private readonly SearchClient? _search = string.IsNullOrEmpty(config["Search:Endpoint"]) ? null
        : new SearchClient(new Uri(config["Search:Endpoint"]!), "videos", new DefaultAzureCredential());

    public async Task<List<SearchHit>> SearchAsync(string q, StreamForgeDb db)
    {
        if (_search is not null)
        {
            try
            {
                var options = new SearchOptions { Size = 20, QueryType = SearchQueryType.Full, SearchMode = SearchMode.Any };
                options.HighlightFields.Add("transcript");
                options.Select.Add("id"); options.Select.Add("title");
                // "~1" on each word = fuzzy: forgives one typo per word.
                var fuzzy = string.Join(' ', q.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w + "~1"));
                Response<SearchResults<SearchDocument>> r = await _search.SearchAsync<SearchDocument>(fuzzy, options);
                var hits = new List<SearchHit>();
                await foreach (var d in r.Value.GetResultsAsync())
                {
                    var snippet = d.Highlights is not null && d.Highlights.TryGetValue("transcript", out var hl) ? hl.FirstOrDefault() : null;
                    hits.Add(new SearchHit(d.Document["id"].ToString()!, d.Document["title"].ToString()!, snippet, null));
                }
                return hits;
            }
            catch (RequestFailedException ex) { log.LogWarning(ex, "AI Search failed, falling back to the database"); }
        }

        var lower = q.ToLowerInvariant();
        var ready = await db.Videos.Where(v => v.Status == VideoStatus.Ready).ToListAsync();
        return ready.Where(v => v.Title.Contains(lower, StringComparison.OrdinalIgnoreCase)
                             || v.Description.Contains(lower, StringComparison.OrdinalIgnoreCase)
                             || (v.Transcript ?? "").Contains(lower, StringComparison.OrdinalIgnoreCase))
                    .Select(v => new SearchHit(v.Id, v.Title, Snip(v.Transcript, lower), null)).Take(20).ToList();
    }

    private static string? Snip(string? text, string word)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var i = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var start = Math.Max(0, i - 40);
        return "…" + text.Substring(start, Math.Min(100, text.Length - start)) + "…";
    }
}
