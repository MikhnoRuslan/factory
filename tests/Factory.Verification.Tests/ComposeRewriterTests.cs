using YamlDotNet.RepresentationModel;

namespace Factory.Verification.Tests;

/// <summary>The copy of a project's compose file that tasks can run side by side (PoC-2), without touching the project.</summary>
public sealed class ComposeRewriterTests
{
    private static readonly string Directory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "repo", "deploy"));

    private static readonly Dictionary<string, string> Labels = new() { ["io.dark-factory.task"] = "7" };

    [Fact]
    public void Fixed_names_and_ports_are_removed_and_ports_go_to_loopback()
    {
        var result = Rewrite("""
            name: orders
            services:
              db:
                image: postgres:17-alpine
                container_name: orders-db
                ports: ["55433:5432", "127.0.0.1:6380:6379", 8080, "9000/udp"]
              api:
                image: example/api
                ports:
                  - target: 80
                    published: 8081
                    host_ip: 0.0.0.0
            """);

        var root = Load(result.Yaml);
        Assert.False(root.Children.ContainsKey(new YamlScalarNode("name")));
        var db = Service(root, "db");
        Assert.False(db.Children.ContainsKey(new YamlScalarNode("container_name")));
        Assert.Equal(["127.0.0.1::5432", "127.0.0.1::6379", "127.0.0.1::8080", "127.0.0.1::9000/udp"], Strings(db, "ports"));
        Assert.Equal(["127.0.0.1::80"], Strings(Service(root, "api"), "ports"));
        Assert.Equal(
            [new ComposeService("db", [new(5432), new(6379), new(8080), new(9000, "udp")]), new ComposeService("api", [new(80)])],
            result.Services,
            new ServiceComparer());
    }

    [Fact]
    public void Relative_paths_point_at_the_projects_folder()
    {
        var result = Rewrite("""
            services:
              db:
                build: ./db
                env_file: test.env
                volumes:
                  - ./init:/docker-entrypoint-initdb.d:ro
                  - ../seed.sql:/seed.sql
                  - data:/var/lib/postgresql/data
                  - type: bind
                    source: ./more
                    target: /more
              web:
                build: { context: ../web, dockerfile: Dockerfile.test }
                env_file: [ ./a.env, { path: ./b.env, required: false } ]
            secrets:
              key: { file: ./key.txt }
            volumes:
              data: {}
            """);

        var root = Load(result.Yaml);
        var db = Service(root, "db");
        Assert.Equal(Path.Combine(Directory, "db"), Scalar((YamlMappingNode)db.Children[new YamlScalarNode("build")], "context"));
        Assert.Equal(Path.Combine(Directory, "test.env"), Scalar(db, "env_file"));
        var volumes = (YamlSequenceNode)db.Children[new YamlScalarNode("volumes")];
        var init = (YamlMappingNode)volumes[0];
        Assert.Equal(("bind", Path.Combine(Directory, "init"), "/docker-entrypoint-initdb.d", "true"),
            (Scalar(init, "type"), Scalar(init, "source"), Scalar(init, "target"), Scalar(init, "read_only")));
        Assert.Equal(Path.GetFullPath(Path.Combine(Directory, "..", "seed.sql")), Scalar((YamlMappingNode)volumes[1], "source"));
        Assert.Equal("data:/var/lib/postgresql/data", ((YamlScalarNode)volumes[2]).Value);
        Assert.Equal(Path.Combine(Directory, "more"), Scalar((YamlMappingNode)volumes[3], "source"));

        var web = Service(root, "web");
        var build = (YamlMappingNode)web.Children[new YamlScalarNode("build")];
        Assert.Equal((Path.GetFullPath(Path.Combine(Directory, "..", "web")), "Dockerfile.test"), (Scalar(build, "context"), Scalar(build, "dockerfile")));
        var envFiles = (YamlSequenceNode)web.Children[new YamlScalarNode("env_file")];
        Assert.Equal(Path.Combine(Directory, "a.env"), ((YamlScalarNode)envFiles[0]).Value);
        Assert.Equal(Path.Combine(Directory, "b.env"), Scalar((YamlMappingNode)envFiles[1], "path"));
        var key = (YamlMappingNode)((YamlMappingNode)root.Children[new YamlScalarNode("secrets")]).Children[new YamlScalarNode("key")];
        Assert.Equal(Path.Combine(Directory, "key.txt"), Scalar(key, "file"));
    }

    [Fact]
    public void Windows_drive_path_is_not_split_on_its_colon()
    {
        var root = Load(Rewrite("""
            services:
              db:
                image: postgres
                volumes: [ "C:\\data\\pg:/var/lib/postgresql/data:ro" ]
            """).Yaml);

        var mount = (YamlMappingNode)((YamlSequenceNode)Service(root, "db").Children[new YamlScalarNode("volumes")])[0];
        Assert.Equal(("C:\\data\\pg", "/var/lib/postgresql/data", "true"), (Scalar(mount, "source"), Scalar(mount, "target"), Scalar(mount, "read_only")));
    }

    [Fact]
    public void Absolute_unix_path_and_mount_options_are_kept()
    {
        var root = Load(Rewrite("""
            services:
              db:
                image: postgres
                volumes: [ "/srv/seed:/seed:ro,rshared", "./cache:/cache:Z" ]
            """).Yaml);

        var volumes = (YamlSequenceNode)Service(root, "db").Children[new YamlScalarNode("volumes")];
        var seed = (YamlMappingNode)volumes[0];
        Assert.Equal(("/srv/seed", "true", "rshared"), (Scalar(seed, "source"), Scalar(seed, "read_only"), Scalar((YamlMappingNode)seed.Children[new YamlScalarNode("bind")], "propagation")));
        Assert.Equal("Z", Scalar((YamlMappingNode)((YamlMappingNode)volumes[1]).Children[new YamlScalarNode("bind")], "selinux"));
    }

    [Fact]
    public void Volumes_and_networks_lose_fixed_names_and_external_networks_stay()
    {
        var root = Load(Rewrite("""
            services:
              db: { image: postgres }
            volumes:
              data: { name: orders-data }
            networks:
              backend: { name: orders-net }
              shared: { name: team-net, external: true }
            """).Yaml);

        var volumes = (YamlMappingNode)root.Children[new YamlScalarNode("volumes")];
        Assert.Null(Scalar((YamlMappingNode)volumes.Children[new YamlScalarNode("data")], "name"));
        var networks = (YamlMappingNode)root.Children[new YamlScalarNode("networks")];
        Assert.Null(Scalar((YamlMappingNode)networks.Children[new YamlScalarNode("backend")], "name"));
        Assert.Equal("team-net", Scalar((YamlMappingNode)networks.Children[new YamlScalarNode("shared")], "name"));
    }

    [Fact]
    public void Inherited_settings_from_anchors_and_merge_keys_are_rewritten_too()
    {
        var result = Rewrite("""
            x-db: &db
              image: postgres
              container_name: shared-db
              ports: ["55433:5432"]
              publishall: true
            services:
              first: { <<: *db }
              second:
                <<: *db
                environment: { ROLE: second }
            """);

        var root = Load(result.Yaml);
        foreach (var name in new[] { "first", "second" })
        {
            var service = Service(root, name);
            Assert.False(service.Children.ContainsKey(new YamlScalarNode("container_name")));
            Assert.False(service.Children.ContainsKey(new YamlScalarNode("publishall")));
            Assert.False(service.Children.ContainsKey(new YamlScalarNode("<<")));
            Assert.Equal(["127.0.0.1::5432"], Strings(service, "ports"));
        }

        Assert.Equal(["first", "second"], result.Services.Select(s => s.Name));
        Assert.DoesNotContain("&", result.Yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Built_service_gets_an_image_of_its_own_project_and_the_labels()
    {
        var root = Load(Rewrite("""
            services:
              api:
                image: orders-api:test
                build: { dockerfile: Dockerfile.test, labels: [ "team=orders" ] }
              Worker_1:
                build: ../worker
            """).Yaml);

        var api = Service(root, "api");
        Assert.Equal("factory-ab12-7-api:latest", Scalar(api, "image"));
        var build = (YamlMappingNode)api.Children[new YamlScalarNode("build")];
        Assert.Equal((Directory, "Dockerfile.test"), (Scalar(build, "context"), Scalar(build, "dockerfile")));
        var labels = (YamlMappingNode)build.Children[new YamlScalarNode("labels")];
        Assert.Equal(("orders", "7"), (Scalar(labels, "team"), Scalar(labels, "io.dark-factory.task")));
        Assert.Equal("factory-ab12-7-worker_1:latest", Scalar(Service(root, "Worker_1"), "image"));
    }

    [Fact]
    public void Duplicate_list_labels_keep_the_last_value()
    {
        var root = Load(Rewrite("""
            services:
              db: { image: postgres, labels: [ "tier=base", "tier=test" ] }
            """).Yaml);

        Assert.Equal("test", Label(root, "db", "tier"));
    }

    [Fact]
    public void Every_service_gets_the_factory_labels_next_to_its_own()
    {
        var root = Load(Rewrite("""
            services:
              db: { image: postgres, labels: { team: orders } }
              cache: { image: redis, labels: [ "tier=cache", "debug" ] }
              api: { image: example/api }
            """).Yaml);

        Assert.Equal(("orders", "7"), (Label(root, "db", "team"), Label(root, "db", "io.dark-factory.task")));
        Assert.Equal(("cache", "", "7"), (Label(root, "cache", "tier"), Label(root, "cache", "debug"), Label(root, "cache", "io.dark-factory.task")));
        Assert.Equal("7", Label(root, "api", "io.dark-factory.task"));
    }

    [Fact]
    public void Services_behind_a_profile_are_not_expected_to_start()
    {
        var result = Rewrite("""
            services:
              db: { image: postgres }
              tools: { image: example/tools, profiles: [debug] }
            """);

        Assert.Equal(["db"], result.Services.Select(s => s.Name));
    }

    [Theory]
    [InlineData("services:\n  db: { image: postgres, network_mode: host }", "network_mode: host")]
    [InlineData("services:\n  db: { image: postgres, pid: host }", "pid: host")]
    [InlineData("services:\n  db: { image: postgres, ports: [\"8000-8010:8000-8010\"] }", "port range")]
    [InlineData("services:\n  db: { image: postgres, ports: [\"abc\"] }", "not a port")]
    [InlineData("services:\n  db: { image: postgres, ports: [\"5000/sctp\"] }", "sctp")]
    [InlineData("services:\n  db: { image: postgres }\nvolumes:\n  data: { external: true }", "external")]
    [InlineData("services:\n  db: { image: postgres, volumes: [\"./x:/x:nocopy\"] }", "nocopy")]
    [InlineData("services:\n  db: { extends: { file: base.yml, service: db } }", "another file")]
    [InlineData("include: [base.yml]\nservices:\n  db: { image: postgres }", "include")]
    [InlineData("services: [", "not valid YAML")]
    [InlineData("- a\n- b", "top-level mapping")]
    public void What_tasks_would_share_or_the_factory_cannot_see_is_refused(string yaml, string reason)
    {
        var error = Assert.Throws<EnvironmentException>(() => Rewrite(yaml));

        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    private static RewrittenCompose Rewrite(string yaml) => ComposeRewriter.Rewrite(yaml, Directory, "factory-ab12-7", Labels);

    private static YamlMappingNode Load(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    private static YamlMappingNode Service(YamlMappingNode root, string name) =>
        (YamlMappingNode)((YamlMappingNode)root.Children[new YamlScalarNode("services")]).Children[new YamlScalarNode(name)];

    private static string? Scalar(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? (value as YamlScalarNode)?.Value : null;

    private static string[] Strings(YamlMappingNode node, string key) =>
        [.. ((YamlSequenceNode)node.Children[new YamlScalarNode(key)]).Children.Select(c => ((YamlScalarNode)c).Value!)];

    private static string? Label(YamlMappingNode root, string service, string label) =>
        Scalar((YamlMappingNode)Service(root, service).Children[new YamlScalarNode("labels")], label);

    private sealed class ServiceComparer : IEqualityComparer<ComposeService>
    {
        public bool Equals(ComposeService? x, ComposeService? y) => x?.Name == y?.Name && x!.Ports.SequenceEqual(y!.Ports);

        public int GetHashCode(ComposeService obj) => obj.Name.GetHashCode(StringComparison.Ordinal);
    }
}
