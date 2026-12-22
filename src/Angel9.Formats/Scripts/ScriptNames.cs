using Angel9.Core.Naming;

namespace Angel9.Formats.Scripts;

/// <summary>
/// Words the script data uses for its tags and attributes. A word only names a hash whose joaat it
/// matches, so a word that is not used costs nothing; the ones that match were checked on the full
/// game (see docs/format-notes.md, Scripts).
/// </summary>
public static class ScriptNames
{
    private static readonly string[] Words =
    [
        "root", "tag", "id", "name", "type", "flags", "position", "heading", "rotation", "scale", "radius", "size", "model",
        "x", "y", "z", "w", "min", "max", "value", "values", "count", "index", "group", "parent", "child", "children",
        "attributes", "dataNodes", "parentIndex", "childIndex", "siblingIndex", "previousSiblingIndex", "attributeStart", "attributeCount",
        "valueHash", "vehicle", "ped", "object", "prop", "pickup", "weapon", "door", "blip", "zone", "area", "trigger", "spawn",
        "spawnPoint", "location", "locations", "point", "points", "node", "nodes", "route", "path", "waypoint", "checkpoint",
        "interior", "room", "entitySet", "entitySets", "scenario", "mission", "script", "event", "events", "state", "time",
        "hour", "minute", "day", "enabled", "active", "default", "true", "false", "none", "label", "text", "description",
        "colour", "color", "health", "armour", "ammo", "speed", "distance", "range", "offset", "direction", "angle",
    ];

    /// <summary>Adds the words to a name dictionary (on top of the name lists).</summary>
    public static void AddTo(NameDictionary names) => names.AddRange(Words);
}
