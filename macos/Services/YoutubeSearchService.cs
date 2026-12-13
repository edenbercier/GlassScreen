
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace GlassScreenMac.Services;

public sealed class YouTubeSearchService
{
    private static readonly HttpClient HttpClient = new();

    private readonly string _apiKey;

    public YouTubeSearchService(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException(
                "YouTube API key is required.",
                nameof(apiKey));
        }

        _apiKey = apiKey;
    }

    // Existing video search, now with better thumbnails.
    public Task<IReadOnlyList<YouTubeVideo>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        return SearchVideosAsync(
            query,
            channelId: null,
            cancellationToken);
    }

    // Find videos belonging to a specific channel.
    public Task<IReadOnlyList<YouTubeVideo>> SearchChannelVideosAsync(
        string channelId,
        CancellationToken cancellationToken = default)
    {
        return SearchVideosAsync(
            query: null,
            channelId: channelId,
            cancellationToken: cancellationToken);
    }

    private async Task<IReadOnlyList<YouTubeVideo>> SearchVideosAsync(
        string? query,
        string? channelId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query) &&
            string.IsNullOrWhiteSpace(channelId))
        {
            return Array.Empty<YouTubeVideo>();
        }

        string url =
            "https://www.googleapis.com/youtube/v3/search" +
            "?part=snippet" +
            "&type=video" +
            "&videoEmbeddable=true" +
            "&videoSyndicated=true" +
            "&maxResults=20";

        if (!string.IsNullOrWhiteSpace(query))
        {
            url += "&q=" +
                Uri.EscapeDataString(query);
        }

        if (!string.IsNullOrWhiteSpace(channelId))
        {
            url += "&channelId=" +
                Uri.EscapeDataString(channelId);

            url += "&order=date";
        }

        url += "&key=" +
            Uri.EscapeDataString(_apiKey);

        using var response = await HttpClient.GetAsync(
            url,
            cancellationToken);

        response.EnsureSuccessStatusCode();

        var result = await response.Content
            .ReadFromJsonAsync<YouTubeSearchResponse>(
                cancellationToken: cancellationToken);

        var videos = new List<YouTubeVideo>();

        if (result?.Items == null)
            return videos;

        foreach (var item in result.Items)
        {
            if (string.IsNullOrWhiteSpace(
                    item.Id?.VideoId))
            {
                continue;
            }

            videos.Add(new YouTubeVideo(
                item.Id.VideoId,
                item.Snippet?.Title ?? "Untitled",
                item.Snippet?.ChannelTitle ?? "",
                GetThumbnail(item.Snippet)));
        }

        return videos;
    }

    // Find YouTube creators and channels.
    public async Task<IReadOnlyList<YouTubeChannel>> SearchChannelsAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<YouTubeChannel>();

        string url =
            "https://www.googleapis.com/youtube/v3/search" +
            "?part=snippet" +
            "&type=channel" +
            "&maxResults=20" +
            "&q=" + Uri.EscapeDataString(query) +
            "&key=" + Uri.EscapeDataString(_apiKey);

        using var response = await HttpClient.GetAsync(
            url,
            cancellationToken);

        response.EnsureSuccessStatusCode();

        var result = await response.Content
            .ReadFromJsonAsync<YouTubeSearchResponse>(
                cancellationToken: cancellationToken);

        var channels = new List<YouTubeChannel>();

        if (result?.Items == null)
            return channels;

        foreach (var item in result.Items)
        {
            if (string.IsNullOrWhiteSpace(
                    item.Id?.ChannelId))
            {
                continue;
            }

            channels.Add(new YouTubeChannel(
                item.Id.ChannelId,
                item.Snippet?.Title ?? "Untitled channel",
                item.Snippet?.Description ?? "",
                GetThumbnail(item.Snippet)));
        }

        return channels;
    }

    private static string GetThumbnail(YouTubeSnippet? snippet)
    {
        return snippet?.Thumbnails?.High?.Url
            ?? snippet?.Thumbnails?.Medium?.Url
            ?? snippet?.Thumbnails?.Default?.Url
            ?? "";
    }

    private sealed class YouTubeSearchResponse
    {
        [JsonPropertyName("items")]
        public List<YouTubeSearchItem>? Items { get; set; }
    }

    private sealed class YouTubeSearchItem
    {
        [JsonPropertyName("id")]
        public YouTubeSearchId? Id { get; set; }

        [JsonPropertyName("snippet")]
        public YouTubeSnippet? Snippet { get; set; }
    }

    private sealed class YouTubeSearchId
    {
        [JsonPropertyName("videoId")]
        public string? VideoId { get; set; }

        [JsonPropertyName("channelId")]
        public string? ChannelId { get; set; }
    }

    private sealed class YouTubeSnippet
    {
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("channelTitle")]
        public string? ChannelTitle { get; set; }

        [JsonPropertyName("thumbnails")]
        public YouTubeThumbnails? Thumbnails { get; set; }
    }

    private sealed class YouTubeThumbnails
    {
        [JsonPropertyName("default")]
        public YouTubeThumbnail? Default { get; set; }

        [JsonPropertyName("medium")]
        public YouTubeThumbnail? Medium { get; set; }

        [JsonPropertyName("high")]
        public YouTubeThumbnail? High { get; set; }
    }

    private sealed class YouTubeThumbnail
    {
        [JsonPropertyName("url")]
        public string? Url { get; set; }
    }
}

public sealed record YouTubeVideo(
    string VideoId,
    string Title,
    string ChannelTitle,
    string ThumbnailUrl);

public sealed record YouTubeChannel(
    string ChannelId,
    string Title,
    string Description,
    string ThumbnailUrl);
