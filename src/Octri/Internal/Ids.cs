using System;
using System.Security.Cryptography;

namespace Octri.Internal;

/// <summary>Creates and checks the ids that identify payloads, spans and traces.</summary>
internal static class Ids
{
    private const int MaxIdempotencyKeyLength = 256;

    public static string Random(int bytes)
    {
        var data = new byte[bytes];
#if NET
        RandomNumberGenerator.Fill(data);
#else
        using (var random = RandomNumberGenerator.Create()) random.GetBytes(data);
#endif
        return Hex(data);
    }

    public static string Hex(byte[] data)
    {
        const string Digits = "0123456789abcdef";
        var text = new char[data.Length * 2];
        for (var index = 0; index < data.Length; index++)
        {
            text[index * 2] = Digits[data[index] >> 4];
            text[(index * 2) + 1] = Digits[data[index] & 0xf];
        }

        return new string(text);
    }

    /// <summary>The caller's event id when it can be sent as a header, else a random one.</summary>
    public static string EventId(string? value)
    {
        var candidate = value?.Trim() ?? "";
        return IsIdempotencyKey(candidate) ? candidate : Random(16);
    }

    /// <summary>Whether a value can go in a header: printable ASCII, and not empty.</summary>
    public static bool IsHeaderValue(string value)
    {
        foreach (var character in value)
        {
            if (character is < ' ' or > '~') return false;
        }

        return value.Length > 0;
    }

    public static bool IsIdempotencyKey(string value) => IsHeaderValue(value) && value.Length <= MaxIdempotencyKeyLength;

    /// <summary>W3C reserves the all-zero id for "no id".</summary>
    public static bool IsZero(string value)
    {
        foreach (var character in value)
        {
            if (character != '0') return false;
        }

        return value.Length > 0;
    }
}
