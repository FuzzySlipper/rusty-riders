using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Mechanics;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Actors;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Enemies;

/// <summary>Why an enemy is in the scene: waiting in a room, chasing through the entry portal, or wandering peacefully in a test range.</summary>
internal enum EnemyRole { Resident, Chaser, Wanderer }

/// <summary>
/// One enemy's live state: its <see cref="ActorId"/> and shared <see cref="Doing"/> in the active
/// <see cref="Actors.LevelRoster"/>, its kind and stats, its physical capsule stepped by the Engine character
/// controller, the way it faces, whether it knows where the player is, and its RustyWorlds walking/pursuit state.
/// </summary>
internal sealed class Enemy : INamed
{
    private readonly Vector3 half;
    private readonly Track health;
    private readonly Stat pace;
    private readonly Stat actionTime;

    /// <summary>Pursuit memory owned by this enemy and advanced in place by <see cref="Pursuit.Step"/>.</summary>
    internal PursuitMemory Pursuit;

    internal Enemy(ActorId actorId, EnemyKind kind, MechanicsDefinition mechanics, Vector3 feet, EnemyRole role, BodySize body, Doing doing)
    {
        ActorId = actorId;
        Kind = kind;
        Role = role;
        Body = body;
        Doing = doing;
        half = new Vector3(kind.Look.Size[0] / 2f, kind.Look.Size[1] / 2f, kind.Look.Size[2] / 2f);
        Centre = feet + Vector3.UnitY * half.Y;
        Aware = role == EnemyRole.Chaser;
        Stats = new ActorStats(mechanics, kind.Stats, null);
        health = Stats.Health;
        pace = Stats.Stat(ActorStats.PaceStat);
        actionTime = Stats.Stat(ActorStats.ActionTimeStat);
    }

    internal EnemyKind Kind { get; }
    internal EnemyRole Role { get; }
    internal BodySize Body { get; }
    /// <summary>The single authoritative <see cref="RustyWorlds.Actors.Doing"/> component registered on this enemy's roster actor.</summary>
    internal Doing Doing { get; }
    /// <summary>The capsule's centre, as the character controller moves it.</summary>
    internal Vector3 Centre { get; set; }
    internal CharacterMotion Motion { get; set; }
    internal ulong Sequence { get; set; }
    /// <summary>The way it faces, as a walker yaw (0 faces -Z, positive turns right).</summary>
    internal float Yaw { get; set; }
    internal bool Aware { get; set; }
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
    /// <summary>Set by <see cref="IHarmRules.Hurt"/> and consumed by sensing so residents react to hits without polling health.</summary>
    internal bool HurtSinceSense { get; set; }
    /// <summary>Set once by <see cref="IHarmRules.FateChanged"/> when the enemy dies.</summary>
    internal bool Dead { get; set; }
    /// <summary>World seconds left of the flinch after it was hurt (its hit clip plays meanwhile).</summary>
    internal float HurtFor { get; set; }
    /// <summary>Pending movement step chosen by <see cref="EnemyDirector.StepDecisions"/> to apply after <see cref="Strikes.Step"/>.</summary>
    internal WalkStep PendingWalk { get; set; }
    internal float PendingPaceScale { get; set; }
    internal bool HasPendingWalk { get; set; }

    internal Vector3 Feet => Centre - Vector3.UnitY * half.Y;
    internal Vector3 Eye => Feet + Vector3.UnitY * (half.Y * 1.7f);
    internal int Health => health.ValueInt;
    internal float Pace => (float)pace.Value;
    internal float ActionTime => (float)actionTime.Value;

    public string Name => Kind.Name;
    internal ActorStats Stats { get; }
    internal ActorId ActorId { get; }
    internal ulong Entity => ActorId.Value;
    internal bool Alive => !Dead && health.ValueInt > 0;
    internal Transform Transform => new(Centre + Vector3.UnitY * Doing.Rise, Quaternion.CreateFromAxisAngle(Vector3.UnitY, -Yaw), half * 2);
}
