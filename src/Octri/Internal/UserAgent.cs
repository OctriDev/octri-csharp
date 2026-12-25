namespace Octri.Internal;

/// <summary>
/// What deliveries announce themselves as. A request with no agent, or a
/// generic one, can be refused by a firewall in front of the ingest endpoint.
/// </summary>
internal static class UserAgent
{
    public static readonly string Value =
        "octri-csharp/" + (typeof(UserAgent).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");
}
