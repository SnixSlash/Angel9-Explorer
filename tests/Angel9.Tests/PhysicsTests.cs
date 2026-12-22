using System.Numerics;
using System.Text;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Models;
using Angel9.Formats.Navigation;
using Angel9.Formats.Physics;
using Angel9.Formats.Resources;

namespace Angel9.Tests;

/// <summary>Collision bounds, navmesh tiles, the road graph and the physics catalogue, on synthetic data.</summary>
public sealed class PhysicsTests : IDisposable
{
    private static readonly ushort[] Surfaces = [SurfaceNames.IdOf("ROAD_TARMAC"), SurfaceNames.IdOf("TERRAIN_GRASS_LUSH"), 0x0123];

    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-physics-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void A_bound_reads_its_shapes_surfaces_and_bvh()
    {
        var at = new Vector3(-5000, 3000, 20);
        (byte[] system, _) = PhysicsTestData.Sampler(at, Surfaces);

        CollisionBounds bounds = CollisionBounds.TryRead(new ResourceData(system, []))!;

        Assert.Empty(bounds.Notes);
        Assert.Equal(CollisionBounds.CompositeType, bounds.Type);
        CollisionGeometry child = Assert.Single(bounds.Children);
        Assert.Equal(11, child.Vertices.Length);
        Assert.Equal(6, bounds.PolygonCount);
        Assert.Equal(2, bounds.Count(CollisionShape.Triangle));
        Assert.Equal(1, bounds.Count(CollisionShape.Box));
        Assert.Equal(1, bounds.Count(CollisionShape.Sphere));
        Assert.Equal(1, bounds.Count(CollisionShape.Capsule));
        Assert.Equal(1, bounds.Count(CollisionShape.Cylinder));
        Assert.True(Vector3.Distance(at + new Vector3(10, 10, 0), child.Vertices[2]) < 0.01f, "vertices are s16 × quantum + centre");
        Assert.Equal(2, child.Polygons[0].C); // the flag bit of the first corner is stripped
        Assert.Equal(0, child.Polygons[0].A);
        Assert.Equal(0.5f, child.Polygons[4].Radius);
        Assert.Equal(Surfaces[0], child.SurfaceOf(child.Polygons[0]));
        Assert.Equal(Surfaces[2], child.SurfaceOf(child.Polygons[3]));
        CollisionBvhNode node = Assert.Single(child.Nodes);
        Assert.True(node.IsLeaf);
        Assert.Equal(6, node.PolygonCount);
        Assert.True(bounds.IsPlacedInWorld);
        Assert.Equal([(Surfaces[0], 2), (Surfaces[2], 2), (Surfaces[1], 2)], bounds.Surfaces().OrderBy(s => s.SurfaceId == Surfaces[0] ? 0 : s.SurfaceId == Surfaces[2] ? 1 : 2));
    }

    [Fact]
    public void A_bound_around_the_origin_belongs_to_a_model()
    {
        (byte[] system, _) = PhysicsTestData.Sampler(new Vector3(-10, -5, 0), Surfaces);

        Assert.False(CollisionBounds.TryRead(new ResourceData(system, []))!.IsPlacedInWorld);
    }

    [Fact]
    public void A_childs_transform_moves_its_vertices()
    {
        Vector3[] vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)];
        (byte[] system, _) = PhysicsTestData.Bound(vertices, [new(0, [0, 1, 2])], [7], Matrix4x4.CreateTranslation(100, 0, 0));

        CollisionGeometry child = CollisionBounds.TryRead(new ResourceData(system, []))!.Children[0];

        Assert.True(Vector3.Distance(new Vector3(101, 0, 0), child.Vertices[1]) < 0.01f);
        Assert.False(child.Transform.IsIdentity);
    }

    [Fact]
    public void Other_resources_are_not_bounds()
    {
        (byte[] drawable, _) = ModelTestData.Drawable(new SyntheticDrawable("crate", [ModelTestData.One(ModelTestData.Triangle())]));

        Assert.False(CollisionBounds.LooksLikeBounds(drawable));
        Assert.Null(CollisionBounds.TryRead(new ResourceData(drawable, [])));
        Assert.False(CollisionBounds.LooksLikeBounds(new byte[0x200]));
        Assert.Null(PhysicsCatalogue.Classify(drawable, 0));
    }

    [Fact]
    public void Shapes_become_coloured_meshes_with_a_legend_and_picking()
    {
        (byte[] system, _) = PhysicsTestData.Sampler(new Vector3(-5000, 3000, 20), Surfaces);
        CollisionBounds bounds = CollisionBounds.TryRead(new ResourceData(system, []))!;
        var names = new SurfaceNames(["ROAD_TARMAC", "TERRAIN_GRASS_LUSH"]);

        ShownData shown = CollisionModel.Build(bounds, "test", names);

        Assert.Equal(3, shown.Model.Meshes.Count);
        Assert.Equal(3, shown.Legend.Count);
        Assert.Contains(shown.Legend, r => r.Name == "ROAD_TARMAC" && r.Count == 2);
        Assert.Contains(shown.Legend, r => r.Name == "surface 0x0123");
        Assert.All(shown.Model.Meshes, m => Assert.True(m.ShowsColors));
        Assert.All(shown.Model.Materials, m => Assert.NotNull(m.Color));
        Assert.Equal(2, shown.Model.Meshes.Single(m => m.Name == "ROAD_TARMAC").TriangleCount);
        Assert.True(shown.Model.Meshes.Single(m => m.Name == "TERRAIN_GRASS_LUSH").TriangleCount >= 12, "a box is 12 triangles, a cylinder more");

        // A ray straight down onto the square hits a triangle of polygon 0 or 1.
        (int mesh, int triangle, float distance) = shown.Pick(new Vector3(-4997, 3002, 100), -Vector3.UnitZ)!.Value;
        SourceRef source = shown.SourceOf(mesh, triangle)!.Value;
        Assert.Equal(0, source.Item);
        Assert.Equal(80, distance, 0.1f);
        PickedItem picked = PhysicsInspector.Describe(bounds, source, names, new Vector3(-4997, 3002, 20));
        Assert.Equal("ROAD_TARMAC", picked.Title);
        Assert.Equal(3, picked.Outline.Length);

        ShownData fewer = CollisionModel.Build(bounds, "test", names, new HashSet<ushort> { Surfaces[0] });
        Assert.Equal(2, fewer.Model.Meshes.Count);
        Assert.Equal(3, fewer.Legend.Count); // hidden surfaces stay in the legend
    }

    [Fact]
    public void Surface_ids_are_the_elf_hash_of_the_name()
    {
        // ROAD_TARMAC → ELF 0x04D164F3 → 18 + 0x04D164F3 % 32749.
        Assert.Equal(18 + (0x04D164F3 % 32749), SurfaceNames.IdOf("ROAD_TARMAC"));
        Assert.Equal(0x1C31, SurfaceNames.IdOf("ROAD_TARMAC"));
        Assert.Equal(0x317B, SurfaceNames.IdOf("DEFAULT"));
        Assert.Equal("DEFAULT", SurfaceNames.Default.Find(0x317B));
        Assert.Equal(["ROAD_TARMAC", "METAL_SOLID"], SurfaceNames.Harvest("<Item>\n  <name>ROAD_TARMAC</name>\n</Item><Item><name> METAL_SOLID </name></Item><name>lower</name>"));
        Assert.Equal(SurfaceGroup.Road, SurfaceNames.GroupOf("ROAD_TARMAC"));
        Assert.Equal(SurfaceGroup.Grass, SurfaceNames.GroupOf("TERRAIN_GRASS_LUSH"));
        Assert.Equal(SurfaceGroup.Water, SurfaceNames.GroupOf("SUBMERGED_ROCK_WATER"));
        Assert.Equal(SurfaceGroup.Unnamed, SurfaceNames.GroupOf(null));
        Assert.Equal("surface 0x0001", SurfaceNames.Empty.NameOf(1));
    }

    [Fact]
    public void A_tile_reads_its_polygons_from_lists_in_parts()
    {
        uint area = (300u * 512) + 200;
        Vector2 corner = NavMesh.TileMin(area);
        var o = new Vector3(corner, 0);
        Vector3[] vertices = [o + new Vector3(10, 10, 1), o + new Vector3(20, 10, 1), o + new Vector3(20, 20, 2), o + new Vector3(10, 20, 2), o + new Vector3(0, 0, 0), o + new Vector3(0, 4, 0)];
        SyntheticNavPolygon[] polygons =
        [
            new([0, 1, 2, 3], 1u << NavFlags.RoadBit),
            new([0, 2, 3], 1u << NavFlags.WaterBit),
            new([4, 5], 0), // a seam along the tile's border
        ];
        (byte[] system, _) = PhysicsTestData.Tile(area, vertices, polygons);

        NavMesh tile = NavMesh.TryRead(new ResourceData(system, []))!;

        Assert.Empty(tile.Notes);
        Assert.Equal(area, tile.AreaId);
        Assert.Equal(200, tile.TileX);
        Assert.Equal(300, tile.TileY);
        Assert.Equal(area, NavMesh.AreaAt(corner.X + 5, corner.Y + 127));
        Assert.Equal(6, tile.Vertices.Length);
        Assert.True(Vector3.Distance(vertices[2], tile.Vertices[2]) < 0.01f);
        Assert.Equal(3, tile.Polygons.Length);
        Assert.Equal(4, tile.Polygons[0].Count);
        Assert.Equal(4, tile.Polygons[1].FirstIndex);
        Assert.Equal(2, tile.Polygons[2].Count);
        Assert.Equal(9, tile.Edges.Length);
        Assert.Equal(NavKind.Road, NavFlags.KindOf(tile.Polygons[0].Flags));
        Assert.Equal(NavKind.Water, NavFlags.KindOf(tile.Polygons[1].Flags));
        Assert.False(tile.IsVehicle);
        Assert.True(PhysicsCatalogue.Classify(system, 0) is { Kind: PhysicsKind.NavMesh, InWorld: true });

        ShownData shown = NavMeshModel.Build(tile, "tile");
        Assert.Equal(2, shown.Legend.Count); // the seam is not a surface
        Assert.Equal(3, shown.Model.TriangleCount);
        (int mesh, int triangle, _) = shown.Pick(new Vector3(o.X + 18, o.Y + 12, 50), -Vector3.UnitZ)!.Value;
        PickedItem picked = PhysicsInspector.Describe(tile, shown.SourceOf(mesh, triangle)!.Value.Item, Vector3.Zero);
        Assert.Equal("Road", picked.Title);
    }

    [Fact]
    public void Flags_decide_a_polygons_kind_in_order()
    {
        Assert.Equal(NavKind.Water, NavFlags.KindOf((1u << 19) | (1u << 13)));
        Assert.Equal(NavKind.Road, NavFlags.KindOf((1u << 13) | (1u << 27)));
        Assert.Equal(NavKind.BesideRoad, NavFlags.KindOf(1u << 27));
        Assert.Equal(NavKind.Steep, NavFlags.KindOf((1u << 15) | (1u << 12)));
        Assert.Equal(NavKind.OpenGround, NavFlags.KindOf(1u << 12));
        Assert.Equal(NavKind.Other, NavFlags.KindOf(0));
        Assert.Equal("0, 13", NavFlags.Bits(0x2001));
    }

    [Fact]
    public void A_vehicle_navmesh_is_not_placed_in_the_world()
    {
        (byte[] system, _) = PhysicsTestData.Tile(0, [new(0, 0, 0), new(2, 0, 0), new(2, 4, 0)], [new([0, 1, 2], 0)], contentFlags: 7);

        NavMesh tile = NavMesh.TryRead(new ResourceData(system, []))!;
        PhysicsItem item = PhysicsCatalogue.Classify(system, 0)!.Value;

        Assert.True(tile.IsVehicle);
        Assert.Empty(tile.Notes); // no complaint that it is not where area 0 is
        Assert.False(item.InWorld);
        Assert.Equal("navmesh_vehicle", item.Label);
    }

    [Fact]
    public void The_road_graph_reads_nodes_and_links_by_field_hash()
    {
        Vector3[] positions = [new(0, 0, 1), new(10, 0, 1), new(10, 10, 1)];
        byte[] nodes = PhysicsTestData.RoadNodes(positions, [1, 2, 1], [1UL << RoadGraph.JunctionBit, 0, 1UL << RoadGraph.WaterBit], [0, 2, 5]);
        byte[] links = PhysicsTestData.RoadLinks([(1, 10), (0, 10), (2, 10), (1, 10)]);
        var types = new List<uint>();

        RoadGraph graph = RoadGraph.Read(new ResourceData(nodes, []), new ResourceData(links, []));

        Assert.Equal(RoadGraph.Part.Nodes, RoadGraph.Classify(nodes, types));
        Assert.Equal(RoadGraph.Part.Links, RoadGraph.Classify(links, types));
        Assert.Empty(graph.Notes);
        Assert.Equal(3, graph.Nodes.Length);
        Assert.Equal(new Vector3(10, 0, 1), graph.Nodes[1].Position);
        Assert.Equal(13.4f, graph.Nodes[0].SpeedLimit, 0.05f);
        Assert.Equal(5, graph.Nodes[2].RoadClass);
        Assert.Equal([0, 2], graph.LinksOf(1).ToArray().Select(l => l.Target));
        Assert.Contains("junction", RoadGraph.Describe(graph.Nodes[0]));
        Assert.Contains("water", RoadGraph.Describe(graph.Nodes[2]));
        Assert.Equal([(0, 1), (1, 2)], RoadExport.Pairs(graph));

        string obj = Path.Combine(_directory, "roads.obj");
        RoadExport.WriteObj(graph, obj);
        string[] lines = File.ReadAllLines(obj);
        Assert.Equal(3, lines.Count(l => l.StartsWith("v ", StringComparison.Ordinal)));
        Assert.Equal(["l 1 2", "l 2 3"], lines.Where(l => l.StartsWith("l ", StringComparison.Ordinal)));
        string csv = Path.Combine(_directory, "roads.csv");
        RoadExport.WriteCsv(graph, csv);
        Assert.Equal(4, File.ReadAllLines(csv).Length);
        Assert.NotNull(PhysicsInspector.DescribeRoad(graph, 1));
    }

    [Fact]
    public void The_catalogue_finds_bounds_and_tiles_and_is_cached()
    {
        (byte[] bytes, long[] offsets) = TextureTestData.BuildResourceArchive(
        [
            PhysicsTestData.Sampler(new Vector3(-5000, 3000, 20), Surfaces),
            PhysicsTestData.Tile((256u * 512) + 256, [new(0, 0, 0), new(4, 0, 0), new(4, 4, 0)], [new([0, 1, 2], 0)]),
            ModelTestData.Drawable(new SyntheticDrawable("crate", [ModelTestData.One(ModelTestData.Triangle())])),
        ]);
        string path = Path.Combine(_directory, "levels.rpf");
        File.WriteAllBytes(path, [.. bytes, .. TestData.BuildArchive(TestData.Compressible(500, seed: 1)).Bytes[0x1000..]]);
        using var source = new FileByteSource(path);
        ArchiveIndex index = CarvingScanner.Scan(source, CarveOptions.Default, namer: new Angel9.Formats.Naming.ContentNamer());
        var cache = new PhysicsCatalogueCache(Path.Combine(_directory, "cache"));

        PhysicsCatalogue built = PhysicsCatalogueCache.LoadOrBuild(source, index, cache, out bool first);
        PhysicsCatalogue cached = PhysicsCatalogueCache.LoadOrBuild(source, index, cache, out bool second);

        Assert.False(first);
        Assert.True(second);
        Assert.Equal(2, built.Items.Length);
        Assert.Equal(PhysicsKind.Bounds, built.ItemAt(offsets[0])!.Value.Kind);
        Assert.Equal("collision_m4990_3010", built.ItemAt(offsets[0])!.Value.Label);
        Assert.Equal(PhysicsKind.NavMesh, built.ItemAt(offsets[1])!.Value.Kind);
        Assert.Equal("navmesh_256_256", built.ItemAt(offsets[1])!.Value.Label);
        Assert.Equal(9u, built.ItemAt(offsets[1])!.Value.Flags);
        Assert.Null(built.ItemAt(offsets[2]));
        Assert.Equal(built.Items, cached.Items);
        Assert.False(built.HasRoads);

        // Entries are typed from it.
        ArchiveEntry bound = index.Entries.Single(e => e.Offset == offsets[0]).Relabel("x", built.Items[0].Content);
        Assert.Equal(EntryCategory.Collisions, bound.Category);
        Assert.Equal("Collision bounds", bound.TypeName);
        Assert.Equal(EntryCategory.Navigation, ContentKindExtensions.Category(FileKind.Resource, ContentKind.NavMesh));
        Assert.Equal("navmesh", EntryCategory.Navigation.Keyword());
    }

    [Fact]
    public void Everything_in_a_bvh_archive_is_a_ray_tracing_bvh()
    {
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive([PhysicsTestData.Sampler(new Vector3(-5000, 3000, 20), Surfaces)]);
        string path = Path.Combine(_directory, "core_bvh4.rpf");
        File.WriteAllBytes(path, [.. bytes, .. TestData.BuildArchive(TestData.Compressible(500, seed: 1)).Bytes[0x1000..]]);
        using var source = new FileByteSource(path);
        ArchiveIndex index = CarvingScanner.Scan(source, CarveOptions.Default, namer: new Angel9.Formats.Naming.ContentNamer());

        PhysicsCatalogue catalogue = PhysicsCatalogue.Build(source, index, path, default);

        PhysicsItem item = Assert.Single(catalogue.Items);
        Assert.Equal(PhysicsKind.RayTracingBvh, item.Kind);
        Assert.Equal(ContentKind.RayTracingBvh, item.Content);
        Assert.False(item.InWorld);
    }

    [Fact]
    public void Exports_carry_each_surfaces_colour()
    {
        (byte[] system, _) = PhysicsTestData.Sampler(new Vector3(-5000, 3000, 20), Surfaces);
        ShownData shown = CollisionModel.Build(CollisionBounds.TryRead(new ResourceData(system, []))!, "bound", SurfaceNames.Default);
        string obj = Path.Combine(_directory, "bound.obj");

        ModelExport.WriteObj(shown.Model, obj);
        using var glb = new MemoryStream();
        ModelExport.WriteGlb(shown.Model, glb);

        string mtl = File.ReadAllText(Path.ChangeExtension(obj, ".mtl"));
        Assert.Contains("Kd 0.", mtl, StringComparison.Ordinal);
        string json = Encoding.UTF8.GetString(glb.ToArray());
        Assert.Contains("baseColorFactor", json, StringComparison.Ordinal);
        Assert.DoesNotContain("COLOR_0", json, StringComparison.Ordinal);
    }
}
