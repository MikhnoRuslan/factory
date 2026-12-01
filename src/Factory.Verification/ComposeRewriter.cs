using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Factory.Verification;

/// <summary>Why the acceptance environment could not be prepared; the message is meant for the report and the fix.</summary>
public sealed class EnvironmentException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A container port a service publishes: <c>tcp</c> or <c>udp</c>.</summary>
public sealed record ComposePort(int Port, string Protocol = "tcp");

/// <summary>A service the compose file starts by default, with the container ports it publishes.</summary>
public sealed record ComposeService(string Name, IReadOnlyList<ComposePort> Ports);

public sealed record RewrittenCompose(string Yaml, IReadOnlyList<ComposeService> Services);

/// <summary>
/// Makes a project's compose file safe to run for several tasks at once without touching the project (ADR-0013,
/// PoC-2). The copy lives in <c>.factory-run/</c>, so relative paths become absolute ones of the project's file.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Anchors, aliases and <c>&lt;&lt;</c> merge keys are expanded first: what a service inherits is rewritten too.</item>
/// <item>No <c>container_name</c>; no fixed name of a volume or network the file defines: the compose project names them.</item>
/// <item>Published ports become random ones on 127.0.0.1, and <c>publishall</c> is dropped: tasks do not collide, and
/// test databases are not on the network.</item>
/// <item>A service the file builds gets an image named after the compose project and is always rebuilt: a task never
/// runs an image built from another task's worktree.</item>
/// <item>Every service and built image gets the given labels, so the factory finds them even when a run crashed.</item>
/// <item>Refused, because they share state with the host or other tasks or bring in files the factory does not see:
/// <c>network_mode</c>/<c>pid</c>/<c>ipc: host</c>, port ranges, external volumes, <c>extends</c> from another file,
/// <c>include</c>.</item>
/// </list>
/// A bind source given by a variable (<c>${DATA}:/data</c>) is left to compose, which resolves it against the copy's
/// folder; write such paths absolute or relative to the file.
/// </remarks>
public static partial class ComposeRewriter
{
    private static readonly string[] Propagation = ["shared", "rshared", "slave", "rslave", "private", "rprivate"];

    public static RewrittenCompose Rewrite(string composeYaml, string composeDirectory, string project, IReadOnlyDictionary<string, string> labels)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(composeYaml));
        }
        catch (YamlException e)
        {
            throw new EnvironmentException($"The compose file is not valid YAML: {e.Message}", e);
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode loaded)
        {
            throw new EnvironmentException("The compose file has no top-level mapping.");
        }

        var root = (YamlMappingNode)Expand(loaded);
        if (root.Children.ContainsKey(Key("include")))
        {
            throw new EnvironmentException("The compose file uses 'include', which the factory does not support yet.");
        }

        root.Children.Remove(Key("name"));
        var services = new List<ComposeService>();
        if (Child(root, "services") is YamlMappingNode serviceMap)
        {
            foreach (var (nameNode, node) in serviceMap.Children)
            {
                var name = ((YamlScalarNode)nameNode).Value!;
                if (node is not YamlMappingNode service)
                {
                    continue;
                }

                var ports = RewriteService(name, service, composeDirectory, project, labels);

                // Services behind a compose profile do not start: the factory runs compose without COMPOSE_PROFILES.
                if (!service.Children.ContainsKey(Key("profiles")))
                {
                    services.Add(new ComposeService(name, ports));
                }
            }
        }

        if (Child(root, "volumes") is YamlMappingNode volumes)
        {
            foreach (var (name, definition) in volumes.Children)
            {
                if (definition is YamlMappingNode volume && IsTrue(Child(volume, "external")))
                {
                    throw new EnvironmentException($"Volume '{((YamlScalarNode)name).Value}' is external: tasks running at the same time would share its data.");
                }

                (definition as YamlMappingNode)?.Children.Remove(Key("name"));
            }
        }

        if (Child(root, "networks") is YamlMappingNode networks)
        {
            foreach (var network in networks.Children.Values.OfType<YamlMappingNode>().Where(n => !IsTrue(Child(n, "external"))))
            {
                network.Children.Remove(Key("name"));
            }
        }

        foreach (var section in new[] { "secrets", "configs" })
        {
            if (Child(root, section) is YamlMappingNode definitions)
            {
                foreach (var definition in definitions.Children.Values.OfType<YamlMappingNode>())
                {
                    AbsolutePath(definition, "file", composeDirectory);
                }
            }
        }

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        new YamlStream(new YamlDocument(root)).Save(writer, assignAnchors: false);
        return new RewrittenCompose(writer.ToString(), services);
    }

    private static List<ComposePort> RewriteService(string name, YamlMappingNode service, string directory, string project, IReadOnlyDictionary<string, string> labels)
    {
        service.Children.Remove(Key("container_name"));
        service.Children.Remove(Key("publishall"));
        foreach (var shared in new[] { "network_mode", "pid", "ipc" })
        {
            if (Scalar(Child(service, shared)) == "host")
            {
                throw new EnvironmentException($"Service '{name}' uses '{shared}: host', which tasks running at the same time would share.");
            }
        }

        if (Child(service, "extends") is YamlMappingNode extends && extends.Children.ContainsKey(Key("file")))
        {
            throw new EnvironmentException($"Service '{name}' extends a service from another file, which the factory does not support yet.");
        }

        var ports = new List<ComposePort>();
        if (Child(service, "ports") is YamlSequenceNode portList)
        {
            var rewritten = new YamlSequenceNode();
            foreach (var entry in portList.Children)
            {
                var port = ContainerPort(name, entry);
                var suffix = port.Protocol == "tcp" ? "" : "/" + port.Protocol;
                rewritten.Add(Quoted($"127.0.0.1::{port.Port.ToString(CultureInfo.InvariantCulture)}{suffix}"));
                ports.Add(port);
            }

            service.Children[Key("ports")] = rewritten;
        }

        if (Child(service, "build") is { } buildNode)
        {
            var build = buildNode as YamlMappingNode ?? new YamlMappingNode { { "context", Scalar(buildNode) ?? "." } };
            if (!build.Children.ContainsKey(Key("context")))
            {
                build.Add("context", ".");
            }

            AbsolutePath(build, "context", directory);
            build.Children[Key("labels")] = MergeLabels(Child(build, "labels"), labels);
            service.Children[Key("build")] = build;

            // The project's own tag could be an image built from another task's worktree.
            service.Children[Key("image")] = Quoted($"{project}-{ImageName().Replace(name.ToLowerInvariant(), "-")}:latest");
        }

        switch (Child(service, "env_file"))
        {
            case YamlScalarNode file:
                service.Children[Key("env_file")] = Quoted(Resolve(file.Value!, directory));
                break;
            case YamlSequenceNode files:
                var resolved = new YamlSequenceNode();
                foreach (var file in files.Children)
                {
                    if (file is YamlMappingNode longForm)
                    {
                        AbsolutePath(longForm, "path", directory);
                        resolved.Add(longForm);
                    }
                    else
                    {
                        resolved.Add(Quoted(Resolve(Scalar(file)!, directory)));
                    }
                }

                service.Children[Key("env_file")] = resolved;
                break;
        }

        if (Child(service, "volumes") is YamlSequenceNode volumes)
        {
            var resolved = new YamlSequenceNode();
            foreach (var volume in volumes.Children)
            {
                resolved.Add(volume is YamlScalarNode shortForm ? BindVolume(shortForm.Value!, directory) : LongVolume(volume, directory));
            }

            service.Children[Key("volumes")] = resolved;
        }

        service.Children[Key("labels")] = MergeLabels(Child(service, "labels"), labels);
        return ports;
    }

    /// <summary>Supports <c>5432</c>, <c>"55433:5432"</c>, <c>"127.0.0.1:55433:5432"</c>, <c>"[::1]:55433:5432"</c>, <c>"53/udp"</c> and the long form.</summary>
    private static ComposePort ContainerPort(string service, YamlNode entry)
    {
        if (entry is YamlMappingNode longForm)
        {
            var target = Scalar(Child(longForm, "target"));
            return int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                ? new ComposePort(port, Protocol(service, Scalar(Child(longForm, "protocol"))))
                : throw new EnvironmentException($"Service '{service}' publishes a port without a numeric 'target'.");
        }

        var value = Scalar(entry) ?? "";
        var slash = value.IndexOf('/', StringComparison.Ordinal);
        var protocol = Protocol(service, slash < 0 ? null : value[(slash + 1)..]);
        var container = (slash < 0 ? value : value[..slash]).Split(':')[^1];
        if (container.Contains('-', StringComparison.Ordinal))
        {
            throw new EnvironmentException($"Service '{service}' publishes the port range '{value}'; the factory publishes single ports only.");
        }

        return int.TryParse(container, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? new ComposePort(number, protocol)
            : throw new EnvironmentException($"Service '{service}' publishes '{value}', which is not a port.");
    }

    private static string Protocol(string service, string? protocol) => protocol?.ToLowerInvariant() switch
    {
        null or "" or "tcp" => "tcp",
        "udp" => "udp",
        _ => throw new EnvironmentException($"Service '{service}' publishes a port over '{protocol}'; the factory supports tcp and udp."),
    };

    /// <summary>
    /// A short volume entry: a named volume stays as it is; a bind mount (a path) becomes the long form with an
    /// absolute source, so a Windows drive letter is never split on its colon.
    /// </summary>
    private static YamlNode BindVolume(string entry, string directory)
    {
        var drive = WindowsDrive().IsMatch(entry) ? 2 : 0;
        var parts = entry[drive..].Split(':');
        parts[0] = entry[..drive] + parts[0];
        var source = parts[0];
        if (parts.Length < 2 || !IsPath(source))
        {
            return new YamlScalarNode(entry);
        }

        var mount = new YamlMappingNode
        {
            { "type", "bind" },
            { "source", Quoted(Resolve(source, directory)) },
            { "target", parts[1] },
        };
        var bind = new YamlMappingNode();
        foreach (var option in parts.Length > 2 ? parts[2].Split(',') : [])
        {
            if (option == "ro")
            {
                mount.Add("read_only", "true");
            }
            else if (option is "z" or "Z")
            {
                bind.Add("selinux", option);
            }
            else if (Propagation.Contains(option))
            {
                bind.Add("propagation", option);
            }
            else if (option is not ("rw" or ""))
            {
                throw new EnvironmentException($"The volume '{entry}' has the option '{option}', which the factory cannot carry over.");
            }
        }

        if (bind.Children.Count > 0)
        {
            mount.Add("bind", bind);
        }

        return mount;
    }

    private static YamlNode LongVolume(YamlNode volume, string directory)
    {
        if (volume is YamlMappingNode mount && Scalar(Child(mount, "type")) == "bind")
        {
            AbsolutePath(mount, "source", directory);
        }

        return volume;
    }

    /// <summary>The project's labels (mapping or <c>key=value</c> list, a later duplicate wins) plus the factory's.</summary>
    private static YamlMappingNode MergeLabels(YamlNode? existing, IReadOnlyDictionary<string, string> labels)
    {
        var merged = new YamlMappingNode();
        switch (existing)
        {
            case YamlMappingNode map:
                foreach (var (key, value) in map.Children)
                {
                    merged.Children[key] = value;
                }

                break;
            case YamlSequenceNode list:
                foreach (var item in list.Children.Select(Scalar).OfType<string>())
                {
                    var equals = item.IndexOf('=', StringComparison.Ordinal);
                    merged.Children[Key(equals < 0 ? item : item[..equals])] = Quoted(equals < 0 ? "" : item[(equals + 1)..]);
                }

                break;
        }

        foreach (var (key, value) in labels)
        {
            merged.Children[Key(key)] = Quoted(value);
        }

        return merged;
    }

    /// <summary>
    /// A copy of the tree with every alias resolved into its own nodes and every <c>&lt;&lt;</c> merge key applied
    /// (keys of the mapping itself win, then earlier merged mappings), so nothing a service inherits escapes the rewrite.
    /// </summary>
    private static YamlNode Expand(YamlNode node) => node switch
    {
        YamlScalarNode scalar => new YamlScalarNode(scalar.Value) { Style = scalar.Style, Tag = scalar.Tag },
        YamlSequenceNode sequence => new YamlSequenceNode(sequence.Children.Select(Expand)),
        YamlMappingNode mapping => ExpandMapping(mapping),
        _ => throw new EnvironmentException("The compose file has a YAML node the factory cannot read."),
    };

    private static YamlMappingNode ExpandMapping(YamlMappingNode mapping)
    {
        var result = new YamlMappingNode();
        foreach (var (key, value) in mapping.Children)
        {
            if (Scalar(key) != "<<")
            {
                result.Children[Expand(key)] = Expand(value);
            }
        }

        if (mapping.Children.TryGetValue(Key("<<"), out var merge))
        {
            var sources = merge is YamlSequenceNode list ? list.Children : [merge];
            foreach (var source in sources)
            {
                if (Expand(source) is not YamlMappingNode inherited)
                {
                    throw new EnvironmentException("A '<<' merge key in the compose file does not refer to a mapping.");
                }

                foreach (var (key, value) in inherited.Children)
                {
                    result.Children.TryAdd(key, value);
                }
            }
        }

        return result;
    }

    private static void AbsolutePath(YamlMappingNode node, string key, string directory)
    {
        // These keys always hold a path (or a URL, which Resolve leaves alone), even without a leading './'.
        if (Scalar(Child(node, key)) is { Length: > 0 } path)
        {
            node.Children[Key(key)] = Quoted(Resolve(path, directory));
        }
    }

    /// <summary>A local path, not a named volume, a URL (git build context) or a variable the compose tool expands.</summary>
    private static bool IsPath(string value) =>
        (value.StartsWith('.') || value.StartsWith('/') || value.StartsWith('\\') || WindowsDrive().IsMatch(value))
        && !value.Contains("://", StringComparison.Ordinal);

    /// <summary>
    /// Relative paths against the project's compose folder. Absolute ones stay as written, a Unix path too: on Windows
    /// it names a path in the Podman machine, not on the current drive.
    /// </summary>
    private static string Resolve(string path, string directory) =>
        path.Contains("://", StringComparison.Ordinal) || path.StartsWith('$') || path.StartsWith('/') || path.StartsWith('\\') || WindowsDrive().IsMatch(path)
            ? path
            : Path.GetFullPath(Path.Combine(directory, path));

    private static YamlScalarNode Quoted(string value) => new(value) { Style = ScalarStyle.DoubleQuoted };

    private static YamlScalarNode Key(string key) => new(key);

    private static YamlNode? Child(YamlMappingNode node, string key) => node.Children.TryGetValue(Key(key), out var child) ? child : null;

    private static string? Scalar(YamlNode? node) => (node as YamlScalarNode)?.Value;

    private static bool IsTrue(YamlNode? node) => node is YamlMappingNode || Scalar(node) is "true" or "yes";

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")]
    private static partial Regex WindowsDrive();

    [GeneratedRegex("[^a-z0-9_.-]+")]
    private static partial Regex ImageName();
}
