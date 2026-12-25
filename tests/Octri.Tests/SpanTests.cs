using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Octri.Tests;

public sealed class SpanTests : IDisposable
{
    private static readonly SpanContext Request = new("4bf92f3577b34da6a3ce929d0e0e4736", "00f067aa0ba902b7");
    private readonly Receiver _receiver = new();

    public void Dispose() => ((IDisposable)_receiver).Dispose();

    private static string? Text(JsonElement span, string field) => span.TryGetProperty(field, out var value) ? value.GetString() : null;

    private async Task<Dictionary<string, JsonElement>> Spans() =>
        (await _receiver.Payloads("/traces")).ToDictionary(span => Text(span, "name")!);

    [Fact]
    public async Task Spans_nest_through_async_work()
    {
        var result = await OctriMonitoring.RunWithSpanContext(Request, async () =>
        {
            await Task.Yield();
            return await OctriMonitoring.WithSpanAsync("outer", async () =>
            {
                await Task.Yield();
                OctriMonitoring.WithSpan("inner", () => { }, "cache");
                using (OctriMonitoring.StartSpan("manual")) await Task.Yield();
                return 42;
            }, "db");
        });

        Assert.Equal(42, result);
        Assert.Null(OctriMonitoring.CurrentSpanContext);
        var spans = await Spans();
        Assert.Equal(3, spans.Count);
        Assert.All(spans.Values, span => Assert.Equal(Request.TraceId, Text(span, "traceId")));
        Assert.Equal(Request.SpanId, Text(spans["outer"], "parentSpanId"));
        Assert.Equal("db", Text(spans["outer"], "service"));
        Assert.Equal(Text(spans["outer"], "spanId"), Text(spans["inner"], "parentSpanId"));
        Assert.Equal("cache", Text(spans["inner"], "service"));
        Assert.Equal(Text(spans["outer"], "spanId"), Text(spans["manual"], "parentSpanId"));
        Assert.Equal("server", Text(spans["manual"], "service"));
    }

    [Fact]
    public async Task A_failure_marks_the_span_and_reaches_the_caller()
    {
        await OctriMonitoring.RunWithSpanContext(Request, async () =>
        {
            Assert.Throws<InvalidOperationException>(() => OctriMonitoring.WithSpan("sync", () => throw new InvalidOperationException()));
            await Assert.ThrowsAsync<InvalidOperationException>(() => OctriMonitoring.WithSpanAsync("async", async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException();
            }));
            var span = OctriMonitoring.StartSpan("failed");
            span.Fail();
            span.Finish();
            span.Finish(SpanStatus.Ok);
        });

        var spans = await Spans();
        Assert.Equal(3, spans.Count);
        Assert.All(spans.Values, span => Assert.Equal("error", Text(span, "status")));
    }

    [Fact]
    public async Task Outside_a_request_nothing_is_reported()
    {
        using (OctriMonitoring.StartSpan("orphan")) Assert.Equal(1, OctriMonitoring.WithSpan("orphan", () => 1));
        Assert.Empty(await _receiver.Payloads());
    }

    [Fact]
    public async Task An_error_joins_the_active_trace()
    {
        OctriMonitoring.RunWithSpanContext(Request, () =>
        {
            OctriMonitoring.CaptureError(new InvalidOperationException("x"));
            return 0;
        });
        Assert.Equal(Request.TraceId, Text(await _receiver.Single(), "traceId"));
    }

    // ─── Instrumentation ────────────────────────────────────────────────────

    public interface IOrders
    {
        string Region { get; }

        int Count(int page);

        Task<string> Find(string id);

        ValueTask<string> Quick(string id);

        ValueTask Touch();

        void Broken();
    }

    private sealed class Orders : IOrders
    {
        public string Region => "eu";

        public int Count(int page) => page * 10;

        public async Task<string> Find(string id)
        {
            await Task.Delay(20);
            return id;
        }

        public async ValueTask<string> Quick(string id)
        {
            await Task.Yield();
            return id;
        }

        public async ValueTask Touch() => await Task.Yield();

        public void Broken() => throw new KeyNotFoundException("order");
    }

    [Fact]
    public async Task Instrument_times_calls_through_an_interface()
    {
        var orders = OctriMonitoring.Instrument<IOrders>(new Orders(), new InstrumentOptions
        {
            Op = "db",
            Name = (method, arguments) => "orders." + method + "/" + arguments.Count,
        });
        await OctriMonitoring.RunWithSpanContext(Request, async () =>
        {
            Assert.Equal("eu", orders.Region);
            Assert.Equal(20, orders.Count(2));
            Assert.Equal("a", await orders.Find("a"));
            Assert.Equal("b", await orders.Quick("b"));
            await orders.Touch();
            Assert.Throws<KeyNotFoundException>(orders.Broken);
        });

        var spans = await Spans();
        Assert.Equal(new[] { "orders.Broken/0", "orders.Count/1", "orders.Find/1", "orders.Quick/1", "orders.Touch/0" }, spans.Keys.Order());
        Assert.Equal("error", Text(spans["orders.Broken/0"], "status"));
        var find = spans["orders.Find/1"];
        Assert.True(find.GetProperty("endTime").GetDateTime() - find.GetProperty("startTime").GetDateTime() >= TimeSpan.FromMilliseconds(15));
    }

    [Fact]
    public async Task Instrument_can_be_limited_to_methods_and_leaves_classes_alone()
    {
        var target = new Orders();
        Assert.Same(target, OctriMonitoring.Instrument(target));
        var orders = OctriMonitoring.Instrument<IOrders>(target, new InstrumentOptions { Methods = new[] { "Find" } });
        await OctriMonitoring.RunWithSpanContext(Request, async () =>
        {
            orders.Count(1);
            await orders.Find("a");
        });
        Assert.Equal("Find", Assert.Single(await Spans()).Key);
    }

    [Fact]
    public async Task InstrumentFunction_wraps_plain_functions()
    {
        var add = OctriMonitoring.InstrumentFunction((int a, int b) => a + b, "add");
        var load = OctriMonitoring.InstrumentFunction(async (string id) =>
        {
            await Task.Yield();
            return id;
        }, "load", "cache");
        var now = OctriMonitoring.InstrumentFunction(() => 7, "now");
        await OctriMonitoring.RunWithSpanContext(Request, async () =>
        {
            Assert.Equal(3, add(1, 2));
            Assert.Equal("a", await load("a"));
            Assert.Equal(7, now());
        });
        Assert.Equal(new[] { "add", "load", "now" }, (await Spans()).Keys.Order());
    }

    // ─── Outbound HTTP and Entity Framework ─────────────────────────────────

    private sealed class Upstream : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri!.AbsolutePath == "/down"
                ? throw new HttpRequestException("down")
                : Task.FromResult(new HttpResponseMessage(request.RequestUri.AbsolutePath == "/500" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK));
    }

    [Fact]
    public async Task The_handler_reports_each_request_and_skips_monitoring()
    {
        using var client = new HttpClient(new OctriHttpHandler(new Upstream()));
        await client.GetAsync(new Uri("https://pay.example.com/untraced"));
        await OctriMonitoring.RunWithSpanContext(Request, async () =>
        {
            await client.GetAsync(new Uri("https://pay.example.com:8443/charges?key=secret"));
            await client.GetAsync(new Uri("https://pay.example.com/500"));
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri("https://pay.example.com/down")));
            await client.GetAsync(new Uri("https://monitoring.example.com/health"));
        });

        var spans = await Spans();
        Assert.Equal(3, spans.Count);
        Assert.Equal("ok", Text(spans["GET pay.example.com:8443/charges"], "status"));
        Assert.Equal("http", Text(spans["GET pay.example.com:8443/charges"], "service"));
        Assert.Equal("error", Text(spans["GET pay.example.com/500"], "status"));
        Assert.Equal("error", Text(spans["GET pay.example.com/down"], "status"));
    }

    private sealed class Shop : DbContext
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) => optionsBuilder.UseSqlite("Data Source=:memory:");
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";
    }

    [Fact]
    public async Task AutoInstrument_traces_http_clients_and_entity_framework()
    {
        OctriMonitoring.AutoInstrument();
        OctriMonitoring.AutoInstrument();
        using var server = new HttpListener();
        var port = Random.Shared.Next(20000, 60000);
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        var serving = Task.Run(async () =>
        {
            for (var index = 0; index < 2; index++)
            {
                var context = await server.GetContextAsync();
                context.Response.StatusCode = context.Request.Url!.AbsolutePath == "/broken" ? 503 : 200;
                context.Response.Close();
            }
        });

        using var plain = new HttpClient();
        using var handled = new HttpClient(new OctriHttpHandler(new SocketsHttpHandler()));
        await using var shop = new Shop();
        await shop.Database.OpenConnectionAsync();
        await shop.Database.EnsureCreatedAsync();
        await OctriMonitoring.RunWithSpanContext(Request, async () =>
        {
            await plain.GetAsync(new Uri($"http://127.0.0.1:{port}/plain?token=secret"));
            await handled.GetAsync(new Uri($"http://127.0.0.1:{port}/broken"));
            await shop.Items.Where(item => item.Name == "hunter2").ToListAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => shop.Database.ExecuteSqlRawAsync("DELETE FROM missing WHERE id = 1 AND x = 2"));
        });
        await serving;

        var spans = await Spans();
        Assert.Equal(4, spans.Count);
        Assert.Equal("ok", Text(spans[$"GET 127.0.0.1:{port}/plain"], "status"));
        Assert.Equal("error", Text(spans[$"GET 127.0.0.1:{port}/broken"], "status"));
        Assert.Equal("error", Text(spans["DELETE FROM missing WHERE id ="], "status"));
        var select = Assert.Single(spans, span => span.Key.StartsWith("SELECT", StringComparison.Ordinal)).Value;
        Assert.Equal("db", Text(select, "service"));
        Assert.Equal(Request.SpanId, Text(select, "parentSpanId"));
        Assert.All(spans.Values, span => Assert.DoesNotContain("secret", span.GetRawText(), StringComparison.Ordinal));
    }
}
