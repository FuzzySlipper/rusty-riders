using RustyRiders.Game.Actions;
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
/// exposes its role, display name, shared <see cref="ActorStats"/>, <see cref="Doing"/>, hit-response
/// <see cref="Reels"/>, optional <see cref="Guard"/> state, and typed enemy or dummy owner when present.
/// </summary>
internal sealed class RiderActor(
    RiderRole role,
    string name,
    ActorStats stats,
    Doing doing,
    ReelValues reels,
    Enemy? enemy = null,
    TrainingDummy? dummy = null,
    GuardConfig? guardConfig = null)
{
    internal static readonly ReelValues PlayerReels = new()
    {
        Weight = 1f,
        Lightest = 0.4f,
        StandsFrom = 3f,
        FlinchStops = true,
        FlinchesAgain = 1f,
        Flinches = 0.3f,
        Staggers = 0.9f,
        Pushed = 0.15f,
    };

    internal static readonly ReelValues DummyReels = new()
    {
        Weight = 1.5f,
        Lightest = 0.4f,
        StandsFrom = 3f,
        FlinchStops = true,
        FlinchesAgain = 0.5f,
        Flinches = 0.25f,
        Staggers = 0.7f,
        Pushed = 0.15f,
    };

    internal RiderRole Role { get; } = role;
    internal string Name { get; } = name;
    internal ActorStats Stats { get; } = stats;
    internal Doing Doing { get; } = doing;
    internal ReelValues Reels { get; } = reels;
    internal Enemy? Enemy { get; } = enemy;
    internal TrainingDummy? Dummy { get; } = dummy;
    internal GuardConfig? GuardConfig { get; set; } = guardConfig;
    internal float GuardBreath { get; set; } = guardConfig?.Breath ?? 100f;
    internal float GuardMaxBreath => GuardConfig?.Breath ?? 100f;

    /// <summary>Hit contributions currently active on this actor (effects and worn gear).</summary>
    internal IEnumerable<ActiveContribution> Contributions => Stats.Effects.HitContributions;

    /// <summary>Extra effects applied on damaging hits (reserved for weapon/item hit enchantments).</summary>
    internal IEnumerable<string> HitEffects => [];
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
