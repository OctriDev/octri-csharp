using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Octri.AspNetCore;

/// <summary>
/// Times each request as a server span, a child of the caller's span when the
/// request carries a <c>traceparent</c>, and reports unhandled exceptions under
/// the same trace. Exceptions are always thrown on. Add it with
/// <see cref="Microsoft.AspNetCore.Builder.OctriApplicationBuilderExtensions.UseOctri"/>.
/// </summary>
public sealed class OctriMiddleware
{
    private readonly RequestDelegate _next;

    /// <summary>Creates the middleware.</summary>
    /// <param name="next">The rest of the pipeline.</param>
    public OctriMiddleware(RequestDelegate next) => _next = next;

    /// <summary>Handles one request.</summary>
    /// <param name="context">The request.</param>
    public async Task InvokeAsync(HttpContext context)
    {
        if (context is null || !OctriMonitoring.IsEnabled)
        {
            await _next(context!).ConfigureAwait(false);
            return;
        }

        var trace = OctriMonitoring.TraceFromHeader(First(context, "traceparent"));
        var active = new SpanContext(trace.TraceId, OctriMonitoring.NewSpanId());
        var path = context.Request.PathBase.Add(context.Request.Path).Value ?? "";
        var span = new Span(trace.TraceId, active.SpanId, $"{context.Request.Method} {path}".Trim(), DateTimeOffset.UtcNow)
        {
            ParentSpanId = trace.ParentSpanId,
        };

        try
        {
            await OctriMonitoring.RunWithSpanContext(active, () => _next(context)).ConfigureAwait(false);

            // An exception handler further in answered the request, and left the
            // exception here.
            var handled = context.Features.Get<IExceptionHandlerFeature>()?.Error;
            if (handled is not null && context.Response.StatusCode >= 500) Report(handled, context.Response.StatusCode);
            if (context.Response.StatusCode >= 500) span.Status = SpanStatus.Error;
        }
        catch (Exception error)
        {
            if (!IsCallersDoing(error, context))
            {
                span.Status = SpanStatus.Error;
                Report(error, StatusCodes.Status500InternalServerError);
            }

            throw;
        }
        finally
        {
            span.EndTime = DateTimeOffset.UtcNow;
            OctriMonitoring.CaptureSpan(span);
        }

        void Report(Exception error, int statusCode) => OctriMonitoring.CaptureError(error, new ErrorOptions
        {
            Trace = new TraceContext(trace.TraceId, active.SpanId),
            RequestId = First(context, "x-request-id"),
            Method = context.Request.Method,
            Path = path,
            StatusCode = statusCode,
        });
    }

    // A malformed request is answered with a 4xx, and a caller that hung up is
    // not waiting for an answer. Neither is a fault in the application.
    private static bool IsCallersDoing(Exception error, HttpContext context) =>
        error is BadHttpRequestException { StatusCode: < 500 }
        || (error is OperationCanceledException && context.RequestAborted.IsCancellationRequested);

    private static string? First(HttpContext context, string header)
    {
        var values = context.Request.Headers[header];
        return values.Count == 0 ? null : values[0];
    }
}
