using RustyRiders.Game.Combat;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Actors;

namespace RustyRiders.Game.Actors;

/// <summary>What role an actor fills inside the current scene's <see cref="LevelRoster"/>.</summary>
internal enum RiderRole
{
    Player,
    Enemy,
    Dummy,
}

/// <summary>
/// Product part attached to every <see cref="Rusty.Engine.Entities.Actor"/> in <see cref="LevelRoster"/>:
/// exposes its role, shared <see cref="ActorStats"/>, and typed enemy or dummy owner when present.
/// </summary>
internal sealed class RiderActor(RiderRole role, ActorStats stats, Enemy? enemy = null, TrainingDummy? dummy = null)
{
    internal RiderRole Role { get; } = role;
    internal ActorStats Stats { get; } = stats;
    internal Enemy? Enemy { get; } = enemy;
    internal TrainingDummy? Dummy { get; } = dummy;
}

/// <summary>Plain per-level ledger record of kept actor state (never persisted across rift travel).</summary>
internal sealed record RiderKept(double? Health = null);

/// <summary>Plain per-level ledger notes record.</summary>
internal sealed record RiderNotes;

/// <summary>Routes health-track damage and healing through the active <see cref="Harm"/> owner.</summary>
internal interface IHealthHarm
{
    double Hurt(ActorId target, double amount, string cause, ActorId? by);
    double Heal(ActorId target, double amount, string cause, ActorId? by);
}
