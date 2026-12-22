namespace Angel9.Formats.Models.Fbx;

/// <summary>
/// One record of an FBX file: a name, a list of typed values and child records. Values are
/// <see cref="bool"/>, <see cref="short"/>, <see cref="int"/>, <see cref="long"/>,
/// <see cref="float"/>, <see cref="double"/>, <see cref="string"/>, raw <see cref="byte"/>
/// arrays, or arrays of <see cref="bool"/>, <see cref="int"/>, <see cref="long"/>,
/// <see cref="float"/> and <see cref="double"/>.
/// </summary>
public sealed class FbxNode(string name, params object[] properties)
{
    public string Name { get; } = name;

    public List<object> Properties { get; } = [.. properties];

    public List<FbxNode> Children { get; } = [];

    /// <summary>Adds a child and returns it, for building trees inline.</summary>
    public FbxNode Add(FbxNode child)
    {
        Children.Add(child);
        return child;
    }

    /// <summary>Adds a child with these values and returns it.</summary>
    public FbxNode Add(string name, params object[] properties) => Add(new FbxNode(name, properties));

    /// <summary>The first child with this name, or null.</summary>
    public FbxNode? Child(string name) => Children.Find(c => c.Name == name);

    /// <summary>Every child with this name.</summary>
    public IEnumerable<FbxNode> ChildrenNamed(string name) => Children.Where(c => c.Name == name);

    /// <summary>The value at <paramref name="index"/> as <typeparamref name="T"/>.</summary>
    /// <exception cref="InvalidDataException">The node has no such value, or it is of another type.</exception>
    public T Value<T>(int index = 0) => index < Properties.Count && Properties[index] is T value
        ? value
        : throw new InvalidDataException($"{Name} has no {typeof(T).Name} value at {index}.");

    /// <summary>The first value of the child named <paramref name="name"/>.</summary>
    public T ChildValue<T>(string name) => (Child(name) ?? throw new InvalidDataException($"{Name} has no {name}.")).Value<T>();

    public override string ToString() => $"{Name} ({Properties.Count} values, {Children.Count} children)";
}

/// <summary>A whole FBX file: its version and its top-level records.</summary>
public sealed class FbxDocument(int version, IReadOnlyList<FbxNode> nodes)
{
    /// <summary>7400 for FBX 7.4, 7500 for 7.5 (which has 64-bit record offsets).</summary>
    public int Version { get; } = version;

    public IReadOnlyList<FbxNode> Nodes { get; } = nodes;

    public FbxNode? Node(string name) => Nodes.FirstOrDefault(n => n.Name == name);

    /// <summary>Every object under Objects, by its id (the first value).</summary>
    public Dictionary<long, FbxNode> Objects() =>
        (Node("Objects")?.Children ?? []).Where(o => o.Properties.Count > 0 && o.Properties[0] is long).ToDictionary(o => o.Value<long>());

    /// <summary>Every connection: kind ("OO" or "OP"), child id, parent id and, for "OP", the property.</summary>
    public IEnumerable<(string Kind, long Child, long Parent, string? Property)> Connections() =>
        (Node("Connections")?.ChildrenNamed("C") ?? []).Select(c => (c.Value<string>(0), c.Value<long>(1), c.Value<long>(2), c.Properties.Count > 3 ? c.Value<string>(3) : null));
}
