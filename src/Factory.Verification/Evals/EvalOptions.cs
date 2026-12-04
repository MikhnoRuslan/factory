namespace Factory.Verification.Evals;

/// <summary>Where the eval harness finds the dataset and works (T-027).</summary>
public sealed record EvalOptions
{
    /// <summary>The <c>evals/</c> folder with the dataset versions; null when this factory has no dataset.</summary>
    public string? Root { get; init; }

    /// <summary>The dataset version a new run takes.</summary>
    public string Version { get; init; } = "v1";

    /// <summary>The cases' origins and the copies the measurements run in.</summary>
    public required string WorkDirectory { get; init; }

    public string GitCommand { get; init; } = "git";

    public string DotnetCommand { get; init; } = "dotnet";

    /// <summary>How long a case may take from its task's creation before it is cancelled and counted as an error.</summary>
    public TimeSpan CaseTimeout { get; init; } = TimeSpan.FromHours(3);

    /// <summary>
    /// A gap this long between the harness's alive marks of a case is time the factory was down, not the case's time
    /// (T-037). The harness marks every few seconds; waiting for an action takes at most a minute.
    /// </summary>
    public TimeSpan DowntimeAfter { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>One <c>dotnet test</c> of a measurement, the build included.</summary>
    public TimeSpan TestTimeout { get; init; } = TimeSpan.FromMinutes(15);
}

public sealed record EvalWorkerOptions
{
    public bool Enabled { get; init; } = true;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);
}
