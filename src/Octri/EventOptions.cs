using System;
using System.Collections.Generic;

namespace Octri;

/// <summary>
/// Optional detail for
/// <see cref="OctriMonitoring.CaptureEvent(string, EventOptions?)"/>. A property
/// left null is not sent.
/// </summary>
public sealed class EventOptions
{
    /// <summary>When the event happened. Defaults to now.</summary>
    public DateTimeOffset? Timestamp { get; set; }

    /// <summary>Severity. Defaults to <see cref="EventLevel.Info"/>.</summary>
    public EventLevel Level { get; set; } = EventLevel.Info;

    /// <summary>The OpenAPI operation id the event belongs to.</summary>
    public string? OperationId { get; set; }

    /// <summary>HTTP method of the request the event belongs to.</summary>
    public string? Method { get; set; }

    /// <summary>Path of that request, without its query string.</summary>
    public string? Path { get; set; }

    /// <summary>Status the request was answered with.</summary>
    public int? StatusCode { get; set; }

    /// <summary>How long the work took, in milliseconds.</summary>
    public double? LatencyMs { get; set; }

    /// <summary>Which attempt this was, starting at 1.</summary>
    public int? Attempt { get; set; }

    /// <summary>The id the caller was given for the request.</summary>
    public string? RequestId { get; set; }

    /// <summary>Who was affected. <c>id</c> is what the dashboard counts users by.</summary>
    public IReadOnlyDictionary<string, object?>? User { get; set; }

    /// <summary>Short values to filter by.</summary>
    public IReadOnlyDictionary<string, object?>? Tags { get; set; }

    /// <summary>
    /// Structured detail. Dictionaries, collections, records and anonymous types
    /// are sent field by field; any other object is sent as its text.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? Context { get; set; }

    /// <summary>The trail leading up to the event.</summary>
    public IReadOnlyList<Breadcrumb>? Breadcrumbs { get; set; }

    /// <summary>Groups events under one issue, in place of the automatic grouping.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>The trace to file the event under.</summary>
    public TraceContext? Trace { get; set; }

    /// <summary>The span the event happened in.</summary>
    public string? SpanId { get; set; }

    /// <summary>
    /// Makes a repeated delivery idempotent. A random id is used when this is
    /// missing or cannot be sent as a header.
    /// </summary>
    public string? EventId { get; set; }
}
