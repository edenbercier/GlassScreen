using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace GlassScreenMac.Services;

internal sealed class BrowserHistoryRecorder : IDisposable
{
    private readonly NativeWebView _webView;
    private readonly BrowserHistoryStore _store;
    private readonly Uri _internalPlayerOrigin;
    private readonly Action _visitsChanged;
    private string? _lastCompletedUrl;
    private string? _reloadUrl;
    private long _reloadRequestedAt;
    private bool _reloadStarted;
    private int _navigationVersion;
    private bool _disposed;

    public BrowserHistoryRecorder(NativeWebView webView, BrowserHistoryStore store,
        Uri internalPlayerOrigin, Action visitsChanged)
    {
        _webView = webView;
        _store = store;
        _internalPlayerOrigin = internalPlayerOrigin;
        _visitsChanged = visitsChanged;
        webView.NavigationStarted += OnNavigationStarted;
        webView.NavigationCompleted += OnNavigationCompleted;
    }

    public void Dispose()
    {
        _disposed = true;
        _webView.NavigationStarted -= OnNavigationStarted;
        _webView.NavigationCompleted -= OnNavigationCompleted;
    }

    public bool Refresh()
    {
        // Suppress a reload only if this exact document already has a recorded visit.
        _reloadUrl = _webView.Source is { IsAbsoluteUri: true } source &&
            source.AbsoluteUri == _lastCompletedUrl ? _lastCompletedUrl : null;
        _reloadRequestedAt = Stopwatch.GetTimestamp();
        _reloadStarted = false;

        bool accepted = _webView.Refresh();
        if (!accepted)
            _reloadUrl = null;

        return accepted;
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (_reloadStarted || !MatchesPendingReload(e.Request))
            _reloadUrl = null;

        _reloadStarted = _reloadUrl != null;
        _navigationVersion++;
        _lastCompletedUrl = null;
    }

    private bool MatchesPendingReload(Uri? uri) =>
        _reloadUrl != null &&
        uri is { IsAbsoluteUri: true } &&
        uri.AbsoluteUri == _reloadUrl &&
        Stopwatch.GetElapsedTime(_reloadRequestedAt) < TimeSpan.FromMinutes(1);

    private async void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        bool isReload = _reloadStarted && MatchesPendingReload(e.Request);
        _reloadUrl = null;
        _reloadStarted = false;

        if (_disposed || !e.IsSuccess || e.Request is not { IsAbsoluteUri: true } uri ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.GetLeftPart(UriPartial.Authority) == _internalPlayerOrigin.GetLeftPart(UriPartial.Authority))
        {
            return;
        }

        string url = uri.AbsoluteUri;
        if (_lastCompletedUrl == url)
            return;

        _lastCompletedUrl = url;
        if (isReload)
            return;

        int version = ++_navigationVersion;
        var visitedAt = DateTimeOffset.UtcNow;
        try
        {
            // Insert before awaiting WebKit so clearing history orders after this visit.
            var record = _store.RecordAsync(url, uri.Host, visitedAt);
            var titleLookup = TryReadTitleAsync(url, version);
            long id = await record;
            string? title = await titleLookup;

            if (!_disposed && title != null && title != uri.Host)
            {
                // An update by ID cannot bring back a deleted visit.
                await _store.UpdateTitleAsync(id, title);
            }

            if (!_disposed)
                _visitsChanged();
        }
        catch (Exception)
        {
            // Storage failures must not interrupt website navigation or log visit data.
            System.Diagnostics.Trace.TraceWarning("GlassScreen could not save a browser history visit.");
        }
    }

    private async Task<string?> TryReadTitleAsync(string url, int version)
    {
        try
        {
            string? result = await _webView.InvokeScript("JSON.stringify([location.href, document.title])");
            if (_disposed || version != _navigationVersion || result == null)
                return null;

            var document = JsonSerializer.Deserialize<string[]>(result);
            if (document is not { Length: 2 } ||
                !Uri.TryCreate(document[0], UriKind.Absolute, out var current) ||
                current.AbsoluteUri != url)
            {
                return null;
            }

            var title = document[1]?.Trim();
            return string.IsNullOrEmpty(title) ? null : title;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
