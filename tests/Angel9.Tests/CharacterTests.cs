using System.Numerics;
using System.Text.Json;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Animation;
using Angel9.Formats.Characters;
using Angel9.Formats.Metadata;
using Angel9.Formats.Models;
using Angel9.Formats.Naming;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;
using Angel9.Render.Scene;

namespace Angel9.Tests;

/// <summary>Characters put together from their wardrobes, and vehicles with wheels and opening doors.</summary>
[Collection(TestGpu.Collection)]
public sealed class CharacterTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-chars-").FullName;
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (IDisposable owned in _owned)
        {
            owned.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    // A man's wardrobe: bare hands and feet built on templates, a shirt with two ways to wear it,
    // shoes, and outfits that include one another (the look includes a "body" outfit).
    private static readonly TestItem[] ManItems =
    [
        new("feet_template", null, "feet", [new("BASE", "feet_mr1_000_nude_cull", 0x10, 0x11)]),
        new("feet_skin", "feet_template", "feet", [new("BASE", null, 0xF0, 0)]),
        new("shirtcasual_mr1_000", null, "shirts", [new("BASE", "shirtcasual_mr1_000_tu_full", 0, 0x21), new("rolled", "shirtcasual_mr1_000_un_roll_full", 0, 0x22)]),
        new("shirt_red", "shirtcasual_mr1_000", "shirts", [], Tint: 0xC02020),
        new("shoessneakers_mr1_000", null, "shoes", [new("BASE", "shoessneakers_mr1_000_low_full")]),
        new("shoesloafers_mr1_000", null, "shoes", [new("BASE", "shoesloafers_mr1_000_low_full")]),
        new("hand_template", null, "hands", [new("BASE", "hand_mr1_000_nude_cull")]),
    ];

    private static readonly TestOutfit[] ManOutfits =
    [
        new("look", [("body", null), ("shirt_red", "rolled"), ("shoessneakers_mr1_000", null)]),
        new("body", [("feet_skin", null), ("hand_template", null), ("missing_item", null)]),
        new("accessories", [("shoesloafers_mr1_000", null)]),
    ];

    private static Wardrobe ReadWardrobe((byte[] System, byte[] Graphics) resource, long offset = 0x1000)
    {
        var view = new MetaView();
        Assert.True(view.Open(new ResourceData(resource.System, resource.Graphics)));
        return Wardrobe.Read(view, offset)!;
    }

    private static Dictionary<ulong, string> Names(params string[] names) => names.ToDictionary(n => Murmur3.AssetKey(n), n => n);

    private static readonly string[] ManParts =
    [
        "feet_mr1_000_nude_cull", "shirtcasual_mr1_000_tu_full", "shirtcasual_mr1_000_un_roll_full", "shoessneakers_mr1_000_low_full",
        "shoesloafers_mr1_000_low_full", "hand_mr1_000_nude_cull",
    ];

    [Fact]
    public void A_wardrobe_reads_items_layers_textures_tints_and_outfits_through_its_schema()
    {
        Wardrobe wardrobe = ReadWardrobe(CharacterTestData.Resource(ManItems, ManOutfits));

        Assert.Equal(ManItems.Length, wardrobe.Items.Count);
        WardrobeItem feet = wardrobe.Items[0];
        Assert.Equal(CharacterTestData.Id("feet_template"), feet.Id);
        Assert.Equal(0u, feet.Parent);
        WardrobeLayer layer = Assert.Single(feet.Layers);
        Assert.Equal(Wardrobe.Base, layer.Variant);
        Assert.Equal(CharacterTestData.Key("feet_mr1_000_nude_cull"), layer.Drawable);
        Assert.Equal((0x10UL, 0x11UL), (layer.Colour, layer.Normal));
        Assert.Equal(CharacterTestData.Id("feet_template"), wardrobe.Items[1].Parent);
        Assert.Equal(0xC02020u, wardrobe.Items[3].Tint);
        Assert.Null(wardrobe.Items[0].Tint); // white means none

        Assert.Equal(3, wardrobe.Outfits.Count);
        Assert.Equal(new WardrobeRef(CharacterTestData.Id("shirt_red"), CharacterTestData.Id("rolled")), wardrobe.Outfits[0].Parts[1]);
        Assert.False(Wardrobe.IsWardrobe([MetaTestData.Root]));
    }

    [Fact]
    public void An_outfit_resolves_through_included_outfits_and_item_chains_with_variants()
    {
        var catalogue = new WardrobeCatalogue([ReadWardrobe(CharacterTestData.Resource(ManItems, ManOutfits))], Names(ManParts));
        Wardrobe wardrobe = catalogue.WardrobeOf(catalogue.Characters[0])!;

        // The look includes the body outfit; "accessories" is a look of its own, smaller.
        IReadOnlyList<WardrobeOutfit> looks = catalogue.Looks(wardrobe);
        Assert.Equal([CharacterTestData.Id("look"), CharacterTestData.Id("accessories")], looks.Select(l => l.Id));

        IReadOnlyList<WardrobePart> parts = catalogue.Resolve(wardrobe, looks[0], out int missing);
        Assert.Equal(1, missing);
        Assert.Equal(["feet_mr1_000_nude_cull", "hand_mr1_000_nude_cull", "shirtcasual_mr1_000_un_roll_full", "shoessneakers_mr1_000_low_full"], parts.Select(p => p.Drawable));

        // The skin item sets only its colour map: the template's drawable and normal map stay.
        WardrobePart feet = parts[0];
        Assert.Equal((0xF0UL, 0x11UL), (feet.Colour, feet.Normal));
        Assert.Equal(Joaat.HashName("feet"), feet.Category);

        // The red shirt worn rolled: its parent's rolled layer, its own tint.
        WardrobePart shirt = parts[2];
        Assert.Equal(CharacterTestData.Id("rolled"), shirt.Variant);
        Assert.Equal(0x22UL, shirt.Normal);
        Assert.Equal(0xC02020u, shirt.Tint);
        Assert.Equal("shirts", WardrobeCatalogue.CategoryName(shirt.Category));

        // An unknown variant falls back to the base one; variants list base first.
        Assert.Equal("shirtcasual_mr1_000_tu_full", catalogue.Wear(CharacterTestData.Id("shirt_red"), CharacterTestData.Id("tucked"), wardrobe)!.Drawable);
        Assert.Equal([Wardrobe.Base, CharacterTestData.Id("rolled")], catalogue.Variants(CharacterTestData.Id("shirt_red"), wardrobe));
        Assert.Null(catalogue.Wear(CharacterTestData.Id("nothing_here"), 0, wardrobe));

        // What else could fill the shoes slot.
        Assert.Equal(["shoessneakers_mr1_000_low_full", "shoesloafers_mr1_000_low_full"], catalogue.Alternatives(wardrobe, Joaat.HashName("shoes")).Select(p => p.Drawable));
    }

    [Fact]
    public void Characters_are_named_from_their_own_parts_and_found_by_the_parts_they_wear()
    {
        TestItem[] dog =
        [
            new("crm_dog_poodle_f_00_body_00", null, "fullbody", [new("BASE", "crm_dog_poodle_f_00_body_00", 0x1)]),
            new("crm_dog_poodle_f_00_head_00", null, "head", [new("BASE", "crm_dog_poodle_f_00_head_00")]),
        ];
        TestItem[] artim = [.. ManItems, new("cs_artim_head", null, "eyes", [new("BASE", "cs_artim_head_mr1_cau_000_m_eyes_full")])];
        var catalogue = new WardrobeCatalogue(
        [
            ReadWardrobe(CharacterTestData.Resource(ManItems, ManOutfits), 0x1000),
            ReadWardrobe(CharacterTestData.Resource(artim, ManOutfits), 0x2000),
            ReadWardrobe(CharacterTestData.Resource(dog, [new("dog", [("crm_dog_poodle_f_00_body_00", null), ("crm_dog_poodle_f_00_head_00", null)])]), 0x3000),
        ], Names([.. ManParts, "cs_artim_head_mr1_cau_000_m_eyes_full", "crm_dog_poodle_f_00_body_00", "crm_dog_poodle_f_00_head_00"]));

        // Named characters first, by name; an ambient one by its body and place.
        Assert.Equal(["crm_dog_poodle_f_00", "cs_artim", "man 0001"], catalogue.Characters.Select(c => c.Name));
        Assert.Equal(["dog", "man", "man"], catalogue.Characters.Select(c => c.Kind));
        Assert.Equal("mr1", catalogue.Characters[1].Body);
        Assert.False(catalogue.Characters[2].Named);

        // A shared part is worn by both men; a character's own head part leads to it by name too.
        Assert.Equal(["cs_artim", "man 0001"], catalogue.Wearing("feet_mr1_000_nude_cull").Select(c => c.Name));
        Assert.Equal(["cs_artim"], catalogue.Wearing("cs_artim_head_mr1_cau_000_m_full").Select(c => c.Name));
        Assert.Empty(catalogue.Wearing("prop_bin"));
    }

    [Fact]
    public void Items_another_wardrobe_defines_are_found_through_the_index_and_the_first_definition_wins()
    {
        // The man's look names "shoes_shared", which only the shop's wardrobe defines; both define "hat".
        TestItem[] man = [new("feet_template", null, "feet", [new("BASE", "feet_mr1_000_nude_cull")]), new("hat", null, "hats", [new("BASE", "hat_a_mr1_000")])];
        TestItem[] shop = [new("shoes_shared", null, "shoes", [new("BASE", "shoessneakers_mr1_000_low_full")]), new("hat", null, "hats", [new("BASE", "hat_b_mr1_000")])];
        Wardrobe first = ReadWardrobe(CharacterTestData.Resource(man, [new("look", [("feet_template", null), ("shoes_shared", null), ("hat", null)])]), 0x1000);
        Wardrobe second = ReadWardrobe(CharacterTestData.Resource(shop, []), 0x2000);
        var catalogue = new WardrobeCatalogue([second, first], Names([.. ManParts, "hat_a_mr1_000", "hat_b_mr1_000"]));

        Assert.Equal((3, 1, 4), catalogue.Counts); // feet, hat, shoes; one outfit; four (drawable, wardrobe) pairs
        CharacterInfo man0 = catalogue.CharacterAt(0x1000)!;
        Wardrobe wardrobe = catalogue.WardrobeOf(man0)!;
        Assert.Same(first, wardrobe);
        Assert.Null(catalogue.CharacterAt(0x1800));

        IReadOnlyList<WardrobePart> parts = catalogue.Resolve(wardrobe, catalogue.Looks(wardrobe)[0], out int missing);
        Assert.Equal(0, missing);
        Assert.Equal(["feet_mr1_000_nude_cull", "shoessneakers_mr1_000_low_full", "hat_a_mr1_000"], parts.Select(p => p.Drawable));
        Assert.Equal("hat_a_mr1_000", catalogue.Wear(CharacterTestData.Id("hat"), 0)!.Drawable); // the lower entry's, with no wardrobe given
        Assert.Equal("hat_b_mr1_000", catalogue.Wear(CharacterTestData.Id("hat"), 0, second)!.Drawable);
    }

    [Fact]
    public void A_catalogue_is_cached_with_its_archive_and_reads_wardrobes_when_asked()
    {
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive(
        [
            ModelTestData.Dictionary([(1u, new SyntheticDrawable("feet_mr1_000_nude_cull.#dr", [ModelTestData.One(ModelTestData.Grid(2))]))]),
            ModelTestData.Dictionary([(1u, new SyntheticDrawable("cs_ann_head_fr1_000_full.#dr", [ModelTestData.One(ModelTestData.Grid(2))]))]),
            CharacterTestData.Resource(
                [new("cs_ann_head", null, "head", [new("BASE", "cs_ann_head_fr1_000_full")]), new("feet", null, "feet", [new("BASE", "feet_mr1_000_nude_cull")])],
                [new("look", [("cs_ann_head", null), ("feet", null)])]),
        ]);
        string path = Path.Combine(_directory, "cached.rpf");
        File.WriteAllBytes(path, [.. bytes, .. TestData.BuildArchive(TestData.Compressible(200, seed: 4)).Bytes[0x1000..]]);
        var source = new FileByteSource(path);
        _owned.Add(source);
        ArchiveIndex index = CarvingScanner.Scan(source, namer: new ContentNamer());
        var cache = new WardrobeCatalogueCache(Path.Combine(_directory, "wardrobes"));

        WardrobeCatalogue built = WardrobeCatalogueCache.LoadOrBuild(source, index, cache);
        Assert.Single(Directory.GetFiles(cache.Directory, "*.a9wardrobe"));
        FileStamp stamp = FileStamp.Of(path);
        WardrobeCatalogue cached = cache.TryLoad(source, index, Path.GetFullPath(path), stamp)!;
        Assert.NotNull(cached);
        Assert.Equal(built.Characters, cached.Characters);
        Assert.Equal(built.Counts, cached.Counts);
        Assert.Equal("cs_ann", Assert.Single(cached.Characters).Name);
        Assert.Equal(["cs_ann"], cached.Wearing("feet_mr1_000_nude_cull").Select(c => c.Name));

        // The wardrobe itself is read from the archive only now.
        Wardrobe wardrobe = cached.WardrobeOf(cached.Characters[0])!;
        Assert.Equal(["cs_ann_head_fr1_000_full", "feet_mr1_000_nude_cull"], cached.Resolve(wardrobe, cached.Looks(wardrobe)[0]).Select(p => p.Drawable));

        // Another version of the archive does not take the cached one.
        Assert.Null(cache.TryLoad(source, index, Path.GetFullPath(path), stamp with { Length = stamp.Length + 1 }));
        cache.Clear();
        Assert.Empty(Directory.GetFiles(cache.Directory, "*.a9wardrobe"));
    }

    [Theory]
    [InlineData("cs_artim_head_mr1_cau_000_m_eyes_full", "cs_artim")]
    [InlineData("hc_cs_skinny_head_mr1_lat_000_m", "hc_cs_skinny")]
    [InlineData("crm_dog_poodlestandard_f_00_body_00", "crm_dog_poodlestandard_f_00")]
    [InlineData("tshirtcrewneck_mr1_000_slim_cc_tu_long_full", null)]
    [InlineData("head_mr1_cau_000_m_full", null)]
    [InlineData("veh_bus_m_01_door", null)] // an animal's pattern, but not an animal's group
    [InlineData("", null)]
    public void A_parts_name_says_whose_it_is(string drawable, string? character) =>
        Assert.Equal(character, WardrobeCatalogue.CharacterPrefix(drawable));

    [Fact]
    public void Body_codes_say_what_a_person_is()
    {
        Assert.Equal("mr1", WardrobeCatalogue.BodyCode("mr1"));
        Assert.Null(WardrobeCatalogue.BodyCode("mx1"));
        Assert.Equal(["man", "woman", "built man", "heavy woman", "boy", "infant", "character"],
            new[] { "mr1", "fr1", "mb1", "fo1", "mk1", "mi1", null }.Select(WardrobeCatalogue.BodyText));
        Assert.Equal("dog", WardrobeCatalogue.AnimalKind("crm_dog_poodle_f_00"));
        Assert.Equal("animal", WardrobeCatalogue.AnimalKind("cs_artim"));
        Assert.Equal("ambient_malebody", ModelPreviewViewModel.BodySkeleton(new CharacterInfo(0, "x", "mr1", false)));
        Assert.Equal("ambient_kidbody", ModelPreviewViewModel.BodySkeleton(new CharacterInfo(0, "x", "fk1", false)));
        Assert.Equal("crm_dog_poodle_f_00", ModelPreviewViewModel.BodySkeleton(new CharacterInfo(0, "crm_dog_poodle_f_00", null, true)));
        Assert.True(ModelPreviewViewModel.LooksLikeCharacterPart("feet_mr1_000_nude_cull"));
        Assert.False(ModelPreviewViewModel.LooksLikeCharacterPart("prop_bin_01"));
    }

    [Fact]
    public void Slots_are_named_by_category_or_by_what_their_part_is()
    {
        Assert.Equal("shoes", ModelPreviewViewModel.SlotName(new WardrobePart(Joaat.HashName("shoes"), 0, 0, 1, "shoessneakers_mr1_000", 0, 0, null)));
        Assert.Equal("necklacemulti", ModelPreviewViewModel.SlotName(new WardrobePart(0x284F1925, 0, 0, 1, "necklacemulti_mr1_000_large", 0, 0, null)));
        Assert.Equal("collar", ModelPreviewViewModel.SlotName(new WardrobePart(0xE80110B6, 0, 0, 1, "crm_dog_poodle_f_00_collar_03", 0, 0, null)));
        Assert.Equal("0x12345678", ModelPreviewViewModel.SlotName(new WardrobePart(0x12345678, 0, 0, 1, null, 0, 0, null)));
    }

    /// <summary>A body skeleton: a root, a spine, a head, and two hands far apart.</summary>
    private static Skeleton Body() => new(
    [
        new SkeletonBone(0, "SKEL_ROOT", Joaat.HashName("SKEL_ROOT"), 0, -1, Quaternion.Identity, Vector3.Zero, Vector3.One),
        new SkeletonBone(1, "SKEL_Spine", Joaat.HashName("SKEL_Spine"), 0, 0, Quaternion.Identity, new Vector3(0, 0, 0.5f), Vector3.One),
        new SkeletonBone(2, "SKEL_Head", Joaat.HashName("SKEL_Head"), 0, 1, Quaternion.Identity, new Vector3(0, 0, 0.3f), Vector3.One),
        new SkeletonBone(3, "SKEL_L_Hand", Joaat.HashName("SKEL_L_Hand"), 0, 1, Quaternion.Identity, new Vector3(0.6f, 0, 0), Vector3.One),
        new SkeletonBone(4, "Watch_Root", Joaat.HashName("Watch_Root"), 0, 0, Quaternion.Identity, new Vector3(0, 0, -1), Vector3.One),
    ]);

    private static ModelMesh Rigid(string name, Vector3 at, uint bone, int material = 0) =>
        new(name, [at, at + new Vector3(0.1f, 0, 0), at + new Vector3(0, 0.1f, 0)], [0, 1, 2], material: material,
            skin: new MeshSkin([0, 0, 0], [255, 255, 255], 1, [bone]));

    [Fact]
    public void Parts_join_on_one_skeleton_with_their_materials_and_their_own_rigs_hung_where_they_are()
    {
        Skeleton body = Body();

        // An eye rig whose root sits near the origin while its eye is at the head, as the game's do.
        var eyeRig = new Skeleton([new SkeletonBone(0, "FB_L_Eye", Joaat.HashName("FB_L_Eye"), 0, -1, Quaternion.Identity, new Vector3(0.03f, 0, 0), Vector3.One)]);
        var eyes = new Model("eyes", [Rigid("eye", new Vector3(0.03f, -0.1f, 0.8f), Joaat.HashName("FB_L_Eye"))], [new ModelMaterial("eye")], skeleton: eyeRig);
        var shirt = new Model("shirt", [Rigid("torso", new Vector3(0, 0, 0.5f), Joaat.HashName("SKEL_Spine"), material: 1)], [new ModelMaterial("a"), new ModelMaterial("b")]);

        Skeleton merged = ModelAssembly.Merge(body, [shirt, eyes]);
        Assert.Equal(6, merged.Count);
        Assert.Equal(2, merged.Bones[5].Parent); // under the head, the body bone nearest the eye
        Assert.Equal(Matrix4x4.Identity, merged.InverseBindMatrices[5] * merged.BindMatrices[5], new MatrixComparer());

        Model whole = ModelAssembly.Combine("person", [new AssemblyPart("shirt", shirt), new AssemblyPart("eyes", eyes)], merged, ["joined"]);
        Assert.Equal(["shirt/torso", "eyes/eye"], whole.Meshes.Select(m => m.Name));
        Assert.Equal([1, 2], whole.Meshes.Select(m => m.Material)); // the eyes' material comes after the shirt's two
        Assert.Same(merged, whole.Skeleton);
        Assert.Equal(["joined"], whole.Notes);

        // A watch hangs on the bones the body keeps at its feet.
        var watch = new Model("watch", [Rigid("strap", new Vector3(0, 0, -1), Joaat.HashName("Watch_Root"))]);
        Assert.True(ModelAssembly.HangsOnWatchBones(watch, merged));
        Assert.False(ModelAssembly.HangsOnWatchBones(shirt, merged));
    }

    [Fact]
    public void A_dressed_part_takes_the_wardrobes_textures_where_it_has_slots_and_its_tint_where_it_has_no_colour_map()
    {
        TexturePool pool = TexturePool.Open(new MemoryByteSource(TextureTestData.BuildPool([new TextureTestData.PoolTexture(TextureTestData.SolidBlocks("c", 8, 8, 1, 0xAA), Page: 16), new TextureTestData.PoolTexture(TextureTestData.SolidBlocks("n", 8, 8, 1, 0xBB), Page: 32)])));
        var lookup = new SourceTextureLookup(pool, "pool");
        TextureHit colour = lookup.Find(new TextureRef(null, AssetKey: 0xAA))!;
        TextureHit normal = lookup.Find(new TextureRef(null, AssetKey: 0xBB))!;
        var part = new Model("part", [Rigid("m", Vector3.Zero, 1)],
        [
            new ModelMaterial("skin", Diffuse: new TextureRef("own"), Normal: new TextureRef("own_n")),
            new ModelMaterial("cloth", Normal: new TextureRef("cloth_n")),
        ]);

        Model dressed = ModelAssembly.Dress(part, colour, normal, 0x204080, TilingRules.Default);

        Assert.Same(colour.Texture, dressed.Materials[0].DiffuseTexture!.Texture);
        Assert.Same(normal.Texture, dressed.Materials[0].NormalTexture!.Texture);
        Assert.Null(dressed.Materials[0].Color); // textured: no tint
        Assert.Null(dressed.Materials[1].DiffuseTexture); // clothes name no colour map of their own
        Assert.Same(normal.Texture, dressed.Materials[1].NormalTexture!.Texture);
        Assert.Equal(new Vector4(0x20 / 255f, 0x40 / 255f, 0x80 / 255f, 1), dressed.Materials[1].Color);
        Assert.Same(part, ModelAssembly.Dress(part, null, null, null, TilingRules.Default));
    }

    [Fact]
    public void A_material_colour_reaches_the_renderers_material()
    {
        Assert.Equal(new Vector4(1, 0, 0, 1), MaterialDesc.From(new ModelMaterial("red", Color: new Vector4(1, 0, 0, 1))).BaseColor);
    }

    [Fact]
    public void A_wheel_is_placed_on_its_bone_sized_to_the_vehicle_and_turned_out_on_the_right()
    {
        var car = new Skeleton(
        [
            new SkeletonBone(0, "chassis", Joaat.HashName("chassis"), 0, -1, Quaternion.Identity, Vector3.Zero, Vector3.One),
            new SkeletonBone(1, "wheel_lf", Joaat.HashName("wheel_lf"), 0, 0, Quaternion.Identity, new Vector3(-0.9f, 1.4f, 0), Vector3.One),
            new SkeletonBone(2, "wheel_rf", Joaat.HashName("wheel_rf"), 0, 0, Quaternion.Identity, new Vector3(0.9f, 1.4f, 0), Vector3.One),
            new SkeletonBone(3, "wheel_turn_lf", Joaat.HashName("wheel_turn_lf"), 0, 0, Quaternion.Identity, Vector3.Zero, Vector3.One),
        ]);
        Assert.True(VehicleRig.IsVehicle(car));
        Assert.Equal([1, 2], VehicleRig.WheelBones(car));

        // The low shell keeps its tyres: they reach 0.35 m below the hub.
        var shell = new Model("car", [new ModelMesh("shell", [new(-0.9f, 1.4f, -0.35f), new(0.9f, 1.4f, -0.35f), new(0, 0, 0.5f)], [0, 1, 2])]);
        IReadOnlyList<WheelSlot> wheels = VehicleRig.Wheels(car, shell);
        Assert.Equal([0.35f, 0.35f], wheels.Select(w => MathF.Round(w.Radius, 3)));
        Assert.Equal([true, false], wheels.Select(w => w.Left));
        Assert.Equal(VehicleRig.DefaultRadius, VehicleRig.Wheels(car, null)[0].Radius);

        // A library tyre modelled 0.7 m across, its axle along X.
        var tyre = new Model("tyre", [new ModelMesh("t", [new(0.25f, 0, 0.7f), new(-0.25f, 0.7f, 0), new(0, 0, -0.7f)], [0, 1, 2])]);
        float modelRadius = VehicleRig.ModelRadius(tyre);
        Assert.Equal(0.7f, modelRadius, 3);

        Model left = ModelAssembly.Attach(tyre, VehicleRig.Placement(car, wheels[0], modelRadius), Joaat.HashName("wheel_lf"));
        Model right = ModelAssembly.Attach(tyre, VehicleRig.Placement(car, wheels[1], modelRadius), Joaat.HashName("wheel_rf"));
        Assert.Equal(new Vector3(-0.9f + 0.125f, 1.4f, 0.35f), left.Meshes[0].Positions[0], new VectorComparer());
        Assert.Equal(new Vector3(0.9f - 0.125f, 1.4f, 0.35f), right.Meshes[0].Positions[0], new VectorComparer()); // turned to face out
        Assert.Equal([Joaat.HashName("wheel_lf")], left.Meshes[0].Skin!.Palette);
        Assert.Null(left.Skeleton);

        // A mirroring placement keeps the triangles facing out.
        Model mirrored = ModelAssembly.Attach(tyre, Matrix4x4.CreateScale(-1, 1, 1), 1);
        Assert.Equal([0, 2, 1], mirrored.Meshes[0].Indices);
    }

    [Fact]
    public void Doors_open_outwards_and_the_bonnet_upwards_about_their_bones()
    {
        var van = new Skeleton(
        [
            new SkeletonBone(0, "chassis", Joaat.HashName("chassis"), 0, -1, Quaternion.Identity, Vector3.Zero, Vector3.One),
            new SkeletonBone(1, "door_dside_f", Joaat.HashName("door_dside_f"), 0, 0, Quaternion.Identity, new Vector3(-1, 1, 0), Vector3.One),
            new SkeletonBone(2, "door_pside_f", Joaat.HashName("door_pside_f"), 0, 0, Quaternion.Identity, new Vector3(1, 1, 0), Vector3.One),
            new SkeletonBone(3, "bonnet", Joaat.HashName("bonnet"), 0, 0, Quaternion.Identity, new Vector3(0, 1.5f, 0.5f), Vector3.One),
            new SkeletonBone(4, "door_droop_dside_f", Joaat.HashName("door_droop_dside_f"), 0, 0, Quaternion.Identity, new Vector3(-1, 1, 0), Vector3.One),
            new SkeletonBone(5, "wheel_lf", Joaat.HashName("wheel_lf"), 0, 0, Quaternion.Identity, new Vector3(-1, 1.5f, -0.3f), Vector3.One),
        ]);
        var model = new Model("van",
        [
            Rigid("left door", new Vector3(-1, 0.2f, 0), Joaat.HashName("door_dside_f")), // behind its hinge
            Rigid("right door", new Vector3(1, 0.2f, 0), Joaat.HashName("door_pside_f")),
            Rigid("bonnet", new Vector3(0, 2.4f, 0.5f), Joaat.HashName("bonnet")), // in front of its hinge
            Rigid("body", new Vector3(0, 0, 0.5f), Joaat.HashName("chassis")),
        ], skeleton: van);

        IReadOnlyList<Hinge> hinges = VehicleRig.Hinges(model);
        Assert.Equal(["door_dside_f", "door_pside_f", "bonnet"], hinges.Select(h => h.Name)); // no droop bone, no part without geometry

        BonePose[] pose = van.RestPose();
        VehicleRig.Open(hinges, 1, pose);
        Matrix4x4[] global = van.GlobalTransforms(pose);
        Vector3 Moved(int bone, Vector3 p) => Vector3.Transform(Vector3.Transform(p, van.InverseBindMatrices[bone]), global[bone]);

        Assert.True(Moved(1, new Vector3(-1, 0.2f, 0)).X < -1.5f); // the left door swings out to the left
        Assert.True(Moved(2, new Vector3(1, 0.2f, 0)).X > 1.5f); // the right one to the right
        Assert.True(Moved(3, new Vector3(0, 2.4f, 0.5f)).Z > 1.0f); // the bonnet lifts

        BonePose[] shut = van.RestPose();
        VehicleRig.Open(hinges, 0, shut);
        Assert.Equal(van.RestPose()[1].Rotation, shut[1].Rotation);
    }

    [Fact]
    public void Vehicle_names_give_their_levels_of_detail_and_a_first_choice_of_wheels()
    {
        Assert.Equal(("ambulance_hi", "ambulance_mid", "ambulance"), (VehicleRig.AtDetail("ambulance", PartDetail.High), VehicleRig.AtDetail("ambulance_hi", PartDetail.Medium), VehicleRig.AtDetail("ambulance_mid", PartDetail.Low)));
        Assert.Equal([PartDetail.High, PartDetail.Medium, PartDetail.Low], new[] { "bmx_hi", "bmx_mid", "bmx" }.Select(VehicleRig.DetailOf));

        WheelSlot Slot(float radius) => new(0, "wheel", true, radius);
        Assert.Equal(("rim_motorbike_bicycle_001", "tyre_bicycle_bmx_001"), VehicleRig.DefaultWheels("bmx", [Slot(0.3f), Slot(0.3f)]));
        Assert.Equal(("rim_motorbike_street_001", "tyre_motorbike_001"), VehicleRig.DefaultWheels("bike", [Slot(0.4f), Slot(0.4f)]));
        Assert.Equal(("rim_truck_001", "tyre_truck_001"), VehicleRig.DefaultWheels("hauler", [.. Enumerable.Repeat(Slot(0.5f), 6)]));
        Assert.Equal(("rim_serv911_01", "tyre_car_001"), VehicleRig.DefaultWheels("ambulance", [.. Enumerable.Repeat(Slot(0.4f), 4)]));
        Assert.Equal(("rim_uni_steel_001", "tyre_car_001"), VehicleRig.DefaultWheels("sedan", [.. Enumerable.Repeat(Slot(0.35f), 4)]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rigid_parts_follow_one_bone_per_vertex_stored_as_one_or_two_bytes(bool wide)
    {
        SyntheticBone[] bones = [.. Enumerable.Range(0, 300).Select(i => new SyntheticBone($"bone_{i}", i == 0 ? -1 : 0, Quaternion.Identity, new Vector3(i * 0.01f, 0, 0)))];
        ushort[] rigid = wide ? [0, 299, 7] : [0, 200, 7];
        SyntheticGeometry triangle = ModelTestData.Triangle() with { RigidJoints = rigid, WideRigid = wide };
        (byte[] system, byte[] graphics) = ModelTestData.Drawable(new SyntheticDrawable("door", [[new SyntheticModel([triangle]) { BitSetBones = 300 }]]) { Skeleton = bones });
        ModelResource resource = ModelResource.TryRead(new ResourceData(system, graphics))!;
        Model model = resource.Decode(resource.Drawables[0], 0, NameDictionary.Empty, TilingRules.Default, ModelResource.TexturesUndecoded);

        MeshSkin skin = model.Meshes[0].Skin!;
        Assert.Equal(1, skin.Influences);
        Assert.Equal(rigid, skin.Joints);
        Assert.All(skin.Weights, w => Assert.Equal(255, w));
        Assert.Equal(rigid.Select(i => model.Skeleton!.Bones[i].Hash), rigid.Select(i => skin.Palette[i]));
    }

    [Fact]
    public void A_skeleton_with_several_roots_exports_under_one_root_node()
    {
        Skeleton skeleton = new(
        [
            new SkeletonBone(0, "root", Joaat.HashName("root"), 0, -1, Quaternion.Identity, Vector3.Zero, Vector3.One),
            new SkeletonBone(1, "arm", Joaat.HashName("arm"), 0, 0, Quaternion.Identity, new Vector3(0, 0, 1), Vector3.One),
            new SkeletonBone(2, "helper", Joaat.HashName("helper"), 0, -1, Quaternion.Identity, new Vector3(0, 0, -1), Vector3.One),
        ]);
        var model = new Model("multi", [Rigid("m", Vector3.Zero, Joaat.HashName("arm"))], skeleton: skeleton);
        using var stream = new MemoryStream();
        ModelExport.WriteGlb(model, stream);

        using JsonDocument json = Glb(stream.ToArray());
        JsonElement nodes = json.RootElement.GetProperty("nodes");
        Assert.Equal(1 + 3 + 1, nodes.GetArrayLength()); // the mesh, three bones, the common root
        JsonElement root = nodes[4];
        Assert.Equal("skeleton", root.GetProperty("name").GetString());
        Assert.Equal([1, 3], root.GetProperty("children").EnumerateArray().Select(c => c.GetInt32()));
        Assert.Equal([0, 4], json.RootElement.GetProperty("scenes")[0].GetProperty("nodes").EnumerateArray().Select(n => n.GetInt32()));
        Assert.Equal(4, json.RootElement.GetProperty("skins")[0].GetProperty("skeleton").GetInt32());
    }

    private static JsonDocument Glb(byte[] glb)
    {
        int length = BitConverter.ToInt32(glb, 12);
        return JsonDocument.Parse(glb.AsMemory(20, length));
    }

    [Fact]
    public void A_clip_can_be_kept_off_bones_a_parts_rig_brings()
    {
        Skeleton skeleton = AnimationTests.TwoBoneSkeleton();
        ClipInfo clip = SkinningTestsClip(skeleton);
        ClipPose all = ClipPose.Bind(clip, skeleton);
        ClipPose body = ClipPose.Bind(clip, skeleton, null, bone => bone < 1);

        BonePose[] everything = all.Sample(0.5f), bodyOnly = body.Sample(0.5f);
        Assert.NotEqual(skeleton.RestPose()[1].Rotation, everything[1].Rotation);
        Assert.Equal(skeleton.RestPose()[1].Rotation, bodyOnly[1].Rotation); // the arm, beyond the body, stays at rest
    }

    /// <summary>A one-second clip turning both bones of <see cref="AnimationTests.TwoBoneSkeleton"/>.</summary>
    private static ClipInfo SkinningTestsClip(Skeleton skeleton)
    {
        AnimationTrack[] tracks = [.. skeleton.Bones.Select(b => AnimationTestData.Rotation(b.Name!))];
        var animation = new SyntheticAnimation("rig@two@0@30_0", 31, 1, tracks,
            [[new ConstantFloat(3, 1), new Quantized(0, [.. Enumerable.Range(0, 31)], 8, 0.02f, 0), new Rebuild(3), new ConstantFloat(7, 1), new Quantized(4, [.. Enumerable.Range(0, 31)], 8, 0.02f, 0), new Rebuild(7)]]);
        (byte[] system, byte[] graphics) = AnimationTestData.Dictionary("rig@two", [animation], [new SyntheticClip("turn", 1, [(0, 0, 1, 1)])]);
        return ClipDictionary.Read(new ResourceData(system, graphics)).Clips[0];
    }

    [Fact]
    public void The_animator_applies_a_pose_editor_and_root_motion()
    {
        Skeleton skeleton = AnimationTests.TwoBoneSkeleton();
        var skin = new MeshSkin([0, 0, 0], [255, 255, 255], 1, [Joaat.HashName("arm")]);
        var model = new Model("m", [new ModelMesh("m", [new(0, 0, 1), new(1, 0, 1), new(0, 1, 1)], [0, 1, 2], skin: skin)], skeleton: skeleton);
        MeshData mesh = ModelMeshes.Build(model);
        RenderScene scene = RenderScene.ForModel(model, mesh);
        var player = new AnimationPlayer();
        var animator = new ModelAnimator(scene, 0, model, mesh, player);
        var updates = new List<(int, MeshVertex[])>();
        animator.OnFrame(0);
        scene.TakeVertexUpdates(updates);
        Vector3[] rest = [.. updates[^1].Item2.Select(v => v.Position)];

        // An editor that turns the arm half a turn about Z moves the vertex to the other side.
        player.Editor = (s, pose) => pose[1].Rotation = Quaternion.Concatenate(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI), pose[1].Rotation);
        Assert.True(animator.OnFrame(0));
        updates.Clear();
        scene.TakeVertexUpdates(updates);
        Assert.True(updates[^1].Item2.Select((v, i) => Vector3.Distance(v.Position, rest[i])).Max() > 1.5f);

        player.Editor = null;
        player.RootMotion = true;
        Assert.True(animator.OnFrame(0));
        Assert.True(player.RootMotion);
    }

    [Fact]
    public void Part_versions_are_picked_by_detail_and_parts_load_once()
    {
        SyntheticDrawable Version(int vertices) => new("feet_mr1_000_nude_cull.#dr", [ModelTestData.One(ModelTestData.Grid(vertices))]);
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive(
        [
            ModelTestData.Dictionary([(1u, Version(2))]),
            ModelTestData.Dictionary([(1u, Version(4))]),
            ModelTestData.Dictionary([(1u, Version(1))]),
        ]);
        string path = Path.Combine(_directory, "parts.rpf");
        File.WriteAllBytes(path, [.. bytes, .. TestData.BuildArchive(TestData.Compressible(200, seed: 2)).Bytes[0x1000..]]);
        var source = new FileByteSource(path);
        _owned.Add(source);
        ArchiveIndex index = CarvingScanner.Scan(source, namer: new ContentNamer());
        var library = new PartLibrary(source, index);

        Assert.Equal(3, library.Entries("feet_mr1_000_nude_cull").Count);
        Assert.True(WardrobeCatalogue.HasCharacterParts(index));
        Model high = library.Load("feet_mr1_000_nude_cull", PartDetail.High);
        Model low = library.Load("feet_mr1_000_nude_cull", PartDetail.Low);
        Assert.True(high.VertexCount > library.Load("feet_mr1_000_nude_cull", PartDetail.Medium).VertexCount);
        Assert.True(low.VertexCount < high.VertexCount);
        Assert.Same(high, library.Load("FEET_mr1_000_nude_cull", PartDetail.High));
        Assert.Throws<InvalidDataException>(() => library.Load("hand_mr1_000_nude_cull", PartDetail.High));
        Assert.Null(library.Skeleton("ambient_malebody"));
    }

    [Fact]
    public async Task An_archives_wardrobes_are_named_under_characters_and_open_put_together()
    {
        // The parts, then the wardrobe naming them.
        (byte[] System, byte[] Graphics)[] parts =
        [
            ModelTestData.Dictionary([(1u, new SyntheticDrawable("feet_mr1_000_nude_cull.#dr", [ModelTestData.One(ModelTestData.Grid(2))]))]),
            ModelTestData.Dictionary([(1u, new SyntheticDrawable("hand_mr1_000_nude_cull.#dr", [ModelTestData.One(ModelTestData.Grid(2, z: 1))]))]),
            ModelTestData.Dictionary([(1u, new SyntheticDrawable("cs_bob_head_mr1_000_full.#dr", [ModelTestData.One(ModelTestData.Grid(2, z: 2))]))]),
            CharacterTestData.Resource(
                [new("cs_bob_feet", null, "feet", [new("BASE", "feet_mr1_000_nude_cull")]), new("cs_bob_hand", null, "hands", [new("BASE", "hand_mr1_000_nude_cull")]),
                 new("cs_bob_head", null, "head", [new("BASE", "cs_bob_head_mr1_000_full")]), new("cs_bob_hat", null, "hats", [new("BASE", "hatcap_mr1_000_gone")])],
                [new("look", [("cs_bob_feet", null), ("cs_bob_hand", null), ("cs_bob_head", null), ("cs_bob_hat", null)])]),
        ];
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive(parts);
        string path = Path.Combine(_directory, "people.rpf");
        File.WriteAllBytes(path, [.. bytes, .. TestData.BuildArchive(TestData.Compressible(200, seed: 3)).Bytes[0x1000..]]);
        var source = new FileByteSource(path);
        var file = new OpenedFileViewModel(FileProbe.Probe(path, source), source);
        _owned.Add(file);
        await file.ScanAsync();
        await file.CharactersFound;

        EntryRowViewModel row = Assert.Single(file.VisibleEntries, r => r.Entry.Category == EntryCategory.Characters);
        Assert.Equal("cs_bob.rsc", row.Name);
        Assert.Equal("Character wardrobe", row.Kind);
        Assert.Contains(file.Categories, c => c.Category == EntryCategory.Characters && c.Count == 1);

        // Selecting it shows the character put together in the Model tab.
        file.SelectedEntry = row;
        Assert.Equal((int)PreviewTab.Model, file.PreviewTabIndex);
        await file.ModelLoading;
        ModelPreviewViewModel preview = file.ModelPreview;
        await preview.Assembling;
        Assert.True(preview.ShowingCharacter);
        Assert.True(preview.HasContent);
        Assert.Equal("cs_bob", preview.Model!.Name);
        Assert.Equal(3, preview.Model.Meshes.Count);
        Assert.Equal(4, preview.Slots.Count);
        Assert.Contains("No model in this archive", preview.Slots[3].Note, StringComparison.Ordinal);

        // Hiding a slot puts it together again without it.
        preview.Slots[1].IsShown = false;
        await preview.Assembling;
        Assert.Equal(2, preview.Model!.Meshes.Count);

        // A part shown alone lists who wears it.
        file.SelectedEntry = file.VisibleEntries.First(r => r.Entry.Label == "feet_mr1_000_nude_cull");
        await file.ModelLoading;
        await preview.Decoding;
        await preview.FindingWearers;
        Assert.False(preview.ShowingCharacter);
        Assert.Equal(["cs_bob"], preview.Wearers.Select(w => w.Name));
        preview.WearerFilter = "-bob";
        Assert.Empty(preview.VisibleWearers);
    }

    private sealed class MatrixComparer : IEqualityComparer<Matrix4x4>
    {
        public bool Equals(Matrix4x4 a, Matrix4x4 b)
        {
            for (int r = 0; r < 4; r++)
            {
                for (int c = 0; c < 4; c++)
                {
                    if (MathF.Abs(a[r, c] - b[r, c]) > 1e-4f)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        public int GetHashCode(Matrix4x4 obj) => 0;
    }

    private sealed class VectorComparer : IEqualityComparer<Vector3>
    {
        public bool Equals(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 1e-3f;

        public int GetHashCode(Vector3 obj) => 0;
    }
}
