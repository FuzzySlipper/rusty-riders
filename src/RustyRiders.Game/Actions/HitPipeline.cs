using System.Numerics;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Actors;

namespace RustyRiders.Game.Actions;

/// <summary>Outcome of one actor-vs-actor hit resolved through <see cref="HitPipeline"/>.</summary>
internal readonly record struct HitOutcome(
    ActorId Attacker,
    ActorId Target,
    ActionDefinition Action,
    ulong Deed,
    int Damage,
    bool Defeated,
    bool TurnedAside,
    string TargetName,
    Vector3 Point,
    HitDoes Does,
    Vector3 Push);

/// <summary>
/// Rift Riders' nine-step hit resolution built over <see cref="HitSteps{TOf}"/>:
/// outgoing/incoming <see cref="DamageContribution"/> guards, multi-packet stat- and power-scaled typed damage,
/// per-kind resistances, <see cref="ActorEffects.Absorb"/> wards, defeating retain guards, <see cref="Harm"/> (step 7,
/// owned by <see cref="Strikes"/>), action/hit effects (step 8), and force-against-weight push/flinch/stagger (step 9).
/// </summary>
internal sealed class HitPipeline
{
    internal const string TurnedAsideWhy = "turned aside";

    private readonly LevelRoster actors;
    private readonly MechanicsDefinition mechanics;
    private readonly Func<string, ActionDefinition?> actionOf;
    private readonly Func<ulong, Vector3?> originOf;
    private readonly Action<HitOutcome> onHit;
    private readonly List<ActiveContribution> scratch = [];
    private readonly List<(string Kind, float Amount)> packets = [];

    internal HitPipeline(
        LevelRoster actors,
        MechanicsDefinition mechanics,
        Func<string, ActionDefinition?> actionOf,
        Func<ulong, Vector3?> originOf,
        Action<HitOutcome> onHit)
    {
        this.actors = actors;
        this.mechanics = mechanics;
        this.actionOf = actionOf;
        this.originOf = originOf;
        this.onHit = onHit;

        Steps = new HitSteps<BlowAt>
        {
            Allows = MayHit,
            Strength = ScaleStrength,
            Armour = ApplyArmourAndWards,
            // Step 7 (Harm) stays null so Strikes executes Harm.Hurt directly.
            Stays = ApplyEffects,
            Push = FinishHit,
        };
    }

    internal HitSteps<BlowAt> Steps { get; }

    // Step 1: outgoing/incoming ContributionStage.Hit prevent guards stop the hit before guards tire or effects land.
    private void MayHit(ref Impact<BlowAt> hit)
    {
        packets.Clear();
        if (actionOf(hit.Of.With.Name) is not { } action) return;
        if (!actors.TryGetRider(hit.Of.Met, out RiderActor target)) return;
        actors.TryGetRider(hit.Of.By, out RiderActor? attacker);

        for (int i = 0; i < action.Damage.Length; i++)
        {
            CollectContributions(attacker, target, ContributionStage.Hit, action.Damage[i].Kind);
            for (int c = 0; c < scratch.Count; c++)
            {
                if (!scratch[c].Contribution.Prevent) continue;
                hit.Spare(TurnedAsideWhy);
                Vector3 at = actors.Roster.StandingOf(hit.Of.Met).Middle;
                onHit(new HitOutcome(hit.Of.By, hit.Of.Met, action, hit.Of.With.Deed, 0, false, true, target.Name, at, HitDoes.Nothing, Vector3.Zero));
                return;
            }
        }
    }

    // Step 4: compute each typed damage packet scaled by attacker's attributes, power stat, blast/penetration Force, and Damage contributions.
    private void ScaleStrength(ref Impact<BlowAt> hit)
    {
        packets.Clear();
        if (actionOf(hit.Of.With.Name) is not { } action) return;
        if (!actors.TryGetRider(hit.Of.Met, out RiderActor target)) return;
        actors.TryGetRider(hit.Of.By, out RiderActor? attacker);

        float force = Math.Clamp(hit.Of.With.Force, 0f, 1f);
        double total = 0d;
        for (int i = 0; i < action.Damage.Length; i++)
        {
            DamageDefinition packet = action.Damage[i];
            float amount = packet.Amount;
            if (attacker is not null)
            {
                for (int s = 0; s < packet.Scaling.Length; s++)
                    amount += (float)attacker.Stats.Stat(packet.Scaling[s].Stat).Value * packet.Scaling[s].PerPoint;
                if (packet.Power is { } power)
                    amount *= (float)attacker.Stats.Stat(power).Value;
            }
            amount *= force;
            CollectContributions(attacker, target, ContributionStage.Damage, packet.Kind);
            for (int c = 0; c < scratch.Count; c++)
                amount = scratch[c].Contribution.Change(amount);

            packets.Add((packet.Kind, amount));
            total += amount;
        }
        hit.Harm = total;
    }

    // Step 6: per-kind resistances, Applying contributions, ward absorption (ActorEffects.Absorb), and Defeating retain guards.
    private void ApplyArmourAndWards(ref Impact<BlowAt> hit)
    {
        if (actionOf(hit.Of.With.Name) is not { } action) return;
        if (!actors.TryGetRider(hit.Of.Met, out RiderActor target)) return;
        actors.TryGetRider(hit.Of.By, out RiderActor? attacker);

        // A fully guarded or turned-aside blow spends no wards and takes no health.
        if (hit.Turned >= 1f)
        {
            hit.Harm = 0d;
            return;
        }

        double keepFactor = 1.0 - hit.Turned;
        int targetHealth = target.Stats.Health.ValueInt;
        int totalPostWard = 0;
        ActiveContribution? saving = null;

        for (int i = 0; i < packets.Count; i++)
        {
            (string kind, float raw) = packets[i];
            int roundedRaw = (int)Math.Round(raw, MidpointRounding.AwayFromZero);
            float applying = target.Stats.Resist(new DamagePacket(roundedRaw, kind));
            CollectContributions(attacker, target, ContributionStage.Applying, kind);
            for (int c = 0; c < scratch.Count; c++)
                applying = scratch[c].Contribution.Change(applying);

            // Apply partial guard reduction before wards absorb from what actually gets through.
            int afterGuard = (int)Math.Round(applying * keepFactor, MidpointRounding.AwayFromZero);
            if (afterGuard <= 0) continue;

            int postWard = target.Stats.Effects.Absorb(kind, afterGuard);
            if (postWard <= 0) continue;

            totalPostWard += postWard;
            CollectContributions(attacker, target, ContributionStage.Defeating, kind);
            for (int c = 0; c < scratch.Count; c++)
                if (saving is null || scratch[c].Contribution.Retain > saving.Contribution.Retain)
                    saving = scratch[c];
        }

        int totalLanded = Math.Clamp(totalPostWard, 0, targetHealth);
        if (totalLanded > 0 && totalLanded >= targetHealth && saving is { Contribution.Retain: > 0 })
        {
            saving.Spend?.Invoke();
            totalLanded = Math.Max(0, targetHealth - saving.Contribution.Retain);
        }

        // UntilHarm multiplies hit.Harm by (1 - hit.Turned) immediately after Armour; pre-divide when partially guarded so
        // Step 7 (Harm.Hurt) receives the exact post-ward, post-defeating integer health loss.
        if (totalLanded <= 0)
        {
            hit.Harm = 0d;
        }
        else if (hit.Turned <= 0f)
        {
            hit.Harm = totalLanded;
        }
        else
        {
            double pre = totalLanded / keepFactor;
            if (pre * keepFactor < totalLanded) pre = Math.BitIncrement(pre);
            hit.Harm = pre;
        }
    }

    // Step 8: apply action.Effects and attacker's HitEffects to surviving targets when the hit was not fully turned aside.
    private void ApplyEffects(ref Impact<BlowAt> hit)
    {
        if (hit.Turned >= 1f || hit.Fells) return;
        if (actionOf(hit.Of.With.Name) is not { } action) return;
        if (!actors.TryGetRider(hit.Of.Met, out RiderActor target) || target.Stats.Health.ValueInt <= 0) return;

        ActorId? by = hit.Of.By == ActorId.Nobody ? null : hit.Of.By;
        Vector3 origin = originOf(hit.Of.With.Deed)
            ?? (by is ActorId attackerId && actors.Roster.PresenceOf(attackerId) != Presence.Away
                ? actors.Roster.StandingOf(attackerId).Middle
                : actors.Roster.StandingOf(hit.Of.Met).Middle - hit.Way);

        for (int i = 0; i < action.Effects.Length; i++)
            target.Stats.Effects.Apply(mechanics.Effect(action.Effects[i])!, $"action.{action.Id}", origin, by);

        if (action.Damage.Length > 0 && by is ActorId sourceId && actors.TryGetRider(sourceId, out RiderActor attacker))
        {
            foreach (string effectId in attacker.HitEffects)
                target.Stats.Effects.Apply(mechanics.Effect(effectId)!, $"held.{effectId}", origin, by);
        }
    }

    // Step 9: report the finalized hit outcome (damage, defeat, guard/aside, push, flinch/stagger) for presentation and HUD.
    private void FinishHit(ref Impact<BlowAt> hit)
    {
        if (actionOf(hit.Of.With.Name) is not { } action) return;
        if (!actors.TryGetRider(hit.Of.Met, out RiderActor target)) return;

        Vector3 at = actors.Roster.PresenceOf(hit.Of.Met) != Presence.Away
            ? actors.Roster.StandingOf(hit.Of.Met).Middle
            : Vector3.Zero;
        int damage = (int)Math.Round(hit.Lost, MidpointRounding.AwayFromZero);
        onHit(new HitOutcome(hit.Of.By, hit.Of.Met, action, hit.Of.With.Deed, damage, hit.Fells,
            hit.Turned >= 1f, target.Name, at, hit.Does, hit.Moves));
    }

    private void CollectContributions(RiderActor? attacker, RiderActor target, ContributionStage stage, string kind)
    {
        scratch.Clear();
        if (attacker is not null)
        {
            foreach (ActiveContribution c in attacker.Contributions)
                if (c.Contribution.Applies(stage, ContributionSide.Outgoing, kind)) scratch.Add(c);
        }
        foreach (ActiveContribution c in target.Contributions)
            if (c.Contribution.Applies(stage, ContributionSide.Incoming, kind)) scratch.Add(c);
    }
}
