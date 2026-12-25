using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Octri.Internal;

/// <summary>
/// Turns an exception into the structured frames the dashboard groups and
/// displays. Innermost frame first, matching the culprit = top frame.
/// </summary>
internal static class StackFrames
{
    private const int MaxFrames = 64;
    private const int ContextLines = 5;

    // What the compiler names the pieces it splits a method into:
    // `<PlaceAsync>d__3` for an async method or iterator, `<Main>b__0_1` for a
    // lambda, `<Main>g__Handle|0_2` for a local function. The numbers shift when
    // unrelated code moves, so they are kept out of the reported name.
    private static readonly Regex StateMachine = new Regex(@"^<(.+)>d(?:__\d+)?(?:`\d+)?$", RegexOptions.CultureInvariant);
    private static readonly Regex Lambda = new Regex(@"^<(.+)>b__", RegexOptions.CultureInvariant);
    private static readonly Regex LocalFunction = new Regex(@"^<(.+)>g__([^|]+)\|", RegexOptions.CultureInvariant);
    private static readonly Regex Arity = new Regex(@"`\d+", RegexOptions.CultureInvariant);

    private static readonly string[] FrameworkAssemblies =
    {
        "System",
        "Microsoft",
        "mscorlib",
        "netstandard",
        "WindowsBase",
        "PresentationCore",
        "PresentationFramework",
    };

    public static List<object?> From(Exception error)
    {
        var frames = Read(new StackTrace(error, fNeedFileInfo: true), skipOwn: false);
        // An exception that was built and never thrown has no stack of its own;
        // the place it was reported from is the next best thing.
        return frames.Count > 0 ? frames : Read(new StackTrace(fNeedFileInfo: true), skipOwn: true);
    }

    private static List<object?> Read(StackTrace trace, bool skipOwn)
    {
        var frames = new List<object?>();
        for (var index = 0; index < trace.FrameCount && frames.Count < MaxFrames; index++)
        {
            var frame = trace.GetFrame(index);
            if (frame is null) continue;
            var method = Describe(frame);
            if (method is null || method.Hidden) continue;
            if (skipOwn && method.Assembly == "Octri") continue;
            skipOwn = false;
            frames.Add(Build(frame, method));
        }

        return frames;
    }

    private static Dictionary<string, object?> Build(StackFrame frame, Method method)
    {
        var file = frame.GetFileName();
        var line = frame.GetFileLineNumber();
        var hasSource = !string.IsNullOrEmpty(file) && line > 0;
        var inApp = InApp(method.Assembly, hasSource ? file : null);
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["function"] = method.Name };
        if (!hasSource)
        {
            // Without symbols the assembly is all that is known about the place.
            fields["filename"] = method.Assembly.Length > 0 ? method.Assembly + ".dll" : "<unknown>";
            fields["inApp"] = inApp;
            return fields;
        }

        fields["filename"] = file;
        fields["lineno"] = line;
        fields["colno"] = frame.GetFileColumnNumber();
        fields["inApp"] = inApp;

        // Only your own files: the dashboard shows them, library source is noise.
        var lines = inApp ? SourceCache.Lines(file!) : null;
        if (lines is null || line > lines.Length) return fields;
        fields["contextLine"] = lines[line - 1];
        var before = Slice(lines, line - 1 - ContextLines, line - 1);
        var after = Slice(lines, line, line + ContextLines);
        if (before.Count > 0) fields["preContext"] = before;
        if (after.Count > 0) fields["postContext"] = after;
        return fields;
    }

    private static List<object?> Slice(string[] lines, int from, int to)
    {
        var slice = new List<object?>();
        for (var index = Math.Max(0, from); index < Math.Min(lines.Length, to); index++) slice.Add(lines[index]);
        return slice;
    }

    internal static bool InApp(string assembly, string? file)
    {
        if (assembly is "Octri" or "Octri.AspNetCore") return false;
        foreach (var framework in FrameworkAssemblies)
        {
            if (assembly == framework || assembly.StartsWith(framework + ".", StringComparison.Ordinal)) return false;
        }

        // Packages built with their symbols embedded name the file they came from.
        if (file is not null) return file.Replace('\\', '/').IndexOf("/.nuget/packages/", StringComparison.OrdinalIgnoreCase) < 0;

        // No symbols. Packages normally ship without them, so this is a
        // dependency unless it is named like the application itself.
        var entry = Assembly.GetEntryAssembly()?.GetName().Name;
        return entry is not null && Root(assembly) == Root(entry);
    }

    private static string Root(string assembly)
    {
        var dot = assembly.IndexOf('.');
        return dot < 0 ? assembly : assembly.Substring(0, dot);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "A frame whose method was trimmed is described from its metadata instead.")]
    private static Method? Describe(StackFrame frame)
    {
        var method = frame.GetMethod();
        if (method is not null)
        {
            var type = method.DeclaringType;
            return new Method(
                Name(type is null ? null : FullName(type), method.Name),
                method.Module.Assembly.GetName().Name ?? "",
                IsHidden(method) || (type is not null && IsHidden(type)));
        }

#if NET
        var info = DiagnosticMethodInfo.Create(frame);
        if (info is null) return null;
        var assembly = info.DeclaringAssemblyName ?? "";
        var comma = assembly.IndexOf(',', StringComparison.Ordinal);
        return new Method(Name(info.DeclaringTypeName, info.Name), comma < 0 ? assembly : assembly[..comma], hidden: false);
#else
        return null;
#endif
    }

    private static string FullName(Type type)
    {
        var name = type.Name;
        for (var outer = type.DeclaringType; outer is not null; outer = outer.DeclaringType) name = outer.Name + "+" + name;
        return string.IsNullOrEmpty(type.Namespace) ? name : type.Namespace + "." + name;
    }

    /// <summary>A readable `Namespace.Type.Method`, undoing what the compiler did to it.</summary>
    internal static string Name(string? type, string method)
    {
        // Nested types are separated by `+`. The compiler's own nesting is peeled
        // off from the inside out: closure class, then state machine.
        var parts = new List<string>((type ?? "").Split('+'));
        if (parts.Count > 1 && StateMachine.Match(parts[parts.Count - 1]) is { Success: true } machine)
        {
            method = machine.Groups[1].Value;
            parts.RemoveAt(parts.Count - 1);
        }

        while (parts.Count > 1 && parts[parts.Count - 1].StartsWith("<>c", StringComparison.Ordinal)) parts.RemoveAt(parts.Count - 1);

        var suffix = "";
        while (true)
        {
            if (LocalFunction.Match(method) is { Success: true } local)
            {
                suffix = "." + local.Groups[2].Value + suffix;
                method = local.Groups[1].Value;
            }
            else if (Lambda.Match(method) is { Success: true } lambda)
            {
                suffix = ".<lambda>" + suffix;
                method = lambda.Groups[1].Value;
            }
            else
            {
                break;
            }
        }

        // `.ctor` and `.cctor` already start with the separator.
        var owner = Arity.Replace(string.Join(".", parts), "");
        var separator = owner.Length == 0 || method.Length == 0 || method[0] == '.' ? "" : ".";
        return owner + separator + method + suffix;
    }

    // The runtime leaves these out of its own stack traces as well.
    private static bool IsHidden(MemberInfo member)
    {
        try
        {
            foreach (var attribute in member.GetCustomAttributesData())
            {
                if (attribute.AttributeType.FullName == "System.Diagnostics.StackTraceHiddenAttribute") return true;
            }
        }
        catch (Exception)
        {
            // An attribute whose assembly is missing says nothing about the frame.
        }

        return false;
    }

    private sealed class Method
    {
        public Method(string name, string assembly, bool hidden)
        {
            Name = name;
            Assembly = assembly;
            Hidden = hidden;
        }

        public string Name { get; }

        public string Assembly { get; }

        public bool Hidden { get; }
    }
}
