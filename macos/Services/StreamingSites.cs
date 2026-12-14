using System;
using System.Linq;
using System.Xml.Linq;
using Avalonia.Controls;

namespace GlassScreenMac.Services;

internal static class StreamingSites
{
    private static readonly string[] PrimeDomains =
    [
        "primevideo.com", "amazon.com", "amazon.co.uk", "amazon.de", "amazon.co.jp",
        "amazon.ca", "amazon.fr", "amazon.it", "amazon.es", "amazon.com.au",
        "amazon.in", "amazon.com.br", "amazon.com.mx"
    ];

    internal static string? Provider(string host)
    {
        return IsDomain(host, "netflix.com") ? "Netflix"
            : Array.Exists(PrimeDomains, domain => IsDomain(host, domain)) ? "Prime Video"
            : IsDomain(host, "disneyplus.com") ? "Disney+"
            : null;
    }

    private static bool IsDomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private static readonly Lazy<string?> SafariAgent = new(ReadSafariAgent);

    private static string? ReadSafariAgent()
    {
        try
        {
            var plist = XDocument.Load("/Applications/Safari.app/Contents/Info.plist");
            var version = plist.Descendants("key")
                .FirstOrDefault(key => key.Value == "CFBundleShortVersionString")?
                .ElementsAfterSelf().FirstOrDefault()?.Value;
            if (Version.TryParse(version, out var parsed))
                return "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 " +
                    $"(KHTML, like Gecko) Version/{parsed.Major}.{parsed.Minor} Safari/605.1.15";
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            // Keep the WebKit default if Safari metadata is inaccessible.
        }
        return null;
    }

    internal static void Navigate(NativeWebView view, Uri uri)
    {
        // Select the Safari player before the initial HTTP request.
        if (OperatingSystem.IsMacOS())
            view.UserAgent = uri.Scheme == "https" && Provider(uri.IdnHost) != null
                ? SafariAgent.Value : null;
        view.Navigate(uri);
    }
}
