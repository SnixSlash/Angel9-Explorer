using System.Numerics;
using Angel9.Formats.Models;

namespace Angel9.Formats.Animation;

/// <summary>How well a clip fits a skeleton.</summary>
/// <param name="Matched">Bones the clip moves that the skeleton has.</param>
/// <param name="Animated">Bones the clip moves.</param>
/// <param name="Bones">Bones the skeleton has.</param>
public readonly record struct SkeletonFit(int Matched, int Animated, int Bones)
{
    /// <summary>The share of the clip's bones the skeleton has, 0–1.</summary>
    public float Score => Animated == 0 ? 0 : Matched / (float)Animated;

    /// <summary>
    /// Shared bones over all bones of either (0–1): highest for clips made for this very
    /// skeleton, lower for a related one's (an otter's clips on a dog) or for clips that move a
    /// few bones of many.
    /// </summary>
    public float Similarity => Animated + Bones - Matched <= 0 ? 0 : Matched / (float)(Animated + Bones - Matched);

    /// <summary>
    /// The clip moves this skeleton: most of its bones are there (clips also move props and IK
    /// helpers a body may lack), and enough of them that it is more than a shared root: one in
    /// eight of the skeleton's bones, at least 3 (or all of a smaller skeleton's) and at most 24.
    /// </summary>
    public bool Fits => Score >= 0.6f && Matched >= Math.Min(Bones, Math.Max(3, Math.Min(Bones / 8, 24)));

    public static SkeletonFit Of(IEnumerable<uint> clipBones, Skeleton skeleton)
    {
        int matched = 0, animated = 0;
        foreach (uint bone in clipBones)
        {
            animated++;
            matched += skeleton.Contains(bone) ? 1 : 0;
        }

        return new SkeletonFit(matched, animated, skeleton.Count);
    }
}

/// <summary>
/// A clip bound to a skeleton: decoded once, then posed at any time. Each part's tracks go to
/// the skeleton's bones by name hash; bones no track moves keep their rest pose. Tracks of the
/// mover (bone 0, the character's motion through the world) are kept apart as root motion.
/// </summary>
public sealed class ClipPose
{
    private readonly Part[] _parts;

    private ClipPose(ClipInfo clip, Skeleton skeleton, Part[] parts, SkeletonFit fit)
    {
        Clip = clip;
        Skeleton = skeleton;
        _parts = parts;
        Fit = fit;
    }

    public ClipInfo Clip { get; }

    public Skeleton Skeleton { get; }

    public SkeletonFit Fit { get; }

    /// <summary>Seconds.</summary>
    public float Duration => Clip.Duration;

    /// <summary>True if the clip moves the character through the world (it has mover tracks).</summary>
    public bool HasRootMotion => _parts.Any(p => p.MoverTranslation >= 0 || p.MoverRotation >= 0);

    /// <summary>Decodes the clip's animations and ties their tracks to the skeleton's bones.</summary>
    /// <param name="decoded">Animations already decoded (shared between clips of one dictionary), filled as more are decoded.</param>
    /// <exception cref="InvalidDataException">An animation does not decode.</exception>
    public static ClipPose Bind(ClipInfo clip, Skeleton skeleton, Dictionary<ClipAnimation, AnimationFrames>? decoded = null) => Bind(clip, skeleton, decoded, null);

    /// <inheritdoc cref="Bind(ClipInfo, Skeleton, Dictionary{ClipAnimation, AnimationFrames}?)"/>
    /// <param name="drives">
    /// Which bones the clip may move (by index); others keep their rest pose. A character put
    /// together from parts passes its body's bones: the bones a part's own rig brings (a face or
    /// cloth rig) rest elsewhere than the clip expects, and would tear away from the body.
    /// </param>
    public static ClipPose Bind(ClipInfo clip, Skeleton skeleton, Dictionary<ClipAnimation, AnimationFrames>? decoded, Func<int, bool>? drives)
    {
        var parts = new Part[clip.Parts.Count];
        for (int p = 0; p < parts.Length; p++)
        {
            ClipPart part = clip.Parts[p];
            AnimationFrames frames;
            if (decoded is null || !decoded.TryGetValue(part.Animation, out frames!))
            {
                frames = part.Animation.Decode();
                decoded?.Add(part.Animation, frames);
            }

            var bindings = new List<(int Track, int Bone, uint Type)>();
            int moverTranslation = -1, moverRotation = -1, moverTurnFromStart = -1;
            for (int t = 0; t < frames.Tracks.Count; t++)
            {
                AnimationTrack track = frames.Tracks[t];
                if (track.Bone == 0 && track.Type is not (TrackTypes.BoneRotation or TrackTypes.BoneTranslation or TrackTypes.BoneScale))
                {
                    // The mover's way through the world; a clip also keeps steps, the foot cycle
                    // and more on it, so tracks are taken by type.
                    switch (track.Type, track.Format)
                    {
                        case (TrackTypes.MoverAbsoluteTranslation, TrackFormat.Vector3):
                            moverTranslation = t;
                            break;
                        case (TrackTypes.MoverAbsoluteRotation, TrackFormat.Quaternion):
                            moverRotation = t;
                            break;
                        case (TrackTypes.MoverRotationFromInitialOrientation, TrackFormat.Quaternion):
                            moverTurnFromStart = t;
                            break;
                    }

                    continue;
                }

                int bone = skeleton.IndexOf(track.Bone);
                bool usable = track.Type switch
                {
                    TrackTypes.BoneRotation => track.Format == TrackFormat.Quaternion,
                    TrackTypes.BoneTranslation or TrackTypes.BoneScale => track.Format == TrackFormat.Vector3,
                    _ => false,
                };
                if (bone >= 0 && usable && (drives?.Invoke(bone) ?? true))
                {
                    bindings.Add((t, bone, track.Type));
                }
            }

            parts[p] = new Part(part, frames, [.. bindings], moverTranslation, moverRotation >= 0 ? moverRotation : moverTurnFromStart);
        }

        return new ClipPose(clip, skeleton, parts, SkeletonFit.Of(clip.Bones, skeleton));
    }

    /// <summary>The pose at <paramref name="seconds"/> into the clip, relative to each bone's parent.</summary>
    public BonePose[] Sample(float seconds)
    {
        BonePose[] pose = Skeleton.RestPose();
        Sample(seconds, pose);
        return pose;
    }

    /// <summary>Writes the pose at a time over <paramref name="pose"/>, which should start at rest.</summary>
    public void Sample(float seconds, Span<BonePose> pose)
    {
        foreach (Part part in _parts)
        {
            float time = part.TimeAt(seconds);
            foreach ((int track, int bone, uint type) in part.Bindings)
            {
                switch (type)
                {
                    case TrackTypes.BoneRotation:
                        pose[bone].Rotation = part.Frames.RotationAt(track, time);
                        break;
                    case TrackTypes.BoneTranslation:
                        pose[bone].Translation = part.Frames.VectorAt(track, time);
                        break;
                    default:
                        Vector3 scale = part.Frames.VectorAt(track, time);
                        pose[bone].Scale = scale.X > 0 && scale.Y > 0 && scale.Z > 0 ? scale : Vector3.One;
                        break;
                }
            }
        }
    }

    /// <summary>The mover's position and turn at a time (identity without mover tracks).</summary>
    public Matrix4x4 RootMotion(float seconds)
    {
        foreach (Part part in _parts)
        {
            if (part.MoverTranslation < 0 && part.MoverRotation < 0)
            {
                continue;
            }

            float time = part.TimeAt(seconds);
            Quaternion rotation = part.MoverRotation >= 0 ? part.Frames.RotationAt(part.MoverRotation, time) : Quaternion.Identity;
            Vector3 translation = part.MoverTranslation >= 0 ? part.Frames.VectorAt(part.MoverTranslation, time) : Vector3.Zero;
            return Skeleton.Compose(Vector3.One, rotation, translation);
        }

        return Matrix4x4.Identity;
    }

    /// <summary>
    /// How far the mover has gone and turned at a time since the clip's start, seen from where it
    /// started: applied after the pose (row vectors), it walks the character along from where it
    /// stood, facing as it did. The mover's way (T − T₀) is turned back by its first orientation.
    /// </summary>
    public Matrix4x4 RootMotionSinceStart(float seconds)
        => Matrix4x4.Invert(RootMotion(0), out Matrix4x4 start) ? RootMotion(seconds) * start : Matrix4x4.Identity;

    private sealed record Part(ClipPart Clip, AnimationFrames Frames, (int Track, int Bone, uint Type)[] Bindings, int MoverTranslation, int MoverRotation)
    {
        /// <summary>Seconds into the part's animation for a time into the clip.</summary>
        public float TimeAt(float seconds) => Math.Clamp(Clip.Start + (seconds * Clip.Rate), Clip.Start, Clip.End);
    }
}
