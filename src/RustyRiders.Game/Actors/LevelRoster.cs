using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Entities;
using Rusty.Engine.Mechanics;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyWorlds.Actors;
using RustyWorlds.Between;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Actors;

/// <summary>
/// Lightweight per-level actor backbone created fresh for each active scene (<c>"level"</c>, <c>"range"</c>, or
/// <c>"gallery"</c>) and disposed on scene switch or run reset. Owns one Engine <see cref="EntityStore"/>, one
/// <see cref="Ledger{TKept, TNotes}"/>, one <see cref="Roster"/>, one <see cref="Harm"/>, one <see cref="Sides"/>,
/// and one <see cref="Barriers"/> bound to the active scene's <see cref="SpatialSession"/>.
/// <para>Run-persistent player state (<see cref="PlayerVitals"/>) stays outside the ledger: its
/// <see cref="StatsComponent"/> is attached on entry and cleanly detached on disposal without destroying vitals.</para>
/// </summary>
internal sealed partial class LevelRoster : IActorMaker<RiderKept, RiderNotes>, IRosterRules, IHarmRules, IHealthHarm, IDisposable
{
    internal const string LevelPlace = "level";
    internal const string RangePlace = "range";
    internal const string GalleryPlace = "gallery";
    internal const string PlayerName = "player";

    private static readonly TrackId HealthTrackId = TrackId.Parse(ActorStats.HealthTrack);

    private readonly PlayerVitals vitals;
    private readonly Dictionary<ActorId, PendingSpawn> pending = [];
    private readonly Dictionary<string, ulong> spawnNumbers = new(StringComparer.Ordinal);
    private readonly Dictionary<ActorId, string> actorNames = [];
    private readonly Dictionary<EnemyKind, TacticChoice[]> compiledTactics = new(ReferenceEqualityComparer.Instance);
    private readonly List<Enemy> livingEnemies = [];
    private readonly List<Enemy> corpseEnemies = [];
    private readonly List<TrainingDummy> dummies = [];
    private BodySize playerBody;
    private Action<Enemy>? onEnemyHurt;
    private Action<Enemy>? onEnemyDied;
    private Action<Enemy>? onEnemyRemoved;

    internal LevelRoster(
        string place,
        ISpatialService spatial,
        SpatialSession session,
        PlayerVitals vitals,
        Vector3 playerFeet,
        float playerYaw,
        BodySize playerBody,
        IAudioService? audio = null,
        IBarrierRules? barrierRules = null)
    {
        Place = place;
        Session = session;
        this.vitals = vitals;
        this.playerBody = playerBody;

        Store = new EntityStore();
        Store.Register(EngineComponentTypes.Transform);
        Ledger = new Ledger<RiderKept, RiderNotes>(this);
        Roster = new Roster(Store, Ledger, this);
        Harm = new Harm(Ledger, Roster, this);
        Sides = new Sides(Ledger, Roster, RiderSides.Between);
        Barriers = new Barriers(spatial, session, rules: barrierRules, audio: audio);

        PlayerDoing = new Doing();
        Player = Ledger.Know(ActorOrigin.Named(PlayerName));
        actorNames[Player] = PlayerName;
        Roster.Send(Player, Whereabouts.At(new Spot(Place, playerFeet, playerYaw)));
        Roster.Step(0);
    }

    internal string Place { get; }
    internal SpatialSession Session { get; }
    internal EntityStore Store { get; }
    internal Ledger<RiderKept, RiderNotes> Ledger { get; }
    internal Roster Roster { get; }
    internal Harm Harm { get; }
    internal Sides Sides { get; }
    internal Barriers Barriers { get; }
    internal ActorId Player { get; }
    /// <summary>The player's single authoritative <see cref="Doing"/> component in this scene's <see cref="Roster"/>.</summary>
    internal Doing PlayerDoing { get; }
    internal bool PlayerDefeated { get; private set; }
    internal bool Disposed { get; private set; }
    /// <summary>Live enemies currently registered in this <see cref="LevelRoster"/>.</summary>
    internal IReadOnlyList<Enemy> LivingEnemies => livingEnemies;
    /// <summary>Fallen enemy corpses retained in this <see cref="LevelRoster"/> until cleared.</summary>
    internal IReadOnlyList<Enemy> CorpseEnemies => corpseEnemies;
    internal IReadOnlyList<TrainingDummy> Dummies => dummies;

    /// <summary>Optional observers for hurt and fate transitions (diagnostics and tests).</summary>
    internal event Action<ActorId, Blow, double>? OnHurt;
    internal event Action<FateChange>? OnFateChanged;

    internal void SetEnemyHandlers(Action<Enemy>? hurt, Action<Enemy>? died, Action<Enemy>? removed = null)
    {
        onEnemyHurt = hurt;
        onEnemyDied = died;
        onEnemyRemoved = removed;
    }

    /// <summary>Spawns an enemy (resident, chaser, or range wanderer) as a uniform <see cref="Roster"/> actor with an <see cref="IMind"/>.</summary>
    internal Enemy SpawnEnemy(EnemyKind kind, MechanicsDefinition mechanics, Vector3 feet, float yaw, EnemyRole role, BodySize body, bool settle = true)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        ulong number = NextSpawnNumber(kind.Id);
        ActorId id = Roster.Make(ActorOrigin.Made(kind.Id, Place, seed: number), new Spot(Place, feet, yaw));
        actorNames[id] = $"{kind.Id}-{number}";
        Doing doing = new() { Guard = kind.Guard is not null ? new Guard() : null };
        TacticChoice[] choices = role == EnemyRole.Wanderer ? EnemyTactics.WanderList : TacticsFor(kind);
        EnemyMind mind = new(id, kind, role, choices);
        Enemy enemy = new(id, kind, mechanics, feet, role, body, doing, mind) { Yaw = yaw };
        string side = role == EnemyRole.Wanderer ? RiderSides.Target : RiderSides.Hostile;
        pending[id] = new PendingSpawn(new Body(body), side,
            new RiderActor(RiderRole.Enemy, kind.Name, enemy.Stats, doing, kind.EffectiveReels, enemy: enemy, guardConfig: kind.Guard));
        enemy.Stats.BindHealth(this, id);
        if (settle) Settle();
        return enemy;
    }

    private ulong NextSpawnNumber(string kindId)
    {
        ulong next = spawnNumbers.GetValueOrDefault(kindId) + 1;
        spawnNumbers[kindId] = next;
        return next;
    }

    /// <summary>Stable unique one-word identifier for any actor in this scene (e.g. <c>player</c>, <c>ripper-1</c>, <c>training-dummy-1</c>).</summary>
    internal string NameOf(ActorId who)
    {
        if (who == Player) return PlayerName;
        if (actorNames.TryGetValue(who, out string? name)) return name;
        if (!Disposed && Ledger.Knows(who))
        {
            ActorOrigin origin = Ledger.OriginOf(who);
            name = origin.Kind == OriginKind.Made && origin.Seed > 0 ? $"{origin.Name}-{origin.Seed}" : origin.Name;
            actorNames[who] = name;
            return name;
        }
        return who.ToString();
    }

    private TacticChoice[] TacticsFor(EnemyKind kind)
    {
        if (!compiledTactics.TryGetValue(kind, out TacticChoice[]? choices))
            compiledTactics[kind] = choices = EnemyTactics.Compile(kind);
        return choices;
    }

    /// <summary>Spawns a training dummy as a uniform <see cref="Roster"/> actor on the <see cref="RiderSides.Target"/> side.</summary>
    internal TrainingDummy SpawnDummy(DummyDefinition definition, MechanicsDefinition mechanics, Vector3 feet, bool settle = true)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        ulong number = NextSpawnNumber("training-dummy");
        ActorId id = Roster.Make(ActorOrigin.Made("training-dummy", Place, seed: number), new Spot(Place, feet, 0f));
        actorNames[id] = $"training-dummy-{number}";
        Doing doing = new();
        TrainingDummy dummy = new(id, definition, mechanics, feet, doing);
        pending[id] = new PendingSpawn(new Body(dummy.BodySize), RiderSides.Target,
            new RiderActor(RiderRole.Dummy, definition.Name, dummy.Stats, doing, RiderActor.DummyReels, dummy: dummy));
        dummy.Stats.BindHealth(this, id);
        dummies.Add(dummy);
        if (settle) Settle();
        return dummy;
    }

    /// <summary>
    /// Attaches or detaches the player's <see cref="Doing.Guard"/> and <see cref="GuardConfig"/> according to the
    /// equipped weapon's opt-in guard settings (ineligible weapons leave <see cref="Doing.Guard"/> null).
    /// </summary>
    internal void ConfigurePlayerGuard(GuardConfig? config)
    {
        if (Disposed || !TryGetRider(Player, out RiderActor player)) return;
        if (config is null)
        {
            PlayerDoing.Guard?.Drops();
            PlayerDoing.Guard = null;
            player.GuardConfig = null;
            return;
        }
        bool hadGuard = PlayerDoing.Guard is not null;
        if (!hadGuard || !Equals(player.GuardConfig, config))
        {
            PlayerDoing.Guard?.Drops();
            PlayerDoing.Guard = new Guard();
            player.GuardConfig = config;
            player.GuardBreath = hadGuard ? MathF.Min(player.GuardBreath, config.Breath) : config.Breath;
        }
    }

    /// <summary>Looks up the <see cref="RiderActor"/> part for any loaded actor in this roster.</summary>
    internal bool TryGetRider(ActorId who, out RiderActor rider)
    {
        if (!Disposed && Roster.TryGet(who, out Actor? actor) && actor.TryGet(out RiderActor? found))
        {
            rider = found;
            return true;
        }
        rider = null!;
        return false;
    }

    /// <summary>Syncs the player's physical feet, yaw, and stance body size from <see cref="Walker"/> into <see cref="Roster"/>.</summary>
    internal void SyncPlayer(Vector3 feet, float yaw, BodySize body)
    {
        if (Disposed || !Roster.TryGet(Player, out _)) return;
        if (body != playerBody)
        {
            playerBody = body;
            Roster.Reshape(Player, new Body(body));
        }
        Roster.Walk(Player, feet, yaw);
    }

    /// <summary>Syncs any live actor's physical feet and yaw into <see cref="Roster"/> without allocating.</summary>
    internal void SyncTransform(ActorId who, Vector3 feet, float yaw)
    {
        if (Disposed || Roster.PresenceOf(who) == Presence.Away) return;
        Roster.Walk(who, feet, yaw);
    }

    /// <summary>Advances <see cref="ActorEffects"/> (and player regeneration) across all awake actors in <see cref="Roster.Awake"/> order without allocating.</summary>
    internal void AdvanceEffects(float seconds)
    {
        if (Disposed || seconds <= 0f) return;
        ReadOnlySpan<ActorId> awake = Roster.Awake;
        for (int i = 0; i < awake.Length; i++)
        {
            ActorId who = awake[i];
            if (Ledger.FateOf(who) != Fate.Alive || !Roster.TryGet(who, out Actor? actor)) continue;
            RiderActor rider = actor.Get<RiderActor>();
            rider.Stats.Effects.Advance(seconds);
            if (rider.Role == RiderRole.Player && Ledger.FateOf(who) == Fate.Alive)
                rider.Stats.Regenerate(seconds);
        }
    }

    /// <summary>Advances only training-dummy effects when stepped standalone in tests.</summary>
    internal void AdvanceDummyEffects(float seconds)
    {
        if (Disposed || seconds <= 0f) return;
        for (int i = dummies.Count - 1; i >= 0; i--)
        {
            TrainingDummy dummy = dummies[i];
            if (dummy.Alive) dummy.Stats.Effects.Advance(seconds);
        }
    }

    /// <summary>Reconciles any awake actor whose health track reached zero outside <see cref="Harm.Hurt"/> through <see cref="Harm.Check"/>.</summary>
    internal void CheckVitals()
    {
        if (Disposed) return;
        ReadOnlySpan<ActorId> awake = Roster.Awake;
        for (int i = 0; i < awake.Length; i++)
        {
            ActorId who = awake[i];
            if (Ledger.FateOf(who) != Fate.Alive || !Roster.TryGet(who, out Actor? actor)) continue;
            Track health = actor.Get<RiderActor>().Stats.Health;
            if (health.Current <= health.Minimum)
                Harm.Check(who, "depleted");
        }
    }

    /// <summary>Settles pending spawns, removals, and body clearances at the current timestamp.</summary>
    internal void Settle()
    {
        if (Disposed) return;
        Roster.Step(Roster.Now);
        SyncMovedBodies();
    }

    /// <summary>Finalizes a world step after actor movement and combat have run.</summary>
    internal void FinishStep(float seconds)
    {
        if (Disposed) return;
        CheckVitals();
        Roster.Step(Roster.Now + MathF.Max(0f, seconds));
        SyncMovedBodies();
    }

    /// <summary>Full allocation-free per-level step: advances awake effects, reconciles vitals, and steps <see cref="Roster"/>.</summary>
    internal void Step(float seconds)
    {
        if (Disposed) return;
        AdvanceEffects(seconds);
        CheckVitals();
        Roster.Step(Roster.Now + MathF.Max(0f, seconds));
        SyncMovedBodies();
    }

    /// <summary>Mirrors out-of-band <see cref="Roster.Send"/> placements (such as <c>jump.bring</c> / <c>jump.put</c>) onto enemy and dummy bodies without allocating.</summary>
    private void SyncMovedBodies()
    {
        const float movedSq = 1e-4f;
        for (int i = 0; i < livingEnemies.Count; i++)
        {
            Enemy enemy = livingEnemies[i];
            if (Roster.PresenceOf(enemy.ActorId) == Presence.Away) continue;
            Standing standing = Roster.StandingOf(enemy.ActorId);
            if (Vector3.DistanceSquared(standing.Feet, enemy.Feet) > movedSq)
                enemy.PlaceAt(standing.Feet, standing.Yaw);
        }
        for (int i = 0; i < dummies.Count; i++)
        {
            TrainingDummy dummy = dummies[i];
            if (Roster.PresenceOf(dummy.ActorId) == Presence.Away) continue;
            Standing standing = Roster.StandingOf(dummy.ActorId);
            if (Vector3.DistanceSquared(standing.Feet, dummy.Feet) > movedSq)
                dummy.PlaceAt(standing.Feet);
        }
    }

    /// <summary>Removes all living, corpse and pending enemies from this roster without firing death callbacks.</summary>
    internal void RemoveAllEnemies(string reason)
    {
        if (Disposed) return;
        for (int i = livingEnemies.Count - 1; i >= 0; i--)
            RemoveActor(livingEnemies[i].ActorId, reason);
        for (int i = corpseEnemies.Count - 1; i >= 0; i--)
            RemoveActor(corpseEnemies[i].ActorId, reason);
        foreach (KeyValuePair<ActorId, PendingSpawn> entry in pending.ToArray())
            if (entry.Value.Rider.Role == RiderRole.Enemy) RemoveActor(entry.Key, reason);
    }

    /// <summary>Removes a non-player actor out of play without firing death callbacks.</summary>
    internal void RemoveActor(ActorId who, string reason)
    {
        if (Disposed || who == Player || !Ledger.Knows(who)) return;
        pending.Remove(who);
        Roster.Remove(who, reason);
    }

    /// <summary>Clears an evicted corpse from <see cref="Roster"/> so its entity and ledger entry are reclaimed.</summary>
    internal void ClearCorpse(ActorId who)
    {
        if (Disposed || !Ledger.Knows(who) || Ledger.FateOf(who) != Fate.Dead) return;
        Roster.ClearBody(who);
    }

    public void Dispose()
    {
        if (Disposed) return;
        Disposed = true;
        onEnemyHurt = null;
        onEnemyDied = null;
        onEnemyRemoved = null;
        OnHurt = null;
        OnFateChanged = null;
        vitals.Stats.UnbindHealth(this);
        foreach (ActorId who in Roster.Here.ToArray())
        {
            if (who == Player) Roster.Leave(who);
            else Roster.Remove(who, "scene-disposed");
        }
        foreach (ActorId who in pending.Keys.ToArray())
        {
            if (Ledger.Knows(who)) Roster.Remove(who, "scene-disposed");
        }
        pending.Clear();
        livingEnemies.Clear();
        corpseEnemies.Clear();
        dummies.Clear();
        Roster.LeaveAll(Place);
        Roster.Step(Roster.Now);
    }

    private sealed record PendingSpawn(Body Body, string Side, RiderActor Rider);
}
