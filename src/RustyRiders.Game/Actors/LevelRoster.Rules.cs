using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Entities;
using Rusty.Engine.Mechanics;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Enemies;
using RustyWorlds.Actors;
using RustyWorlds.Between;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Actors;

/// <summary>Solid stone dungeon walls attenuate straight-through sound so round-corner doorway paths carry cleanly.</summary>
internal sealed class LevelBarrierRules(float wallSoundLeft) : IBarrierRules
{
    public float Left(in SpatialHit first, in SpatialHit last) => wallSoundLeft;
}

/// <summary>
/// <see cref="IActorMaker{TKept, TNotes}"/>, <see cref="IRosterRules"/>, <see cref="IHarmRules"/>, and
/// <see cref="IHealthHarm"/> rules for <see cref="LevelRoster"/>.
/// </summary>
internal sealed partial class LevelRoster
{
    double IHealthHarm.Hurt(ActorId target, double amount, string cause, ActorId? by) =>
        Disposed || !Ledger.Knows(target) ? 0d : Harm.Hurt(target, new Blow(amount, cause, by)).Amount;

    double IHealthHarm.Heal(ActorId target, double amount, string cause, ActorId? by) =>
        Disposed || !Ledger.Knows(target) ? 0d : Harm.Heal(target, amount, cause, by).Amount;

    public void Make(ActorId who, Actor actor, ActorOrigin origin, RiderKept? kept, RiderNotes? notes)
    {
        if (origin.Kind == OriginKind.Named && origin.Name == PlayerName)
        {
            actor.Add(new Body(playerBody));
            actor.Add(new Side(RiderSides.Player));
            actor.Add(PlayerDoing);
            actor.Add(vitals.Stats.Stats);
            actor.Add(new RiderActor(RiderRole.Player, "Player", vitals.Stats, PlayerDoing, RiderActor.PlayerReels));
            vitals.Stats.BindHealth(this, who);
            return;
        }
        if (!pending.Remove(who, out PendingSpawn? spawn))
            throw new InvalidOperationException($"No pending actor specification for {who} ({origin}).");
        actor.Add(spawn.Body);
        actor.Add(new Side(spawn.Side));
        actor.Add(spawn.Rider.Doing);
        actor.Add(spawn.Rider.Stats.Stats);
        actor.Add(spawn.Rider);
        spawn.Rider.Stats.BindHealth(this, who);
        if (spawn.Rider.Role == RiderRole.Enemy && spawn.Rider.Enemy is { } enemy)
        {
            actor.Add<IMind>(enemy.Mind);
            livingEnemies.Add(enemy);
        }
    }

    public RiderKept? Read(ActorId who, Actor actor, ActorOrigin origin) => null;

    public void Unmake(ActorId who, Actor actor)
    {
        // Detach the harm sink binding (clearing scene-local effect attributions) while keeping run-persistent vitals intact.
        if (!actor.TryGet(out RiderActor? rider)) return;
        rider.Stats.UnbindHealth(this);
        if (rider.Role == RiderRole.Enemy && rider.Enemy is { } enemy)
        {
            livingEnemies.Remove(enemy);
            corpseEnemies.Remove(enemy);
            if (!Disposed) onEnemyRemoved?.Invoke(enemy);
        }
        else if (rider.Role == RiderRole.Dummy && rider.Dummy is { } dummy)
        {
            dummies.Remove(dummy);
        }
    }

    public Ground GroundAt(in Spot spot) => Ground.Ready;
    public Spot? Room(ActorId who, in Spot near, BodySize body) => near;
    public void CatchUp(ActorId who, Actor actor, in Lapse lapse) { }
    public Vector3 SceneOffset(string place) => Vector3.Zero;

    public TrackId Health => HealthTrackId;
    public bool Protects(ActorId who, ActorOrigin origin) => false;
    public Fate WithoutHealth(ActorId who, Actor actor, Fate was, in Blow blow) => Fate.Dead;

    public void Hurt(ActorId who, Actor actor, in Blow blow, double lost)
    {
        if (Disposed || lost <= 0d) return;
        OnHurt?.Invoke(who, blow, lost);
        if (actor.TryGet(out RiderActor? rider) && rider.Role == RiderRole.Enemy && rider.Enemy is { } enemy)
            onEnemyHurt?.Invoke(enemy);
    }

    public void FateChanged(in FateChange change, Actor actor)
    {
        if (Disposed || change.Is != Fate.Dead) return;
        if (actor.TryGet(out RiderActor? rider))
        {
            switch (rider.Role)
            {
                case RiderRole.Player:
                    PlayerDefeated = true;
                    vitals.MarkDefeated();
                    break;
                case RiderRole.Enemy when rider.Enemy is { } enemy:
                    enemy.Dead = true;
                    livingEnemies.Remove(enemy);
                    corpseEnemies.Add(enemy);
                    onEnemyDied?.Invoke(enemy);
                    break;
                case RiderRole.Dummy when rider.Dummy is { } dummy:
                    dummy.Dead = true;
                    dummies.Remove(dummy);
                    Roster.ClearBody(change.Who);
                    break;
            }
        }
        OnFateChanged?.Invoke(change);
    }
}
