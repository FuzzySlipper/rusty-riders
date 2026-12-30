using RustyRiders.Game.Actions;
using RustyWorlds.Actors;

namespace RustyRiders.Game.Enemies;

/// <summary>Zero-allocation live query bridge read by <see cref="TacticChoice"/> weights during <see cref="Chooser{T}.Look"/>.</summary>
internal interface ITacticContext
{
    ActionRefusal ActionReady(string actionId);
    bool HasTurnFor(string actionId);
}

/// <summary>
/// What an enemy goes by when its <see cref="Chooser{T}"/> weighs its authored tactics: only facts it knows and observes
/// (distance to known target, line of sight, player's visible guard/windup, turn state, heart state, and blast threat).
/// Plain readonly struct so weighing allocates zero bytes.
/// </summary>
internal readonly record struct TacticsSituation(
    bool TargetAlive,
    bool SeesTarget,
    bool HasLineOfSight,
    float Distance,
    float AttackRange,
    float KeepAway,
    float TargetHealthRatio,
    bool TargetGuarding,
    bool TargetAttacking,
    bool Cornered,
    bool HasTurn,
    Heart Heart,
    bool BlastThreat,
    bool CanGuard,
    ITacticContext Context);

/// <summary>One authored <see cref="Choice{T}"/> on an enemy kind's <see cref="Chooser{T}"/> list.</summary>
internal sealed record TacticChoice(EnemyTactic Definition, Weighs<TacticsSituation> Weighs)
    : Choice<TacticsSituation>(Definition.Name, Weighs);

/// <summary>
/// Compiles each <see cref="EnemyKind"/>'s authored <see cref="EnemyTactic"/> list into reusable zero-allocation
/// <see cref="TacticChoice"/> lists with plain-text refusal and worth reasons.
/// </summary>
internal static class EnemyTactics
{
    private static readonly Worth NoTarget = Worth.Cannot("no target");
    private static readonly Worth NoLine = Worth.Cannot("no clear line");
    private static readonly Worth TooFar = Worth.Cannot("too far");
    private static readonly Worth TooClose = Worth.Cannot("too close");
    private static readonly Worth CoolingDown = Worth.Cannot("cooling down");
    private static readonly Worth ShortOfResource = Worth.Cannot("short of resource");
    private static readonly Worth Busy = Worth.Cannot("busy");
    private static readonly Worth NotTheirTurn = Worth.Cannot("not their turn");
    private static readonly Worth LostHeart = Worth.Cannot("lost heart");
    private static readonly Worth Cornered = Worth.Cannot("cornered");
    private static readonly Worth SafeDistance = Worth.Cannot("safe distance");
    private static readonly Worth HasTheTurn = Worth.Cannot("has the turn");
    private static readonly Worth AlreadyClose = Worth.Cannot("already close");
    private static readonly Worth InFiringRange = Worth.Cannot("in firing range");
    private static readonly Worth CannotGuard = Worth.Cannot("cannot guard");
    private static readonly Worth StillSteady = Worth.Cannot("still steady");

    /// <summary>Passive choice list for unalerted <see cref="EnemyRole.Wanderer"/> range targets.</summary>
    internal static TacticChoice[] WanderList { get; } =
    [
        new TacticChoice(
            new EnemyTactic("wander", TacticKind.Hold, 10f),
            static (in TacticsSituation _) => Worth.Of(10f, "wandering peacefully")),
    ];

    /// <summary>Compiles <paramref name="kind"/>'s authored (or default) tactics into a shared <see cref="TacticChoice"/> array.</summary>
    internal static TacticChoice[] Compile(EnemyKind kind)
    {
        EnemyTactic[] authored = kind.EffectiveTactics;
        bool needsReactiveGuard = kind.Guard is not null && !authored.Any(t => t.Kind == TacticKind.Guard);
        TacticChoice[] compiled = new TacticChoice[authored.Length + (needsReactiveGuard ? 1 : 0)];
        for (int i = 0; i < authored.Length; i++)
        {
            EnemyTactic tactic = authored[i];
            compiled[i] = new TacticChoice(tactic, BuildWeigher(tactic)) { AtLeast = tactic.AtLeast };
        }
        if (needsReactiveGuard)
        {
            EnemyTactic reactiveGuard = new(
                "guard",
                TacticKind.Guard,
                BaseWorth: 20f,
                MaxRange: MathF.Max(kind.AttackRange + 2f, 5f),
                TargetAttackingBonus: 140f,
                AtLeast: 0.2f);
            compiled[authored.Length] = new TacticChoice(reactiveGuard, BuildWeigher(reactiveGuard)) { AtLeast = reactiveGuard.AtLeast };
        }
        return compiled;
    }

    private static Weighs<TacticsSituation> BuildWeigher(EnemyTactic tactic) => tactic.Kind switch
    {
        TacticKind.Attack => (in TacticsSituation s) => WeighAttack(tactic, in s),
        TacticKind.KeepAway => (in TacticsSituation s) => WeighKeepAway(tactic, in s),
        TacticKind.Flank => (in TacticsSituation s) => WeighFlank(tactic, in s),
        TacticKind.Hold => (in TacticsSituation s) => WeighHold(tactic, in s),
        TacticKind.Chase => (in TacticsSituation s) => WeighChase(tactic, in s),
        TacticKind.Guard => (in TacticsSituation s) => WeighGuard(tactic, in s),
        TacticKind.Flee => (in TacticsSituation s) => WeighFlee(tactic, in s),
        _ => static (in TacticsSituation _) => Worth.Cannot("unknown tactic"),
    };

    private static Worth WeighAttack(EnemyTactic tactic, in TacticsSituation s)
    {
        if (!s.TargetAlive) return NoTarget;
        if (s.Heart == Heart.Broken && !s.Cornered) return LostHeart;
        if (tactic.RequiresLineOfSight && !s.HasLineOfSight) return NoLine;
        if (tactic.MaxRange > 0f && s.Distance > tactic.MaxRange) return TooFar;
        if (tactic.MinRange > 0f && s.Distance < tactic.MinRange && !(tactic.WhenCornered && s.Cornered)) return TooClose;

        ActionRefusal readiness = s.Context.ActionReady(tactic.Action!);
        if (readiness != ActionRefusal.None)
        {
            return readiness switch
            {
                ActionRefusal.Cooldown => CoolingDown,
                ActionRefusal.Cost => ShortOfResource,
                _ => Busy,
            };
        }

        if (tactic.RequiresTurn && !s.Context.HasTurnFor(tactic.Action!)) return NotTheirTurn;

        Worth worth;
        if (s.KeepAway > 0f && s.Distance < s.KeepAway)
        {
            worth = s.Cornered && tactic.WhenCornered
                ? Worth.Of(tactic.BaseWorth, "cornered shot")
                : Worth.Of(tactic.BaseWorth * 0.25f, "in reach").And(-tactic.BaseWorth * 0.1f, "wants distance first");
        }
        else
        {
            worth = Worth.Of(tactic.BaseWorth, "in reach");
        }

        if (s.TargetGuarding && tactic.TargetGuardingBonus != 0f)
            worth = worth.And(tactic.TargetGuardingBonus, "target holds guard");
        if (s.TargetAttacking && tactic.TargetAttackingBonus != 0f)
            worth = worth.And(tactic.TargetAttackingBonus, "target is striking");
        if (s.TargetHealthRatio < 0.5f && tactic.TargetHurtBonus != 0f)
            worth = worth.And(tactic.TargetHurtBonus, "target is hurt");
        if (tactic.CloseBonus != 0f && tactic.MaxRange > 0f && s.Distance <= tactic.MaxRange * 0.72f)
            worth = worth.And(tactic.CloseBonus, "up close");
        if (s.Heart == Heart.Wavering)
            worth = worth.And(tactic.WaveringBonus != 0f ? tactic.WaveringBonus : -10f, "wavering");
        return worth;
    }

    private static Worth WeighKeepAway(EnemyTactic tactic, in TacticsSituation s)
    {
        if (!s.TargetAlive) return NoTarget;
        if (s.Heart == Heart.Broken) return LostHeart;
        if (s.Cornered) return Cornered;
        if (tactic.RequiresLineOfSight && !s.HasLineOfSight) return NoLine;
        float ceiling = tactic.MaxRange > 0f ? tactic.MaxRange : s.KeepAway;
        if (ceiling > 0f && s.Distance >= ceiling) return SafeDistance;

        Worth worth = Worth.Of(tactic.BaseWorth, "too close");
        if (tactic.CloseBonus != 0f && ceiling > 0f && s.Distance < ceiling * 0.65f)
            worth = worth.And(tactic.CloseBonus, "very close");
        if (s.Heart == Heart.Wavering && tactic.WaveringBonus != 0f)
            worth = worth.And(tactic.WaveringBonus, "wavering");
        if (s.BlastThreat && tactic.BlastThreatBonus != 0f)
            worth = worth.And(tactic.BlastThreatBonus, "blast nearby");
        return worth;
    }

    private static Worth WeighFlank(EnemyTactic tactic, in TacticsSituation s)
    {
        if (!s.TargetAlive) return NoTarget;
        if (s.Heart == Heart.Broken) return LostHeart;
        if (tactic.RequiresLineOfSight && !s.HasLineOfSight) return NoLine;
        if (tactic.MaxRange > 0f && s.Distance > tactic.MaxRange) return TooFar;
        if (tactic.MinRange > 0f && s.Distance < tactic.MinRange) return TooClose;
        if (tactic.WhenNoTurn && s.HasTurn && !s.TargetGuarding && !s.BlastThreat) return HasTheTurn;

        Worth worth = Worth.Of(tactic.BaseWorth, !s.HasTurn ? "circling for an opening" : "repositioning");
        if (s.TargetGuarding && tactic.TargetGuardingBonus != 0f)
            worth = worth.And(tactic.TargetGuardingBonus, "target holds guard");
        if (s.TargetAttacking && tactic.TargetAttackingBonus != 0f)
            worth = worth.And(tactic.TargetAttackingBonus, "target is striking");
        if (s.Heart == Heart.Wavering && tactic.WaveringBonus != 0f)
            worth = worth.And(tactic.WaveringBonus, "wavering");
        if (s.BlastThreat && tactic.BlastThreatBonus != 0f)
            worth = worth.And(tactic.BlastThreatBonus, "avoiding blast");
        return worth;
    }

    private static Worth WeighHold(EnemyTactic tactic, in TacticsSituation s)
    {
        if (!s.TargetAlive) return NoTarget;
        if (s.Heart == Heart.Broken) return LostHeart;
        if (tactic.RequiresLineOfSight && !s.HasLineOfSight) return NoLine;
        if (tactic.MaxRange > 0f && s.Distance > tactic.MaxRange) return TooFar;
        if (tactic.MinRange > 0f && s.Distance < tactic.MinRange) return TooClose;

        Worth worth = Worth.Of(tactic.BaseWorth, "holding firing range");
        if (s.Heart == Heart.Wavering && tactic.WaveringBonus != 0f)
            worth = worth.And(tactic.WaveringBonus, "wavering");
        return worth;
    }

    private static Worth WeighChase(EnemyTactic tactic, in TacticsSituation s)
    {
        if (!s.TargetAlive) return NoTarget;
        if (s.Heart == Heart.Broken) return LostHeart;
        if (s.KeepAway > 0f && s.HasLineOfSight && s.Distance < s.KeepAway) return TooClose;
        if (s.KeepAway > 0f && s.HasLineOfSight && s.Distance <= s.AttackRange) return InFiringRange;
        if (tactic.MinRange > 0f && s.HasLineOfSight && s.Distance < tactic.MinRange) return AlreadyClose;

        Worth worth = Worth.Of(tactic.BaseWorth, !s.HasLineOfSight ? "seeking clear line" : "closing in");
        if (s.Heart == Heart.Wavering)
            worth = worth.And(tactic.WaveringBonus != 0f ? tactic.WaveringBonus : -8f, "wavering");
        return worth;
    }

    private static Worth WeighGuard(EnemyTactic tactic, in TacticsSituation s)
    {
        if (!s.CanGuard) return CannotGuard;
        if (!s.TargetAlive) return NoTarget;
        if (s.Heart == Heart.Broken) return LostHeart;
        if (tactic.MaxRange > 0f && s.Distance > tactic.MaxRange) return TooFar;

        Worth worth = Worth.Of(tactic.BaseWorth, "raising guard");
        if (s.TargetAttacking && tactic.TargetAttackingBonus != 0f)
            worth = worth.And(tactic.TargetAttackingBonus, "incoming blow");
        if (s.Heart == Heart.Wavering && tactic.WaveringBonus != 0f)
            worth = worth.And(tactic.WaveringBonus, "wavering");
        return worth;
    }

    private static Worth WeighFlee(EnemyTactic tactic, in TacticsSituation s)
    {
        if (s.Heart != Heart.Broken) return StillSteady;
        return Worth.Of(MathF.Max(1f, tactic.BaseWorth + tactic.BrokenBonus), "heart broken");
    }
}
