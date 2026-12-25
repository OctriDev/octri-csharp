using System;
using System.Threading;
using System.Threading.Tasks;
using Octri.Internal;

namespace Octri;

// Sub-spans: where the time goes inside a request. The active span follows
// async work, so a span opened anywhere in a request nests under it.
public static partial class OctriMonitoring
{
    private static readonly AsyncLocal<SpanContext?> Active = new AsyncLocal<SpanContext?>();

    /// <summary>The active span of the running request, or null outside one.</summary>
    public static SpanContext? CurrentSpanContext => Active.Value;

    /// <summary>
    /// Runs <paramref name="work"/> with <paramref name="context"/> as the active
    /// span. The ASP.NET Core middleware does this for each request; call it
    /// yourself in a message handler or a job.
    /// </summary>
    /// <typeparam name="T">What the work returns. A task keeps the span for its whole run.</typeparam>
    /// <param name="context">The span to make active.</param>
    /// <param name="work">The work to run.</param>
    public static T RunWithSpanContext<T>(SpanContext context, Func<T> work)
    {
        var previous = Active.Value;
        Active.Value = context;
        try
        {
            return work();
        }
        finally
        {
            Active.Value = previous;
        }
    }

    /// <summary>
    /// Opens a sub-span under the active span. Dispose it, or call
    /// <see cref="ActiveSpan.Finish()"/>, when the work is done.
    /// </summary>
    /// <remarks>Outside a request there is nothing to nest under, so nothing is reported.</remarks>
    /// <param name="name">What the dashboard labels the bar with.</param>
    /// <param name="op">Category that colours the bar, such as <c>db</c>, <c>cache</c> or <c>http</c>.</param>
    public static ActiveSpan StartSpan(string name, string? op = null)
    {
        var parent = Active.Value;
        return parent is null || !IsEnabled ? new ActiveSpan(null) : Open(parent, NewSpanId(), name, op);
    }

    /// <summary>Times <paramref name="work"/> as a sub-span. The span is an error if it throws.</summary>
    /// <param name="name">What the dashboard labels the bar with.</param>
    /// <param name="work">The work to time.</param>
    /// <param name="op">Category that colours the bar.</param>
    public static void WithSpan(string name, Action work, string? op = null) => Run<object?>(name, op, () =>
    {
        work();
        return null;
    });

    /// <summary>Times <paramref name="work"/> as a sub-span. The span is an error if it throws.</summary>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="name">What the dashboard labels the bar with.</param>
    /// <param name="work">The work to time.</param>
    /// <param name="op">Category that colours the bar.</param>
    /// <returns>What <paramref name="work"/> returned.</returns>
    public static T WithSpan<T>(string name, Func<T> work, string? op = null) => Run(name, op, work);

    /// <summary>Times asynchronous <paramref name="work"/> as a sub-span. The span is an error if it fails.</summary>
    /// <param name="name">What the dashboard labels the bar with.</param>
    /// <param name="work">The work to time.</param>
    /// <param name="op">Category that colours the bar.</param>
    public static Task WithSpanAsync(string name, Func<Task> work, string? op = null) => Run(name, op, work);

    /// <summary>Times asynchronous <paramref name="work"/> as a sub-span. The span is an error if it fails.</summary>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="name">What the dashboard labels the bar with.</param>
    /// <param name="work">The work to time.</param>
    /// <param name="op">Category that colours the bar.</param>
    /// <returns>What <paramref name="work"/> returned.</returns>
    public static Task<T> WithSpanAsync<T>(string name, Func<Task<T>> work, string? op = null) => Run(name, op, work);

    internal static ActiveSpan Open(SpanContext parent, string spanId, string name, string? op) =>
        new ActiveSpan(new Span(parent.TraceId, spanId, name, DateTimeOffset.UtcNow)
        {
            ParentSpanId = parent.SpanId,
            Service = string.IsNullOrEmpty(op) ? "server" : op!,
        });

    // Runs the work with a child span active, and reports the span when the work
    // settles: at once for a plain result, on completion for a task.
    private static T Run<T>(string name, string? op, Func<T> work)
    {
        var parent = Active.Value;
        if (parent is null || !IsEnabled) return work();

        var spanId = NewSpanId();
        var span = Open(parent, spanId, name, op);
        T result;
        try
        {
            result = RunWithSpanContext(new SpanContext(parent.TraceId, spanId), work);
        }
        catch
        {
            span.Finish(SpanStatus.Error);
            throw;
        }

        return (T)Completion.Observe(result, span)!;
    }
}
