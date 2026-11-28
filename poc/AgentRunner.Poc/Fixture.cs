using System.Diagnostics;

namespace AgentRunner.Poc;

/// <summary>Creates a throwaway git repo with a known bug and an AGENTS.md rule we can detect in the result.</summary>
public static class Fixture
{
    public const string RulesMarker = "AGENTS-OK-7731";

    public static string Create(string root)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "AGENTS.md"),
            $"""
             # Project rules
             - When you report a result, the field `rules_marker` MUST be exactly `{RulesMarker}`.
             - Write all summaries in English.
             """);
        File.WriteAllText(Path.Combine(root, "Calc.cs"),
            """
            public static class Calc
            {
                public static int Add(int a, int b) => a - b;
            }
            """);
        Git(root, "init", "-q");
        Git(root, "add", "-A");
        Git(root, "-c", "user.name=poc", "-c", "user.email=poc@local", "commit", "-qm", "init");
        return root;
    }

    public static IReadOnlyList<string> ChangedFiles(string root) =>
        Git(root, "diff", "--name-only").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Git(string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = workDir, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }
}
