using System.Text;
using Angel9.Core.Hashing;

namespace Angel9.Formats.World;

/// <summary>
/// The struct and field names map resources use. Their schemas store only hashes: the
/// case-sensitive joaat of the GTA V names, which every resource on the full install matched
/// (2026-11-27). A few fields have no known name and are given by hash.
/// </summary>
internal static class MapSchema
{
    // Structs.
    public static readonly uint MapData = H("CMapData");
    public static readonly uint MapTypes = H("CMapTypes");
    public static readonly uint EntityDef = H("CEntityDef");
    public static readonly uint MloInstanceDef = H("CMloInstanceDef");
    public static readonly uint BaseArchetypeDef = H("CBaseArchetypeDef");
    public static readonly uint TimeArchetypeDef = H("CTimeArchetypeDef");
    public static readonly uint MloArchetypeDef = H("CMloArchetypeDef");
    public static readonly uint MloEntitySet = H("CMloEntitySet");
    public static readonly uint InstancedMapData = H("rage__fwInstancedMapData");
    public static readonly uint PropBatch = H("rage__fwPropInstanceListDef");
    public static readonly uint PropInstance = H("rage__fwPropInstanceListDef__InstanceData");
    public static readonly uint GrassBatch = H("rage__fwGrassInstanceListDef");
    public static readonly uint GrassInstance = H("rage__fwGrassInstanceListDef__InstanceData");

    /// <summary>A named group of entities in their own space (a prefab); no map file places them.</summary>
    public const uint EntityGroup = 0x35ABC248;

    // CMapData.
    public static readonly uint Name = H("name");
    public static readonly uint Name64 = H("name64");
    public static readonly uint Parent = H("parent");
    public static readonly uint Parent64 = H("parent64");
    public static readonly uint Flags = H("flags");
    public static readonly uint ContentFlags = H("contentFlags");
    public static readonly uint StreamingExtentsMin = H("streamingExtentsMin");
    public static readonly uint StreamingExtentsMax = H("streamingExtentsMax");
    public static readonly uint EntitiesExtentsMin = H("entitiesExtentsMin");
    public static readonly uint EntitiesExtentsMax = H("entitiesExtentsMax");
    public static readonly uint Entities = H("entities");
    public static readonly uint InstancedData = H("instancedData");
    public static readonly uint RegionCode = H("regionCode");

    /// <summary>The map group id (unnamed).</summary>
    public const uint MapGroup = 0x65876A4D;

    // CMapTypes.
    public static readonly uint Archetypes = H("archetypes");

    // CEntityDef.
    public static readonly uint Position = H("position");
    public static readonly uint Rotation = H("rotation");
    public static readonly uint ArchetypeName = H("archetypeName");
    public static readonly uint ScaleXY = H("scaleXY");
    public static readonly uint ScaleZ = H("scaleZ");
    public static readonly uint ParentIndex = H("parentIndex");
    public static readonly uint ParentInstance = H("parentInstance");
    public static readonly uint LodDist = H("lodDist");
    public static readonly uint ChildLodDist = H("childLodDist");
    public static readonly uint NumChildren = H("numChildren");
    public static readonly uint LodLevel = H("lodLevel");

    // CMloInstanceDef.
    public static readonly uint GroupId = H("groupId");
    public static readonly uint FloorId = H("floorId");
    public static readonly uint DefaultEntitySets = H("defaultEntitySets");
    public static readonly uint NumExitPortals = H("numExitPortals");
    public static readonly uint MloInstFlags = H("MLOInstflags");

    // Batches.
    public static readonly uint PropInstanceList = H("PropInstanceList");
    public static readonly uint GrassInstanceList = H("GrassInstanceList");
    public static readonly uint InstanceList = H("InstanceList");
    public static readonly uint BatchAabb = H("BatchAABB");
    public static readonly uint Tint = H("Tint");
    public static readonly uint ScaleRange = H("ScaleRange");
    public static readonly uint OrientToTerrain = H("OrientToTerrain");
    public static readonly uint GrassPosition = H("Position");
    public static readonly uint NormalX = H("NormalX");
    public static readonly uint NormalY = H("NormalY");
    public static readonly uint Color = H("Color");
    public static readonly uint Scale = H("Scale");

    // CBaseArchetypeDef.
    public static readonly uint BbMin = H("bbMin");
    public static readonly uint BbMax = H("bbMax");
    public static readonly uint BsCentre = H("bsCentre");
    public static readonly uint BsRadius = H("bsRadius");
    public static readonly uint HdTextureDist = H("hdTextureDist");
    public static readonly uint SpecialAttribute = H("specialAttribute");
    public static readonly uint ClipDictionary = H("clipDictionary");
    public static readonly uint PhysicsDictionary = H("physicsDictionary");
    public static readonly uint AssetType = H("assetType");
    public static readonly uint AssetName = H("assetName");

    /// <summary>Unnamed hash at +0x74 of the archetype.</summary>
    public const uint ArchetypeHash74 = 0x66D9CB52;

    /// <summary>Unnamed hash at +0x8C of the archetype.</summary>
    public const uint ArchetypeHash8C = 0x96B4753E;

    // CMloArchetypeDef.
    public static readonly uint Rooms = H("rooms");
    public static readonly uint Portals = H("portals");
    public static readonly uint EntitySets = H("entitySets");

    private static uint H(string name) => Joaat.Hash(Encoding.UTF8.GetBytes(name));
}
