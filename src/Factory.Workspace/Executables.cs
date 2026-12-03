namespace Factory.Workspace;

/// <summary>Finds a program the way a shell would: a path as it is, a bare name on <c>PATH</c> (with <c>PATHEXT</c> on Windows).</summary>
public static class Executables
{
    public static string? Find(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var extensions = OperatingSystem.IsWindows()
            ? ["", .. (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)]
            : new[] { "" };
        if (name.Contains('/') || name.Contains('\\'))
        {
            return extensions.Select(e => name + e).FirstOrDefault(File.Exists);
        }

        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(folder.Trim('"'), name + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The interpreter a script's shebang names: <c>bash</c> for <c>#!/usr/bin/env bash</c> or <c>#!/bin/bash</c>; null
    /// without a shebang.
    /// </summary>
    public static string? Interpreter(string firstLine)
    {
        if (!firstLine.StartsWith("#!", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = firstLine[2..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return null;
        }

        // env takes the program from the next word, after its own options (-S).
        if (Path.GetFileName(parts[0]) == "env")
        {
            return parts.Skip(1).FirstOrDefault(p => !p.StartsWith('-')) is { } program ? Path.GetFileName(program) : null;
        }

        return Path.GetFileName(parts[0]);
    }
}
