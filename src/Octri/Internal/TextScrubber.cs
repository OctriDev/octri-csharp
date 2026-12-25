using System;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Octri.Internal;

/// <summary>
/// The redaction rules every Octri monitoring runtime shares: which keys are
/// never sent, and which shapes are stripped out of free text.
/// </summary>
internal static class TextScrubber
{
    public const string Redacted = "[redacted]";

    // Keys whose value never leaves the process. Compared against the key with
    // case and separators removed, so `api_key`, `apiKey` and `API-KEY` all match
    // `apikey`, and the test is a substring one, so `stripeSecretKey` matches too.
    private static readonly string[] BuiltInKeys =
    {
        "password",
        "passwd",
        "passphrase",
        "secret",
        "token",
        "apikey",
        "authorization",
        "credential",
        "cookie",
        "session",
        "privatekey",
        "accesskey",
        "cardnumber",
        "creditcard",
        "cvv",
        "ssn",

        // Direct identifiers, matched the same way: `phone` also covers
        // `phoneNumber` and `customerPhone`, `address` covers `ipAddress` and
        // `billingAddress`. Bare `ip`, `url` and `name` are deliberately absent:
        // as substrings they would take `zip`, `curl` and the error name with them.
        "email",
        "phone",
        "address",
        "firstname",
        "lastname",
        "fullname",
        "username",
        "useragent",
        "passport",
        "taxid",
        "nationalid",
        "dateofbirth",
        "birthdate",
        "birthday",
        "postalcode",
        "zipcode",
        "latitude",
        "longitude",
        "socialsecurity",
        "ipaddress",
    };

    // A text that takes longer than this to match is redacted whole.
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    // The classes are spelled out because .NET's \w and \d are Unicode-wide,
    // and the other runtimes match ASCII.
    private static readonly Regex Bearer = new Regex(
        @"(?<![A-Za-z0-9_])bearer\s+[A-Za-z0-9_.~+/-]+=*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex Jwt = new Regex(
        @"(?<![A-Za-z0-9_])eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static readonly Regex DigitRun = new Regex(
        @"(?<![A-Za-z0-9_])(?:[0-9][ -]?){12,18}[0-9](?![A-Za-z0-9_])",
        RegexOptions.CultureInvariant,
        MatchTimeout);

    private static string[] _extraKeys = Array.Empty<string>();

    public static void AddKeys(string?[]? fields)
    {
        if (fields is null) return;
        foreach (var field in fields)
        {
            var key = Normalize(field ?? "");
            if (key.Length == 0) continue;
            string[] current;
            string[] next;
            do
            {
                current = Volatile.Read(ref _extraKeys);
                if (Array.IndexOf(current, key) >= 0) break;
                next = new string[current.Length + 1];
                current.CopyTo(next, 0);
                next[current.Length] = key;
            }
            while (Interlocked.CompareExchange(ref _extraKeys, next, current) != current);
        }
    }

    internal static void ResetKeys() => Volatile.Write(ref _extraKeys, Array.Empty<string>());

    public static bool IsSecretKey(string key)
    {
        var normalized = Normalize(key);
        return normalized.Length > 0
            && (ContainsAny(normalized, BuiltInKeys) || ContainsAny(normalized, Volatile.Read(ref _extraKeys)));
    }

    /// <summary>Removes credentials and personal data that leaked into free text.</summary>
    public static string Scrub(string value)
    {
        if (value.Length == 0) return value;
        try
        {
            value = Bearer.Replace(value, Redacted);
            value = Jwt.Replace(value, Redacted);
            value = DigitRun.Replace(value, match => PassesLuhn(match.Value) ? Redacted : match.Value);
            return ScrubEmails(value);
        }
        catch (RegexMatchTimeoutException)
        {
            return Redacted;
        }
    }

    private static string Normalize(string key)
    {
        var builder = new StringBuilder(key.Length);
        foreach (var character in key)
        {
            var lower = char.ToLowerInvariant(character);
            if (lower is (>= 'a' and <= 'z') or (>= '0' and <= '9')) builder.Append(lower);
        }

        return builder.ToString();
    }

    private static bool ContainsAny(string key, string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (key.Contains(candidate)) return true;
        }

        return false;
    }

    // Tells a card number from the order ids and timestamps that look like one.
    private static bool PassesLuhn(string text)
    {
        var sum = 0;
        var doubling = false;
        for (var index = text.Length - 1; index >= 0; index--)
        {
            if (text[index] is < '0' or > '9') continue;
            var digit = text[index] - '0';
            if (doubling)
            {
                digit *= 2;
                if (digit > 9) digit -= 9;
            }

            sum += digit;
            doubling = !doubling;
        }

        return sum % 10 == 0;
    }

    // The same language as `[\w.%+-]+@[\w-]+(?:\.[\w-]+)+`, walked outwards from
    // each `@`. As a regular expression it takes quadratic time on a long run of
    // word characters, and a message can hold a whole encoded file.
    private static string ScrubEmails(string value)
    {
        var at = value.IndexOf('@');
        if (at < 0) return value;

        StringBuilder? builder = null;
        var copied = 0;
        while (at >= 0)
        {
            var start = at;
            while (start > copied && IsLocalPart(value[start - 1])) start--;
            var end = start == at ? -1 : DomainEnd(value, at + 1);
            if (end >= 0)
            {
                builder ??= new StringBuilder(value.Length);
                builder.Append(value, copied, start - copied).Append(Redacted);
                copied = end;
            }

            at = value.IndexOf('@', Math.Max(at + 1, copied));
        }

        return builder is null ? value : builder.Append(value, copied, value.Length - copied).ToString();
    }

    // End of a host with at least two labels, or -1.
    private static int DomainEnd(string value, int index)
    {
        var end = -1;
        for (var label = 0; ; label++)
        {
            var start = index;
            while (index < value.Length && (IsWord(value[index]) || value[index] == '-')) index++;
            if (index == start) return end;
            if (label > 0) end = index;
            if (index >= value.Length || value[index] != '.') return end;
            index++;
        }
    }

    private static bool IsWord(char value) =>
        value is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_';

    private static bool IsLocalPart(char value) => IsWord(value) || value is '.' or '%' or '+' or '-';
}
