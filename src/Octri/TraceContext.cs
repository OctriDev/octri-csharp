using System;

namespace Octri;

/// <summary>
/// Identifies one W3C distributed trace, and the span that called into this
/// process.
/// </summary>
public sealed class TraceContext
{
    /// <summary>Creates a trace context.</summary>
    /// <param name="traceId">Trace id, 32 hexadecimal characters.</param>
    /// <param name="parentSpanId">Id of the span that made the call, 16 hexadecimal characters.</param>
    public TraceContext(string traceId, string? parentSpanId = null)
    {
        TraceId = traceId ?? throw new ArgumentNullException(nameof(traceId));
        ParentSpanId = parentSpanId;
    }

    /// <summary>The id every span in the trace shares.</summary>
    public string TraceId { get; }

    /// <summary>The caller's span id, or null when this process started the trace.</summary>
    public string? ParentSpanId { get; }
}
