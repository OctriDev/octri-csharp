using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Octri.Internal;

namespace Octri;

public static partial class OctriMonitoring
{
    /// <summary>
    /// Wraps an object behind an interface so that its calls become sub-spans.
    /// Point it at a repository, cache or client once, where you register it:
    /// <code>
    /// IOrders orders = OctriMonitoring.Instrument&lt;IOrders&gt;(new SqlOrders(), new() { Op = "db" });
    /// </code>
    /// </summary>
    /// <typeparam name="T">The interface to wrap. Any other type is returned as it is.</typeparam>
    /// <param name="target">The object to trace.</param>
    /// <param name="options">Which methods to trace, and how to label them.</param>
    /// <returns>An object that calls <paramref name="target"/> and times it.</returns>
#if NET
    [RequiresDynamicCode("Builds a proxy at run time. Use InstrumentFunction or WithSpan in a native AOT application.")]
#endif
    public static T Instrument<
#if NET
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
#endif
    T>(T target, InstrumentOptions? options = null)
        where T : class
    {
        if (target is null || !typeof(T).IsInterface) return target!;
        try
        {
            var proxy = DispatchProxy.Create<T, SpanProxy>();
            ((SpanProxy)(object)proxy).Attach(target, options ?? new InstrumentOptions());
            return proxy;
        }
        catch (Exception)
        {
            return target;
        }
    }

    /// <summary>Wraps a function so that each call becomes a sub-span.</summary>
    /// <typeparam name="TResult">What the function returns. A task is timed until it completes.</typeparam>
    /// <param name="function">The function to trace.</param>
    /// <param name="name">What the dashboard labels the bar with.</param>
    /// <param name="op">Category that colours the bar.</param>
    public static Func<TResult> InstrumentFunction<TResult>(Func<TResult> function, string name, string? op = null) =>
        () => Run(name, op, function);

    /// <summary>Wraps a function so that each call becomes a sub-span.</summary>
    /// <typeparam name="T">The argument.</typeparam>
    /// <typeparam name="TResult">What the function returns. A task is timed until it completes.</typeparam>
    /// <param name="function">The function to trace.</param>
    /// <param name="name">What the dashboard labels the bar with.</param>
    /// <param name="op">Category that colours the bar.</param>
    public static Func<T, TResult> InstrumentFunction<T, TResult>(Func<T, TResult> function, string name, string? op = null) =>
        argument => Run(name, op, () => function(argument));

    /// <summary>Wraps a function so that each call becomes a sub-span.</summary>
    /// <typeparam name="T1">The first argument.</typeparam>
    /// <typeparam name="T2">The second argument.</typeparam>
    /// <typeparam name="TResult">What the function returns. A task is timed until it completes.</typeparam>
    /// <param name="function">The function to trace.</param>
    /// <param name="name">What the dashboard labels the bar with.</param>
    /// <param name="op">Category that colours the bar.</param>
    public static Func<T1, T2, TResult> InstrumentFunction<T1, T2, TResult>(Func<T1, T2, TResult> function, string name, string? op = null) =>
        (first, second) => Run(name, op, () => function(first, second));

    /// <summary>
    /// Traces outbound HTTP and Entity Framework Core commands made during a
    /// request, with no change to the code that makes them. Call it once, after
    /// <see cref="Init(OctriOptions)"/>.
    /// </summary>
    /// <remarks>
    /// It listens to the diagnostics .NET already publishes. Requests to the
    /// monitoring service are never traced. .NET Framework does not publish
    /// them for <c>HttpClient</c>; use <see cref="OctriHttpHandler"/> there.
    /// </remarks>
    /// <param name="http">Whether to trace <c>HttpClient</c>.</param>
    /// <param name="database">Whether to trace Entity Framework Core.</param>
    public static void AutoInstrument(bool http = true, bool database = true)
    {
        try
        {
            DiagnosticSubscription.Start(http, database);
        }
        catch (Exception)
        {
            // Tracing that cannot be turned on must not stop the application.
        }
    }

    internal static object? RunProxied(string name, string? op, Func<object?> work) => Run(name, op, work);
}
