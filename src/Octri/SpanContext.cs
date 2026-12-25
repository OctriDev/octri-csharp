using System;

namespace Octri;

/// <summary>The active span that new sub-spans nest under.</summary>
public sealed class SpanContext
{
    /// <summary>Creates a span context.</summary>
    /// <param name="traceId">Trace id, 32 hexadecimal characters.</param>
    /// <param name="spanId">Id of the active span, 16 hexadecimal characters.</param>
    public SpanContext(string traceId, string spanId)
    {
        TraceId = traceId ?? throw new ArgumentNullException(nameof(traceId));
        SpanId = spanId ?? throw new ArgumentNullException(nameof(spanId));
    }

    /// <summary>The trace the span belongs to.</summary>
    public string TraceId { get; }

    /// <summary>The id of the span itself.</summary>
    public string SpanId { get; }
}
