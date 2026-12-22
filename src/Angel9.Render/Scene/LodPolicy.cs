namespace Angel9.Render.Scene;

/// <summary>
/// Picks a level of detail for something at a distance. Each level has a switch distance: the
/// farthest it is drawn at. Past the last one the thing is not drawn at all. The bias scales
/// every distance, so 2 keeps detailed levels twice as far, and 0 or less always takes level 0.
/// </summary>
public sealed record LodPolicy(float Bias = 1)
{
    public static LodPolicy Default { get; } = new();

    /// <summary>Always level 0, never culled by distance: how the benchmark draws its full triangle load.</summary>
    public static LodPolicy Highest { get; } = new(0);

    /// <summary>The level to draw, or −1 if <paramref name="distance"/> is past every switch distance.</summary>
    /// <param name="switchDistances">Ascending; one per level.</param>
    public int Select(float distance, ReadOnlySpan<float> switchDistances)
    {
        if (switchDistances.IsEmpty)
        {
            return -1;
        }

        if (Bias <= 0)
        {
            return 0;
        }

        for (int level = 0; level < switchDistances.Length; level++)
        {
            if (distance <= switchDistances[level] * Bias)
            {
                return level;
            }
        }

        return -1;
    }

    /// <summary>
    /// Switch distances that keep each level's triangles about <paramref name="pixelsPerTriangle"/>
    /// pixels apart on screen: a level with fewer triangles is used farther away.
    /// </summary>
    /// <param name="radius">The object's bounding radius.</param>
    /// <param name="triangles">Triangles per level, most detailed first.</param>
    /// <param name="pixelsPerUnitAtOne">From <see cref="CameraView.PixelsPerUnitAtOne"/>.</param>
    public static float[] DistancesFor(float radius, IReadOnlyList<int> triangles, float pixelsPerUnitAtOne, float pixelsPerTriangle = 6)
    {
        var distances = new float[triangles.Count];
        for (int level = 0; level < triangles.Count; level++)
        {
            // Screen diameter in pixels ≈ 2r·k/d. A level of t triangles looks right while that is
            // at least √t·pixelsPerTriangle, so d ≤ 2r·k / (√t·p).
            float edge = MathF.Sqrt(Math.Max(1, triangles[level])) * pixelsPerTriangle;
            distances[level] = 2 * radius * pixelsPerUnitAtOne / edge;
        }

        // The least detailed level stays until the object is a few pixels across.
        distances[^1] = Math.Max(distances[^1], 2 * radius * pixelsPerUnitAtOne / 3);
        for (int level = 1; level < distances.Length; level++)
        {
            distances[level] = Math.Max(distances[level], distances[level - 1]);
        }

        return distances;
    }
}
