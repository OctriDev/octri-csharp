using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Octri.Internal;

namespace Octri;

/// <summary>
/// Error and performance monitoring for .NET applications. Call
/// <see cref="Init(OctriOptions)"/> once at startup; every other member does
/// nothing until then.
/// </summary>
/// <remarks>
/// Reporting is best-effort. No member throws, waits for the network, or changes
/// what your application does when monitoring is unreachable.
/// </remarks>
public static partial class OctriMonitoring
{
    private const int MaxRequestIdLength = 200;
    private static readonly TimeSpan DefaultFlushTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ExitFlushTimeout = TimeSpan.FromSeconds(2);
    private static readonly Regex Traceparent = new Regex(
        "^00-([0-9a-f]{32})-([0-9a-f]{16})-[0-9a-f]{2}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Outbox Outbox = new Outbox();
    private static Settings? _settings;
    private static Func<IDictionary<string, object?>, IDictionary<string, object?>?>? _beforeSend;
    private static int _exitHooked;

    /// <summary>
    /// Whether <see cref="Init(OctriOptions)"/> ran with a usable URL. Nothing is
    /// reported while this is false.
    /// </summary>
    public static bool IsEnabled => Volatile.Read(ref _settings) is not null;

    /// <summary>Configures the reporter. Call it once at startup.</summary>
    /// <remarks>
    /// Monitoring stays off when the URL is missing or is not an absolute HTTP
    /// address; check <see cref="IsEnabled"/> if you want to know.
    /// </remarks>
    /// <param name="options">The project's connection settings.</param>
    public static void Init(OctriOptions options)
    {
        try
        {
            var url = options?.Url?.Trim().TrimEnd('/') ?? "";
            if (options is null
                || !Uri.TryCreate(url, UriKind.Absolute, out var address)
                || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps))
            {
                Volatile.Write(ref _settings, null);
                return;
            }

            var client = new HttpMessageInvoker(options.HttpHandler ?? CreateHandler(), disposeHandler: false);
            Volatile.Write(
                ref _settings,
                new Settings(url, options.Token, options.Environment, options.Release, Math.Max(1, options.MaxQueueSize), client));
            if (Interlocked.Exchange(ref _exitHooked, 1) == 0) AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }
        catch (Exception)
        {
            Volatile.Write(ref _settings, null);
        }
    }

    /// <summary>
    /// Logs an application event. A generated Octri SDK is not needed.
    /// </summary>
    /// <param name="message">What happened, such as <c>checkout.completed</c>.</param>
    /// <param name="options">Optional detail.</param>
    public static void CaptureEvent(string message, EventOptions? options = null)
    {
        var settings = Volatile.Read(ref _settings);
        if (settings is null || Outbox.IsFull(settings)) return;
        try
        {
            options ??= new EventOptions();
            var eventId = Ids.EventId(options.EventId);
            var tags = new Dictionary<string, object?>(StringComparer.Ordinal) { ["octri.origin"] = "standalone" };
            if (options.Tags is not null)
            {
                foreach (var tag in options.Tags) tags[tag.Key] = tag.Value;
            }

            Send(settings, "/ingest", eventId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["eventId"] = eventId,
                ["timestamp"] = PayloadShaper.Timestamp(options.Timestamp ?? DateTimeOffset.UtcNow),
                ["level"] = Name(options.Level),
                ["message"] = message ?? "",
                ["operationId"] = options.OperationId,
                ["method"] = options.Method,
                ["path"] = options.Path,
                ["statusCode"] = options.StatusCode,
                ["latencyMs"] = options.LatencyMs,
                ["attempt"] = options.Attempt,
                ["requestId"] = options.RequestId,
                ["environment"] = settings.Environment,
                ["release"] = settings.Release,
                ["user"] = options.User,
                ["tags"] = tags,
                ["context"] = options.Context,
                ["breadcrumbs"] = Trail(options.Breadcrumbs),
                ["fingerprint"] = options.Fingerprint,
                ["traceId"] = options.Trace?.TraceId,
                ["spanId"] = options.SpanId,
            });
        }
        catch (Exception)
        {
            // Invalid caller data must not affect the application.
        }
    }

    /// <summary>
    /// Reports an exception with its stack, tagged <c>octri.origin=server</c> and
    /// linked to the active request's trace.
    /// </summary>
    /// <param name="error">The exception. Ignored when null.</param>
    /// <param name="options">Optional request and trace detail.</param>
    public static void CaptureError(Exception error, ErrorOptions? options = null)
    {
        var settings = Volatile.Read(ref _settings);
        if (settings is null || error is null || Outbox.IsFull(settings)) return;
        try
        {
            options ??= new ErrorOptions();
            error = Unwrap(error);
            var traceId = options.Trace?.TraceId ?? CurrentSpanContext?.TraceId ?? Ids.Random(16);
            var eventId = Ids.Random(16);
            Send(settings, "/ingest", eventId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["eventId"] = eventId,
                ["timestamp"] = PayloadShaper.Timestamp(DateTimeOffset.UtcNow),
                ["level"] = Name(options.Level),
                ["method"] = options.Method,
                ["path"] = options.Path,
                ["operationId"] = options.OperationId,
                ["statusCode"] = options.StatusCode,
                ["requestId"] = RequestIdFromHeader(options.RequestId),
                ["environment"] = settings.Environment,
                ["release"] = settings.Release,
                ["traceId"] = traceId,
                ["spanId"] = NewSpanId(),
                ["tags"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["octri.origin"] = "server" },
                ["error"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = error.GetType().ToString(),
                    ["message"] = error.Message,
                    ["stack"] = error.ToString(),
                    ["frames"] = StackFrames.From(error),
                },
            });
        }
        catch (Exception)
        {
            // An exception that cannot describe itself must not raise another.
        }
    }

    /// <summary>
    /// Reports one span. Spans that share a trace id line up as one request
    /// waterfall. A span without a trace id, span id or name is ignored.
    /// </summary>
    /// <param name="span">The span to report.</param>
    public static void CaptureSpan(Span span)
    {
        var settings = Volatile.Read(ref _settings);
        if (settings is null || span is null || Outbox.IsFull(settings)) return;
        try
        {
            if (string.IsNullOrWhiteSpace(span.TraceId)
                || string.IsNullOrWhiteSpace(span.SpanId)
                || string.IsNullOrWhiteSpace(span.Name)
                || span.StartTime == default
                || (span.TraceId.Length == 32 && Ids.IsZero(span.TraceId))
                || (span.SpanId.Length == 16 && Ids.IsZero(span.SpanId)))
            {
                return;
            }

            Send(settings, "/traces", span.TraceId + ":" + span.SpanId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["service"] = string.IsNullOrEmpty(span.Service) ? "server" : span.Service,
                ["environment"] = settings.Environment,
                ["traceId"] = span.TraceId,
                ["spanId"] = span.SpanId,
                ["parentSpanId"] = span.ParentSpanId,
                ["name"] = span.Name,
                ["operationId"] = span.OperationId,
                ["startTime"] = PayloadShaper.Timestamp(span.StartTime),
                ["endTime"] = span.EndTime is { } end ? PayloadShaper.Timestamp(end) : null,
                ["status"] = span.Status == SpanStatus.Error ? "error" : "ok",
            });
        }
        catch (Exception)
        {
            // Invalid caller data must not affect the application.
        }
    }

    /// <summary>
    /// Redacts more key names, on top of the built-in list. Matching ignores case
    /// and separators and is a substring test, so <c>account</c> also covers
    /// <c>accountNumber</c>.
    /// </summary>
    /// <param name="fields">The key names to add.</param>
    public static void AddScrubFields(params string[] fields) => TextScrubber.AddKeys(fields);

    /// <summary>
    /// Runs a hook on every payload just before it is sent. Return the payload,
    /// edited in place if you like, to send it, or null to drop it.
    /// </summary>
    /// <remarks>
    /// Redaction still runs afterwards, so a hook cannot leak a credential by
    /// accident. A payload whose hook throws is dropped.
    /// </remarks>
    /// <param name="hook">The hook, or null to remove the current one.</param>
    public static void SetBeforeSend(Func<IDictionary<string, object?>, IDictionary<string, object?>?>? hook) =>
        Volatile.Write(ref _beforeSend, hook);

    /// <summary>Reads the trace from a <c>traceparent</c> header, or starts a new one.</summary>
    /// <param name="traceparent">The header's value, if the request had one.</param>
    public static TraceContext TraceFromHeader(string? traceparent)
    {
        var match = traceparent is null ? null : Traceparent.Match(traceparent.Trim());
        return match is { Success: true } && !Ids.IsZero(match.Groups[1].Value) && !Ids.IsZero(match.Groups[2].Value)
            ? new TraceContext(match.Groups[1].Value.ToLowerInvariant(), match.Groups[2].Value.ToLowerInvariant())
            : new TraceContext(Ids.Random(16));
    }

    /// <summary>
    /// The id a load balancer, gateway or your own code put on the request, from
    /// <c>X-Request-Id</c>. Pass it to
    /// <see cref="CaptureError(Exception, ErrorOptions?)"/> so the error can be
    /// found by the id the caller was given.
    /// </summary>
    /// <param name="value">The header's value, if the request had one.</param>
    /// <returns>The trimmed id, cut to 200 characters, or null when it is blank.</returns>
    public static string? RequestIdFromHeader(string? value)
    {
        var id = value?.Trim();
        if (string.IsNullOrEmpty(id)) return null;
        return id!.Length > MaxRequestIdLength ? id.Substring(0, MaxRequestIdLength) : id;
    }

    /// <summary>
    /// The path part of a request URL, without its query or fragment. Query
    /// strings carry reset tokens and API keys, so they do not belong in a report.
    /// </summary>
    /// <param name="url">The URL or path.</param>
    public static string RequestPath(string? url)
    {
        if (url is null) return "";
        for (var index = 0; index < url.Length; index++)
        {
            if (url[index] is '?' or '#') return url.Substring(0, index);
        }

        return url;
    }

    /// <summary>A new span id: 16 hexadecimal characters.</summary>
    public static string NewSpanId() => Ids.Random(8);

    /// <summary>
    /// Waits until everything captured so far was sent, for at most
    /// <paramref name="timeout"/>.
    /// </summary>
    /// <param name="timeout">The longest to wait. Defaults to five seconds.</param>
    /// <param name="cancellationToken">Stops the wait early.</param>
    /// <returns>False when the wait ended first.</returns>
    public static Task<bool> FlushAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        Outbox.FlushAsync(timeout ?? DefaultFlushTimeout, cancellationToken);

    /// <summary>
    /// Stops accepting reports, then waits for the queued ones as
    /// <see cref="FlushAsync(TimeSpan?, CancellationToken)"/> does.
    /// <see cref="Init(OctriOptions)"/> turns reporting back on.
    /// </summary>
    /// <param name="timeout">The longest to wait. Defaults to five seconds.</param>
    /// <param name="cancellationToken">Stops the wait early.</param>
    /// <returns>False when the wait ended first.</returns>
    public static Task<bool> ShutdownAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref _settings, null);
        return FlushAsync(timeout, cancellationToken);
    }

    /// <summary>Whether a request goes to the monitoring service itself.</summary>
    internal static bool IsMonitoringUrl(Uri? url)
    {
        var settings = Volatile.Read(ref _settings);
        return settings is not null
            && url is { IsAbsoluteUri: true }
            && Uri.TryCreate(settings.Url, UriKind.Absolute, out var monitoring)
            && url.Scheme == monitoring.Scheme
            && url.Authority == monitoring.Authority
            && url.AbsolutePath.StartsWith(monitoring.AbsolutePath, StringComparison.Ordinal);
    }

    // The last thing every payload passes through. Both the hook and the
    // redaction live here rather than in the capture methods, so nothing can be
    // reported around them.
    private static void Send(Settings settings, string path, string idempotencyKey, Dictionary<string, object?> payload)
    {
        if (!Ids.IsIdempotencyKey(idempotencyKey)) return;
        if (!string.IsNullOrEmpty(settings.Token) && !Ids.IsHeaderValue(settings.Token!)) return;

        IDictionary<string, object?>? outgoing = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in payload)
        {
            if (field.Value is not null) outgoing[field.Key] = field.Value;
        }

        var hook = Volatile.Read(ref _beforeSend);
        if (hook is not null) outgoing = hook(PayloadShaper.Snapshot(outgoing));
        if (outgoing is null) return;
        Outbox.Add(new Delivery(settings, path, JsonWriter.Write(PayloadShaper.Scrub(outgoing)), idempotencyKey));
    }

#if NET
    // A bounded lifetime picks up DNS changes, which a connection kept for good
    // would not.
    private static HttpMessageHandler CreateHandler() => SocketsHttpHandler.IsSupported
        ? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), UseCookies = false }
        : new HttpClientHandler();
#else
    private static HttpClientHandler CreateHandler() => new HttpClientHandler();
#endif

    private static void OnProcessExit(object? sender, EventArgs args)
    {
        try
        {
            if (!Outbox.IsIdle) Outbox.FlushAsync(ExitFlushTimeout, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // The process is ending either way.
        }
    }

    // These two only say that something else failed.
    private static Exception Unwrap(Exception error)
    {
        while (true)
        {
            switch (error)
            {
                case AggregateException aggregate when aggregate.Flatten().InnerExceptions.Count == 1:
                    error = aggregate.Flatten().InnerExceptions[0];
                    continue;
                case TargetInvocationException { InnerException: { } inner }:
                    error = inner;
                    continue;
                default:
                    return error;
            }
        }
    }

    private static List<object?>? Trail(IReadOnlyList<Breadcrumb>? breadcrumbs)
    {
        if (breadcrumbs is null) return null;
        var trail = new List<object?>(breadcrumbs.Count);
        foreach (var breadcrumb in breadcrumbs)
        {
            if (breadcrumb is null) continue;
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (breadcrumb.Timestamp is { } timestamp) fields["timestamp"] = PayloadShaper.Timestamp(timestamp);
            if (breadcrumb.Type is not null) fields["type"] = breadcrumb.Type;
            if (breadcrumb.Category is not null) fields["category"] = breadcrumb.Category;
            if (breadcrumb.Level is { } level) fields["level"] = Name(level);
            if (breadcrumb.Message is not null) fields["message"] = breadcrumb.Message;
            if (breadcrumb.Data is not null) fields["data"] = breadcrumb.Data;
            trail.Add(fields);
        }

        return trail;
    }

    private static string Name(EventLevel level) => level switch
    {
        EventLevel.Debug => "debug",
        EventLevel.Info => "info",
        EventLevel.Warning => "warning",
        EventLevel.Fatal => "fatal",
        _ => "error",
    };
}
