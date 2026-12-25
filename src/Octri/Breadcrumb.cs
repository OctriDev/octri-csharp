using System;
using System.Collections.Generic;

namespace Octri;

/// <summary>One step in the trail leading up to an event.</summary>
public sealed class Breadcrumb
{
    /// <summary>When the step happened.</summary>
    public DateTimeOffset? Timestamp { get; set; }

    /// <summary>Kind of step, such as <c>http</c> or <c>navigation</c>.</summary>
    public string? Type { get; set; }

    /// <summary>Where the step came from, such as <c>orders.repository</c>.</summary>
    public string? Category { get; set; }

    /// <summary>Severity of the step.</summary>
    public EventLevel? Level { get; set; }

    /// <summary>What happened.</summary>
    public string? Message { get; set; }

    /// <summary>Anything else worth keeping about the step.</summary>
    public IReadOnlyDictionary<string, object?>? Data { get; set; }
}
