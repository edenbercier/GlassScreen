using System;

namespace GlassScreenMac.Models;

internal sealed record BrowserVisit(long Id, string Title, string Url, DateTimeOffset VisitedAt);
