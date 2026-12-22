using System.Numerics;
using Angel9.Render.Scene;

namespace Angel9.Render.World;

/// <summary>An instance an overlay draws with the world, and what it stands for (for picking).</summary>
/// <param name="Archetype">An archetype the overlay added to the scene.</param>
/// <param name="Tag">What the instance draws, handed back by <see cref="WorldStreamer.OverlayOf"/>.</param>
public readonly record struct OverlayInstance(int Archetype, InstanceData Data, object Tag);

/// <summary>
/// Something drawn with the world on top of the map's placements: collision, navmeshes, paths.
/// The streamer asks it on its own thread, at every pass, what to draw around the camera.
/// </summary>
public interface IWorldOverlay
{
    /// <summary>
    /// Adds archetypes to <paramref name="scene"/> as needed (streamed ones load when first seen)
    /// and lists the instances to draw. May also set the scene's lines. Called on the streaming thread.
    /// </summary>
    void Select(Vector3 eye, RenderScene scene, List<OverlayInstance> into);
}
