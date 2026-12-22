using Angel9.Formats.Models;

namespace Angel9.Render.Scene;

/// <summary>Turns a decoded <see cref="Model"/> into GPU-ready geometry.</summary>
public static class ModelMeshes
{
    /// <summary>One part per mesh, with smooth normals worked out where the model has none.</summary>
    public static MeshData Build(Model model)
    {
        var builder = new MeshBuilder();
        foreach (ModelMesh mesh in model.Meshes)
        {
            builder.AddPart(mesh.Positions, mesh.Indices, mesh.Normals ?? [], mesh.TexCoords ?? [], mesh.Colors ?? [], mesh.Material, mesh.ShowsColors);
        }

        return builder.Build(model.Name);
    }
}
