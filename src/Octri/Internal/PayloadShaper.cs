using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;

namespace Octri.Internal;

/// <summary>
/// Copies a payload into plain dictionaries, lists and scalars. This is where
/// caller data stops being live objects, and where redaction happens.
/// </summary>
internal static class PayloadShaper
{
    private const string Truncated = "[truncated]";
    private const string Circular = "[circular]";

    /// <summary>Deep enough for real context objects, shallow enough to stay cheap.</summary>
    private const int MaxDepth = 8;

    /// <summary>Bound for sequences that cannot say how long they are.</summary>
    private const int MaxLazyItems = 1000;

    /// <summary>The generic shape a before-send hook sees. Nothing is redacted yet.</summary>
    public static Dictionary<string, object?> Snapshot(IDictionary<string, object?> payload) =>
        (Dictionary<string, object?>)new Walker(redact: false).Walk(payload, 0, text: false)!;

    /// <summary>The payload as it may leave the process.</summary>
    public static Dictionary<string, object?> Scrub(IDictionary<string, object?> payload) =>
        (Dictionary<string, object?>)new Walker(redact: true).Walk(payload, 0, text: true)!;

    /// <summary>The way every timestamp is written: UTC with milliseconds.</summary>
    public static string Timestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private sealed class Walker
    {
        private readonly bool _redact;
        private readonly HashSet<object> _seen = new HashSet<object>(ByReference.Instance);

        public Walker(bool redact) => _redact = redact;

        /// <param name="value">The value to copy.</param>
        /// <param name="depth">How many containers enclose it.</param>
        /// <param name="text">
        /// Whether strings are swept. <c>user</c> is the field you deliberately
        /// fill with an identity, so its strings are left alone; its keys are
        /// still checked.
        /// </param>
        public object? Walk(object? value, int depth, bool text)
        {
            switch (value)
            {
                case null:
                case bool:
                case sbyte:
                case byte:
                case short:
                case ushort:
                case int:
                case uint:
                case long:
                case ulong:
                case decimal:
                    return value;
                case double number:
                    return double.IsNaN(number) || double.IsInfinity(number) ? null : value;
                case float number:
                    return float.IsNaN(number) || float.IsInfinity(number) ? null : value;
                case string words:
                    return Text(words, text);
                case DateTimeOffset moment:
                    return Timestamp(moment);
                case DateTime moment:
                    return moment.ToString("O", CultureInfo.InvariantCulture);
                case byte[] bytes:
                    return $"[{bytes.Length} bytes]";
                case Uri:
                case Type:
                case IFormattable:
                    return Text(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "", text);
            }

            if (!value.GetType().IsValueType)
            {
                // A context object holding a reference back to itself is common
                // enough to be worth surviving.
                if (!_seen.Add(value)) return Circular;
            }

            try
            {
                return WalkObject(value, depth, text);
            }
            finally
            {
                _seen.Remove(value);
            }
        }

        private object? WalkObject(object value, int depth, bool text)
        {
            var fields = ObjectReader.Fields(value);
            if (fields is not null)
            {
                if (depth >= MaxDepth) return Truncated;
                var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var pair in fields)
                {
                    copy[pair.Key] = _redact && TextScrubber.IsSecretKey(pair.Key)
                        ? TextScrubber.Redacted
                        : Walk(pair.Value, depth + 1, text && pair.Key != "user");
                }

                return copy;
            }

            var items = ObjectReader.Items(value);
            if (items is not null)
            {
                if (depth >= MaxDepth) return Truncated;
                var bounded = value is ICollection || value is IReadOnlyCollection<object?>;
                var copy = new List<object?>();
                foreach (var item in items)
                {
                    if (!bounded && copy.Count >= MaxLazyItems)
                    {
                        copy.Add(Truncated);
                        break;
                    }

                    copy.Add(Walk(item, depth + 1, text));
                }

                return copy;
            }

            return ObjectReader.IsScalar(value, out var scalar) ? Walk(scalar, depth, text) : Text(ObjectReader.Describe(value), text);
        }

        private string Text(string value, bool text) => _redact && text ? TextScrubber.Scrub(value) : value;
    }

    private sealed class ByReference : IEqualityComparer<object>
    {
        public static readonly ByReference Instance = new ByReference();

        bool IEqualityComparer<object>.Equals(object? x, object? y) => ReferenceEquals(x, y);

        int IEqualityComparer<object>.GetHashCode(object obj) =>
            System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    /// <summary>
    /// Reads the shapes callers put in a context object. Whatever has named
    /// fields has to be read as fields, because its text would show the value of
    /// a secret one with no key left to check.
    /// </summary>
    private static class ObjectReader
    {
        private const string Trimming =
            "Reads objects the caller holds. A member the trimmer removed is left out of the report.";

        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = Trimming)]
        public static IEnumerable<KeyValuePair<string, object?>>? Fields(object value)
        {
            switch (value)
            {
                case IDictionary<string, object?> map:
                    return map;
                case IDictionary map:
                    return FromDictionary(map);
#if NET
                case System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Object } element:
                    return FromJson(element);
#endif
            }

            var type = value.GetType();
            if (type.FullName == "System.Text.Json.JsonElement")
            {
                return Kind(type, value) == "Object" ? FromPairs(Enumerate(type, value, "EnumerateObject"), "Name") : null;
            }

            foreach (var candidate in type.GetInterfaces())
            {
                if (!candidate.IsGenericType || candidate.GetGenericTypeDefinition() != typeof(IEnumerable<>)) continue;
                var item = candidate.GetGenericArguments()[0];
                if (!item.IsGenericType || item.GetGenericTypeDefinition() != typeof(KeyValuePair<,>)) continue;
                return candidate.GetMethod("GetEnumerator")?.Invoke(value, null) is IEnumerator entries
                    ? FromPairs(entries, "Key")
                    : null;
            }

            return IsRecord(type) ? FromProperties(type, value) : null;
        }

        public static IEnumerable? Items(object value)
        {
#if NET
            if (value is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Array } element)
            {
                return element.EnumerateArray();
            }
#endif
            var type = value.GetType();
            if (type.FullName == "System.Text.Json.JsonElement")
            {
                return Kind(type, value) == "Array" ? Drain(Enumerate(type, value, "EnumerateArray")) : null;
            }

            // Walking a query would run it.
            return value is IEnumerable items && value is not System.Linq.IQueryable ? items : null;
        }

        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = Trimming)]
        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = Trimming)]
        public static bool IsScalar(object value, out object? scalar)
        {
            scalar = null;
            var type = value.GetType();
            if (type.FullName != "System.Text.Json.JsonElement") return false;
            switch (Kind(type, value))
            {
                case "String":
                    scalar = value.ToString();
                    return true;
                case "Number":
                    var number = value.ToString() ?? "";
                    scalar = decimal.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed
                        : number;
                    return true;
                case "True":
                    scalar = true;
                    return true;
                case "False":
                    scalar = false;
                    return true;
                default:
                    return true;
            }
        }

        public static string Describe(object value)
        {
            var type = value.GetType();
            var words = value.ToString() ?? "";

            // A record whose members were trimmed away still prints them.
            return words.StartsWith(type.Name + " {", StringComparison.Ordinal) ? type.ToString() : words;
        }

        private static IEnumerable<KeyValuePair<string, object?>> FromDictionary(IDictionary map)
        {
            foreach (DictionaryEntry entry in map)
            {
                yield return new KeyValuePair<string, object?>(
                    Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "",
                    entry.Value);
            }
        }

        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = Trimming)]
        private static IEnumerable<KeyValuePair<string, object?>> FromPairs(IEnumerator? entries, string keyProperty)
        {
            if (entries is null) yield break;
            while (entries.MoveNext())
            {
                var entry = entries.Current;
                var key = entry?.GetType().GetProperty(keyProperty)?.GetValue(entry);
                if (key is null) continue;
                yield return new KeyValuePair<string, object?>(
                    Convert.ToString(key, CultureInfo.InvariantCulture) ?? "",
                    entry!.GetType().GetProperty("Value")?.GetValue(entry));
            }
        }

        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = Trimming)]
        private static IEnumerable<KeyValuePair<string, object?>> FromProperties(Type type, object value)
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanRead || property.GetIndexParameters().Length > 0) continue;
                yield return new KeyValuePair<string, object?>(property.Name, property.GetValue(value));
            }
        }

        // Records and anonymous types are data by definition. Other classes are
        // not walked: reading an entity's properties can load it from a database.
        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = Trimming)]
        private static bool IsRecord(Type type) =>
            type.Name.Contains("AnonymousType")
            || type.GetMethod(
                "PrintMembers",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(System.Text.StringBuilder) },
                null) is not null;

        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = Trimming)]
        private static string? Kind(Type type, object value) => type.GetProperty("ValueKind")?.GetValue(value)?.ToString();

        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = Trimming)]
        private static IEnumerator? Enumerate(Type type, object value, string method) =>
            (type.GetMethod(method, Type.EmptyTypes)?.Invoke(value, null) as IEnumerable)?.GetEnumerator();

        private static IEnumerable Drain(IEnumerator? items)
        {
            if (items is null) yield break;
            while (items.MoveNext()) yield return items.Current;
        }

#if NET
        private static IEnumerable<KeyValuePair<string, object?>> FromJson(System.Text.Json.JsonElement element)
        {
            foreach (var property in element.EnumerateObject())
            {
                yield return new KeyValuePair<string, object?>(property.Name, property.Value);
            }
        }
#endif
    }
}
