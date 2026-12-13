#if DEBUG
using System;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Platform;

namespace GlassScreenMac.Services;

internal sealed class MacMediaDiagnostics : IDisposable
{
    private static readonly string[] PrimeDomains =
    [
        "primevideo.com", "amazon.com", "amazon.co.uk", "amazon.de", "amazon.co.jp",
        "amazon.ca", "amazon.fr", "amazon.it", "amazon.es", "amazon.com.au",
        "amazon.in", "amazon.com.br", "amazon.com.mx"
    ];

    // Only fixed categories and bounded numeric values may enter the output.
    private static readonly Regex AllowedReport = new(
        @"\A(?:page secure=[01] cookies=[01] eme=[01] mse=[01] safariToken=[01] webkitToken=[01] frames=[01]|codec (?:h264|hevc|vp9|av1|aac|hls) element=[012] mse=[01]|fairplay (?:skd|sinf) (?:available|unavailable|unsupported|denied|other)|video id=(?:[1-9]|1[0-6]) (?:initial|sample|loadstart|loadedmetadata|play|playing|waiting|stalled|encrypted|waitingforkey|abort|error) ready=[0-4] network=[0-3] error=[0-4] keys=[01] paused=[01] muted=[01] visible=[01] source=(?:none|blob|url|object) duration=(?:unknown|short|medium|long|live)|interaction click|page rejection=(?:NotAllowedError|NotSupportedError|AbortError|SecurityError|InvalidStateError|OperationError|NetworkError|QuotaExceededError))\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly NativeWebView _view;
    private readonly Func<string> _windowState;
    private string? _provider;
    private string? _prefix;
    private int _reportCount;

    private MacMediaDiagnostics(NativeWebView view, Func<string> windowState)
    {
        _view = view;
        _windowState = windowState;
        view.AdapterCreated += OnAdapterCreated;
        view.NavigationCompleted += OnNavigationCompleted;
        view.WebMessageReceived += OnWebMessageReceived;
    }

    public static MacMediaDiagnostics? Attach(NativeWebView view, Func<string> windowState) =>
        OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("GLASS_SCREEN_MEDIA_DIAGNOSTICS") == "1"
            ? new MacMediaDiagnostics(view, windowState)
            : null;

    public void Dispose()
    {
        _prefix = null;
        _view.AdapterCreated -= OnAdapterCreated;
        _view.NavigationCompleted -= OnNavigationCompleted;
        _view.WebMessageReceived -= OnWebMessageReceived;
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        if (e.TryGetPlatformHandle() is not IAppleWKWebViewPlatformHandle { WKWebView: var view } ||
            view == IntPtr.Zero)
        {
            Log("No WKWebView handle");
            return;
        }

        if (OperatingSystem.IsMacOSVersionAtLeast(13, 3))
            SendBool(view, Selector("setInspectable:"), true);

        var configuration = SendPointer(view, Selector("configuration"));
        var dataStore = SendPointer(configuration, Selector("websiteDataStore"));
        bool persistent = GetBool(dataStore, Selector("isPersistent"));
        string? customUserAgent = ReadString(view, "customUserAgent");
        string? applicationName = ReadString(configuration, "applicationNameForUserAgent");
        nuint gestureMask = GetUnsigned(configuration, Selector("mediaTypesRequiringUserActionForPlayback"));

        Log($"macOS={Environment.OSVersion.Version} process={RuntimeInformation.ProcessArchitecture} " +
            $"os={RuntimeInformation.OSArchitecture} persistent={persistent} " +
            $"customUA={DescribeValue(customUserAgent)} appNameForUA={DescribeValue(applicationName)} " +
            $"gestureMask={gestureMask} inspector={OperatingSystem.IsMacOSVersionAtLeast(13, 3)}");
        if (!string.IsNullOrEmpty(customUserAgent))
            Log($"native custom UA={FormatUserAgent(customUserAgent)}");
    }

    private async void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        _prefix = null;
        _provider = null;
        if (!e.IsSuccess || e.Request is not { IsAbsoluteUri: true, Scheme: "https" } request)
            return;

        string host = request.IdnHost;
        string? provider = IsDomain(host, "netflix.com") ? "Netflix"
            : Array.Exists(PrimeDomains, domain => IsDomain(host, domain)) ? "Prime Video"
            : null;
        if (provider == null)
            return;

        _provider = provider;
        string prefix = "glassscreen-media:" + Guid.NewGuid().ToString("N") + ":";
        _prefix = prefix;
        _reportCount = 0;

        try
        {
            string? effectiveUserAgent = await _view.InvokeScript(
                "(() => { const expectedHost = " + JsonSerializer.Serialize(host) +
                "; const messagePrefix = " + JsonSerializer.Serialize(prefix) + ";\n" + Script + "\n})();");
            if (_prefix == prefix && effectiveUserAgent != null)
                Log($"{provider} effective UA={FormatUserAgent(effectiveUserAgent)}");
        }
        catch (Exception)
        {
            if (_prefix == prefix)
                Log("Media probe unavailable for this document");
        }
    }

    private void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        if (_prefix == null || _reportCount >= 80 || e.Body is not { Length: <= 240 } body ||
            !body.StartsWith(_prefix, StringComparison.Ordinal))
            return;

        string report = body[_prefix.Length..];
        if (!AllowedReport.IsMatch(report))
            return;

        _reportCount++;
        Log($"{_provider} {report} {_windowState()}");
    }

    private static string? ReadString(IntPtr receiver, string property)
    {
        var value = SendPointer(receiver, Selector(property));
        return value == IntPtr.Zero
            ? null
            : Marshal.PtrToStringUTF8(SendPointer(value, Selector("UTF8String")));
    }

    private static string DescribeValue(string? value) =>
        value == null ? "nil" : value.Length == 0 ? "empty" : "set";

    // Keep identity diagnostics single-line and bounded.
    private static string FormatUserAgent(string value) =>
        value.Length <= 512 ? JsonSerializer.Serialize(value) : "<oversized>";

    private static bool IsDomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private static void Log(string message) => Console.WriteLine($"[Media diagnostics] {message}");

    private const string Script = """
        if (location.hostname !== expectedHost || typeof window.invokeCSharpAction !== 'function') return;

        const seen = new Set();
        const send = (report) => {
            if (seen.size >= 80 || seen.has(report)) return;
            seen.add(report);
            window.invokeCSharpAction(messagePrefix + report);
        };
        const bit = (value) => value ? 1 : 0;
        const eme = typeof navigator.requestMediaKeySystemAccess === 'function';
        const mse = typeof MediaSource !== 'undefined';
        const ua = navigator.userAgent;
        send(`page secure=${bit(isSecureContext)} cookies=${bit(navigator.cookieEnabled)} eme=${bit(eme)} mse=${bit(mse)} safariToken=${bit(ua.includes('Safari/'))} webkitToken=${bit(ua.includes('AppleWebKit/'))} frames=${bit(window.frames.length > 0)}`);

        const sample = document.createElement('video');
        for (const [name, mime] of [
            ['h264', 'video/mp4; codecs="avc1.42E01E"'],
            ['hevc', 'video/mp4; codecs="hvc1.1.6.L93.B0"'],
            ['vp9', 'video/webm; codecs="vp09.00.10.08"'],
            ['av1', 'video/mp4; codecs="av01.0.01M.08"'],
            ['aac', 'audio/mp4; codecs="mp4a.40.2"'],
            ['hls', 'application/vnd.apple.mpegurl']
        ]) {
            const support = sample.canPlayType(mime);
            send(`codec ${name} element=${support === 'probably' ? 2 : support === 'maybe' ? 1 : 0} mse=${bit(mse && MediaSource.isTypeSupported(mime))}`);
        }

        const ids = new WeakMap();
        let nextId = 0;
        const reportVideo = (kind, video) => {
            if (!ids.has(video)) {
                if (nextId >= 16) return;
                ids.set(video, ++nextId);
            }
            const bounds = video.getBoundingClientRect();
            const style = getComputedStyle(video);
            const visible = bounds.width > 0 && bounds.height > 0 &&
                bounds.bottom > 0 && bounds.right > 0 &&
                bounds.top < innerHeight && bounds.left < innerWidth &&
                style.visibility === 'visible' && style.opacity !== '0';
            const source = video.srcObject ? 'object'
                : !video.currentSrc ? 'none' : video.currentSrc.startsWith('blob:') ? 'blob' : 'url';
            const duration = video.duration === Infinity ? 'live' : !Number.isFinite(video.duration) ? 'unknown'
                : video.duration <= 180 ? 'short' : video.duration <= 900 ? 'medium' : 'long';
            send(`video id=${ids.get(video)} ${kind} ready=${video.readyState} network=${video.networkState} error=${video.error?.code ?? 0} keys=${bit(video.mediaKeys)} paused=${bit(video.paused)} muted=${bit(video.muted)} visible=${bit(visible)} source=${source} duration=${duration}`);
        };

        for (const kind of ['loadstart', 'loadedmetadata', 'play', 'playing', 'waiting', 'stalled',
                            'encrypted', 'waitingforkey', 'abort', 'error']) {
            document.addEventListener(kind, (e) => {
                if (e.target instanceof HTMLVideoElement) reportVideo(kind, e.target);
            }, true);
        }

        const sampleVideos = (kind) => {
            for (const video of document.querySelectorAll('video')) reportVideo(kind, video);
        };
        sampleVideos('initial');

        let sampleTimer;
        document.addEventListener('click', (event) => {
            if (!event.isTrusted) return;
            send('interaction click');
            clearTimeout(sampleTimer);
            sampleTimer = setTimeout(() => sampleVideos('sample'), 1500);
        }, true);

        window.addEventListener('unhandledrejection', (event) => {
            const name = event.reason?.name;
            if (['NotAllowedError', 'NotSupportedError', 'AbortError', 'SecurityError',
                 'InvalidStateError', 'OperationError', 'NetworkError', 'QuotaExceededError'].includes(name))
                send(`page rejection=${name}`);
        });

        const probeFairPlay = async (initDataType) => {
            let result = 'unavailable';
            if (eme) {
                try {
                    await navigator.requestMediaKeySystemAccess('com.apple.fps', [{
                        initDataTypes: [initDataType],
                        sessionTypes: ['temporary'],
                        videoCapabilities: [{ contentType: 'video/mp4; codecs="avc1.42E01E"' }]
                    }]);
                    result = 'available';
                } catch (error) {
                    result = error.name === 'NotSupportedError' ? 'unsupported'
                        : ['NotAllowedError', 'SecurityError'].includes(error.name) ? 'denied'
                        : 'other';
                }
            }
            send(`fairplay ${initDataType} ${result}`);
        };
        void probeFairPlay('skd');
        void probeFairPlay('sinf');
        return ua;
        """;

    private const string ObjectiveC = "/usr/lib/libobjc.A.dylib";

    [DllImport(ObjectiveC, EntryPoint = "sel_registerName")]
    private static extern IntPtr Selector(string name);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendPointer(IntPtr receiver, IntPtr selector);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern nuint GetUnsigned(IntPtr receiver, IntPtr selector);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool GetBool(IntPtr receiver, IntPtr selector);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern void SendBool(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.I1)] bool value);
}
#endif
