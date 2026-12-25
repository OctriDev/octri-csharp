using System;

namespace Octri;

/// <summary>
/// One timed segment of a trace, for
/// <see cref="OctriMonitoring.CaptureSpan(Span)"/>. Spans that share a trace id
/// form one request waterfall.
/// </summary>
public sealed class Span
{
    /// <summary>Creates a finished or still running span.</summary>
    /// <param name="traceId">The trace it belongs to.</param>
    /// <param name="spanId">Its own id; see <see cref="OctriMonitoring.NewSpanId"/>.</param>
    /// <param name="name">What the dashboard labels the bar with.</param>
    /// <param name="startTime">When the work began.</param>
    public Span(string traceId, string spanId, string name, DateTimeOffset startTime)
    {
        TraceId = traceId;
        SpanId = spanId;
        Name = name;
        StartTime = startTime;
    }

    /// <summary>The trace the span belongs to.</summary>
    public string TraceId { get; }

    /// <summary>The span's own id.</summary>
    public string SpanId { get; }

    /// <summary>The span this one ran inside, when there is one.</summary>
    public string? ParentSpanId { get; set; }

    /// <summary>What the dashboard labels the bar with.</summary>
    public string Name { get; }

    /// <summary>Category that colours the bar, such as <c>db</c>. Defaults to <c>server</c>.</summary>
    public string Service { get; set; } = "server";

    /// <summary>The OpenAPI operation id the span belongs to.</summary>
    public string? OperationId { get; set; }

    /// <summary>When the work began.</summary>
    public DateTimeOffset StartTime { get; }

    /// <summary>When the work ended.</summary>
    public DateTimeOffset? EndTime { get; set; }

    /// <summary>How the work ended.</summary>
    public SpanStatus Status { get; set; }
}
