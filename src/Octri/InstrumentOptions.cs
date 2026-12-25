using System;
using System.Collections.Generic;

namespace Octri;

/// <summary>
/// Settings for
/// <see cref="OctriMonitoring.Instrument{T}(T, InstrumentOptions?)"/>.
/// </summary>
public sealed class InstrumentOptions
{
    /// <summary>Names of the methods to trace. Every method is traced when this is null.</summary>
    public IReadOnlyCollection<string>? Methods { get; set; }

    /// <summary>Category that colours the bar, such as <c>db</c>, <c>cache</c> or <c>http</c>.</summary>
    public string? Op { get; set; }

    /// <summary>
    /// Builds the span name from the method name and its arguments. The method
    /// name is used when this is null.
    /// </summary>
    public Func<string, IReadOnlyList<object?>, string>? Name { get; set; }
}
