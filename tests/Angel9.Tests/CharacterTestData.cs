using System.Buffers.Binary;
using Angel9.Core.Hashing;
using Angel9.Formats.Characters;
using Angel9.Formats.Metadata;

namespace Angel9.Tests;

/// <summary>A synthetic wardrobe layer: a variant name, a drawable by name, and texture keys.</summary>
internal sealed record TestLayer(string Variant, string? Drawable, ulong Colour = 0, ulong Normal = 0);

/// <summary>A synthetic wardrobe item.</summary>
internal sealed record TestItem(string Id, string? Parent, string Category, TestLayer[] Layers, uint Tint = 0xFFFFFF);

/// <summary>A synthetic outfit: parts as (item or outfit id, variant name or null).</summary>
internal sealed record TestOutfit(string Id, (string Id, string? Variant)[] Parts);

/// <summary>
/// Synthetic character wardrobes (0DRP metadata) in the shape the game's have: the root holds two
/// inline item lists and two inline outfit lists; items hold layers whose drawable is a struct with
/// the drawable's 64-bit key and two texture keys. Struct and field names are the hashes the game
/// uses; offsets follow the game's where they matter to nobody but the reader's schema lookup.
/// </summary>
internal static class CharacterTestData
{
    public const uint ItemList = 0x60BCB6F3, OutfitList = 0x4C70A132, Item = 0xF795E8BA, Layer = 0x37E52277, Drawable = 0x147FDAB5, Outfit = 0xA9D57751, Ref = 0x67E54CB2;

    private record Field(uint Name, int Offset, byte Type, ushort Element = 0, uint Reference = 0);

    private static readonly (uint Hash, int Size, Field[] Fields)[] Schema =
    [
        (Wardrobe.RootType, 192,
        [
            new(MetaField.ElementDescriptor, 0, MetaTypes.Struct, Reference: ItemList), new(Wardrobe.ItemListsField, 0, MetaTypes.InlineArray, 0, 2),
            new(MetaField.ElementDescriptor, 0, MetaTypes.Struct, Reference: OutfitList), new(Wardrobe.OutfitListsField, 96, MetaTypes.InlineArray, 2, 2),
        ]),
        (ItemList, 48, [new(MetaField.ElementDescriptor, 0, MetaTypes.Struct, Reference: Item), new(Wardrobe.RecordsField, 0, MetaTypes.Array, 0)]),
        (OutfitList, 48, [new(MetaField.ElementDescriptor, 0, MetaTypes.Struct, Reference: Outfit), new(Wardrobe.RecordsField, 0, MetaTypes.Array, 0)]),
        (Item, 88,
        [
            new(Wardrobe.IdField, 0, MetaTypes.Hash), new(Wardrobe.ParentField, 4, MetaTypes.Hash),
            new(MetaField.ElementDescriptor, 0, MetaTypes.Struct, Reference: Layer), new(Wardrobe.LayersField, 8, MetaTypes.ArrayCountFirst, 2),
            new(Wardrobe.CategoryField, 24, MetaTypes.Hash), new(Wardrobe.RedField, 32, MetaTypes.UInt8), new(Wardrobe.GreenField, 33, MetaTypes.UInt8), new(Wardrobe.BlueField, 34, MetaTypes.UInt8),
        ]),
        (Layer, 48, [new(Wardrobe.VariantField, 0, MetaTypes.Hash), new(Wardrobe.DrawableField, 8, MetaTypes.Struct, Reference: Drawable)]),
        (Drawable, 32,
        [
            new(Wardrobe.NameField, 0, MetaTypes.Hash64), new(Wardrobe.ColourField, 8, MetaTypes.Hash64),
            new(Wardrobe.NormalField, 16, MetaTypes.Hash64), new(Wardrobe.MaterialField, 24, MetaTypes.Hash64),
        ]),
        (Outfit, 32, [new(Wardrobe.IdField, 0, MetaTypes.Hash), new(MetaField.ElementDescriptor, 0, MetaTypes.Struct, Reference: Ref), new(Wardrobe.PartsField, 8, MetaTypes.Array, 1)]),
        (Ref, 8, [new(Wardrobe.IdField, 0, MetaTypes.Hash), new(Wardrobe.VariantField, 4, MetaTypes.Hash)]),
    ];

    public static uint Id(string name) => Joaat.HashName(name);

    public static ulong Key(string name) => Murmur3.AssetKey(name);

    private static ulong Pointer(int block, int offset = 0) => ((ulong)offset << 20) | (uint)block;

    /// <summary>A wardrobe resource: items in the first item list, outfits in the first outfit list.</summary>
    public static (byte[] System, byte[] Graphics) Resource(TestItem[] items, TestOutfit[] outfits)
    {
        // Blocks: 1 root, 2 items, 3 layers, 4 outfits, 5 refs.
        var layers = items.SelectMany(i => i.Layers).ToArray();
        var refs = outfits.SelectMany(o => o.Parts).ToArray();
        byte[] root = new byte[192];
        W64(root, 0, Pointer(2));
        W16(root, 8, items.Length);
        W64(root, 96, Pointer(4));
        W16(root, 104, outfits.Length);

        byte[] itemBlock = new byte[Math.Max(1, items.Length) * 88];
        int layerAt = 0;
        for (int i = 0; i < items.Length; i++)
        {
            Span<byte> r = itemBlock.AsSpan(i * 88, 88);
            TestItem item = items[i];
            W32(r, 0, Id(item.Id));
            W32(r, 4, item.Parent is null ? 0 : Id(item.Parent));
            W32(r, 8, (uint)item.Layers.Length);
            W64(r, 16, Pointer(3, layerAt * 48));
            W32(r, 24, Id(item.Category));
            r[32] = (byte)(item.Tint >> 16);
            r[33] = (byte)(item.Tint >> 8);
            r[34] = (byte)item.Tint;
            layerAt += item.Layers.Length;
        }

        byte[] layerBlock = new byte[Math.Max(1, layers.Length) * 48];
        for (int l = 0; l < layers.Length; l++)
        {
            Span<byte> r = layerBlock.AsSpan(l * 48, 48);
            W32(r, 0, Id(layers[l].Variant));
            W64(r, 8, layers[l].Drawable is { } name ? Key(name) : 0);
            W64(r, 16, layers[l].Colour);
            W64(r, 24, layers[l].Normal);
            W64(r, 32, layers[l].Drawable is null ? 0 : 0x1234UL);
        }

        byte[] outfitBlock = new byte[Math.Max(1, outfits.Length) * 32];
        int refAt = 0;
        for (int o = 0; o < outfits.Length; o++)
        {
            Span<byte> r = outfitBlock.AsSpan(o * 32, 32);
            W32(r, 0, Id(outfits[o].Id));
            W64(r, 8, Pointer(5, refAt * 8));
            W16(r, 16, outfits[o].Parts.Length);
            refAt += outfits[o].Parts.Length;
        }

        byte[] refBlock = new byte[Math.Max(1, refs.Length) * 8];
        for (int p = 0; p < refs.Length; p++)
        {
            W32(refBlock, p * 8, Id(refs[p].Id));
            W32(refBlock, (p * 8) + 4, refs[p].Variant is { } variant ? Id(variant) : 0);
        }

        return Build([(Wardrobe.RootType, root), (Item, itemBlock), (Layer, layerBlock), (Outfit, outfitBlock), (Ref, refBlock)]);
    }

    private static (byte[] System, byte[] Graphics) Build(IReadOnlyList<(uint Type, byte[] Data)> blocks)
    {
        const int StructTable = 0x100;
        int fieldArea = StructTable + (Schema.Length * 32);
        int blockTable = (fieldArea + (Schema.Sum(s => s.Fields.Length) * 16) + 15) & ~15;
        int position = (blockTable + (blocks.Count * 16) + 15) & ~15;
        int[] addresses = new int[blocks.Count];
        for (int i = 0; i < blocks.Count; i++)
        {
            addresses[i] = position;
            position = (position + blocks[i].Data.Length + 15) & ~15;
        }

        byte[] system = new byte[position + 16];
        Span<byte> s = system;
        W64(s, 0x08, 0x5000_0060);
        "0DRP"u8.CopyTo(s[0x10..]);
        W32(s, 0x14, MetaResource.Version);
        W32(s, 0x20, 1);
        W64(s, 0x28, 0x5000_0000UL + StructTable);
        W64(s, 0x38, 0x5000_0000UL + (ulong)blockTable);
        W16(s, 0x48, Schema.Length);
        W16(s, 0x4C, blocks.Count);
        s[0x68] = (byte)TextureTestData.Blocks(system.Length);

        int fieldAt = fieldArea;
        for (int i = 0; i < Schema.Length; i++)
        {
            int row = StructTable + (i * 32);
            W32(s, row, Schema[i].Hash);
            W64(s, row + 0x10, 0x5000_0000UL + (ulong)fieldAt);
            W32(s, row + 0x18, (uint)Schema[i].Size);
            W16(s, row + 0x1E, Schema[i].Fields.Length);
            foreach (Field f in Schema[i].Fields)
            {
                W32(s, fieldAt, f.Name);
                W32(s, fieldAt + 4, (uint)f.Offset);
                s[fieldAt + 8] = f.Type;
                W16(s, fieldAt + 10, f.Element);
                W32(s, fieldAt + 12, f.Reference);
                fieldAt += 16;
            }
        }

        for (int i = 0; i < blocks.Count; i++)
        {
            int row = blockTable + (i * 16);
            W32(s, row, blocks[i].Type);
            W32(s, row + 4, (uint)blocks[i].Data.Length);
            W64(s, row + 8, 0x5000_0000UL + (ulong)addresses[i]);
            blocks[i].Data.CopyTo(system, addresses[i]);
        }

        return (system, []);
    }

    private static void W16(Span<byte> s, int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(s[at..], (ushort)value);

    private static void W32(Span<byte> s, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(s[at..], value);

    private static void W64(Span<byte> s, int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(s[at..], value);
}
