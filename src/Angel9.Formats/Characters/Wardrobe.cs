// The layout of the game's character variation metadata was worked out here on the full install
// (2026-11-27): field meanings from what their values do, since the schema stores hashes only.
// See docs/format-notes.md, Characters.

using System.Buffers.Binary;
using System.Text;
using Angel9.Core.Hashing;
using Angel9.Formats.Metadata;

namespace Angel9.Formats.Characters;

/// <summary>What one wardrobe item shows in one of its variants: a drawable and the textures it is drawn with.</summary>
/// <param name="Variant">The variant's name hash: <see cref="Wardrobe.Base"/>, LEFT, RIGHT, or one a garment defines (a shirt tucked or not, sleeves rolled or not).</param>
/// <param name="Drawable">The drawable dictionary's name as a 64-bit asset key (Murmur3 of "feet_mr1_000_nude_cull"); 0 where this layer only changes textures of the item it is built on.</param>
/// <param name="Colour">Asset key of the colour map that replaces the drawable's own, 0 for none. Skin parts name real colour maps; clothes name a black placeholder, their colours coming from a layered material Angel9 does not decode.</param>
/// <param name="Normal">Asset key of the normal map that replaces the drawable's own, 0 for none.</param>
/// <param name="Material">A third asset key, shared by layers that share a drawable; not a pool texture (meaning unknown).</param>
public sealed record WardrobeLayer(uint Variant, ulong Drawable, ulong Colour, ulong Normal, ulong Material);

/// <summary>
/// One item of a wardrobe: a part a character can wear or be made of. Items are built on one
/// another: an item names its <see cref="Parent"/>, takes its layers, and replaces what it sets
/// (a skin tone's textures over the bare hands; a colourway's tint over a shirt).
/// </summary>
/// <param name="Id">Its name hash; for an item that is a drawable as it comes, the joaat of the drawable's name.</param>
/// <param name="Parent">The item it is built on, 0 for none. It may be in another wardrobe.</param>
/// <param name="Category">What slot it fills, as a name hash: "shoes", "pants", "HAIR", "eyes", "teeth", "fullbody"…</param>
/// <param name="Tint">An RGB colour (0xRRGGBB) the item sets, or null; white and black mean none.</param>
public sealed record WardrobeItem(uint Id, uint Parent, uint Category, IReadOnlyList<WardrobeLayer> Layers, uint? Tint);

/// <summary>A part of an outfit: an item in one of its variants, or another outfit (whose parts it then includes).</summary>
public readonly record struct WardrobeRef(uint Id, uint Variant);

/// <summary>A look: items to wear together, and outfits it includes (a body, a face, then the clothes).</summary>
public sealed record WardrobeOutfit(uint Id, IReadOnlyList<WardrobeRef> Parts);

/// <summary>
/// A character's wardrobe: a 0DRP metadata resource whose root struct is <see cref="RootType"/>.
/// packs.rpf holds one per character (2,715 on the full install): a person or an animal, with
/// the parts it is made of, the clothes and colours it may wear, and the outfits that combine them.
/// </summary>
/// <remarks>
/// Root: two lists of item lists (<c>0x05269A03</c>; people use the first, animals the second),
/// and two lists of outfit lists (<c>0x9BCF5F90</c>). Each list: <c>0x593BC9C3</c> an array of records.
/// Item: <c>0x65121749</c> id, <c>0x080EEC39</c> parent, <c>0xEBACF18C</c> layers, <c>0xB53667BE</c>
/// category, <c>0xC4D75D79</c>, <c>0xF4FB3DEC</c>, <c>0xAB5D2A85</c> u8 red, green, blue. Layer:
/// <c>0x3EADDCD7</c> variant, <c>0xE7CB9E1B</c> a struct with <c>0x41ACF8EB</c> the drawable's name,
/// <c>0xEAD733FC</c> colour map key, <c>0xD689B17F</c> normal map key, <c>0x9D1000D8</c> a key.
/// Outfit: <c>0x65121749</c> id and <c>0xFB5BB20D</c> parts, each an id and a variant.
/// </remarks>
public sealed class Wardrobe
{
    /// <summary>The root struct's name hash.</summary>
    public const uint RootType = 0x8DCB4CF5;

    /// <summary>The variant every item has: joaat("BASE").</summary>
    public static readonly uint Base = Joaat.HashName("BASE");

    internal const uint ItemListsField = 0x05269A03;
    internal const uint OutfitListsField = 0x9BCF5F90;
    internal const uint RecordsField = 0x593BC9C3;
    internal const uint IdField = 0x65121749;
    internal const uint ParentField = 0x080EEC39;
    internal const uint LayersField = 0xEBACF18C;
    internal const uint CategoryField = 0xB53667BE;
    internal const uint RedField = 0xC4D75D79;
    internal const uint GreenField = 0xF4FB3DEC;
    internal const uint BlueField = 0xAB5D2A85;
    internal const uint VariantField = 0x3EADDCD7;
    internal const uint DrawableField = 0xE7CB9E1B;
    internal const uint NameField = 0x41ACF8EB;
    internal const uint ColourField = 0xEAD733FC;
    internal const uint NormalField = 0xD689B17F;
    internal const uint MaterialField = 0x9D1000D8;
    internal const uint PartsField = 0xFB5BB20D;

    private const int MaxRecords = 65_536;

    public Wardrobe(long entryOffset, IReadOnlyList<WardrobeItem> items, IReadOnlyList<WardrobeOutfit> outfits)
    {
        EntryOffset = entryOffset;
        Items = items;
        Outfits = outfits;
    }

    /// <summary>The metadata resource's entry in its archive.</summary>
    public long EntryOffset { get; }

    public IReadOnlyList<WardrobeItem> Items { get; }

    public IReadOnlyList<WardrobeOutfit> Outfits { get; }

    private Dictionary<uint, WardrobeItem>? _itemsById;
    private Dictionary<uint, WardrobeOutfit>? _outfitsById;

    /// <summary>This wardrobe's item with that id (its first), or null.</summary>
    public WardrobeItem? ItemById(uint id) =>
        LazyInitializer.EnsureInitialized(ref _itemsById, () => ById(Items, i => i.Id)).GetValueOrDefault(id);

    /// <summary>This wardrobe's outfit with that id (its first), or null.</summary>
    public WardrobeOutfit? OutfitById(uint id) =>
        LazyInitializer.EnsureInitialized(ref _outfitsById, () => ById(Outfits, o => o.Id)).GetValueOrDefault(id);

    private static Dictionary<uint, T> ById<T>(IReadOnlyList<T> values, Func<T, uint> id)
    {
        var map = new Dictionary<uint, T>(values.Count);
        foreach (T value in values)
        {
            map.TryAdd(id(value), value);
        }

        return map;
    }

    /// <summary>True if a resource with these block types is a wardrobe.</summary>
    public static bool IsWardrobe(IReadOnlyList<uint> blockTypes) => blockTypes.Contains(RootType);

    /// <summary>Reads the wardrobe of an opened metadata resource, or returns null if it is not one.</summary>
    /// <exception cref="InvalidDataException">Its records do not fit their blocks.</exception>
    public static Wardrobe? Read(MetaView view, long entryOffset)
    {
        int rootBlock = 0;
        for (int i = 0; i < view.Blocks.Count; i++)
        {
            if (view.Blocks[i].Type == RootType && view.Blocks[i].Size > 0)
            {
                rootBlock = i + 1;
                break;
            }
        }

        if (rootBlock == 0 || view.Layout(RootType) is not { } rootLayout)
        {
            return null;
        }

        var root = new Record(rootBlock, 0, rootLayout);
        _ = root.Data(view); // throws if the root record is cut short

        var items = new List<WardrobeItem>();
        var outfits = new List<WardrobeOutfit>();
        foreach (Record list in Records(view, root, ItemListsField))
        {
            foreach (Record item in Records(view, list, RecordsField))
            {
                items.Add(ReadItem(view, item));
            }
        }

        foreach (Record list in Records(view, root, OutfitListsField))
        {
            foreach (Record outfit in Records(view, list, RecordsField))
            {
                ReadOnlySpan<byte> data = outfit.Data(view);
                var parts = new List<WardrobeRef>();
                foreach (Record part in Records(view, outfit, PartsField))
                {
                    ReadOnlySpan<byte> p = part.Data(view);
                    parts.Add(new WardrobeRef(U32(p, part.Layout, IdField), U32(p, part.Layout, VariantField)));
                }

                outfits.Add(new WardrobeOutfit(U32(data, outfit.Layout, IdField), parts));
            }
        }

        return new Wardrobe(entryOffset, items, outfits);
    }

    private static WardrobeItem ReadItem(MetaView view, Record item)
    {
        ReadOnlySpan<byte> data = item.Data(view);
        StructLayout layout = item.Layout;
        var layers = new List<WardrobeLayer>();
        foreach (Record layer in Records(view, item, LayersField))
        {
            ReadOnlySpan<byte> l = layer.Data(view);
            ulong drawable = 0, colour = 0, normal = 0, material = 0;
            if (layer.Layout.Field(DrawableField) is { Type: MetaTypes.Struct } nested && view.Layout(nested.Reference) is { } inner
                && nested.Offset + inner.Size <= l.Length)
            {
                ReadOnlySpan<byte> d = l.Slice(nested.Offset, inner.Size);
                drawable = Key(view, d, inner, NameField);
                colour = U64(d, inner, ColourField);
                normal = U64(d, inner, NormalField);
                material = U64(d, inner, MaterialField);
            }

            layers.Add(new WardrobeLayer(U32(l, layer.Layout, VariantField), drawable, colour, normal, material));
        }

        uint? tint = null;
        if (layout.Field(RedField) is { } red && layout.Field(GreenField) is { } green && layout.Field(BlueField) is { } blue
            && Math.Max(red.Offset, Math.Max(green.Offset, blue.Offset)) < data.Length)
        {
            uint rgb = ((uint)data[red.Offset] << 16) | ((uint)data[green.Offset] << 8) | data[blue.Offset];
            tint = rgb is 0 or 0xFFFFFF ? null : rgb;
        }

        return new WardrobeItem(U32(data, layout, IdField), U32(data, layout, ParentField), U32(data, layout, CategoryField), layers, tint);
    }

    /// <summary>A record in a block: where it is and its struct's layout.</summary>
    private readonly record struct Record(int Block, int Offset, StructLayout Layout)
    {
        public ReadOnlySpan<byte> Data(MetaView view)
        {
            ReadOnlySpan<byte> block = view.Data(Block);
            if (Offset < 0 || Offset + Layout.Size > block.Length)
            {
                throw new InvalidDataException($"A {Layout.Hash:X8} record runs past its block.");
            }

            return block.Slice(Offset, Layout.Size);
        }
    }

    /// <summary>
    /// The struct records of an array field: an array in another block (0x52, 0x5C) or inline in
    /// the record (0x50, the count being the field's reference), of structs or of pointers to them.
    /// </summary>
    private static List<Record> Records(MetaView view, Record parent, uint field)
    {
        var records = new List<Record>();
        StructLayout layout = parent.Layout;
        if (layout.Field(field) is not { } array || layout.ElementOf(array) is not { } element)
        {
            return records;
        }

        int block, offset, count;
        if (array.Type == MetaTypes.InlineArray)
        {
            (block, offset, count) = (parent.Block, parent.Offset + array.Offset, (int)array.Reference);
        }
        else if (!view.TryArray(parent.Data(view), array, out block, out offset, out count))
        {
            return records;
        }

        if (count == 0)
        {
            return records;
        }

        if (count > MaxRecords)
        {
            throw new InvalidDataException($"An array lists {count:N0} records.");
        }

        if (element.Type == MetaTypes.Struct && view.Layout(element.Reference) is { Size: > 0 } elementLayout)
        {
            for (int i = 0; i < count; i++)
            {
                records.Add(new Record(block, offset + (i * elementLayout.Size), elementLayout));
            }
        }
        else if (element.Type == MetaTypes.Pointer)
        {
            ReadOnlySpan<byte> pointers = view.Data(block);
            for (int i = 0; i < count && offset + (i * 8) + 8 <= pointers.Length; i++)
            {
                if (view.TryResolve(BinaryPrimitives.ReadUInt64LittleEndian(pointers[(offset + (i * 8))..]), out int target, out int at)
                    && view.Layout(view.Blocks[target - 1].Type) is { Size: > 0 } targetLayout)
                {
                    records.Add(new Record(target, at, targetLayout));
                }
            }
        }

        return records;
    }

    private static uint U32(ReadOnlySpan<byte> record, StructLayout layout, uint field) =>
        layout.Field(field) is { } f && f.Offset + 4 <= record.Length ? BinaryPrimitives.ReadUInt32LittleEndian(record[f.Offset..]) : 0;

    private static ulong U64(ReadOnlySpan<byte> record, StructLayout layout, uint field) =>
        layout.Field(field) is { } f && f.Offset + 8 <= record.Length ? BinaryPrimitives.ReadUInt64LittleEndian(record[f.Offset..]) : 0;

    /// <summary>
    /// A name field as a 64-bit asset key: stored as one (0x4F, as on the full install), or as a
    /// string (pointer, or pointer and length), which is then keyed the same way.
    /// </summary>
    private static ulong Key(MetaView view, ReadOnlySpan<byte> record, StructLayout layout, uint field)
    {
        if (layout.Field(field) is not { } f || f.Offset + 8 > record.Length)
        {
            return 0;
        }

        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(record[f.Offset..]);
        switch (f.Type)
        {
            case MetaTypes.Hash64 or MetaTypes.Hash64Alt:
                return value;
            case MetaTypes.String or MetaTypes.StringWithLength:
                if (!view.TryResolve(value, out int block, out int offset))
                {
                    return 0;
                }

                ReadOnlySpan<byte> data = view.Data(block);
                if (offset >= data.Length)
                {
                    return 0;
                }

                data = data[offset..];
                int length = f.Type == MetaTypes.StringWithLength && f.Offset + 10 <= record.Length
                    ? Math.Min(data.Length, BinaryPrimitives.ReadUInt16LittleEndian(record[(f.Offset + 8)..]))
                    : Math.Min(data.Length, 256);
                int end = data[..length].IndexOf((byte)0);
                string text = Encoding.UTF8.GetString(data[..(end >= 0 ? end : length)]);
                return text.Length == 0 ? 0 : Murmur3.AssetKey(text);
            default:
                return 0;
        }
    }
}
