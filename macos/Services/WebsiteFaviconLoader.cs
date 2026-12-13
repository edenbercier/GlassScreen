using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;

namespace GlassScreenMac.Services;

internal static class WebsiteFaviconLoader
{
    private const int MaxDownloadBytes = 256 * 1024;
    private const int MaxImageDimension = 512;
    private const int MaxRedirects = 3;
    private const int CacheCapacity = 96;

    internal const string ReadCandidatesScript = """
        JSON.stringify({
            Page: location.href,
            Icons: Array.from(document.querySelectorAll('link[rel~="icon" i][href]'))
                .filter(link => !link.media || matchMedia(link.media).matches)
                .slice(-6).reverse().map(link => link.href).filter(url => url.length <= 2048)
        })
        """;

    private sealed record Candidates(string Page, string[] Icons);

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false
    });

    private static readonly SemaphoreSlim DownloadSlots = new(4);
    private static readonly Dictionary<Uri, byte[]> Cache = new();
    private static readonly Queue<Uri> CacheOrder = new();

    internal static async Task<byte[]?> LoadAsync(
        Uri page, string? metadata, CancellationToken cancellationToken)
    {
        Candidates? candidates = null;
        if (metadata is { Length: <= 16384 })
        {
            try
            {
                candidates = JsonSerializer.Deserialize<Candidates>(metadata);
            }
            catch (JsonException)
            {
                // The origin fallback is still available when page metadata is malformed.
            }

            if (candidates != null && (!TryHttpUri(candidates.Page, out var document) ||
                document.AbsoluteUri != page.AbsoluteUri))
            {
                return null;
            }
        }

        var urls = new HashSet<Uri>();
        foreach (string candidate in candidates?.Icons ?? [])
        {
            if (TryHttpUri(candidate, out var uri) && urls.Add(uri))
            {
                var icon = await TryLoadAsync(uri, cancellationToken).ConfigureAwait(false);
                if (icon != null)
                    return icon;
            }
        }

        var fallback = new Uri(page, "/favicon.ico");
        return urls.Add(fallback) && TryHttpUri(fallback.AbsoluteUri, out _)
            ? await TryLoadAsync(fallback, cancellationToken).ConfigureAwait(false)
            : null;
    }

    private static async Task<byte[]?> TryLoadAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            await DownloadSlots.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                lock (Cache)
                {
                    if (Cache.TryGetValue(uri, out var cached))
                        return cached;
                }

                var bytes = await DownloadAsync(uri, timeout.Token).ConfigureAwait(false);
                if (bytes == null)
                    return null;

                var icon = await Task.Run(() => DecodeThumbnail(bytes), timeout.Token)
                    .ConfigureAwait(false);
                if (icon == null)
                    return null;

                lock (Cache)
                {
                    if (Cache.TryAdd(uri, icon))
                    {
                        CacheOrder.Enqueue(uri);
                        if (CacheOrder.Count > CacheCapacity)
                            Cache.Remove(CacheOrder.Dequeue());
                    }
                }

                return icon;
            }
            finally
            {
                DownloadSlots.Release();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> DownloadAsync(Uri uri, CancellationToken cancellationToken)
    {
        for (int redirects = 0; redirects <= MaxRedirects; redirects++)
        {
            using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } location ||
                    !Uri.TryCreate(uri, location, out var resolved) ||
                    !TryHttpUri(resolved.AbsoluteUri, out uri))
                {
                    return null;
                }

                continue;
            }

            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxDownloadBytes)
                return null;

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var data = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                if (data.Length + count > MaxDownloadBytes)
                    return null;

                data.Write(buffer, 0, count);
            }

            return data.ToArray();
        }

        return null;
    }

    private static bool TryHttpUri(string? value, out Uri uri)
    {
        if (value is { Length: <= 2048 } &&
            Uri.TryCreate(value, UriKind.Absolute, out var candidate) &&
            candidate.Scheme is "http" or "https" && candidate.Host.Length > 0 &&
            candidate.UserInfo.Length == 0)
        {
            uri = candidate;
            return true;
        }

        uri = null!;
        return false;
    }

    private static byte[]? DecodeThumbnail(byte[] encoded)
    {
        using var stream = new MemoryStream(encoded, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec == null || codec.Info.Width is <= 0 or > MaxImageDimension ||
            codec.Info.Height is <= 0 or > MaxImageDimension ||
            codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Ico
                or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp or SKEncodedImageFormat.Gif))
        {
            return null;
        }

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height,
            SKColorType.Rgba8888, SKAlphaType.Premul);
        using var decoded = new SKBitmap(info);
        if (codec.GetPixels(info, decoded.GetPixels()) != SKCodecResult.Success)
            return null;

        float scale = 32f / Math.Max(info.Width, info.Height);
        using var thumbnail = decoded.Resize(
            new SKImageInfo(Math.Max(1, (int)(info.Width * scale)),
                Math.Max(1, (int)(info.Height * scale)), info.ColorType, info.AlphaType),
            new SKSamplingOptions(SKFilterMode.Linear));
        using var png = thumbnail?.Encode(SKEncodedImageFormat.Png, 100);
        return png?.ToArray();
    }
}
