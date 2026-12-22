using Angel9.Core.Naming;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Models;

/// <summary>One texture slot of one material: the shader parameter it fills and the texture it refers to.</summary>
/// <param name="Drawable">Index into <see cref="ModelResource.Drawables"/>.</param>
/// <param name="Material">The shader's position in the drawable's shader group.</param>
/// <param name="Parameter">joaat of the shader parameter the slot fills ("diffusetex"); 0 when no parameter names the slot.</param>
public sealed record MaterialTexture(int Drawable, int Material, uint Parameter, TextureRef Texture);

public sealed partial class ModelResource
{
    /// <summary>
    /// Every texture the drawables' materials refer to, slot by slot, as stored: a name when the
    /// slot keeps one as text, otherwise an asset key and usually a name hash. Reads only the
    /// system part, so a resource assembled without its graphics part will do. A shader or slot
    /// that cannot be read is skipped.
    /// </summary>
    public IReadOnlyList<MaterialTexture> TextureSlots()
    {
        var slots = new List<MaterialTexture>();
        var groups = new HashSet<ulong>();
        for (int d = 0; d < Drawables.Count; d++)
        {
            ulong group = Resource.U64(Drawables[d].Offset + 0x10);
            if (!ResourceData.IsSystemPointer(group))
            {
                continue;
            }

            // Fragment drawables can share one shader group; list its slots once, under the first.
            if (!groups.Add(group))
            {
                continue;
            }

            int count, array;
            try
            {
                int at = Resource.SystemOffset(group, 0x20);
                count = Resource.U16(at + 0x18);
                if (count is < 1 or > MaxShaders)
                {
                    continue;
                }

                array = Resource.Pointer(at + 0x10, count * 8);
            }
            catch (InvalidDataException)
            {
                continue;
            }

            for (int m = 0; m < count; m++)
            {
                try
                {
                    AddSlots(Resource.Pointer(array + (m * 8), 0x40), d, m, slots);
                }
                catch (InvalidDataException)
                {
                    // An unreadable shader contributes nothing.
                }
            }
        }

        return slots;
    }

    /// <summary>The shader's texture slots, each with the parameter that names it (see <see cref="ReadShader"/>).</summary>
    private void AddSlots(int shader, int drawable, int material, List<MaterialTexture> slots)
    {
        ResourceData r = Resource;
        ulong slotList = r.U64(shader + 0x10), table = r.U64(shader + 0x20);
        if (!ResourceData.IsSystemPointer(slotList) || !ResourceData.IsSystemPointer(table))
        {
            return;
        }

        int parameters = r.SystemOffset(table, 8);
        int textures = r.U8(parameters + 1);
        if (textures == 0)
        {
            return;
        }

        int listed = r.U8(parameters + 4);
        int count = Math.Min(MaxParameters, listed > 0 ? listed : textures);
        r.SystemOffset(table, 8 + (count * 8));
        int slotArray = r.SystemOffset(slotList, textures * 8);

        uint[] parameterOf = new uint[textures];
        for (int k = 0; k < count; k++)
        {
            uint parameter = r.U32(parameters + 8 + (k * 8)), value = r.U32(parameters + 12 + (k * 8));
            int slot = (int)((value >> 2) & 0xFF);
            if ((value & 3) == 0 && slot < textures && parameterOf[slot] == 0)
            {
                parameterOf[slot] = parameter;
            }
        }

        for (int s = 0; s < textures; s++)
        {
            try
            {
                if (TextureRefAt(r.U64(slotArray + (s * 8)), NameDictionary.Empty) is { } texture)
                {
                    slots.Add(new MaterialTexture(drawable, material, parameterOf[s], texture));
                }
            }
            catch (InvalidDataException)
            {
                // A slot whose record or name cannot be read is left out.
            }
        }
    }
}
