using System;
using System.Collections.Generic;
using System.IO;

namespace Octri.Internal;

/// <summary>Reads source files for stack frames, within fixed bounds.</summary>
internal static class SourceCache
{
    private const int MaxBytes = 512 * 1024;
    private const int MaxFiles = 256;

    private static readonly Dictionary<string, string[]?> Files = new Dictionary<string, string[]?>(StringComparer.Ordinal);

    /// <summary>The file's lines, or null when it is missing or too large.</summary>
    public static string[]? Lines(string path)
    {
        lock (Files)
        {
            if (Files.TryGetValue(path, out var known)) return known;
            var lines = Read(path);
            // A stack can name any number of files, so the cache is bounded too.
            if (Files.Count >= MaxFiles) Files.Clear();
            Files[path] = lines;
            return lines;
        }
    }

    private static string[]? Read(string path)
    {
        try
        {
            // Big files are skipped, not truncated, so line numbers keep lining up.
            var file = new FileInfo(path);
            return file.Exists && file.Length <= MaxBytes ? File.ReadAllLines(path) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
