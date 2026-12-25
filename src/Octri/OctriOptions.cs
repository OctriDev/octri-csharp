using System.Net.Http;

namespace Octri;

/// <summary>
/// Connection settings for one Octri monitoring project, passed to
/// <see cref="OctriMonitoring.Init(OctriOptions)"/>.
/// </summary>
/// <remarks>
/// Hosted users can copy the URL, token and environment from the Monitoring
/// connection settings in the dashboard.
/// </remarks>
public sealed class OctriOptions
{
    /// <summary>Base URL of the monitoring service, such as <c>https://monitoring.example.com</c>.</summary>
    public string? Url { get; set; }

    /// <summary>
    /// Project ingest token, sent as a bearer token on every request. Leave it
    /// empty only for an open self-hosted endpoint.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>The dashboard project id that events and spans are filed under.</summary>
    public string? Environment { get; set; }

    /// <summary>The release this process is running, such as a commit SHA.</summary>
    public string? Release { get; set; }

    /// <summary>
    /// How many payloads may wait to be sent. Once the queue is full new
    /// payloads are dropped, so an unreachable monitoring service costs a fixed
    /// amount of memory. Defaults to 1000.
    /// </summary>
    public int MaxQueueSize { get; set; } = 1000;

    /// <summary>
    /// The handler deliveries go through, for a custom proxy or certificate.
    /// It is not disposed. The platform default is used when this is null.
    /// </summary>
    public HttpMessageHandler? HttpHandler { get; set; }
}
