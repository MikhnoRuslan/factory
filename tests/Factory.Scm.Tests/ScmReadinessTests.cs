using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Domain.Readiness;

namespace Factory.Scm.Tests;

/// <summary>A local working copy (T-039): its tasks end with a branch pushed into it, so Publish PR has nothing to open there.</summary>
public sealed class ScmReadinessTests
{
    private static readonly Project Local = new(1, "shop", "#5e6ad2", Domain.Scm.Local, @"D:\work\shop", "main", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    [Fact]
    public void A_local_folder_with_publish_off_ends_tasks_with_a_branch_in_it()
    {
        var profile = ProfileLoader.Defaults().Profile!;
        var off = profile with { Steps = profile.Steps with { Publish = new SwitchSettings { Enabled = false } } };

        var item = ScmReadiness.LocalItem(Local, off);

        Assert.Equal((ReadinessStatus.Ok, "local_branches", @"D:\work\shop"), (item.Status, item.Code, item.Params!["path"]));
    }

    [Fact]
    public void A_local_folder_with_publish_on_warns()
    {
        var item = ScmReadiness.LocalItem(Local, ProfileLoader.Defaults().Profile!);

        Assert.Equal((ReadinessStatus.Warning, "local_publish_on"), (item.Status, item.Code));
    }
}
