using Octri.AspNetCore;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Adds Octri monitoring to an ASP.NET Core pipeline.</summary>
public static class OctriApplicationBuilderExtensions
{
    /// <summary>
    /// Times every request and reports unhandled exceptions. Add it first, or
    /// right after <c>UseExceptionHandler</c> when you use that.
    /// </summary>
    /// <param name="app">The application.</param>
    /// <returns>The same application, for chaining.</returns>
    public static IApplicationBuilder UseOctri(this IApplicationBuilder app) => app.UseMiddleware<OctriMiddleware>();
}
