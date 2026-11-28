using YamlDotNet.RepresentationModel;

namespace Isolation.Poc;

public sealed record PublishedPort(string Service, int ContainerPort);

/// <summary>
/// Makes a project's compose file safe to run several times in parallel without touching the project:
/// removes fixed container_name and replaces fixed host port bindings with ephemeral ones (container port only).
/// The factory then asks podman which host port was assigned.
/// </summary>
public static class ComposeRewriter
{
    public static (string Yaml, IReadOnlyList<PublishedPort> Ports) Rewrite(string composeYaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(composeYaml));
        var root = (YamlMappingNode)stream.Documents[0].RootNode;
        var ports = new List<PublishedPort>();

        if (root.Children.TryGetValue(new YamlScalarNode("services"), out var servicesNode) && servicesNode is YamlMappingNode services)
        {
            foreach (var (nameNode, serviceNode) in services.Children)
            {
                if (serviceNode is not YamlMappingNode service)
                {
                    continue;
                }

                var name = ((YamlScalarNode)nameNode).Value!;
                service.Children.Remove(new YamlScalarNode("container_name"));

                if (service.Children.TryGetValue(new YamlScalarNode("ports"), out var portsNode) && portsNode is YamlSequenceNode portList)
                {
                    var rewritten = new YamlSequenceNode();
                    foreach (var entry in portList.Children)
                    {
                        var containerPort = ContainerPort(entry);
                        rewritten.Add(new YamlScalarNode(containerPort.ToString()) { Style = YamlDotNet.Core.ScalarStyle.DoubleQuoted });
                        ports.Add(new PublishedPort(name, containerPort));
                    }

                    service.Children[new YamlScalarNode("ports")] = rewritten;
                }
            }
        }

        using var writer = new StringWriter();
        stream.Save(writer, assignAnchors: false);
        return (writer.ToString(), ports);
    }

    /// <summary>Supports "5432", "55433:5432", "127.0.0.1:55433:5432", "5432/tcp" and the long form with `target`.</summary>
    private static int ContainerPort(YamlNode entry)
    {
        if (entry is YamlMappingNode longForm)
        {
            return int.Parse(((YamlScalarNode)longForm.Children[new YamlScalarNode("target")]).Value!);
        }

        var value = ((YamlScalarNode)entry).Value!;
        var last = value.Split(':')[^1];
        return int.Parse(last.Split('/')[0]);
    }
}
