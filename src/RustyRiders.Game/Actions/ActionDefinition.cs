using System.Numerics;
using System.Text.Json.Serialization;
using Rusty.Engine;
using RustyRiders.Game.Content;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Actors;

namespace RustyRiders.Game.Actions;

/// <summary>Why an action was not started.</summary>
internal enum ActionRefusal { None, Busy, Cooldown, Cost }

/// <summary>How an action reaches what it affects, translated into <see cref="RustyWorlds.Actors.Strikes"/> and <see cref="Blasts"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeliveryKind>))]
internal enum DeliveryKind
{
    /// <summary>A melee blow within reach: crosshair-prioritised cleave for the player, or an authored <see cref="Lunge"/> for melee enemies.</summary>
    Melee,
    /// <summary>A high-velocity shot along the aim resolved through <see cref="Strikes"/> shots.</summary>
    Hitscan,
    /// <summary>A shot that travels along the aim at an authored speed through <see cref="Strikes"/> shots.</summary>
    Projectile,
    /// <summary>A wall-occluded area blast resolved through <see cref="Blasts"/>.</summary>
    Area,
    /// <summary>A self-targeted cast (reloads, self-buffs) on the shared <see cref="Strikes"/> clock.</summary>
    Self,
}

/// <summary>
/// One gameplay action used by the player's hands and by enemies alike: how it is delivered, what it costs, its
/// timing, the damage packets it deals (scaled by the user's stats) and the effects it puts on what it hits and on its
/// user. The labels name its windup and commit phases on the HUD. A reloading action (<see cref="Reloads"/>) refills
/// the hand's magazine when its cast leaves the hand. Its events are cues at other moments (a case ejected, a magazine
/// out and in). Its whole duration is what a player's use of it costs in world time.
/// </summary>
internal sealed record ActionDefinition(string Id, string Name, ActionDelivery Delivery, ActionCost Cost, ActionTiming Timing,
    DamageDefinition[] Damage, string[] Effects, string[] SelfEffects, string WindupLabel, string CommitLabel, bool Reloads = false,
    ActionEvent[]? Events = null)
{
    /// <summary>The action's events, in the order authored.</summary>
    internal ActionEvent[] Cues => Events ?? [];

    /// <summary>World seconds from start to ready, before the user's action-time scale.</summary>
    internal float Duration => Timing.Windup + Timing.Commit + Timing.Recovery;

    /// <summary>Whether this action executes as a <see cref="RustyWorlds.Actors.Cast"/> (cost paid on <see cref="IStrikeRules.LetsGo"/>).</summary>
    internal bool IsCast => Delivery.Cast is not null || Delivery.Kind is DeliveryKind.Self or DeliveryKind.Area;

    /// <summary>Whether this action can be readied and held until the player releases Attack (<see cref="ActionCast.Holds"/> &gt; 0).</summary>
    internal bool HoldsReady => Delivery.Cast is { Holds: > 0f };

    /// <summary>Whether this action is a channelled/kept-up cast (<see cref="ActionCast.Keeps"/>).</summary>
    internal bool IsChannel => Delivery.Cast?.Keeps is not null;
}

/// <param name="Range">Reach (melee), distance (hitscan, projectile), or how far along the aim an area is centred (0 is the user).</param>
/// <param name="Width">A melee blow's thickness/width or a projectile's diameter.</param>
/// <param name="Radius">An area blast's radius.</param>
/// <param name="Speed">A projectile's speed, metres per second.</param>
/// <param name="Most">How many bodies one melee cleave may strike (nearest / crosshair first).</param>
/// <param name="HalfArcDegrees">Half-arc of a melee cleave in degrees (0 derives from <paramref name="Width"/> and <paramref name="Range"/>).</param>
/// <param name="Way">Striker-local direction the struck body is pushed along ([right, up, forward]); null pushes straight ahead.</param>
/// <param name="Push">How far the blow pushes a weight-1 actor, in metres.</param>
/// <param name="Heavy">Whether the blow is heavy (staggers lighter targets through <see cref="HitSteps{TOf}"/>).</param>
/// <param name="Flat">For an area blast: whether strength stays flat across the radius instead of falling off with distance.</param>
/// <param name="Settles">Seconds before release that a shooter commits under <see cref="Pressure"/>.</param>
/// <param name="Cast">Optional authored cast behaviour (held-ready, channelled, or area-bursting spell/focus actions).</param>
internal sealed record ActionDelivery(
    DeliveryKind Kind,
    float Range = 0,
    float Width = 0,
    float Radius = 0,
    float Speed = 0,
    int Most = 1,
    float HalfArcDegrees = 0,
    float[]? Way = null,
    float Push = 0,
    bool Heavy = false,
    bool Flat = false,
    float Settles = 0.3f,
    ActionCast? Cast = null)
{
    /// <summary>Striker-local push direction, normalised.</summary>
    internal Vector3 LocalWay => Way is { Length: 3 } w && new Vector3(w[0], w[1], w[2]) is var v && v.LengthSquared() > 1e-6f
        ? Vector3.Normalize(v)
        : Vector3.UnitZ;

    /// <summary>Half-arc in radians for a non-lunge melee swing.</summary>
    internal float HalfArcRadians => HalfArcDegrees > 0f
        ? HalfArcDegrees * MathF.PI / 180f
        : MathF.Atan2(MathF.Max(0.1f, Width * 0.5f), MathF.Max(0.25f, Range));
}

/// <summary>Authored <see cref="RustyWorlds.Actors.Cast"/> settings for a spell, focus or self action.</summary>
internal sealed record ActionCast(
    CastTo To,
    bool Harms = true,
    float Holds = 0,
    float Release = 0.15f,
    bool HandsFree = false,
    bool FlinchBreaks = true,
    bool Slows = false,
    bool Bursts = false,
    float StaggersFrom = 0.35f,
    float Drops = 3f,
    ActionKeeping? Keeps = null);

/// <summary>Authored <see cref="Keeping"/> settings for a channelled/kept-up cast.</summary>
internal sealed record ActionKeeping(float Every, float Longest = 10f, float TurnsDegrees = 45f);

/// <summary>
/// What an action costs, spent once when accepted (or when a cast leaves the hand): track points (charge, ammunition)
/// and <see cref="Rounds"/> from the magazine of the weapon in the hand that uses it.
/// </summary>
internal sealed record ActionCost(Dictionary<string, int> Tracks, int Rounds = 0);

/// <summary>Seconds of windup before it lands, of commitment after, of recovery, and before it may be used again.</summary>
internal sealed record ActionTiming(float Windup, float Commit, float Recovery, float Cooldown);

/// <summary>
/// A damage packet: its kind, base amount, how much each point of a stat adds, and the stat (melee or spell power) the
/// sum is multiplied by, if any.
/// </summary>
internal sealed record DamageDefinition(string Kind, int Amount, StatScaling[] Scaling, string? Power = null);
internal sealed record StatScaling(string Stat, float PerPoint);

internal sealed record ActionCatalog(ActionDefinition[] Actions)
{
    internal const string Path = "actions/actions.json";

    internal static ActionCatalog Load(IEngineContext engine, MechanicsDefinition mechanics)
    {
        ActionCatalog catalog = Authored.Read(engine, Path, ActionJson.Default.ActionCatalog);
        string? repeated = catalog.Actions.GroupBy(a => a.Id).FirstOrDefault(g => g.Count() > 1)?.Key;
        Authored.Require(repeated is null, Path, "actions", $"id '{repeated}' appears more than once.");
        for (int i = 0; i < catalog.Actions.Length; i++) catalog.Actions[i].Validate($"actions[{i}]", mechanics);
        return catalog;
    }

    internal ActionDefinition? Action(string id) => Actions.FirstOrDefault(a => a.Id == id);

    /// <summary>Checks action ids authored elsewhere, naming the file and field of an unknown one.</summary>
    internal void Require(string path, string field, params string[] ids)
    {
        for (int i = 0; i < ids.Length; i++)
            Authored.Require(Action(ids[i]) is not null, path, $"{field}[{i}]", $"unknown action '{ids[i]}'; see content/{Path}.");
    }
}

internal static class ActionValidation
{
    internal static void Validate(this ActionDefinition a, string at, MechanicsDefinition mechanics)
    {
        string path = ActionCatalog.Path;
        Template.Plain(path, ($"{at}.name", a.Name), ($"{at}.windupLabel", a.WindupLabel), ($"{at}.commitLabel", a.CommitLabel));
        ActionDelivery d = a.Delivery;
        switch (d.Kind)
        {
            case DeliveryKind.Melee:
                Authored.Positive(path, $"{at}.delivery.range", d.Range);
                Authored.AtLeast(path, $"{at}.delivery.width", d.Width, 0);
                Authored.Require(d.Most >= 1, path, $"{at}.delivery.most", "must be at least 1.");
                Authored.Within(path, $"{at}.delivery.halfArcDegrees", d.HalfArcDegrees, 0, 180);
                break;
            case DeliveryKind.Hitscan:
                Authored.Positive(path, $"{at}.delivery.range", d.Range);
                break;
            case DeliveryKind.Projectile:
                Authored.Positive(path, $"{at}.delivery.range", d.Range);
                Authored.Positive(path, $"{at}.delivery.width", d.Width);
                Authored.Positive(path, $"{at}.delivery.speed", d.Speed);
                break;
            case DeliveryKind.Area:
                Authored.AtLeast(path, $"{at}.delivery.range", d.Range, 0);
                Authored.Positive(path, $"{at}.delivery.radius", d.Radius);
                break;
            case DeliveryKind.Self:
                Authored.Require(a.Damage.Length == 0 && a.Effects.Length == 0, path, at, "a self action deals no damage and puts no effect on a target; use selfEffects.");
                break;
        }
        if (d.Way is not null)
        {
            Authored.Point(path, $"{at}.delivery.way", d.Way);
            Authored.Require(new Vector3(d.Way[0], d.Way[1], d.Way[2]).LengthSquared() > 1e-6f, path, $"{at}.delivery.way", "must not be zero.");
        }
        Authored.AtLeast(path, $"{at}.delivery.push", d.Push, 0);
        Authored.AtLeast(path, $"{at}.delivery.settles", d.Settles, 0);
        if (d.Cast is { } cast)
        {
            Authored.AtLeast(path, $"{at}.delivery.cast.holds", cast.Holds, 0);
            Authored.Positive(path, $"{at}.delivery.cast.release", cast.Release);
            Authored.Within(path, $"{at}.delivery.cast.staggersFrom", cast.StaggersFrom, 0, 1);
            Authored.AtLeast(path, $"{at}.delivery.cast.drops", cast.Drops, 0);
            if (cast.Keeps is { } keeps)
            {
                Authored.Positive(path, $"{at}.delivery.cast.keeps.every", keeps.Every);
                Authored.Positive(path, $"{at}.delivery.cast.keeps.longest", keeps.Longest);
                Authored.AtLeast(path, $"{at}.delivery.cast.keeps.turnsDegrees", keeps.TurnsDegrees, 0);
            }
        }
        Authored.Require(!a.Reloads || d.Kind == DeliveryKind.Self, path, $"{at}.reloads", "a reload is a self action.");
        Authored.AtLeast(path, $"{at}.timing.windup", a.Timing.Windup, 0);
        Authored.Positive(path, $"{at}.timing.commit", a.Timing.Commit);
        Authored.AtLeast(path, $"{at}.timing.recovery", a.Timing.Recovery, 0);
        Authored.AtLeast(path, $"{at}.timing.cooldown", a.Timing.Cooldown, 0);
        foreach (var (track, amount) in a.Cost.Tracks)
        {
            Authored.Require(mechanics.Tracks.Any(t => t.Id == track), path, $"{at}.cost.tracks.{track}", "is not a track.");
            Authored.AtLeast(path, $"{at}.cost.tracks.{track}", amount, 1);
        }
        Authored.Require(a.Cost.Rounds >= 0, path, $"{at}.cost.rounds", "must not be negative.");
        for (int i = 0; i < a.Damage.Length; i++)
        {
            Authored.Require(mechanics.DamageKind(a.Damage[i].Kind) is not null, path, $"{at}.damage[{i}].kind", $"unknown damage kind '{a.Damage[i].Kind}'.");
            Authored.AtLeast(path, $"{at}.damage[{i}].amount", a.Damage[i].Amount, 0);
            for (int s = 0; s < a.Damage[i].Scaling.Length; s++)
            {
                Authored.Require(mechanics.HasStat(a.Damage[i].Scaling[s].Stat), path, $"{at}.damage[{i}].scaling[{s}].stat",
                    $"'{a.Damage[i].Scaling[s].Stat}' is not a stat.");
                Authored.Finite(path, $"{at}.damage[{i}].scaling[{s}].perPoint", a.Damage[i].Scaling[s].PerPoint);
            }
            if (a.Damage[i].Power is { } power)
                Authored.Require(mechanics.HasStat(power), path, $"{at}.damage[{i}].power", $"'{power}' is not a stat.");
        }
        for (int i = 0; i < a.Cues.Length; i++) a.Cues[i].Validate(path, $"{at}.events[{i}]");
        mechanics.RequireEffects(path, $"{at}.effects", a.Effects);
        mechanics.RequireEffects(path, $"{at}.selfEffects", a.SelfEffects);
    }
}

// Authored: missing constructor values, nulls in non-nullable fields and unknown members are errors, not defaults.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(ActionCatalog))]
internal sealed partial class ActionJson : JsonSerializerContext;
