# Changelog

## 1.0.0

First public release.

- `CaptureError` reports an exception with original source context for each stack
  frame in your own code. Async methods, lambdas and local functions are shown
  under the names you gave them.
- `CaptureEvent` and `CaptureSpan` send your own events and spans, with
  idempotent, best-effort delivery.
- Request and sub-span timing, drawn as a waterfall in the dashboard: `StartSpan`,
  `WithSpan`, `WithSpanAsync`, `Instrument`, `InstrumentFunction`, and
  `AutoInstrument` for `HttpClient` and Entity Framework Core.
- W3C `traceparent` propagation, so a server error links to the client SDK error
  for the same request.
- A bounded queue that sends in the background, with `FlushAsync` and
  `ShutdownAsync`.
- Credentials and direct identifiers are redacted before anything is sent.
  `AddScrubFields` adds your own key names and `SetBeforeSend` sees each payload
  first.
- `Octri.AspNetCore` adds `app.UseOctri()`, which times requests and reports
  unhandled exceptions.
