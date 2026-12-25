namespace Octri;

/// <summary>Severity of an event or error.</summary>
public enum EventLevel
{
    /// <summary>Detail useful while developing.</summary>
    Debug,

    /// <summary>Something worth recording happened. The default for events.</summary>
    Info,

    /// <summary>Something is off, and the work still completed.</summary>
    Warning,

    /// <summary>The work failed. The default for errors.</summary>
    Error,

    /// <summary>The process cannot carry on.</summary>
    Fatal,
}
