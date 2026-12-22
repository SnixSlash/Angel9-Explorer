using System.Globalization;
using System.Numerics;
using System.Text;
using Angel9.Formats.Models;

namespace Angel9.Formats.Navigation;

/// <summary>Writes the road graph out: as lines for 3D programs, or as a table of nodes.</summary>
public static class RoadExport
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private static bool Placed(in RoadNode node) => float.IsFinite(node.Position.X) && float.IsFinite(node.Position.Y) && float.IsFinite(node.Position.Z);

    /// <summary>One vertex per node and one line per linked pair (each way once), Y-up like the model exports.</summary>
    public static void WriteObj(RoadGraph graph, string path)
    {
        var obj = new StringBuilder();
        obj.Append("# Road graph exported by Angel9: one vertex per path node, one line per linked pair. Y-up.\n");
        foreach (RoadNode node in graph.Nodes)
        {
            Vector3 p = Placed(node) ? ModelExport.ToYUp(node.Position) : Vector3.Zero;
            obj.Append(Invariant, $"v {p.X:0.###} {p.Y:0.###} {p.Z:0.###}\n");
        }

        foreach ((int a, int b) in Pairs(graph))
        {
            obj.Append(Invariant, $"l {a + 1} {b + 1}\n");
        }

        File.WriteAllText(path, obj.ToString());
    }

    /// <summary>A row per node: index, position, flags, speed, class, links (as node indices).</summary>
    public static void WriteCsv(RoadGraph graph, string path)
    {
        var csv = new StringBuilder("index,x,y,z,flags,street_hash,speed_mps,class,kind,density,links\n");
        for (int i = 0; i < graph.Nodes.Length; i++)
        {
            RoadNode n = graph.Nodes[i];
            var links = new List<string>();
            foreach (RoadLink link in graph.LinksOf(i))
            {
                links.Add(link.Target.ToString(Invariant));
            }

            csv.Append(Invariant, $"{i},{n.Position.X:0.###},{n.Position.Y:0.###},{n.Position.Z:0.###},0x{n.Flags:X13},0x{n.StreetName:X8},{n.SpeedLimit:0.##},{n.RoadClass},{n.Kind},{n.Density},{string.Join(' ', links)}\n");
        }

        File.WriteAllText(path, csv.ToString());
    }

    /// <summary>
    /// Every linked pair once (the lower index first). Nodes without a position are left out: the
    /// game's list ends with two placeholders whose x is NaN (checked on the full install).
    /// </summary>
    public static IEnumerable<(int A, int B)> Pairs(RoadGraph graph)
    {
        var seen = new HashSet<long>();
        for (int i = 0; i < graph.Nodes.Length; i++)
        {
            RoadNode node = graph.Nodes[i];
            if (node.FirstLink < 0 || node.FirstLink + node.LinkCount > graph.Links.Length)
            {
                continue;
            }

            for (int k = 0; k < node.LinkCount; k++)
            {
                int j = graph.Links[node.FirstLink + k].Target;
                if ((uint)j >= (uint)graph.Nodes.Length || j == i || !Placed(graph.Nodes[i]) || !Placed(graph.Nodes[j]))
                {
                    continue;
                }

                (int a, int b) = i < j ? (i, j) : (j, i);
                if (seen.Add(((long)a << 32) | (uint)b))
                {
                    yield return (a, b);
                }
            }
        }
    }
}
