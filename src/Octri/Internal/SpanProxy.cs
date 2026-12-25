using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace Octri.Internal;

/// <summary>
/// The object behind <see cref="OctriMonitoring.Instrument{T}"/>. It is public
/// only because the generated proxy class has to derive from it.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public class SpanProxy : DispatchProxy
{
    private object? _target;
    private InstrumentOptions _options = new InstrumentOptions();
    private HashSet<string>? _methods;

    internal void Attach(object target, InstrumentOptions options)
    {
        _target = target;
        _options = options;
        _methods = options.Methods is null ? null : new HashSet<string>(options.Methods, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null) return null;

        // Property and event accessors are not calls anyone wants to see.
        var traced = _methods?.Contains(targetMethod.Name) ?? !targetMethod.IsSpecialName;
        return traced
            ? OctriMonitoring.RunProxied(Name(targetMethod.Name, args), _options.Op, () => Call(targetMethod, args))
            : Call(targetMethod, args);
    }

    private object? Call(MethodInfo method, object?[]? args)
    {
        try
        {
            return method.Invoke(_target, args);
        }
        catch (TargetInvocationException wrapped) when (wrapped.InnerException is not null)
        {
            // The caller has to see what the target threw, with its own stack.
            ExceptionDispatchInfo.Capture(wrapped.InnerException).Throw();
            throw;
        }
    }

    private string Name(string method, object?[]? args)
    {
        if (_options.Name is null) return method;
        try
        {
            return _options.Name(method, args ?? Array.Empty<object?>()) ?? method;
        }
        catch (Exception)
        {
            return method;
        }
    }
}
