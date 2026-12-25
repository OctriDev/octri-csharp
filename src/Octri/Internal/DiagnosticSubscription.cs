using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using System.Reflection;
using System.Threading;

namespace Octri.Internal;

/// <summary>
/// Listens to the diagnostic events <c>HttpClient</c> and Entity Framework Core
/// publish, and reports the work they describe as sub-spans.
/// </summary>
/// <remarks>
/// <c>DiagnosticListener</c> is part of .NET but a separate package for
/// netstandard2.0. Everything needed from it is reachable through the
/// framework's own observer interfaces, so it is looked up instead of referenced.
/// </remarks>
internal static class DiagnosticSubscription
{
    private const string HttpListener = "HttpHandlerDiagnosticListener";
    private const string HttpStart = "System.Net.Http.HttpRequestOut.Start";
    private const string HttpStop = "System.Net.Http.HttpRequestOut.Stop";
    private const string EntityFrameworkListener = "Microsoft.EntityFrameworkCore";
    private const string CommandExecuted = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted";
    private const string CommandError = "Microsoft.EntityFrameworkCore.Database.Command.CommandError";
    private const int StatementWords = 6;

    private static readonly char[] Whitespace = { ' ', '\t', '\r', '\n' };
    private static int _started;
    private static volatile bool _http;
    private static volatile bool _database;

    public static void Start(bool http, bool database)
    {
        if (http) _http = true;
        if (database) _database = true;
        if ((!http && !database) || Interlocked.Exchange(ref _started, 1) != 0) return;
#if NET
        System.Diagnostics.DiagnosticListener.AllListeners.Subscribe(new ListenerObserver());
#else
        var type = Type.GetType("System.Diagnostics.DiagnosticListener, System.Diagnostics.DiagnosticSource", throwOnError: false);
        (type?.GetProperty("AllListeners")?.GetValue(null) as IObservable<object>)?.Subscribe(new ListenerObserver());
#endif
    }

    private static void OnHttp(string name, object? payload)
    {
        if (!_http || Read(payload, "Request") is not HttpRequestMessage request) return;
        if (name == HttpStart)
        {
            HttpSpans.Start(request);
        }
        else if (name == HttpStop && HttpSpans.Find(request) is { } span)
        {
            HttpSpans.Finish(request, span, Read(payload, "Response") as HttpResponseMessage);
        }
    }

    private static void OnCommand(string name, object? payload)
    {
        var parent = OctriMonitoring.CurrentSpanContext;
        if (!_database || parent is null || !OctriMonitoring.IsEnabled) return;
        if (Read(payload, "Command") is not DbCommand command
            || Read(payload, "StartTime") is not DateTimeOffset start
            || Read(payload, "Duration") is not TimeSpan duration)
        {
            return;
        }

        OctriMonitoring.CaptureSpan(new Span(parent.TraceId, OctriMonitoring.NewSpanId(), Statement(command.CommandText), start)
        {
            ParentSpanId = parent.SpanId,
            Service = "db",
            EndTime = start + duration,
            Status = name == CommandError ? SpanStatus.Error : SpanStatus.Ok,
        });
    }

    /// <summary>The first words of a statement: enough to recognise it, without its values.</summary>
    internal static string Statement(string? text)
    {
        var words = (text ?? "").Split(Whitespace, StatementWords + 1, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? "query" : string.Join(" ", words, 0, Math.Min(words.Length, StatementWords));
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Publishers keep the members of their event payloads. A missing one means no span.")]
    private static object? Read(object? payload, string property) =>
        payload?.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance)?.GetValue(payload);

    private sealed class ListenerObserver : IObserver<object>
    {
        public void OnNext(object value)
        {
            try
            {
                switch (value.ToString())
                {
                    case HttpListener:
                        Subscribe(value, new EventObserver(OnHttp), name => name.StartsWith("System.Net.Http.HttpRequestOut", StringComparison.Ordinal));
                        break;
                    case EntityFrameworkListener:
                        Subscribe(value, new EventObserver(OnCommand), name => name is CommandExecuted or CommandError);
                        break;
                }
            }
            catch (Exception)
            {
                // A listener that cannot be observed is left alone.
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        // The filter keeps publishers from building events nobody reads.
        private static void Subscribe(object listener, EventObserver observer, Predicate<string> filter)
        {
#if NET
            ((System.Diagnostics.DiagnosticListener)listener).Subscribe(observer, filter);
#else
            var subscribe = listener.GetType().GetMethod(
                "Subscribe",
                new[] { typeof(IObserver<KeyValuePair<string, object?>>), typeof(Predicate<string>) });
            subscribe?.Invoke(listener, new object[] { observer, filter });
#endif
        }
    }

    private sealed class EventObserver : IObserver<KeyValuePair<string, object?>>
    {
        private readonly Action<string, object?> _handle;

        public EventObserver(Action<string, object?> handle) => _handle = handle;

        public void OnNext(KeyValuePair<string, object?> value)
        {
            try
            {
                _handle(value.Key, value.Value);
            }
            catch (Exception)
            {
                // Observers run inside the traced call, which must not fail for them.
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
