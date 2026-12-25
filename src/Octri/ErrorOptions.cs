namespace Octri;

/// <summary>
/// Optional detail for
/// <see cref="OctriMonitoring.CaptureError(System.Exception, ErrorOptions?)"/>. A
/// property left null is not sent.
/// </summary>
public sealed class ErrorOptions
{
    /// <summary>Severity. Defaults to <see cref="EventLevel.Error"/>.</summary>
    public EventLevel Level { get; set; } = EventLevel.Error;

    /// <summary>The OpenAPI operation id that failed.</summary>
    public string? OperationId { get; set; }

    /// <summary>HTTP method of the request that failed.</summary>
    public string? Method { get; set; }

    /// <summary>Path of that request, without its query string.</summary>
    public string? Path { get; set; }

    /// <summary>Status the request was answered with.</summary>
    public int? StatusCode { get; set; }

    /// <summary>The id the caller was given for this request, such as its <c>X-Request-Id</c>.</summary>
    public string? RequestId { get; set; }

    /// <summary>
    /// The trace to file the error under. Defaults to the active request span,
    /// then to a new trace.
    /// </summary>
    public TraceContext? Trace { get; set; }
}
