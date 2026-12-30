using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Mechanics;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Actors;
using RustyWorlds.Noticing;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Enemies;

/// <summary>Why an enemy is in the scene: waiting in a room, chasing through the entry portal, or wandering peacefully in a test range.</summary>
internal enum EnemyRole { Resident, Chaser, Wanderer }

/// <summary>
/// One enemy's live state: its <see cref="ActorId"/>, <see cref="Doing"/> and <see cref="EnemyMind"/> (<see cref="IMind"/>)
/// in the active <see cref="Actors.LevelRoster"/>, its kind and stats, its physical capsule stepped by the Engine character
/// controller, its <see cref="RustyWorlds.Noticing.Awareness"/> state, and its RustyWorlds walking/pursuit state.
/// </summary>
internal sealed class Enemy : INamed
{
    private readonly Vector3 half;
    private readonly Track health;
    private readonly Stat pace;
    private readonly Stat actionTime;

    /// <summary>Pursuit memory owned by this enemy and advanced in place by <see cref="Pursuit.Step"/>.</summary>
    internal PursuitMemory Pursuit;

    internal Enemy(ActorId actorId, EnemyKind kind, MechanicsDefinition mechanics, Vector3 feet, EnemyRole role, BodySize body, Doing doing, EnemyMind mind)
    {
        ActorId = actorId;
        WatcherId = $"enemy-{actorId.Value}";
        Kind = kind;
        Role = role;
        Body = body;
        Doing = doing;
        Mind = mind;
        half = new Vector3(kind.Look.Size[0] / 2f, kind.Look.Size[1] / 2f, kind.Look.Size[2] / 2f);
        Centre = feet + Vector3.UnitY * half.Y;
        Awareness = role == EnemyRole.Chaser ? Awareness.Knows : Awareness.Unaware;
        AwarenessShare = role == EnemyRole.Chaser ? 1f : 0f;
        Stats = new ActorStats(mechanics, kind.Stats, null);
        health = Stats.Health;
        pace = Stats.Stat(ActorStats.PaceStat);
        actionTime = Stats.Stat(ActorStats.ActionTimeStat);
    }

    internal EnemyKind Kind { get; }
    internal EnemyRole Role { get; }
    internal BodySize Body { get; }
    /// <summary>Stable watcher/holder identifier used inside <see cref="Noticing"/> and <see cref="Knowledge"/>.</summary>
    internal string WatcherId { get; }
    /// <summary>The single authoritative <see cref="RustyWorlds.Actors.Doing"/> component registered on this enemy's roster actor.</summary>
    internal Doing Doing { get; }
    /// <summary>The <see cref="IMind"/> component owning this enemy's <see cref="Chooser{T}"/> and optional <see cref="Courage"/>.</summary>
    internal EnemyMind Mind { get; }
    /// <summary>The capsule's centre, as the character controller moves it.</summary>
    internal Vector3 Centre { get; set; }
    internal CharacterMotion Motion { get; set; }
    internal ulong Sequence { get; set; }
    /// <summary>The way it faces, as a walker yaw (0 faces -Z, positive turns right).</summary>
    internal float Yaw { get; set; }
    /// <summary>Current perception state from <see cref="Noticing"/> (always <see cref="Awareness.Knows"/> for chase-wave chasers, <see cref="Awareness.Unaware"/> for passive wanderers).</summary>
    internal Awareness Awareness { get; set; }
    /// <summary>Progress toward knowing the player (0..1) projected from <see cref="Aware.Share"/>.</summary>
    internal float AwarenessShare { get; set; }
    /// <summary>Last seen or heard disturbance spot from <see cref="Aware.Where"/> while uneasy or searching.</summary>
    internal Vector3? InvestigateAt { get; set; }
    /// <summary>Plain-text reason from <see cref="Aware.Why"/> explaining what alerted this resident.</summary>
    internal string? AwarenessWhy { get; set; }
    /// <summary>Whether the resident's last <see cref="Noticing"/> look actively saw the player.</summary>
    internal bool CurrentlySeenInNoticing { get; set; }
    /// <summary>Whether this enemy has entered full hostile combat awareness (<see cref="Awareness.Knows"/>).</summary>
    internal bool Aware => Role == EnemyRole.Chaser || Awareness == Awareness.Knows;
    /// <summary>The last step target from <see cref="Wayfinder"/>, for inspection.</summary>
    internal Vector3? Waypoint { get; set; }
    /// <summary>A range wanderer's current destination inside its wander area.</summary>
    internal Vector3? WanderGoal { get; set; }
    internal float PauseLeft { get; set; }
    /// <summary>How its last route query ended, for inspection.</summary>
    internal NavigationPathOutcome Route { get; set; }
    /// <summary>The kind of step <see cref="Wayfinder"/> last gave, for inspection.</summary>
    internal WalkKind WalkKind { get; set; }
    /// <summary>The melee turn last assigned by <see cref="MeleeCircle"/>, if any.</summary>
    internal MeleeTurnKind? MeleeTurn { get; set; }
    /// <summary>Set once by <see cref="IHarmRules.FateChanged"/> when the enemy dies.</summary>
    internal bool Dead { get; set; }
    /// <summary>World seconds left of the flinch after it was hurt (its hit clip plays meanwhile).</summary>
    internal float HurtFor { get; set; }
    /// <summary>Whether this enemy already reported fleeing to nearby allies' <see cref="Courage"/>.</summary>
    internal bool ReportedFlee { get; set; }
    /// <summary>Pending movement step chosen by <see cref="EnemyDirector.StepDecisions"/> to apply after <see cref="Strikes.Step"/>.</summary>
    internal WalkStep PendingWalk { get; set; }
    internal float PendingPaceScale { get; set; }
    internal bool HasPendingWalk { get; set; }

    internal Vector3 Feet => Centre - Vector3.UnitY * half.Y;
    internal Vector3 Eye => Feet + Vector3.UnitY * (half.Y * 1.7f);
    internal int Health => health.ValueInt;
    internal float MaxHealth => MathF.Max(1f, (float)health.MaximumValue);
    internal float WoundsRatio => Math.Clamp(1f - (float)(health.Current / health.MaximumValue), 0f, 1f);
    internal float Pace => (float)pace.Value;
    internal float ActionTime => (float)actionTime.Value;

    /// <summary>Places this enemy's physical body at a spot (e.g. after <c>jump.bring</c> or <c>jump.put</c>).</summary>
    internal void PlaceAt(Vector3 feet, float yaw)
    {
        Centre = feet + Vector3.UnitY * half.Y;
        Yaw = yaw;
        Motion = default;
        Waypoint = null;
    }

    public string Name => Kind.Name;
    internal ActorStats Stats { get; }
    internal ActorId ActorId { get; }
    internal ulong Entity => ActorId.Value;
    internal bool Alive => !Dead && health.ValueInt > 0;
    internal Transform Transform => new(Centre + Vector3.UnitY * Doing.Rise, Quaternion.CreateFromAxisAngle(Vector3.UnitY, -Yaw), half * 2);
}
