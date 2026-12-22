using System.Numerics;
using System.Runtime.CompilerServices;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Models;

/// <summary>A skeleton found for a model that does not carry the one its meshes are skinned to.</summary>
/// <param name="Source">The model it came from, as the entry list names it.</param>
/// <param name="Covered">Bones the meshes name that it has.</param>
/// <param name="Wanted">Bones the meshes name.</param>
public sealed record FoundSkeleton(Skeleton Skeleton, string Source, long EntryOffset, int Covered, int Wanted);

/// <summary>
/// Finds the skeleton a model's meshes are skinned to when the model does not carry it: an
/// animal's body and head are drawable dictionaries, and its skeleton is in a fragment named like
/// them (crm_dog_poodlestandard_f_00_body_00 and crm_dog_poodlestandard_f_00); clothes name the
/// bones of a body (ambient_malebody). Looks first at fragments whose name starts the model's,
/// then at every fragment of the archive (read once per archive and kept).
/// </summary>
public static class SkeletonFinder
{
    private static readonly ConditionalWeakTable<ArchiveIndex, Lazy<Candidate[]>> Directories = [];

    /// <summary>Every bone the model's meshes name.</summary>
    public static HashSet<uint> WantedBones(Model model)
    {
        var wanted = new HashSet<uint>();
        foreach (ModelMesh mesh in model.Meshes)
        {
            if (mesh.Skin is { } skin)
            {
                wanted.UnionWith(skin.Palette);
            }
        }

        return wanted;
    }

    /// <summary>True if the model's own skeleton already has every bone its meshes name.</summary>
    public static bool HasWhatItNeeds(Model model) =>
        !model.IsSkinned || (model.Skeleton is { } own && WantedBones(model).All(own.Contains));

    /// <summary>
    /// The best skeleton in the archive for the model, merged with the model's own bones, or null
    /// if none has more of the bones than the model's own skeleton.
    /// </summary>
    /// <param name="label">The model's entry name, to try fragments named like it first.</param>
    public static FoundSkeleton? Find(IByteSource source, ArchiveIndex index, string? label, Model model, CancellationToken cancellationToken = default)
    {
        HashSet<uint> wanted = WantedBones(model);
        if (wanted.Count == 0)
        {
            return null;
        }

        int own = model.Skeleton is { } mine ? wanted.Count(mine.Contains) : 0;
        if (own == wanted.Count)
        {
            return null;
        }

        // Fragments named like the start of the model's name, longest first.
        if (label is { Length: > 0 })
        {
            foreach (ArchiveEntry entry in index.Entries
                .Where(e => e.Content == ContentKind.Fragment && e.Label is { Length: > 0 } l && label.StartsWith(l, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.Label!.Length))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Read(source, index, entry) is { } skeleton && wanted.Count(skeleton.Contains) == wanted.Count)
                {
                    return Result(skeleton, entry, wanted.Count);
                }
            }
        }

        // Every fragment of the archive. Several bodies share most bone names (an adult's and a
        // child's), so among those covering about as many bones the one whose bones sit where the
        // model's vertices are wins: each bone at rest against the middle of the vertices it moves.
        Candidate[] candidates = Directories.GetValue(index, i => new Lazy<Candidate[]>(() => Survey(source, i, cancellationToken))).Value;
        Dictionary<uint, Vector3> middles = Middles(model);
        HashSet<string> words = Animation.AnimationCatalogue.Words(label);
        words.UnionWith(BodyWords(label));
        var scored = new List<(Candidate Candidate, int Covered, float Error, int Shared)>();
        foreach (Candidate candidate in candidates)
        {
            int covered = 0, placed = 0;
            float error = 0;
            foreach (uint bone in wanted)
            {
                int at = Array.BinarySearch(candidate.Bones, bone);
                if (at < 0)
                {
                    continue;
                }

                covered++;
                if (middles.TryGetValue(bone, out Vector3 middle))
                {
                    error += Vector3.Distance(candidate.Positions[at], middle);
                    placed++;
                }
            }

            if (covered > own)
            {
                scored.Add((candidate, covered, placed == 0 ? float.MaxValue : error / placed, Animation.AnimationCatalogue.Words(candidate.Label).Count(words.Contains)));
            }
        }

        if (scored.Count == 0)
        {
            return null;
        }

        // Bodies that fit about as well (a man's and a woman's feet sit alike) are told apart by name.
        int most = scored.Max(s => s.Covered);
        var close = scored.Where(s => s.Covered >= most * 0.9).ToList();
        float least = close.Min(s => s.Error);
        (Candidate best, int bestCovered, _, _) = close
            .Where(s => s.Error <= (least * 1.5f) + 0.01f)
            .OrderByDescending(s => s.Shared)
            .ThenBy(s => s.Error)
            .ThenByDescending(s => s.Covered)
            .ThenBy(s => s.Candidate.Bones.Length)
            .First();

        ArchiveEntry found = index.Entries.First(e => e.Offset == best.Offset);
        return Read(source, index, found) is { } body ? Result(body, found, wanted.Count) : null;

        FoundSkeleton Result(Skeleton skeleton, ArchiveEntry entry, int count)
        {
            Skeleton merged = model.Skeleton is { } extra ? skeleton.Merge(extra) : skeleton;
            return new FoundSkeleton(merged, entry.DisplayName, entry.Offset, wanted.Count(merged.Contains), count);
        }
    }

    /// <summary>
    /// The body a character part is made for, from the code in its name: "_mr1_" a man of regular
    /// build (the skeleton ambient_malebody), "_fb1_" a heavily built woman (ambient_femalebb),
    /// "_mo1_" a heavy man (ambient_malexxl), "_mk1_" or "_mc1_" a child (ambient_kidbody), "_mi1_" an infant.
    /// </summary>
    internal static IEnumerable<string> BodyWords(string? label)
    {
        foreach (string word in (label ?? string.Empty).Split('_'))
        {
            if (word.Length != 3 || word[0] is not ('m' or 'f') || !char.IsAsciiDigit(word[2]))
            {
                continue;
            }

            string sex = word[0] == 'm' ? "male" : "female";
            string? body = word[1] switch
            {
                'r' => sex + "body",
                'b' => sex + "bb",
                'o' => sex + "xxl",
                'k' or 'c' => "kidbody",
                'i' => "infantbody",
                _ => null,
            };
            if (body is not null)
            {
                yield return body;
            }
        }
    }

    /// <param name="Bones">Bone name hashes, sorted.</param>
    /// <param name="Positions">Each of those bones' place at rest, in the same order.</param>
    private sealed record Candidate(long Offset, string? Label, uint[] Bones, Vector3[] Positions);

    /// <summary>For each bone the meshes name, the weighted middle of the vertices it moves.</summary>
    private static Dictionary<uint, Vector3> Middles(Model model)
    {
        var sums = new Dictionary<uint, (Vector3 Sum, float Weight)>();
        foreach (ModelMesh mesh in model.Meshes)
        {
            if (mesh.Skin is not { } skin)
            {
                continue;
            }

            for (int v = 0; v < skin.VertexCount; v++)
            {
                for (int k = 0; k < skin.Influences; k++)
                {
                    int joint = skin.Joints[(v * skin.Influences) + k];
                    byte weight = skin.Weights[(v * skin.Influences) + k];
                    if (weight > 0 && joint < skin.Palette.Length)
                    {
                        uint bone = skin.Palette[joint];
                        (Vector3 sum, float total) = sums.GetValueOrDefault(bone);
                        sums[bone] = (sum + (mesh.Positions[v] * weight), total + weight);
                    }
                }
            }
        }

        return sums.Where(s => s.Value.Weight > 0).ToDictionary(s => s.Key, s => s.Value.Sum / s.Value.Weight);
    }

    private static Candidate[] Survey(IByteSource source, ArchiveIndex index, CancellationToken cancellationToken)
    {
        ArchiveEntry[] fragments = [.. index.Entries.Where(e => e.Content == ContentKind.Fragment)];
        var found = new Candidate?[fragments.Length];
        var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
        Parallel.For(0, fragments.Length, options, i =>
        {
            if (Read(source, index, fragments[i]) is { } skeleton)
            {
                uint[] bones = [.. skeleton.Bones.Select(b => b.Hash)];
                Vector3[] positions = [.. skeleton.BindMatrices.Select(m => m.Translation)];
                Array.Sort(bones, positions);
                found[i] = new Candidate(fragments[i].Offset, fragments[i].Label, bones, positions);
            }
        });
        return [.. found.OfType<Candidate>()];
    }

    /// <summary>The first skeleton among the resource's drawables, or null.</summary>
    private static Skeleton? Read(IByteSource source, ArchiveIndex index, ArchiveEntry entry)
    {
        try
        {
            ResourceData system = ResourceAssembler.Assemble(source, index, entry, includeGraphics: false);
            return ModelResource.TryRead(system) is { } models ? models.Drawables.Select(models.SkeletonOf).FirstOrDefault(s => s is not null) : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return null;
        }
    }
}
