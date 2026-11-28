using Isolation.Poc;

namespace Isolation.Poc.Tests;

public class ComposeRewriterTests
{
    private const string Compose =
        """
        services:
          db:
            image: postgres:17
            container_name: fixture-db
            environment:
              POSTGRES_PASSWORD: test
            ports:
              - "55433:5432"
          cache:
            image: redis:7
            container_name: fixture-cache
            ports:
              - "127.0.0.1:6379:6379"
              - "9121/tcp"
          queue:
            image: rabbitmq:4
            ports:
              - target: 5672
                published: 5672
          worker:
            image: busybox
        """;

    [Fact]
    public void Removes_container_names()
    {
        var (yaml, _) = ComposeRewriter.Rewrite(Compose);

        Assert.DoesNotContain("container_name", yaml);
    }

    [Fact]
    public void Replaces_fixed_host_ports_with_container_ports_in_every_syntax()
    {
        var (yaml, ports) = ComposeRewriter.Rewrite(Compose);

        Assert.Equal(
            [new("db", 5432), new("cache", 6379), new("cache", 9121), new("queue", 5672)],
            ports);
        Assert.DoesNotContain("55433", yaml);
        Assert.DoesNotContain("127.0.0.1", yaml);
        Assert.DoesNotContain("published", yaml);
    }

    [Fact]
    public void Keeps_everything_else()
    {
        var (yaml, _) = ComposeRewriter.Rewrite(Compose);

        Assert.Contains("POSTGRES_PASSWORD", yaml);
        Assert.Contains("image: busybox", yaml);
        Assert.Contains("redis:7", yaml);
    }
}
