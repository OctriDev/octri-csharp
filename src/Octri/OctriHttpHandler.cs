using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Octri.Internal;

namespace Octri;

/// <summary>
/// Turns every request an <see cref="HttpClient"/> makes during a traced request
/// into an <c>http</c> sub-span. Requests to the monitoring service are never
/// traced.
/// </summary>
/// <example>
/// <code>
/// var client = new HttpClient(new OctriHttpHandler(new HttpClientHandler()));
///
/// // or, with IHttpClientFactory
/// services.AddHttpClient("payments").AddHttpMessageHandler(() => new OctriHttpHandler());
/// </code>
/// </example>
public sealed class OctriHttpHandler : DelegatingHandler
{
    /// <summary>Creates a handler for <c>AddHttpMessageHandler</c>, which sets the inner one.</summary>
    public OctriHttpHandler()
    {
    }

    /// <summary>Creates a handler in front of another.</summary>
    /// <param name="innerHandler">The handler that sends the request.</param>
    public OctriHttpHandler(HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var span = HttpSpans.Start(request);
        if (span is null) return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        HttpResponseMessage? response = null;
        try
        {
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response;
        }
        finally
        {
            HttpSpans.Finish(request, span, response);
        }
    }

#if NET
    /// <inheritdoc />
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var span = HttpSpans.Start(request);
        if (span is null) return base.Send(request, cancellationToken);
        HttpResponseMessage? response = null;
        try
        {
            response = base.Send(request, cancellationToken);
            return response;
        }
        finally
        {
            HttpSpans.Finish(request, span, response);
        }
    }
#endif
}
