using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Octri.Tests;
using Xunit;

namespace Octri.AspNetCore.Tests;

public sealed class MiddlewareTests : IAsyncLifetime
{
    private const string Traceparent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
    private readonly Receiver _receiver = new();
    private readonly HttpClient _client = new();
    private WebApplication? _app;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _client.Dispose();
        if (_app is not null) await _app.DisposeAsync();
        ((IDisposable)_receiver).Dispose();
    }

    private async Task Serve(Action<WebApplication> configure)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        configure(_app);
        await _app.StartAsync();
        _client.BaseAddress = new Uri(_app.Urls.Single());
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, bool traced = true)
    {
        var request = new HttpRequestMessage(method, path);
        if (traced) request.Headers.Add("traceparent", Traceparent);
        request.Headers.Add("X-Request-Id", " req_42 ");
        return _client.SendAsync(request);
    }

    private async Task<(JsonElement? Error, JsonElement Span)> Reported()
    {
        var spans = await _receiver.Payloads("/traces");
        var errors = await _receiver.Payloads("/ingest");
        return (errors.Count == 0 ? null : Assert.Single(errors), spans[^1]);
    }

    [Fact]
    public async Task An_unhandled_exception_is_reported_under_the_callers_trace()
    {
        await Serve(app =>
        {
            app.UseOctri();
            app.MapPost("/orders/{id}", async (string id) =>
            {
                await Task.Yield();
                if (id.Length > 0) throw new InvalidOperationException("payments timed out");
                return "ok";
            });
        });
        Assert.Equal(HttpStatusCode.InternalServerError, (await Send(HttpMethod.Post, "/orders/42?token=secret")).StatusCode);

        var (error, span) = await Reported();
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", error!.Value.GetProperty("traceId").GetString());
        Assert.Equal("req_42", error.Value.GetProperty("requestId").GetString());
        Assert.Equal("POST", error.Value.GetProperty("method").GetString());
        Assert.Equal("/orders/42", error.Value.GetProperty("path").GetString());
        Assert.Equal(500, error.Value.GetProperty("statusCode").GetInt32());
        Assert.True(error.Value.GetProperty("error").GetProperty("frames")[0].GetProperty("inApp").GetBoolean());
        Assert.Equal("POST /orders/42", span.GetProperty("name").GetString());
        Assert.Equal("00f067aa0ba902b7", span.GetProperty("parentSpanId").GetString());
        Assert.Equal("error", span.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_exception_handler_on_either_side_is_no_obstacle(bool octriFirst)
    {
        await Serve(app =>
        {
            if (octriFirst) app.UseOctri();
            app.UseExceptionHandler(errors => errors.Run(context => context.Response.WriteAsync("sorry")));
            if (!octriFirst) app.UseOctri();
            app.MapGet("/orders", string () => throw new InvalidOperationException("boom"));
        });
        Assert.Equal("sorry", await (await Send(HttpMethod.Get, "/orders", traced: false)).Content.ReadAsStringAsync());

        var (error, span) = await Reported();
        Assert.Equal("boom", error!.Value.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(error.Value.GetProperty("traceId").GetString(), span.GetProperty("traceId").GetString());
        Assert.False(span.TryGetProperty("parentSpanId", out _));
        Assert.Equal("error", span.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Sub_spans_nest_under_the_request()
    {
        await Serve(app =>
        {
            app.UsePathBase("/api");
            app.UseOctri();
            app.MapGet("/orders", () => OctriMonitoring.WithSpanAsync("orders.list", async () =>
            {
                await Task.Yield();
                return "ok";
            }, "db"));
        });
        (await Send(HttpMethod.Get, "/api/orders")).EnsureSuccessStatusCode();

        var spans = await _receiver.Payloads("/traces");
        Assert.Equal(2, spans.Count);
        Assert.Equal("GET /api/orders", spans[1].GetProperty("name").GetString());
        Assert.Equal("ok", spans[1].GetProperty("status").GetString());
        Assert.Equal(spans[1].GetProperty("spanId").GetString(), spans[0].GetProperty("parentSpanId").GetString());
    }

    [Fact]
    public async Task A_callers_mistake_is_not_an_error()
    {
        await Serve(app =>
        {
            app.UseOctri();
            app.MapGet("/bad", string () => throw new BadHttpRequestException("malformed"));
            app.MapGet("/gone", (HttpContext context) =>
            {
                context.Features.Get<IHttpRequestLifetimeFeature>()!.Abort();
                return Task.Delay(-1, context.RequestAborted);
            });
        });
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Get, "/bad")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/missing")).StatusCode);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Send(HttpMethod.Get, "/gone"));
        for (var wait = 0; wait < 100 && (await _receiver.Payloads("/traces")).Count < 3; wait++) await Task.Delay(20);

        Assert.Empty(await _receiver.Payloads("/ingest"));
        Assert.All(await _receiver.Payloads("/traces"), span => Assert.Equal("ok", span.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Without_init_the_pipeline_runs_untouched()
    {
        await OctriMonitoring.ShutdownAsync();
        await Serve(app =>
        {
            app.UseOctri();
            app.MapGet("/", () => "ok");
        });
        (await Send(HttpMethod.Get, "/")).EnsureSuccessStatusCode();
        Assert.Empty(_receiver.Requests);
    }
}
