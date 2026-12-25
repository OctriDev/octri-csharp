using System.Text;

namespace Octri.Internal;

/// <summary>The resolved settings of one <c>Init</c> call.</summary>
internal sealed class Settings
{
    public Settings(string url, string? token, string? environment, string? release, int maxQueueSize, System.Net.Http.HttpMessageInvoker client)
    {
        Url = url;
        Token = token;
        Environment = environment;
        Release = release;
        MaxQueueSize = maxQueueSize;
        Client = client;
    }

    public string Url { get; }

    public string? Token { get; }

    public string? Environment { get; }

    public string? Release { get; }

    public int MaxQueueSize { get; }

    public System.Net.Http.HttpMessageInvoker Client { get; }
}

/// <summary>One serialized payload on its way out.</summary>
internal sealed class Delivery
{
    public Delivery(Settings settings, string path, string body, string idempotencyKey)
    {
        Settings = settings;
        Path = path;
        Body = body;
        IdempotencyKey = idempotencyKey;
        Size = Encoding.UTF8.GetByteCount(body);
    }

    public Settings Settings { get; }

    public string Path { get; }

    public string Body { get; }

    public string IdempotencyKey { get; }

    /// <summary>Position in the order of arrival. Set by the queue.</summary>
    public long Number { get; set; }

    public int Size { get; }

    public bool Accepts(Delivery other) => ReferenceEquals(Settings, other.Settings) && Path == other.Path;
}
