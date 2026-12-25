using System;
using System.Net.Http;
using System.Runtime.CompilerServices;

namespace Octri.Internal;

/// <summary>What the handler and the automatic HTTP tracing have in common.</summary>
internal static class HttpSpans
{
    // Requests that already have a span, so a client with the handler is not
    // counted twice when automatic tracing is on as well.
    private static readonly ConditionalWeakTable<HttpRequestMessage, ActiveSpan> Open =
        new ConditionalWeakTable<HttpRequestMessage, ActiveSpan>();

    /// <summary>Opens the request's span, or gives null when it should not have one.</summary>
    public static ActiveSpan? Start(HttpRequestMessage request)
    {
        var parent = OctriMonitoring.CurrentSpanContext;
        if (parent is null || !OctriMonitoring.IsEnabled || OctriMonitoring.IsMonitoringUrl(request.RequestUri)) return null;
        if (Open.TryGetValue(request, out _)) return null;
        var span = OctriMonitoring.Open(parent, OctriMonitoring.NewSpanId(), Name(request), "http");
        Open.Add(request, span);
        return span;
    }

    public static void Finish(HttpRequestMessage request, ActiveSpan span, HttpResponseMessage? response)
    {
        span.Finish(response is null || (int)response.StatusCode >= 500 ? SpanStatus.Error : SpanStatus.Ok);
        Open.Remove(request);
    }

    public static ActiveSpan? Find(HttpRequestMessage request) => Open.TryGetValue(request, out var span) ? span : null;

    private static string Name(HttpRequestMessage request)
    {
        var url = request.RequestUri;
        var target = url is { IsAbsoluteUri: true } ? url.Authority + url.AbsolutePath : OctriMonitoring.RequestPath(url?.ToString());
        return (request.Method + " " + target).Trim();
    }
}
