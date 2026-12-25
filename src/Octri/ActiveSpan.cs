using System;
using System.Threading;

namespace Octri;

/// <summary>
/// An open sub-span from
/// <see cref="OctriMonitoring.StartSpan(string, string?)"/>. Disposing it is the
/// same as calling <see cref="Finish()"/>.
/// </summary>
public sealed class ActiveSpan : IDisposable
{
    private readonly Span? _span;
    private int _finished;
    private volatile bool _failed;

    internal ActiveSpan(Span? span) => _span = span;

    /// <summary>Marks the work as failed. Call it before the span is finished.</summary>
    public void Fail() => _failed = true;

    /// <summary>Closes the span and reports it. Later calls do nothing.</summary>
    public void Finish() => Finish(_failed ? SpanStatus.Error : SpanStatus.Ok);

    /// <summary>Closes the span with a status and reports it. Later calls do nothing.</summary>
    /// <param name="status">How the work ended.</param>
    public void Finish(SpanStatus status)
    {
        if (_span is null || Interlocked.Exchange(ref _finished, 1) != 0) return;
        _span.EndTime = DateTimeOffset.UtcNow;
        _span.Status = status;
        OctriMonitoring.CaptureSpan(_span);
    }

    /// <inheritdoc />
    public void Dispose() => Finish();
}
