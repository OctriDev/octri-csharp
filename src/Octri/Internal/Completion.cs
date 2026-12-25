using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Octri.Internal;

/// <summary>Finishes a span when the work behind a returned value is done.</summary>
internal static class Completion
{
    /// <summary>Hooks the span to the result, and gives back the value to return.</summary>
    public static object? Observe(object? result, ActiveSpan span)
    {
        if (result is Task task)
        {
            Watch(task, span);
            return result;
        }

        if (result is not null && TryShare(result, span, out var replacement)) return replacement;

        span.Finish();
        return result;
    }

    private static void Watch(Task task, ActiveSpan span)
    {
        if (task.IsCompleted)
        {
            Finish(task, span);
            return;
        }

        task.ContinueWith(
            static (finished, state) => Finish(finished, (ActiveSpan)state!),
            span,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void Finish(Task task, ActiveSpan span) =>
        span.Finish(task.Status == TaskStatus.RanToCompletion ? SpanStatus.Ok : SpanStatus.Error);

    // A ValueTask may be awaited once, so watching one means handing the caller
    // another that stands on the same task. It is a package of its own for
    // netstandard2.0, hence the lookup by name.
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Falls back to timing the call itself.")]
    private static bool TryShare(object result, ActiveSpan span, out object? replacement)
    {
        replacement = null;
        var type = result.GetType();
        if (type.Namespace != "System.Threading.Tasks" || !type.Name.StartsWith("ValueTask", StringComparison.Ordinal)) return false;

        var convert = type.GetMethod("AsTask", Type.EmptyTypes);
        var constructor = convert is null ? null : type.GetConstructor(new[] { convert.ReturnType });
        if (constructor is null || convert!.Invoke(result, null) is not Task shared) return false;
        Watch(shared, span);
        replacement = constructor.Invoke(new object[] { shared });
        return true;
    }
}
