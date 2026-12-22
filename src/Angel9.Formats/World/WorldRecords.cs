using System.Numerics;
using System.Runtime.InteropServices;

namespace Angel9.Formats.World;

/// <summary>
/// An entity's place in the LOD hierarchy (CEntityDef lodLevel). Each parent is one rung coarser;
/// <see cref="OrphanHd"/> is detailed with no parent.
/// </summary>
public enum LodLevel : byte
{
    Hd = 0,
    Lod = 1,
    Slod1 = 2,
    Slod2 = 3,
    Slod3 = 4,
    OrphanHd = 5,
    Slod4 = 6,
}

/// <summary>What an entity record is.</summary>
public enum EntityKind : byte
{
    /// <summary>A CEntityDef placed by a map file, in world space.</summary>
    Placed,

    /// <summary>A CMloInstanceDef: where an interior goes. Its contents are <see cref="InteriorContent"/> copies.</summary>
    InteriorPlacement,

    /// <summary>An interior's entity copied into the world through one of the interior's placements.</summary>
    InteriorContent,
}

/// <summary>What coordinates a map file's entities are in.</summary>
public enum MapSpace : byte
{
    /// <summary>A CMapData file: world space.</summary>
    World,

    /// <summary>A CMapTypes file defining interiors: the entities are around the interior's origin.</summary>
    Interior,

    /// <summary>Anything else: archetype definitions, entity groups.</summary>
    Other,
}

/// <summary>
/// One placed thing in world space. Rotation is the world rotation: the stored quaternion is the
/// inverse (checked on the full install), so it is turned back when read.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct WorldEntity
{
    public Vector3 Position;
    public Quaternion Rotation;
    public float ScaleXY;
    public float ScaleZ;

    /// <summary>joaat of the model name, as stored.</summary>
    public uint ArchetypeHash;

    public uint Flags;

    /// <summary>As stored; −1 means "use the archetype's". See <see cref="WorldIndex.LodDistance"/>.</summary>
    public float LodDistance;

    /// <summary>Within this distance the children are drawn instead.</summary>
    public float ChildLodDistance;

    /// <summary>Index into <see cref="WorldIndex.Archetypes"/>, or −1.</summary>
    public int Archetype;

    /// <summary>Index into <see cref="WorldIndex.MapFiles"/> of the file that places it.</summary>
    public int MapFile;

    /// <summary>The LOD parent entity, or −1.</summary>
    public int Parent;

    /// <summary>The LOD parent when it is a prop batch instance (index into the instances), or −1.</summary>
    public int ParentInstance;

    /// <summary>The stored parentIndex: a LOD slot in the parent map file.</summary>
    public short ParentSlot;

    /// <summary>The stored parentInstance: −1, or an instance of the prop batch in that slot.</summary>
    public short ParentSlotInstance;

    public ushort NumChildren;
    public LodLevel LodLevel;
    public EntityKind Kind;

    /// <summary>For interior placements and their contents, the index into <see cref="WorldIndex.InteriorPlacements"/>; −1 otherwise.</summary>
    public int Interior;

    /// <summary>Radius of a sphere around <see cref="Position"/> holding the model (archetype bounds × scale); 0 when unknown.</summary>
    public float Radius;

    public readonly bool HasParent => Parent >= 0 || ParentInstance >= 0;
}

/// <summary>A batch of one prop model placed many times (rage::fwPropInstanceListDef).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct PropBatch
{
    public Vector3 Min;
    public Vector3 Max;
    public Vector3 Position;
    public uint ArchetypeHash;
    public int Archetype;
    public float LodDistance;
    public uint Flags;
    public int MapFile;

    /// <summary>The batch's LOD slot in its map file: the file's entity count plus its position among the file's batches.</summary>
    public int Slot;

    public int FirstInstance;
    public int InstanceCount;
    public LodLevel LodLevel;
}

/// <summary>
/// One prop of a batch, compacted to 32 bytes: the stored 3×4 world matrix is split into a
/// rotation, a scale per axis and the translation (world space; checked on the full install).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public struct PropInstance
{
    public Vector3 Position;

    // Unit quaternion, each component × 32767.
    public short Qx;
    public short Qy;
    public short Qz;
    public short Qw;

    public Half ScaleX;
    public Half ScaleY;
    public Half ScaleZ;
    private readonly ushort _reserved;

    /// <summary>Stored tint word (RGBA, or a small palette number in some records).</summary>
    public uint Tint;

    public readonly Quaternion Rotation => Quaternion.Normalize(new Quaternion(Qx / 32767f, Qy / 32767f, Qz / 32767f, Qw / 32767f));

    public readonly Vector3 Scale => new((float)ScaleX, (float)ScaleY, (float)ScaleZ);
}

/// <summary>Grass placed by a map file (rage::fwGrassInstanceListDef). Only counted for now.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GrassBatch
{
    public Vector3 Min;
    public Vector3 Max;
    public uint ArchetypeHash;
    public float LodDistance;
    public int MapFile;
    public int InstanceCount;
}

public enum ArchetypeKind : byte
{
    Base,
    Time,
    Interior,
}

/// <summary>A model's shared definition (CBaseArchetypeDef, or the time and interior kinds built on it).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ArchetypeDef
{
    /// <summary>joaat of the model name (+0x78 "name"; +0x74, +0x80 and +0x88 held the same in every record checked).</summary>
    public uint NameHash;

    /// <summary>The unnamed hash at +0x74 (field 0x66d9cb52).</summary>
    public uint Hash74;

    public uint PhysicsDictionary;
    public uint ClipDictionary;
    public uint AssetName;

    /// <summary>The unnamed hash at +0x8C (field 0x96b4753e).</summary>
    public uint Hash8C;

    public float LodDistance;
    public float HdTextureDistance;
    public Vector3 BoundsMin;
    public Vector3 BoundsMax;
    public Vector3 SphereCentre;
    public float SphereRadius;
    public uint Flags;
    public uint SpecialAttribute;

    /// <summary>Index into <see cref="WorldIndex.MapFiles"/> of the file defining it.</summary>
    public int MapFile;

    /// <summary>Index into <see cref="WorldIndex.Drawables"/>, or −1 when no model was found for it.</summary>
    public int Drawable;

    public ArchetypeKind Kind;
    public byte AssetType;
}

/// <summary>Where a model lives: an archive, the entry (by offset) and, in a drawable dictionary, which drawable.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct DrawableRef(long EntryOffset, uint NameHash, ushort Archive, ushort DictionaryIndex, Core.ContentKind Content)
{
    /// <summary><see cref="DictionaryIndex"/> when the entry is a single drawable or a fragment.</summary>
    public const ushort NotInDictionary = ushort.MaxValue;
}

/// <summary>A map file: one CMapData (world) or CMapTypes (definitions, interiors) resource.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct MapFile
{
    public uint NameHash;
    public uint ParentHash;
    public ulong Name64;
    public ulong Parent64;

    /// <summary>The map group (field 0x65876a4d): ids gameplay switches on and off.</summary>
    public ulong Group;

    public uint RegionCode;
    public uint Flags;
    public uint ContentFlags;
    public Vector3 StreamingMin;
    public Vector3 StreamingMax;
    public Vector3 EntitiesMin;
    public Vector3 EntitiesMax;

    /// <summary>The map file named by <see cref="ParentHash"/>, or −1.</summary>
    public int Parent;

    /// <summary>Index into <see cref="WorldIndex.Archives"/>.</summary>
    public int Archive;

    /// <summary>The resource's entry offset in its archive.</summary>
    public long EntryOffset;

    /// <summary>This file's entities, in its own order (its LOD slots), from <see cref="FirstEntity"/>.</summary>
    public int FirstEntity;

    public int EntityCount;
    public int FirstBatch;
    public int BatchCount;
    public int FirstGrass;
    public int GrassCount;

    /// <summary>Archetype records the file defines (identical definitions are kept once in <see cref="WorldIndex.Archetypes"/>).</summary>
    public int ArchetypeCount;
    public MapSpace Space;
}

/// <summary>An interior's definition (CMloArchetypeDef) with its entities in its own space.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct InteriorDef
{
    public uint NameHash;
    public int Archetype;
    public int MapFile;

    /// <summary>The interior's own entities (walls, shell, fixtures), from <see cref="WorldIndex.InteriorEntities"/>.</summary>
    public int FirstEntity;

    public int EntityCount;
    public int FirstEntitySet;
    public int EntitySetCount;
    public int RoomCount;
    public int PortalCount;
}

/// <summary>A named set of an interior's entities that scripts switch on (CMloEntitySet).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct InteriorEntitySet
{
    public uint NameHash;

    /// <summary>Into <see cref="WorldIndex.InteriorEntities"/>.</summary>
    public int FirstEntity;

    public int EntityCount;
}

/// <summary>One placement of an interior in the world (CMloInstanceDef).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct InteriorPlacement
{
    /// <summary>The placement's own entity record.</summary>
    public int Entity;

    /// <summary>Index into <see cref="WorldIndex.Interiors"/>, or −1 when no definition was found.</summary>
    public int Interior;

    public uint GroupId;
    public uint FloorId;
    public uint Flags;
    public int ExitPortals;

    /// <summary>The <see cref="EntityKind.InteriorContent"/> entities this placement put into the world.</summary>
    public int FirstContent;

    public int ContentCount;
}
