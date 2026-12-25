using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Octri.Internal;

/// <summary>
/// Writes the plain tree <see cref="PayloadShaper"/> produces. It only has to
/// know dictionaries, lists, strings, numbers, booleans and null, which keeps
/// the library free of a serializer dependency and safe to trim.
/// </summary>
internal static class JsonWriter
{
    public static string Write(object? value)
    {
        var builder = new StringBuilder(1024);
        Append(builder, value);
        return builder.ToString();
    }

    private static void Append(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null:
                builder.Append("null");
                break;
            case string text:
                AppendString(builder, text);
                break;
            case bool flag:
                builder.Append(flag ? "true" : "false");
                break;
            case double number:
                builder.Append(number.ToString("R", CultureInfo.InvariantCulture));
                break;
            case float number:
                builder.Append(number.ToString("R", CultureInfo.InvariantCulture));
                break;
            case IDictionary<string, object?> map:
                AppendMap(builder, map);
                break;
            case IReadOnlyList<object?> list:
                AppendList(builder, list);
                break;
            case IFormattable number:
                builder.Append(number.ToString(null, CultureInfo.InvariantCulture));
                break;
            default:
                AppendString(builder, value.ToString() ?? "");
                break;
        }
    }

    private static void AppendMap(StringBuilder builder, IDictionary<string, object?> map)
    {
        builder.Append('{');
        var first = true;
        foreach (var pair in map)
        {
            if (!first) builder.Append(',');
            first = false;
            AppendString(builder, pair.Key);
            builder.Append(':');
            Append(builder, pair.Value);
        }

        builder.Append('}');
    }

    private static void AppendList(StringBuilder builder, IReadOnlyList<object?> list)
    {
        builder.Append('[');
        for (var index = 0; index < list.Count; index++)
        {
            if (index > 0) builder.Append(',');
            Append(builder, list[index]);
        }

        builder.Append(']');
    }

    private static void AppendString(StringBuilder builder, string value)
    {
        builder.Append('"');
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (char.IsHighSurrogate(character) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                    {
                        builder.Append(character).Append(value[++index]);
                    }
                    else if (character < 0x20 || char.IsSurrogate(character))
                    {
                        // Half of a surrogate pair is not valid UTF-8 on its own.
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
    }
}
