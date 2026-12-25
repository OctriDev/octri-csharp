using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Octri.Internal;
using Xunit;

namespace Octri.Tests;

public sealed class MonitoringTests : IDisposable
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string SpanId = "00f067aa0ba902b7";
    private readonly Receiver _receiver = new();

    public void Dispose() => ((IDisposable)_receiver).Dispose();

    [Fact]
    public async Task CaptureEvent_sends_a_standalone_idempotent_event()
    {
        OctriMonitoring.CaptureEvent("checkout.completed", new EventOptions
        {
            EventId = "event-123",
            Tags = new Dictionary<string, object?> { ["plan"] = "growth" },
            Context = new Dictionary<string, object?> { ["orderId"] = "order-1" },
        });
        await _receiver.Payloads();

        var request = Assert.Single(_receiver.Requests);
        Assert.Equal("/ingest", request.Path);
        Assert.Equal("event-123", request.Headers["idempotency-key"]);
        Assert.Equal("application/json", request.Headers["content-type"]);
        Assert.Equal("octri-csharp/1.0.0", request.Headers["user-agent"]);
        Assert.False(request.Headers.ContainsKey("authorization"));
        Assert.Equal("event-123", request.Body.GetProperty("eventId").GetString());
        Assert.Equal("project-1", request.Body.GetProperty("environment").GetString());
        Assert.Equal("info", request.Body.GetProperty("level").GetString());
        Assert.Equal("""{"octri.origin":"standalone","plan":"growth"}""", request.Body.GetProperty("tags").GetRawText());
        Assert.Equal("""{"orderId":"order-1"}""", request.Body.GetProperty("context").GetRawText());
        Assert.False(request.Body.TryGetProperty("release", out _));
        Assert.False(request.Body.TryGetProperty("traceId", out _));
    }

    [Fact]
    public async Task CaptureEvent_sends_every_option()
    {
        _receiver.Start(options =>
        {
            options.Token = "ingest-token";
            options.Release = "abc123";
        });
        OctriMonitoring.CaptureEvent("retrying", new EventOptions
        {
            EventId = "e1",
            Timestamp = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero),
            Level = EventLevel.Warning,
            OperationId = "createOrder",
            Method = "POST",
            Path = "/orders",
            StatusCode = 503,
            LatencyMs = 12.5,
            Attempt = 2,
            RequestId = "req_1",
            User = new Dictionary<string, object?> { ["id"] = "u_1" },
            Breadcrumbs = new[]
            {
                new Breadcrumb
                {
                    Timestamp = new DateTimeOffset(2026, 12, 22, 9, 59, 0, TimeSpan.Zero),
                    Type = "http",
                    Category = "payments",
                    Level = EventLevel.Debug,
                    Message = "connect",
                    Data = new Dictionary<string, object?> { ["host"] = "pay" },
                },
            },
            Fingerprint = "retry",
            Trace = new TraceContext(TraceId),
            SpanId = SpanId,
        });
        await _receiver.Payloads();

        var request = Assert.Single(_receiver.Requests);
        Assert.Equal("Bearer ingest-token", request.Headers["authorization"]);
        Assert.Equal(
            """{"eventId":"e1","timestamp":"2026-12-22T10:00:00.000Z","level":"warning","message":"retrying","operationId":"createOrder","method":"POST","path":"/orders","statusCode":503,"latencyMs":12.5,"attempt":2,"requestId":"req_1","environment":"project-1","release":"abc123","user":{"id":"u_1"},"tags":{"octri.origin":"standalone"},"breadcrumbs":[{"timestamp":"2026-12-22T09:59:00.000Z","type":"http","category":"payments","level":"debug","message":"connect","data":{"host":"pay"}}],"fingerprint":"retry","traceId":"4bf92f3577b34da6a3ce929d0e0e4736","spanId":"00f067aa0ba902b7"}""",
            request.Raw);
    }

    [Fact]
    public void TraceFromHeader_trims_valid_context_and_rejects_zero_identifiers()
    {
        var valid = OctriMonitoring.TraceFromHeader("  00-4BF92F3577B34DA6A3CE929D0E0E4736-00F067AA0BA902B7-01  ");
        Assert.Equal(TraceId, valid.TraceId);
        Assert.Equal(SpanId, valid.ParentSpanId);

        foreach (var header in new[]
        {
            null,
            "",
            "nonsense",
            "01-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
            "00-00000000000000000000000000000000-00f067aa0ba902b7-01",
            "00-4bf92f3577b34da6a3ce929d0e0e4736-0000000000000000-01",
        })
        {
            var fresh = OctriMonitoring.TraceFromHeader(header);
            Assert.Matches("^[0-9a-f]{32}$", fresh.TraceId);
            Assert.NotEqual(new string('0', 32), fresh.TraceId);
            Assert.Null(fresh.ParentSpanId);
        }
    }

    [Fact]
    public void Small_helpers()
    {
        Assert.Equal("req_42", OctriMonitoring.RequestIdFromHeader(" req_42 "));
        Assert.Null(OctriMonitoring.RequestIdFromHeader("   "));
        Assert.Null(OctriMonitoring.RequestIdFromHeader(null));
        Assert.Equal(200, OctriMonitoring.RequestIdFromHeader(new string('x', 300))!.Length);
        Assert.Equal("/reset", OctriMonitoring.RequestPath("/reset?token=secret"));
        Assert.Equal("/orders", OctriMonitoring.RequestPath("/orders#note"));
        Assert.Equal("", OctriMonitoring.RequestPath(null));
        Assert.Matches("^[0-9a-f]{16}$", OctriMonitoring.NewSpanId());
    }

    [Fact]
    public async Task Unsafe_event_ids_are_replaced()
    {
        foreach (var id in new[] { "  event-123  ", " \t ", "bad\r\nX-Injected: true", new string('x', 257), "é" })
        {
            OctriMonitoring.CaptureEvent("test", new EventOptions { EventId = id });
        }

        var ids = (await _receiver.Payloads()).Select(payload => payload.GetProperty("eventId").GetString()!).ToList();
        Assert.Equal("event-123", ids[0]);
        Assert.Equal(5, ids.Count);
        Assert.All(ids.Skip(1), id => Assert.Matches("^[0-9a-f]{32}$", id));
    }

    [Fact]
    public async Task An_unsafe_token_is_never_sent()
    {
        _receiver.Start(options => options.Token = "token\r\nX-Injected: true");
        OctriMonitoring.CaptureEvent("suppressed");
        Assert.Empty(await _receiver.Payloads());
    }

    [Fact]
    public async Task Invalid_spans_are_suppressed()
    {
        var now = DateTimeOffset.UtcNow;
        OctriMonitoring.CaptureSpan(null!);
        OctriMonitoring.CaptureSpan(new Span("", "span-1", "test", now));
        OctriMonitoring.CaptureSpan(new Span("trace-1", "span-1", " ", now));
        OctriMonitoring.CaptureSpan(new Span("trace-1", "span-1", "test", default));
        OctriMonitoring.CaptureSpan(new Span(new string('0', 32), new string('0', 16), "test", now));
        Assert.Empty(await _receiver.Payloads());

        OctriMonitoring.CaptureSpan(new Span("trace-1", "span-1", "test", now) { EndTime = now.AddMilliseconds(5), Status = SpanStatus.Error });
        await _receiver.Payloads();
        var request = Assert.Single(_receiver.Requests);
        Assert.Equal("/traces", request.Path);
        Assert.Equal("trace-1:span-1", request.Headers["idempotency-key"]);
        Assert.Equal("error", request.Body.GetProperty("status").GetString());
        Assert.Equal("server", request.Body.GetProperty("service").GetString());
        Assert.False(request.Body.TryGetProperty("parentSpanId", out _));
    }

    private sealed class HostileException : Exception
    {
        public override string Message => throw new InvalidOperationException("no message");
    }

    private sealed class Hostile
    {
        public override string ToString() => throw new InvalidOperationException("no text");
    }

    [Fact]
    public async Task Data_that_cannot_be_read_is_dropped_and_never_thrown()
    {
        OctriMonitoring.CaptureError(null!);
        OctriMonitoring.CaptureError(new HostileException());
        OctriMonitoring.CaptureEvent("hostile", new EventOptions { Context = new Dictionary<string, object?> { ["value"] = new Hostile() } });
        OctriMonitoring.AddScrubFields(null!);
        Assert.Empty(await _receiver.Payloads());

        OctriMonitoring.CaptureEvent(null!);
        Assert.Equal("", (await _receiver.Single()).GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_hook_can_drop_by_path_and_a_failing_hook_drops_the_payload()
    {
        OctriMonitoring.SetBeforeSend(payload => payload.TryGetValue("path", out var path) && Equals(path, "/health") ? null : payload);
        OctriMonitoring.CaptureEvent("no path");
        OctriMonitoring.CaptureEvent("probe", new EventOptions { Path = "/health" });
        OctriMonitoring.SetBeforeSend(payload => throw new InvalidOperationException((string?)payload["message"]));
        OctriMonitoring.CaptureEvent("unhooked");
        Assert.Equal("no path", (await _receiver.Single()).GetProperty("message").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://monitoring.example.com")]
    public void An_unusable_url_leaves_monitoring_off(string? url)
    {
        OctriMonitoring.Init(new OctriOptions { Url = url });
        Assert.False(OctriMonitoring.IsEnabled);
        OctriMonitoring.CaptureEvent("nothing");
        OctriMonitoring.Init(null!);
        Assert.False(OctriMonitoring.IsEnabled);
    }

    // ─── Queue, batching, flush and shutdown ────────────────────────────────

    [Fact]
    public async Task Payloads_that_pile_up_are_sent_together_in_order()
    {
        var gate = new TaskCompletionSource();
        using var receiver = new Receiver(async (_, _) =>
        {
            await gate.Task;
            return HttpStatusCode.Accepted;
        });
        for (var index = 0; index < 120; index++) OctriMonitoring.CaptureEvent("event " + index);
        OctriMonitoring.CaptureSpan(new Span("t", "s", "span", DateTimeOffset.UtcNow));
        gate.SetResult();

        var messages = (await receiver.Payloads("/ingest")).Select(payload => payload.GetProperty("message").GetString());
        Assert.Equal(Enumerable.Range(0, 120).Select(index => "event " + index), messages);
        Assert.InRange(receiver.Requests.Count, 4, 6);
        Assert.All(receiver.Requests, request => Assert.True(request.Body.ValueKind != JsonValueKind.Array || request.Body.GetArrayLength() is > 1 and <= 50));
        Assert.Equal(receiver.Requests.Count, receiver.Requests.Select(request => request.Headers["idempotency-key"]).Distinct().Count());
        Assert.Equal("/traces", receiver.Requests[^1].Path);
    }

    [Fact]
    public async Task Interleaved_events_and_spans_still_share_requests()
    {
        var gate = new TaskCompletionSource();
        using var receiver = new Receiver(async (_, _) =>
        {
            await gate.Task;
            return HttpStatusCode.Accepted;
        });
        for (var index = 0; index < 40; index++)
        {
            OctriMonitoring.CaptureEvent("event " + index);
            OctriMonitoring.CaptureSpan(new Span("t", "s" + index, "span " + index, DateTimeOffset.UtcNow));
        }

        var flushed = OctriMonitoring.FlushAsync(TimeSpan.FromSeconds(10));
        for (var index = 0; index < 40; index++) OctriMonitoring.CaptureEvent("later " + index);
        gate.SetResult();
        Assert.True(await flushed);
        Assert.Equal(40, receiver.Requests.Where(request => request.Path == "/traces").Sum(request => request.Body.ValueKind == JsonValueKind.Array ? request.Body.GetArrayLength() : 1));

        var messages = (await receiver.Payloads("/ingest")).Select(payload => payload.GetProperty("message").GetString());
        Assert.Equal(Enumerable.Range(0, 40).Select(index => "event " + index).Concat(Enumerable.Range(0, 40).Select(index => "later " + index)), messages);
        Assert.InRange(receiver.Requests.Count, 3, 6);
    }

    [Fact]
    public async Task A_refused_batch_is_sent_again_one_by_one()
    {
        var gate = new TaskCompletionSource();
        using var receiver = new Receiver(async (raw, _) =>
        {
            await gate.Task;
            return raw.StartsWith('[') || raw.Contains("poison", StringComparison.Ordinal) ? HttpStatusCode.BadRequest : HttpStatusCode.Accepted;
        });
        foreach (var message in new[] { "first", "good", "poison", "fine" }) OctriMonitoring.CaptureEvent(message);
        gate.SetResult();
        await receiver.Payloads();

        var single = receiver.Requests.Where(request => request.Body.ValueKind == JsonValueKind.Object).Select(request => request.Body.GetProperty("message").GetString());
        Assert.Superset(new HashSet<string?> { "good", "poison", "fine" }, single.ToHashSet());
    }

    [Fact]
    public async Task A_full_queue_drops_new_payloads_without_waiting()
    {
        var gate = new TaskCompletionSource();
        using var receiver = new Receiver(async (_, _) =>
        {
            await gate.Task;
            return HttpStatusCode.Accepted;
        });
        receiver.Start(options => options.MaxQueueSize = 10);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var index = 0; index < 5000; index++) OctriMonitoring.CaptureEvent("event");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
        gate.SetResult();

        Assert.Equal(10, (await receiver.Payloads()).Count);
    }

    [Fact]
    public async Task Flush_reports_whether_it_finished()
    {
        Assert.True(await OctriMonitoring.FlushAsync(TimeSpan.Zero));
        var gate = new TaskCompletionSource();
        using var receiver = new Receiver(async (_, _) =>
        {
            await gate.Task;
            return HttpStatusCode.Accepted;
        });
        OctriMonitoring.CaptureEvent("slow");
        Assert.False(await OctriMonitoring.FlushAsync(TimeSpan.FromMilliseconds(50)));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        Assert.False(await OctriMonitoring.FlushAsync(TimeSpan.FromSeconds(30), cancelled.Token));
        gate.SetResult();
        Assert.True(await OctriMonitoring.FlushAsync());
    }

    [Fact]
    public async Task Shutdown_sends_what_is_queued_and_stops_accepting_more()
    {
        OctriMonitoring.CaptureEvent("last words");
        Assert.True(await OctriMonitoring.ShutdownAsync());
        Assert.False(OctriMonitoring.IsEnabled);
        OctriMonitoring.CaptureEvent("too late");
        Assert.Equal("last words", (await _receiver.Single()).GetProperty("message").GetString());

        _receiver.Start();
        OctriMonitoring.CaptureEvent("back");
        Assert.Equal(2, (await _receiver.Payloads()).Count);
    }

    [Fact]
    public async Task A_failing_transport_is_suppressed_and_the_queue_moves_on()
    {
        var failed = 0;
        using var receiver = new Receiver((_, _) => Interlocked.Increment(ref failed) == 1
            ? throw new InvalidOperationException("transport")
            : Task.FromResult(HttpStatusCode.Accepted));
        OctriMonitoring.CaptureEvent("lost");
        Assert.True(await OctriMonitoring.FlushAsync());
        OctriMonitoring.CaptureEvent("kept");
        Assert.Equal(2, (await receiver.Payloads()).Count);
    }

    [Fact]
    public async Task Capturing_from_many_threads_loses_nothing()
    {
        Parallel.For(0, 400, index => OctriMonitoring.CaptureEvent("event", new EventOptions { EventId = "e" + index }));
        Assert.Equal(400, (await _receiver.Payloads()).Select(payload => payload.GetProperty("eventId").GetString()).Distinct().Count());
    }

    [Fact]
    public void Ids_are_random() => Assert.Equal(1000, Enumerable.Range(0, 1000).Select(_ => Ids.Random(8)).Distinct().Count());
}
