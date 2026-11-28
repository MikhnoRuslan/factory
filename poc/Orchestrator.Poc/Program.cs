using Orchestrator.Poc;

// Usage:
//   dotnet run -- e2e                                   full crash/recovery scenario with 3 worker processes
//   dotnet run -- worker --id w1 [--die-on-claim 3] [--stall-on-claim 4]   one worker process (spawned by e2e)
var options = new PipelineOptions();
var lease = TimeSpan.FromSeconds(4);
var heartbeat = TimeSpan.FromSeconds(1);
const int maxActivePerProject = 2;

await using var db = Schema.CreateDataSource();
var engine = new Engine(db, options, maxActivePerProject, lease);

switch (args.FirstOrDefault())
{
    case "worker":
    {
        var id = OptionValue("--id") ?? "w";
        var dieOnClaim = OptionValue("--die-on-claim") is { } d ? int.Parse(d) : (int?)null;
        var stallOnClaim = OptionValue("--stall-on-claim") is { } s ? int.Parse(s) : (int?)null;
        await new Worker(db, engine, id, dieOnClaim, stallOnClaim, heartbeat, lease).RunAsync(CancellationToken.None);
        break;
    }

    case "e2e":
        return await E2E.RunAsync(db, engine, options, maxActivePerProject);

    default:
        Console.WriteLine("usage: e2e | worker --id <id> [--die-on-claim <n>]");
        return 2;
}

return 0;

string? OptionValue(string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}
