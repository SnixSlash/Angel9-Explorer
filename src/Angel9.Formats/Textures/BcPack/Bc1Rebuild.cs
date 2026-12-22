// Ported from bcpack-rs by Ahmet Dedeler (https://github.com/Ahmet-Dedeler/bcpack-rs, commit
// 7b2b421, src/bc1.rs, MIT OR Apache-2.0, used under MIT). The preset window and the quadrant
// codebook are bcpack-rs's data/bc1_window.json and data/bc1_quad_table.json. See
// THIRD-PARTY-NOTICES.md.

using System.Buffers.Binary;
using System.Text.Json;

namespace Angel9.Formats.Textures.BcPack;

/// <summary>The 256-slot preset endpoint window that references before block 0 read.</summary>
internal sealed class Bc1Window
{
    /// <summary>Six endpoint fields (R0 G0 B0 R1 G1 B1) per slot.</summary>
    public byte[] Slots { get; } = new byte[256 * 6];

    public bool[] Fitted { get; } = new bool[256];

    public static Bc1Window Default { get; } = Load();

    private static Bc1Window Load()
    {
        using JsonDocument json = BcPackFormat.LoadTable("bc1_window");
        var window = new Bc1Window();
        int s = 0;
        foreach (JsonElement slot in json.RootElement.GetProperty("slots").EnumerateArray())
        {
            if (slot.ValueKind != JsonValueKind.Null)
            {
                int k = 0;
                foreach (JsonElement value in slot.GetProperty("value").EnumerateArray())
                {
                    window.Slots[(s * 6) + k++] = value.GetByte();
                }

                window.Fitted[s] = true;
            }

            s++;
        }

        return window;
    }
}

/// <summary>The 256-entry codebook of 2x2 index patterns: for each quadrant and symbol, the bits it adds to the BC1 index word.</summary>
internal sealed class Bc1QuadTable
{
    private static readonly (int X, int Y)[] QuadOrigin = [(0, 0), (2, 0), (0, 2), (2, 2)];
    private static readonly (int X, int Y)[] GroupPixel = [(0, 0), (1, 0), (0, 1), (1, 1)];

    public Bc1QuadTable(byte[,] codes)
    {
        Codes = codes;
        for (int q = 0; q < 4; q++)
        {
            for (int s = 0; s < 256; s++)
            {
                uint word = 0;
                for (int k = 0; k < 4; k++)
                {
                    int x = QuadOrigin[q].X + GroupPixel[k].X, y = QuadOrigin[q].Y + GroupPixel[k].Y;
                    word |= (uint)(codes[s, k] & 3) << (2 * ((4 * y) + x));
                }

                Masks[(q * 256) + s] = word;
            }
        }
    }

    /// <summary>Codes TL, TR, BL, BR of the 2x2 group, per symbol.</summary>
    public byte[,] Codes { get; }

    /// <summary>Index-word bits per quadrant (TL, TR, BL, BR) and symbol: [quadrant * 256 + symbol].</summary>
    public uint[] Masks { get; } = new uint[4 * 256];

    public static Bc1QuadTable Default { get; } = Load();

    private static Bc1QuadTable Load()
    {
        using JsonDocument json = BcPackFormat.LoadTable("bc1_quad_table");
        var codes = new byte[256, 4];
        foreach (JsonElement entry in json.RootElement.GetProperty("entries").EnumerateArray())
        {
            int s = entry.GetProperty("sym").GetInt32();
            int k = 0;
            foreach (JsonElement code in entry.GetProperty("codes").EnumerateArray())
            {
                codes[s, k++] = code.GetByte();
            }
        }

        return new Bc1QuadTable(codes);
    }
}

/// <summary>
/// BC1: 12 lanes, one symbol each per block. Lanes 0 and 1 are the references, lanes 2-7 zigzag
/// residuals of R0 G0 B0 R1 G1 B1 (5, 6, 5, 5, 6, 5 bits) against the endpoint reference, lanes
/// 8-11 codebook symbols for the 2x2 index quadrants, added along the endpoint line to the index
/// reference's indices. Blocks come out in stream order, which is the texture's stored tile order.
/// </summary>
internal static class Bc1Rebuild
{
    private static ReadOnlySpan<int> EndpointBits => [5, 6, 5, 5, 6, 5];

    // Position along the endpoint line of each BC1 code (codes 0, 2, 3, 1 are positions 0, 1, 2, 3), and back.
    private static ReadOnlySpan<uint> CodeToLine => [0, 3, 1, 2];

    private static ReadOnlySpan<uint> LineToCode => [0, 2, 3, 1];

    /// <summary>The decoded lanes as BC1 blocks (8 bytes each); also how many depend on an unfitted window slot.</summary>
    public static (byte[] Blocks, int Unfitted) Assemble(LaneOutput lanes, Bc1Window window, Bc1QuadTable quads)
    {
        int n = lanes.Target;
        var fields = new byte[256 * 6];
        var tainted = new bool[256];
        var lines = new uint[256];
        var output = new byte[n * 8];
        int unfitted = 0;
        Span<byte> e = stackalloc byte[6];
        for (int i = 0; i < n; i++)
        {
            (int d, int x) = BcPackFormat.References((byte)lanes.Lane(0)[i], (byte)lanes.Lane(1)[i]);
            ReadOnlySpan<byte> prediction;
            bool taint;
            if (d == 0)
            {
                prediction = [0, 0, 0, 0, 0, 0];
                taint = false;
            }
            else if (d <= i)
            {
                prediction = fields.AsSpan(((i - d) & 255) * 6, 6);
                taint = tainted[(i - d) & 255];
            }
            else
            {
                int slot = ((i - d) % 256 + 256) % 256;
                prediction = window.Slots.AsSpan(slot * 6, 6);
                taint = !window.Fitted[slot];
            }

            for (int k = 0; k < 6; k++)
            {
                int mask = (1 << EndpointBits[k]) - 1;
                e[k] = (byte)((prediction[k] + BcPackFormat.Unzigzag(lanes.Lane(2 + k)[i])) & mask);
            }

            e.CopyTo(fields.AsSpan((i & 255) * 6, 6));
            tainted[i & 255] = taint;
            unfitted += taint ? 1 : 0;

            ushort c0 = (ushort)((e[0] << 11) | (e[1] << 5) | e[2]);
            ushort c1 = (ushort)((e[3] << 11) | (e[4] << 5) | e[5]);
            uint residual = quads.Masks[lanes.Lane(8)[i] & 0xFF]
                | quads.Masks[256 + (lanes.Lane(9)[i] & 0xFF)]
                | quads.Masks[512 + (lanes.Lane(10)[i] & 0xFF)]
                | quads.Masks[768 + (lanes.Lane(11)[i] & 0xFF)];
            (uint referenceLine, bool referenceTaint) = x == 0 ? (0u, false) : x <= i ? (lines[(i - x) & 255], tainted[(i - x) & 255]) : (0u, true);
            uint line = AddLines(CodesToLines(residual), referenceLine);
            lines[i & 255] = line;
            if (referenceTaint && !taint)
            {
                tainted[i & 255] = true;
                unfitted++;
            }

            Span<byte> block = output.AsSpan(i * 8, 8);
            BinaryPrimitives.WriteUInt16LittleEndian(block, c0);
            BinaryPrimitives.WriteUInt16LittleEndian(block[2..], c1);
            BinaryPrimitives.WriteUInt32LittleEndian(block[4..], LinesToCodes(line));
        }

        return (output, unfitted);
    }

    private static uint CodesToLines(uint word)
    {
        uint result = 0;
        for (int p = 0; p < 16; p++)
        {
            result |= CodeToLine[(int)((word >> (2 * p)) & 3)] << (2 * p);
        }

        return result;
    }

    private static uint LinesToCodes(uint line)
    {
        uint result = 0;
        for (int p = 0; p < 16; p++)
        {
            result |= LineToCode[(int)((line >> (2 * p)) & 3)] << (2 * p);
        }

        return result;
    }

    /// <summary>Per-pixel sum of two line-position words, modulo 4.</summary>
    private static uint AddLines(uint a, uint b)
    {
        uint result = 0;
        for (int p = 0; p < 16; p++)
        {
            result |= (((a >> (2 * p)) + (b >> (2 * p))) & 3) << (2 * p);
        }

        return result;
    }
}
