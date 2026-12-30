using System.Numerics;
using System.Text.Json.Serialization;
using Rusty.Engine;
using Rusty.Engine.FirstPerson;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Content;
using RustyWorlds.Actors;
using RustyWorlds.Holding;
using ActorHands = RustyWorlds.Actors.Hands;

namespace RustyRiders.Game.Held;

/// <summary>
/// Which looks the arms play clips for (content/held/clips.json): per arm rig (a clip set is on one skeleton), per motion
/// family, the idle loop the arms play at rest and the Engine <see cref="ArmClip"/> each action plays, its phases marked
/// in the clip. A look whose motion has clips on the drawing rig is clip-led there (the look rides the main hand); an
/// action without a clip, and every other rig, stays weapon-led.
/// </summary>
internal sealed record ArmClipCatalog(Dictionary<string, RigClips> Rigs)
{
    internal const string Path = "held/clips.json";

    internal static ArmClipCatalog Load(IEngineContext engine, IReadOnlyDictionary<string, ArmRig> rigs, HeldMotionCatalog motion)
    {
        ArmClipCatalog catalog = Authored.Read(engine, Path, ArmClipJson.Default.ArmClipCatalog);
        foreach (var (rig, set) in catalog.Rigs)
        {
            Authored.Require(rigs.ContainsKey(rig), Path, $"rigs.{rig}", $"unknown rig; profiles: {string.Join(", ", rigs.Keys)}.");
            foreach (var (id, clips) in set.Motions)
            {
                string at = $"rigs.{rig}.motions.{id}";
                Authored.Require(motion.Motions.ContainsKey(id), Path, at, $"unknown motion; see content/{HeldMotionCatalog.Path}.");
                Authored.Positive(Path, $"{at}.idle.seconds", clips.Idle.Seconds);
                foreach (var (action, clip) in clips.Actions) Authored.Require(Path, $"{at}.actions.{action}", clip.Problems());
                foreach (string action in clips.LeftHand ?? [])
                    Authored.Require(clips.Actions.ContainsKey(action), Path, $"{at}.leftHand", $"'{action}' has no clip here.");
            }
        }
        return catalog;
    }

    /// <summary>The clips a motion plays on a rig, or null where it is weapon-led.</summary>
    internal MotionClips? For(string rig, string motion) => Rigs.GetValueOrDefault(rig)?.Motions.GetValueOrDefault(motion);

    /// <summary>How far a rig's arms are carried to frame its clips (zero for a rig without clips).</summary>
    internal Vector3 Carry(string rig) => Rigs.GetValueOrDefault(rig)?.Carry ?? Vector3.Zero;

    /// <summary>Whether a rig's clip-led hand takes its look's hand shape over its clips (Engine <see cref="HandAim.ShapeClip"/>).</summary>
    internal bool ShapesHand(string rig) => Rigs.GetValueOrDefault(rig)?.Digits == ClipDigits.Look;

    /// <summary>Takes a reloaded file's clips in place.</summary>
    internal void Take(ArmClipCatalog fresh)
    {
        Rigs.Clear();
        foreach (var (rig, set) in fresh.Rigs) Rigs[rig] = set;
    }
}

/// <summary>
/// One rig's clip-led motion families, by motion id, and where its clips are framed: how far (camera-space metres) the
/// rig's arms are carried from the shared shoulder (content/held/arms.json) to where the clips were authored to be
/// seen. The carry holds while the rig draws, clip-led or not; weapon-led hands keep their grips under it. Its clips'
/// digits say how a clip-led main hand is shaped.
/// </summary>
internal sealed record RigClips(Dictionary<string, MotionClips> Motions)
{
    public Vector3 Carry { get; init; }
    public ClipDigits Digits { get; init; } = ClipDigits.Clip;
}

/// <summary>
/// How a rig's clip-led main hand is shaped: as its clips shape it (a clip pack with its own hands, such as the PSX
/// knife clips), or by its look's hand shape over the rig's own hands, which retargeted packs keep (authoring/tools/held/arm-clips).
/// </summary>
internal enum ClipDigits
{
    Clip,
    Look,
}

/// <summary>
/// A motion family's clips on one rig: its idle loop and each action's clip, by action id; and the actions whose clips
/// move the left hand too (a reload's magazine), which an empty left hand plays instead of resting.
/// </summary>
internal sealed record MotionClips(IdleClip Idle, Dictionary<string, ArmClip> Actions)
{
    public string[]? LeftHand { get; init; }

    /// <summary>Whether an action's clip moves the left hand too.</summary>
    internal bool MovesLeft(string action) => LeftHand?.Contains(action) ?? false;
}

/// <summary>A clip the arms loop at rest, once every <see cref="Seconds"/> of world time.</summary>
internal sealed record IdleClip(string Clip, float Seconds);

/// <summary>
/// What clip the arms play now (Engine <see cref="FirstPersonArms.Lead"/>) and the world seconds since they were last
/// led: the main hand's action fitted to its scaled phases, or the idle loop, on the world time the actions run on.
/// </summary>
internal sealed class ArmsLead
{
    private float since;
    private double idle;

    /// <summary>World seconds admitted (a held world holds the arms' clips as it holds the actions).</summary>
    internal void Step(float seconds)
    {
        since += seconds;
        idle += seconds;
    }

    /// <summary>The seconds since the last lead, taken.</summary>
    internal float Take()
    {
        float seconds = since;
        since = 0;
        return seconds;
    }

    /// <summary>
    /// The clip for a hand's active <see cref="Doing"/> action via <see cref="HeldTimeline.ClipAt"/> (so strike marks
    /// stay locked to real <see cref="Strikes"/> contact under <c>action-time</c> scaling), its active non-combat work
    /// (such as a gun reload driven by <see cref="HeldHands"/>), its idle loop at rest, or null (weapon-led) for an
    /// action without a clip.
    /// </summary>
    internal ArmClipFrame? Frame(MotionClips? clips, Doing? doing, DoingView user)
    {
        if (clips is null) return null;
        if (doing is not null && HeldTimeline.TryPhaseTiming(doing, ActorHands.Right, out _, out _, out _)
            && doing.Of(ActorHands.Right).Attack is { } attack)
        {
            if (!clips.Actions.TryGetValue(attack.Name, out ArmClip? clip)) return null;
            return HeldTimeline.ClipAt(doing, ActorHands.Right, clip);
        }
        if (user.Current is { } action)
        {
            if (!clips.Actions.TryGetValue(action.Id, out ArmClip? clip)) return null;
            PhaseTiming timing = HeldMotionCatalog.Timing(action);
            return clip.At(new(timing.Windup * user.Scale, timing.Commit * user.Scale, timing.Recovery * user.Scale), user.Elapsed);
        }
        return new(clips.Idle.Clip, (float)(idle / clips.Idle.Seconds % 1));
    }

    /// <summary>Whether an action plays a clip on these clips (its motion is then not tweened).</summary>
    internal static bool Plays(MotionClips? clips, ActionDefinition action) => clips?.Actions.ContainsKey(action.Id) ?? false;
}

// Authored: missing constructor values, nulls in non-nullable fields and unknown members are errors, not defaults.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, Converters = [typeof(Vector3Json)],
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(ArmClipCatalog))]
internal sealed partial class ArmClipJson : JsonSerializerContext;
