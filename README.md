# Octri (.NET)

**Error and performance monitoring for .NET services.** Report exceptions with
original source context per stack frame, time every request and the work inside
it into a waterfall, and join each server error to the client SDK error for the
same request through the W3C `traceparent` header. In the dashboard you see the
full client and server stack under one trace.

Octri turns an OpenAPI spec into a documentation site, client SDKs for twelve
languages, an MCP server your AI assistant can call, and monitoring for the
API behind them. This package is the .NET monitoring runtime, and it works on
its own: a generated Octri API SDK is not required. See
[octri.dev/monitoring](https://octri.dev/monitoring).

| Package | For | Targets |
|---|---|---|
| `Octri` | Any .NET application | `net10.0`, `netstandard2.0` |
| `Octri.AspNetCore` | The request middleware | `net10.0`, `net8.0` |

The middleware is a package of its own so that a console app or a library never
pulls in ASP.NET Core. On `net10.0` neither package has a NuGet dependency.

## Install

```bash
dotnet add package Octri.AspNetCore
```

That brings `Octri` with it. Outside ASP.NET Core, install `Octri` alone:

```bash
dotnet add package Octri
```

## Setup

```csharp
using Octri;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

OctriMonitoring.Init(new OctriOptions
{
    Url = "https://monitoring.example.com",
    Token = Environment.GetEnvironmentVariable("OCTRI_TOKEN"),
    Environment = "<your project id>",
    Release = Environment.GetEnvironmentVariable("GIT_SHA"), // optional
});
OctriMonitoring.AutoInstrument(); // optional: HttpClient and Entity Framework Core

app.UseOctri(); // before the middleware and endpoints you want watched
app.MapGet("/orders", () => "ok");
app.Run();
```

Hosted users can copy the project-scoped URL, token, and environment from the
Monitoring connection settings (or its API). Leave `Token` empty only when
pointing at an open self-hosted ingest endpoint. Every request carries an
idempotency key.

Enable Monitoring for this project in the dashboard (or its API) before
deploying. Enabling it creates or rotates the project ingest token; events are
rejected while Monitoring is off. This SDK configures local reporting only and
cannot enable Monitoring for a project.

`UseOctri` times each request, reports exceptions your code did not handle with
the incoming `X-Request-Id`, and throws them on so your own error handling still
answers. It works before or after `UseExceptionHandler`. A 404, a malformed
request and a caller who hung up are not errors and are not reported.

## Standalone events

No generated API SDK is required to send your own events:

```csharp
OctriMonitoring.CaptureEvent("checkout.completed", new EventOptions
{
    User = new Dictionary<string, object?> { ["id"] = customer.Id },
    Tags = new Dictionary<string, object?> { ["region"] = "eu-west", ["plan"] = "growth" },
    Context = new Dictionary<string, object?> { ["orderId"] = order.Id, ["total"] = order.Total },
});
```

`EventOptions` also carries `Level`, `Breadcrumbs`, `Fingerprint`, `OperationId`,
`Method`, `Path`, `StatusCode`, `LatencyMs`, `Attempt`, `RequestId`, `Trace`,
`SpanId` and `Timestamp`. Set `EventId` to make a retried delivery idempotent.

## Reporting an error

```csharp
try
{
    await payments.ChargeAsync(order);
}
catch (PaymentException error)
{
    OctriMonitoring.CaptureError(error, new ErrorOptions
    {
        Method = "POST",
        Path = "/orders",
        StatusCode = 502,
    });
}
```

`OctriMonitoring.CaptureError(error)` reports without the request metadata.
During a request the error joins that request's trace by itself.

Line numbers come from your `.pdb` files, so deploy them with your assemblies;
`dotnet publish` does this unless you turned it off. The lines around each frame
are read from your source when it is on the machine. When it is not, upload it
once per release with the [Octri CLI](https://github.com/octridev/octri-cli)
and the dashboard fills them in.

## Sub-spans (where time goes)

`AutoInstrument` traces `HttpClient` and Entity Framework Core during a request.
Time anything else with a small helper:

```csharp
var orders = await OctriMonitoring.WithSpanAsync("orders.list", () => repository.ListAsync(), "db");
```

Or manage a span directly:

```csharp
using (var span = OctriMonitoring.StartSpan("report.render", "cache"))
{
    if (!Render()) span.Fail();
}
```

Or trace every call through an interface, where you register it:

```csharp
builder.Services.AddSingleton<IOrderRepository>(
    OctriMonitoring.Instrument<IOrderRepository>(new SqlOrderRepository(), new InstrumentOptions { Op = "db" }));
```

Spans follow `async` calls, so nested ones nest correctly. The label (`db`,
`cache`, `http`, and so on) color-codes the waterfall. Requests to the monitoring
backend are never traced (no feedback loop).

On .NET Framework `HttpClient` publishes nothing to listen to. Put a handler in
front of it instead:

```csharp
var client = new HttpClient(new OctriHttpHandler(new HttpClientHandler()));
```

## Joining the caller's trace yourself

The middleware does this for ASP.NET Core. In a queue consumer or a job, read
the header and make it the active span:

```csharp
var trace = OctriMonitoring.TraceFromHeader(message.Headers["traceparent"]);
var started = DateTimeOffset.UtcNow;
var spanId = OctriMonitoring.NewSpanId();

await OctriMonitoring.RunWithSpanContext(new SpanContext(trace.TraceId, spanId), () => HandleAsync(message));

OctriMonitoring.CaptureSpan(new Span(trace.TraceId, spanId, "orders.consume", started)
{
    ParentSpanId = trace.ParentSpanId,
    EndTime = DateTimeOffset.UtcNow,
});
```

`TraceFromHeader(null)` starts a fresh trace, so the same code works for messages
that arrive without a header.

## Delivery

No call waits for the network or throws. Payloads go into a queue that one
background task empties, and what piled up behind a request is sent together.
The queue holds 1,000 payloads (`MaxQueueSize`). When it is full, new ones are
dropped, so a monitoring outage costs a fixed amount of memory and nothing else.

What is still queued is sent when the process exits, for up to two seconds. Wait
for it yourself where a process ends without warning, such as a serverless
function:

```csharp
await OctriMonitoring.FlushAsync(TimeSpan.FromSeconds(2));
```

`ShutdownAsync` does the same and then stops reporting.

---

## What gets redacted

Payloads are scrubbed on the way out, so a credential that ended up in a log
line or a context object never reaches the dashboard.

Any key whose name looks like a credential (`password`, `secret`, `token`,
`apiKey`, `authorization`, `cookie`, `ssn` and the rest of the usual list) has
its value replaced with `[redacted]`, at any depth. Matching ignores case and
separators, so `api_key`, `apiKey` and `X-API-KEY` are all the same key.

Free text is swept too: the message, an error message and its stack, and
anything else you send as a string. Bearer tokens, JWTs, card numbers and email
addresses come out as `[redacted]`. A card number has to pass the Luhn check
first, so an order number or a timestamp survives.

`user.id` is retained so the dashboard can count affected users. Direct
identifier keys in `user`, including `email`, `phone`, `address`, `userAgent`,
and `ipAddress`, are replaced with `[redacted]` before sending. Other strings
inside `user` are not scanned as free text, so do not put personal data there.

Redaction is not consent management. This SDK does not collect or record
end-user consent; call capture methods only after your application decides it
may send data. Use the hook below to remove fields or drop events.

Add your own key names:

```csharp
OctriMonitoring.AddScrubFields("accountNumber", "otp");
```

Or take the payload yourself, and return `null` to drop the event:

```csharp
OctriMonitoring.SetBeforeSend(payload =>
    payload.TryGetValue("path", out var path) && Equals(path, "/health") ? null : payload);
```

Redaction runs after your hook, so a hook cannot leak a credential by accident.

## The rest of Octri

| Product | What it does |
|---|---|
| [API Studio](https://octri.dev/api-studio) | Your OpenAPI spec becomes a hosted documentation site with a live request playground, editable page by page. |
| [SDK Studio](https://octri.dev/sdk-studio) | The same spec becomes client libraries for twelve languages, versioned and released together. |
| [MCP](https://octri.dev/mcp) | Your endpoints and docs become tools an AI assistant can call, generated from the same spec. |
| [Monitoring](https://octri.dev/monitoring) | Errors, traces, uptime and releases for the API, joined to the SDK calls that reached it. |

### Monitoring runtimes

- [Node](https://github.com/octridev/octri-node)
- [Python](https://github.com/octridev/octri-python)
- [Go](https://github.com/octridev/octri-go)
- [Ruby](https://github.com/octridev/octri-ruby)
- [Rust](https://github.com/octridev/octri-rust)
- [PHP](https://github.com/octridev/octri-php)
- [Java](https://github.com/octridev/octri-java)
- [Kotlin](https://github.com/octridev/octri-kotlin)
- [Swift](https://github.com/octridev/octri-swift)
- [Dart](https://github.com/octridev/octri-dart)
- [C#](https://github.com/octridev/octri-csharp)
- [Elixir](https://github.com/octridev/octri-elixir)

### More

- [Documentation](https://octri.dev/developers)
- [Pricing](https://octri.dev/pricing)
- [Changelog](https://github.com/octridev/octri-csharp/blob/main/CHANGELOG.md)

MIT licensed.
