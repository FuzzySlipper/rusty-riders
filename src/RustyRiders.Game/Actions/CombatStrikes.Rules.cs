using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Entities;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Levels.Voxels;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Range;
using RustyWorlds.Actors;
using RustyWorlds.Between;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Actions;

/// <summary>
/// <see cref="IStrikeRules"/> and <see cref="IBlastRules"/> implementations for <see cref="CombatStrikes"/>:
/// translates <see cref="ActionDefinition"/> + <see cref="EnemyKind"/> into <see cref="Attack"/> / <see cref="Lunge"/> /
/// <see cref="Cast"/> / <see cref="Charge"/>, wires <see cref="HitSteps{TOf}"/>, <see cref="Guard"/>,
/// <see cref="Pressure"/>, and range <see cref="PhysicsProps"/> <see cref="Breakable"/> reactions.
/// </summary>
internal sealed partial class CombatStrikes
{
    public HitSteps<BlowAt>? Steps => pipeline.Steps;

    public Attack? AttackOf(ActorId who, Actor actor, string deed, out string? refusal)
    {
        refusal = null;
        if (actions.Action(deed) is not { } definition) return null;
        if (!actor.TryGet(out RiderActor? rider))
        {
            refusal = "missing actor";
            return null;
        }
        if (Cooldown(who, definition.Id) > 0f)
        {
            refusal = "cooldown";
            return null;
        }
        if (who == actors.Player && definition.Cost.Rounds > 0 && pendingPlayerWeaponId is not null
            && getPlayerRounds is not null && getPlayerRounds(pendingPlayerWeaponId) < definition.Cost.Rounds)
        {
            refusal = "empty";
            return null;
        }
        foreach ((string track, int amount) in definition.Cost.Tracks)
        {
            if (rider.Stats.Track(track).ValueInt < amount)
            {
                refusal = $"short:{track}";
                return null;
            }
        }

        float scale = MathF.Max(0.25f, (float)rider.Stats.Stat(ActorStats.ActionTimeStat).Value);
        return BuildAttack(rider, definition, scale);
    }

    public void Began(ActorId who, Actor actor, Attack attack)
    {
        if (actions.Action(attack.Name) is not { } definition || !actor.TryGet(out RiderActor? rider)) return;
        float scale = MathF.Max(0.25f, (float)rider.Stats.Stat(ActorStats.ActionTimeStat).Value);
        if (definition.Timing.Cooldown > 0f)
            cooldowns[(who, definition.Id)] = definition.Timing.Cooldown;

        // Non-cast attacks spend their cost up front; casts spend in LetsGo so interrupted casts keep their charge.
        if (!definition.IsCast)
        {
            foreach ((string track, int amount) in definition.Cost.Tracks)
                rider.Stats.Track(track).Spend(amount);
            if (who == actors.Player && definition.Cost.Rounds > 0 && pendingPlayerWeaponId is not null)
                spendPlayerRounds?.Invoke(pendingPlayerWeaponId);
        }

        Vector3 aim = who == actors.Player
            ? pendingPlayerAim
            : actors.Roster.PresenceOf(who) != Presence.Away
                ? Facing.Forward(actors.Roster.StandingOf(who).Yaw)
                : -Vector3.UnitZ;
        ActiveDeed state = new(who, definition, scale, aim, who == actors.Player ? pendingPlayerWeaponId : null, who == actors.Player && pendingPlayerHolds);
        deeds[attack.Deed] = state;
        latestDeedByActor[who] = attack.Deed;

        // Apply self-effects immediately for non-cast melee/shot actions (casts apply SelfEffects in Casts).
        if (!definition.IsCast && definition.SelfEffects.Length > 0)
        {
            for (int i = 0; i < definition.SelfEffects.Length; i++)
                rider.Stats.Effects.Apply(mechanics.Effect(definition.SelfEffects[i])!, $"action.{definition.Id}", by: who);
        }
    }

    public bool LetsGo(ActorId who, Actor actor, Attack attack)
    {
        if (actions.Action(attack.Name) is not { } definition || !actor.TryGet(out RiderActor? rider)) return false;

        if (definition.IsCast)
        {
            foreach ((string track, int amount) in definition.Cost.Tracks)
                if (rider.Stats.Track(track).ValueInt < amount) return false;
            foreach ((string track, int amount) in definition.Cost.Tracks)
                rider.Stats.Track(track).Spend(amount);
        }

        if (who == actors.Player && definition.Delivery.Kind is DeliveryKind.Hitscan or DeliveryKind.Projectile)
            onPlayerFired?.Invoke(definition);
        if (definition.Delivery.Kind is DeliveryKind.Hitscan or DeliveryKind.Projectile && actors.Roster.PresenceOf(who) != Presence.Away)
            onNoise?.Invoke(who, definition, actors.Roster.StandingOf(who).Feet);
        return true;
    }

    public string? Breaks(ActorId who, Actor actor, Attack attack) =>
        actor.TryGet(out RiderActor? rider) && rider.Stats.Effects.Stunned ? "stunned" : null;

    public void Casts(in CastAt cast)
    {
        if (actions.Action(cast.With.Name) is not { } definition) return;
        if (!actors.TryGetRider(cast.By, out RiderActor rider)) return;

        for (int i = 0; i < definition.SelfEffects.Length; i++)
            rider.Stats.Effects.Apply(mechanics.Effect(definition.SelfEffects[i])!, $"action.{definition.Id}", by: cast.By);

        if (deeds.TryGetValue(cast.With.Deed, out ActiveDeed? deed))
            deed.Origin = cast.At.Feet;

        if (cast.By == actors.Player && definition.Delivery.Kind == DeliveryKind.Area)
            onPlayerFired?.Invoke(definition);
    }

    public bool Pays(ActorId who, Actor actor, Attack attack, int beat)
    {
        if (actions.Action(attack.Name) is not { } definition || !actor.TryGet(out RiderActor? rider)) return false;
        foreach ((string track, int amount) in definition.Cost.Tracks)
            if (rider.Stats.Track(track).ValueInt < amount) return false;
        foreach ((string track, int amount) in definition.Cost.Tracks)
            rider.Stats.Track(track).Spend(amount);
        return true;
    }

    public Blow? BlowOf(ActorId who, Attack attack, ActorId met, out string? why)
    {
        why = null;
        if (who == actors.Player)
        {
            if (deeds.TryGetValue(attack.Deed, out ActiveDeed? deed)) deed.StruckActors.Add(met);
            pendingMeleeCrosshairFocus = null;
        }
        if (actions.Action(attack.Name) is not { } definition) return null;
        double baseAmount = 0d;
        for (int i = 0; i < definition.Damage.Length; i++) baseAmount += definition.Damage[i].Amount;
        return new Blow(baseAmount, definition.Id, who == ActorId.Nobody ? null : who);
    }

    public bool Spares(ActorId who, ActorId met)
    {
        if (BaseSpares(who, met)) return true;
        if (who == actors.Player && pendingMeleeCrosshairFocus is ActorId focus && met != focus) return true;
        return false;
    }

    private bool BaseSpares(ActorId who, ActorId met)
    {
        if (who == met) return true;
        if (actors.Sides.Of(who, met) == Attitude.Friendly) return true;
        // Hostile enemies spare neutral range targets / dummies so enemy attacks target the player.
        if (actors.TryGetRider(who, out RiderActor striker) && striker.Role == RiderRole.Enemy
            && actors.TryGetRider(met, out RiderActor other) && other.Role != RiderRole.Player)
            return true;
        return false;
    }

    public Vector3? OriginOf(ActorId who, Attack attack, in Standing own)
    {
        pendingMeleeCrosshairFocus = null;
        if (who == actors.Player && attack.Speed <= 0f && attack.Cast is null
            && actors.PlayerDoing.IsActing && actors.PlayerDoing.Into >= attack.WindUp - Due
            && deeds.TryGetValue(attack.Deed, out ActiveDeed? deed)
            && deed.StruckActors.Count < attack.Most)
        {
            pendingMeleeCrosshairFocus = CrosshairTarget(who, attack, deed.Aim, deed.StruckActors);
        }
        return who == actors.Player ? playerEye() : own.Feet + Vector3.UnitY * (own.Body.Height * 0.85f);
    }

    public void Breakables(string place, Vector3 at, float reach, List<Breakable> into) =>
        props?.AppendBreakables(at, reach, into);

    public void Struck(ActorId who, Attack attack, Breakable met)
    {
        // Shots resolve prop contact once in Ended(in ShotEnd) using the exact post-flight Shot.At and Way.
        if (attack.Speed > 0f) return;
        if (props?.Find(met.Key) is not { } prop || actions.Action(attack.Name) is not { } definition) return;
        Vector3 origin = actors.Roster.PresenceOf(who) != Presence.Away
            ? (who == actors.Player ? playerEye() : actors.Roster.StandingOf(who).Middle)
            : prop.Position;
        Vector3 hitPoint = Vector3.Clamp(origin, met.Min, met.Max);
        Vector3 direction = deeds.TryGetValue(attack.Deed, out ActiveDeed? activeDeed) && activeDeed.Aim.LengthSquared() > 1e-6f
            ? activeDeed.Aim
            : hitPoint - origin;
        if (direction.LengthSquared() < 1e-6f) direction = prop.Position - origin;
        direction = direction.LengthSquared() < 1e-6f ? -Vector3.UnitZ : Vector3.Normalize(direction);

        string propNotice = prop.ApplyStrike(definition, origin, hitPoint, direction);
        if (deeds.TryGetValue(attack.Deed, out ActiveDeed? deed)) deed.HitAny = true;
        onBurst?.Invoke(hitPoint);
        if (who == actors.Player)
            onPlayerPropHit?.Invoke(definition, propNotice);
    }

    public void Ended(in ShotEnd end)
    {
        if (end.On == EndedOn.Breakable && end.Thing is Breakable met
            && props?.Find(met.Key) is { } prop
            && actions.Action(end.Shot.Attack.Name) is { } struckDef)
        {
            Vector3 shotOrigin = end.Shot.At - end.Shot.Way * MathF.Max(0.01f, end.Shot.Gone);
            string propNotice = prop.ApplyStrike(struckDef, shotOrigin, end.Shot.At, end.Shot.Way);
            if (deeds.TryGetValue(end.Shot.Attack.Deed, out ActiveDeed? deed)) deed.HitAny = true;
            if (end.Shot.By == actors.Player)
                onPlayerPropHit?.Invoke(struckDef, propNotice);
        }
        if (end.On == EndedOn.Wall)
        {
            Vector3 shotOrigin = end.Shot.At - end.Shot.Way * MathF.Max(0.01f, end.Shot.Gone);
            onWorldImpact?.Invoke(shotOrigin, end.Shot.At, end.Shot.Way, VoxelImpactKind.Shot);
        }
        if (end.On != EndedOn.NoGround)
            onBurst?.Invoke(end.Shot.At);
        if (end.Shot.By == actors.Player && end.On is EndedOn.Wall or EndedOn.Reach
            && actions.Action(end.Shot.Attack.Name) is { } definition)
        {
            onPlayerMissed?.Invoke(definition);
        }
    }

    public ReelValues ReelsOf(ActorId who, Actor actor) =>
        actor.TryGet(out RiderActor? rider) ? rider.Reels : RiderActor.PlayerReels;

    public void Guards(ref Impact<BlowAt> hit, Actor actor, Doing struck)
    {
        if (struck.Guard is not { } guard || !actor.TryGet(out RiderActor? rider)) return;
        if (hit.Of.By == ActorId.Nobody || actors.Roster.PresenceOf(hit.Of.By) == Presence.Away) return;
        Standing met = actors.Roster.StandingOf(hit.Of.Met);
        Standing by = actors.Roster.StandingOf(hit.Of.By);
        GuardNow now = GuardNowFor(rider);
        float cost = rider.GuardConfig?.CostPerBlow ?? PlayerGuardCostPerBlow;
        GuardedBlow blow = guard.Meets(now, Guard.Off(met.Feet, Facing.Forward(met.Yaw), by.Feet), cost);
        if (blow.Stops > 0f && blow.Fresh && blow.Up <= ParryFreshWindowSeconds
            && actors.Roster.TryGet(hit.Of.By, out Actor? attacker) && attacker.TryGet(out Doing? attackerDoing))
        {
            attackerDoing.Opens(ParryOpensSeconds);
        }
        guard.Takes(now, ref blow);
        rider.GuardBreath = MathF.Max(0f, rider.GuardBreath - blow.Spends);
        hit.Stops = blow.Stops;
        if (blow.Stops > 0f) hit.Why = "guarded";
    }

    public StruckAt HowStruck(ActorId who, Actor actor) =>
        who == actors.Player ? StruckAt.SeenFromInside : StruckAt.SeenFromOutside;

    public Vector3 GoingOf(ActorId who, Actor actor)
    {
        if (who == actors.Player) return playerVelocity();
        if (actor.TryGet(out RiderActor? rider) && rider.Enemy is { } enemy) return enemy.Motion.ControlledVelocity;
        return Vector3.Zero;
    }

    public void Comes(ActorId who, Actor actor, in LungeStep step, float seconds)
    {
        if (actor.TryGet(out RiderActor? rider) && rider.Enemy is { } enemy)
            moveEnemyLunge(enemy, step, seconds);
    }

    public float? GuardsIn(ActorId who, Actor actor, ActorId by)
    {
        if (!actor.TryGet(out RiderActor? rider) || rider.Doing.Guard is not { } guard) return null;
        GuardValues values = rider.GuardConfig?.ToGuardValues() ?? PlayerGuardValues;
        return !guard.Counts(values) ? (values.CountsFrom - guard.Height) * values.Rises : null;
    }

    public PressureValues? PressureOn(ActorId who, Actor actor) =>
        who == actors.Player ? pressure : null;

    // IBlastRules

    Blow? IBlastRules.BlowOf(in Burst blast, ActorId met, float share, out string? why)
    {
        why = null;
        if (actions.Action(blast.Of.Name) is not { } definition) return null;
        if (deeds.TryGetValue(blast.Deed, out ActiveDeed? deed))
            deed.Origin = blast.At;
        double baseAmount = 0d;
        for (int i = 0; i < definition.Damage.Length; i++) baseAmount += definition.Damage[i].Amount;
        return new Blow(baseAmount * share, definition.Id, blast.By);
    }

    bool IBlastRules.Spares(in Burst blast, ActorId met) =>
        blast.By is ActorId by && Spares(by, met);

    SetsOff? IBlastRules.Reached(in Burst blast, in Breakable thing, float share)
    {
        if (props?.Find(thing.Key) is { } prop && actions.Action(blast.Of.Name) is { } definition)
        {
            string propNotice = prop.ApplyBlast(definition, blast.At, share);
            if (blast.By == actors.Player)
                onPlayerPropHit?.Invoke(definition, propNotice);
        }
        return null;
    }

    void IBlastRules.WentOff(in Burst blast, ReadOnlySpan<BurstMet> met)
    {
        onWorldImpact?.Invoke(blast.At, blast.At, Vector3.UnitY, VoxelImpactKind.Blast);
        onBurst?.Invoke(blast.At);
        bool hitAnything = false;
        for (int i = 0; i < met.Length; i++)
        {
            if (met[i].Share > 0f && !met[i].Spared)
            {
                hitAnything = true;
                break;
            }
        }
        if (blast.By == actors.Player && !hitAnything && actions.Action(blast.Of.Name) is { } definition)
            onPlayerMissed?.Invoke(definition);
        if (blast.By is ActorId blaster && actions.Action(blast.Of.Name) is { } blastAction)
            onNoise?.Invoke(blaster, blastAction, blast.At);
    }

    private static Attack BuildAttack(RiderActor rider, ActionDefinition def, float scale)
    {
        ActionDelivery d = def.Delivery;

        // Melee enemies with an authored Lunge run on Lunge's BlowTimes, BlowPath, BlowCurve, and TurnValues.
        if (rider.Enemy is { Kind: { } enemyKind } && d.Kind == DeliveryKind.Melee && enemyKind.LungeFor(def.Id) is { } enemyLunge)
        {
            return new Attack(def.Id, enemyLunge.ToLunge(scale))
            {
                Way = d.LocalWay,
                Push = d.Push,
                Heavy = d.Heavy,
                Most = d.Most,
                As = Reaching.Blow,
            };
        }

        float windup = def.Timing.Windup * scale;
        float commit = def.Timing.Commit * scale;
        float recovery = def.Timing.Recovery * scale;

        if (def.IsCast)
        {
            ActionCast? authored = d.Cast;
            CastTo to = authored?.To ?? (d.Kind switch
            {
                DeliveryKind.Area => d.Range > 0f ? CastTo.Spot : CastTo.Around,
                DeliveryKind.Projectile => CastTo.Line,
                _ => CastTo.Oneself,
            });
            bool harms = authored?.Harms ?? (d.Kind != DeliveryKind.Self);
            bool bursts = authored?.Bursts ?? (d.Kind == DeliveryKind.Area);
            Charge? charge = bursts
                ? new Charge(new Attack(def.Id, d.Radius, 0f, 0f)
                {
                    Push = d.Push,
                    Heavy = d.Heavy,
                    As = Reaching.Spell,
                })
                {
                    Even = d.Flat,
                    StaggersFrom = authored?.StaggersFrom ?? 0.35f,
                }
                : null;
            Keeping? keeps = authored?.Keeps is { } k
                ? new Keeping(k.Every) { Longest = k.Longest, Turns = k.TurnsDegrees * MathF.PI / 180f }
                : null;
            Cast cast = new(to)
            {
                Harms = harms,
                Holds = authored?.Holds ?? 0f,
                Release = authored?.Release ?? 0.15f,
                HandsFree = authored?.HandsFree ?? false,
                FlinchBreaks = authored?.FlinchBreaks ?? true,
                Slows = authored?.Slows ?? false,
                Bursts = charge,
                Keeps = keeps,
                Drops = authored?.Drops ?? 3f,
            };
            float castSpeed = to == CastTo.Line && keeps is null ? MathF.Max(1f, d.Speed) : 0f;
            float castReach = to == CastTo.Around ? d.Radius : d.Range;
            return new Attack(def.Id, castReach, windup, commit + recovery)
            {
                Speed = castSpeed,
                Girth = d.Width > 0f ? d.Width * 0.5f : 0.05f,
                Settles = d.Settles,
                As = Reaching.Spell,
                Way = d.LocalWay,
                Push = d.Push,
                Heavy = d.Heavy,
                Cast = cast,
            };
        }

        if (d.Kind == DeliveryKind.Hitscan)
        {
            return new Attack(def.Id, d.Range, windup, recovery)
            {
                Lasts = commit,
                Speed = MathF.Max(d.Range * 120f, HitscanMinSpeed),
                Girth = 0.02f,
                Settles = d.Settles,
                As = Reaching.Blow,
                Way = d.LocalWay,
                Push = d.Push,
                Heavy = d.Heavy,
            };
        }

        if (d.Kind == DeliveryKind.Projectile)
        {
            return new Attack(def.Id, d.Range, windup, recovery)
            {
                Lasts = commit,
                Speed = d.Speed,
                Girth = MathF.Max(0.05f, d.Width * 0.5f),
                Settles = d.Settles,
                As = Reaching.Blow,
                Way = d.LocalWay,
                Push = d.Push,
                Heavy = d.Heavy,
            };
        }

        // Standard melee swing (player crosshair-prioritised cleave or non-lunge enemy melee).
        return new Attack(def.Id, d.Range, windup, recovery)
        {
            Lasts = commit,
            HalfArc = d.HalfArcRadians,
            Most = d.Most,
            As = Reaching.Blow,
            Way = d.LocalWay,
            Push = d.Push,
            Heavy = d.Heavy,
        };
    }
}
