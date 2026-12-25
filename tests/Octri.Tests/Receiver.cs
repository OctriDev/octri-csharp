using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Octri;
using Xunit;

// The reporter is one per process, so tests that use it take turns.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Octri.Tests;

/// <summary>A payload as it arrived at the ingest endpoint.</summary>
public sealed record Received(string Path, IReadOnlyDictionary<string, string> Headers, string Raw, JsonElement Body);

/// <summary>Stands in for the monitoring service.</summary>
public sealed class Receiver : HttpMessageHandler, IDisposable
{
    private readonly List<Received> _received = new();
    private readonly Func<string, CancellationToken, Task<HttpStatusCode>> _answer;

    public Receiver(Func<string, CancellationToken, Task<HttpStatusCode>>? answer = null)
    {
        _answer = answer ?? ((_, _) => Task.FromResult(HttpStatusCode.Accepted));
        Start();
    }

    /// <summary>One entry per HTTP request.</summary>
    public IReadOnlyList<Received> Requests
    {
        get
        {
            lock (_received) return _received.ToList();
        }
    }

    public void Start(Action<OctriOptions>? configure = null)
    {
        var options = new OctriOptions
        {
            Url = "https://monitoring.example.com/",
            Environment = "project-1",
            HttpHandler = this,
        };
        configure?.Invoke(options);
        OctriMonitoring.Init(options);
    }

    /// <summary>Every payload, with batches taken apart.</summary>
    public async Task<IReadOnlyList<JsonElement>> Payloads(string? path = null)
    {
        Assert.True(await OctriMonitoring.FlushAsync(TimeSpan.FromSeconds(10)));
        return Requests
            .Where(request => path is null || request.Path == path)
            .SelectMany(request => request.Body.ValueKind == JsonValueKind.Array ? request.Body.EnumerateArray().ToArray() : new[] { request.Body })
            .ToList();
    }

    public async Task<JsonElement> Single(string? path = null) => Assert.Single(await Payloads(path));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var raw = await request.Content!.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.Concat(request.Content.Headers)
            .ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase);
        lock (_received) _received.Add(new Received(request.RequestUri!.AbsolutePath, headers, raw, JsonDocument.Parse(raw).RootElement));
        return new HttpResponseMessage(await _answer(raw, cancellationToken));
    }

    void IDisposable.Dispose()
    {
        OctriMonitoring.ShutdownAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
        OctriMonitoring.SetBeforeSend(null);
        base.Dispose();
    }
}
