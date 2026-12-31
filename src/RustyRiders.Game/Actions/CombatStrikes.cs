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
/// Single per-scene combat coordinator owning one <see cref="RustyWorlds.Actors.Strikes"/>, one <see cref="Blasts"/>,
/// one <see cref="StrikeLog"/>, and one <see cref="HitPipeline"/> for the active <see cref="LevelRoster"/>.
/// Drives player and enemy melee, crosshair cleaves, lunges, guns, wands, area blasts, reloads, casts, guards,
/// pressure, per-action cooldowns, and <see cref="ActionEvent"/> cues off <see cref="Doing"/>.
/// </summary>
internal sealed partial class CombatStrikes : IStrikeRules, IBlastRules
{
    private const float Due = 1e-4f;
    private const float CrosshairGrazeRadius = 0.10f;
    private const float HitscanMinSpeed = 3600f;
    private const float GuardBreathRecoveryPerSecond = 25f;
    private const float PlayerGuardCostPerBlow = 20f;
    private const float ParryFreshWindowSeconds = 0.25f;
    private const float ParryOpensSeconds = 0.9f;
    private static readonly GuardValues PlayerGuardValues = new();

    private readonly LevelRoster actors;
    private readonly ActionCatalog actions;
    private readonly MechanicsDefinition mechanics;
    private readonly PressureValues pressure;
    private readonly HitPipeline pipeline;
    private readonly Func<Vector3> playerEye;
    private readonly Func<Vector3> playerVelocity;
    private readonly Action<Enemy, LungeStep, float> moveEnemyLunge;
    private readonly Dictionary<(ActorId Actor, string Action), float> cooldowns = [];
    private readonly List<(ActorId Actor, string Action)> expiredCooldowns = [];
    private readonly Dictionary<ulong, ActiveDeed> deeds = [];
    private readonly List<ulong> finishedDeeds = [];
    private readonly Dictionary<ActorId, ulong> latestDeedByActor = [];
    private readonly Dictionary<(string Kind, string Action), Attack> enemyAttackPreviews = [];
    private readonly Nearby crosshairNear = new();

    private PhysicsProps? props;
    private Action<HitOutcome>? onHit;
    private Action<ActorId, ActionDefinition, Vector3>? onNoise;
    private Action<Vector3, Vector3, Vector3, VoxelImpactKind>? onWorldImpact;
    private Action<string, string, float>? onPlayerMoment;
    private Action<Vector3>? onBurst;
    private Action<ActionDefinition, bool, bool>? onPlayerSwingEnded;
    private Action<ActionDefinition, string>? onPlayerPropHit;
    private Action<ActionDefinition>? onPlayerFired;
    private Action<ActionDefinition>? onPlayerMissed;
    private Func<string, bool>? spendPlayerRounds;
    private Func<string, int>? getPlayerRounds;
    private string? pendingPlayerWeaponId;
    private Vector3 pendingPlayerAim = -Vector3.UnitZ;
    private bool pendingPlayerHolds;
    private ulong lastPlayerStartedDeed;
    private ulong pendingPlayerReleaseDeed;
    private ActorId? pendingMeleeCrosshairFocus;

    internal CombatStrikes(
        LevelRoster actors,
        ActionCatalog actions,
        MechanicsDefinition mechanics,
        PressureValues pressure,
        Func<Vector3> playerEye,
        Func<Vector3> playerVelocity,
        Action<Enemy, LungeStep, float> moveEnemyLunge)
    {
        this.actors = actors;
        this.actions = actions;
        this.mechanics = mechanics;
        this.pressure = pressure;
        this.playerEye = playerEye;
        this.playerVelocity = playerVelocity;
        this.moveEnemyLunge = moveEnemyLunge;

        pipeline = new HitPipeline(actors, mechanics, actions.Action, OriginOfDeed, HandleHitOutcome);
        Log = new StrikeLog(NameOf);
        Strikes = new Strikes(actors.Ledger, actors.Roster, actors.Harm, actors.Barriers, this) { Log = Log };
        Blasts = new Blasts(Strikes, this);
    }

    internal LevelRoster Actors => actors;
    internal Strikes Strikes { get; }
    internal Blasts Blasts { get; }
    internal StrikeLog Log { get; }
    internal HitPipeline Pipeline => pipeline;
    /// <summary>True when a held-ready player cast has been released via <see cref="ReleasePlayer"/> and awaits the next <see cref="Strikes.Step"/> handoff.</summary>
    internal bool HasPendingPlayerRelease =>
        !actors.Disposed && pendingPlayerReleaseDeed != 0 && actors.PlayerDoing.Ready is { } ready && ready.Deed == pendingPlayerReleaseDeed;

    internal void AttachProps(PhysicsProps? rangeProps) => props = rangeProps;

    internal void BindNoise(Action<ActorId, ActionDefinition, Vector3>? noise) => onNoise = noise;

    internal void BindWorldImpact(Action<Vector3, Vector3, Vector3, VoxelImpactKind>? worldImpact) => onWorldImpact = worldImpact;

    internal void BindPlayerCallbacks(
        Action<HitOutcome>? hit,
        Action<string, string, float>? moment,
        Action<Vector3>? burst,
        Action<ActionDefinition, bool, bool>? swingEnded,
        Action<ActionDefinition, string>? propHit,
        Action<ActionDefinition>? fired,
        Action<ActionDefinition>? missed,
        Func<string, bool>? spendRounds,
        Func<string, int>? getRounds)
    {
        onHit = hit;
        onPlayerMoment = moment;
        onBurst = burst;
        onPlayerSwingEnded = swingEnded;
        onPlayerPropHit = propHit;
        onPlayerFired = fired;
        onPlayerMissed = missed;
        spendPlayerRounds = spendRounds;
        getPlayerRounds = getRounds;
    }

    internal float Cooldown(ActorId who, string actionId) => cooldowns.GetValueOrDefault((who, actionId));

    internal ActionRefusal Readiness(ActorId who, ActionDefinition action)
    {
        if (actors.Disposed || !actors.TryGetRider(who, out RiderActor rider)) return ActionRefusal.Busy;
        if (!rider.Doing.IsFree(Hands.Both)) return ActionRefusal.Busy;
        if (Cooldown(who, action.Id) > 0f) return ActionRefusal.Cooldown;
        return ActionRefusal.None;
    }

    /// <summary>Starts a player weapon or spell action through <see cref="Strikes"/>; melee crosshair priority resolves live at strike time.</summary>
    internal bool BeginPlayer(ActionDefinition action, Vector3 aim, string? weaponId, out ulong started, bool holds = false)
    {
        started = 0;
        if (actors.Disposed) return false;
        pendingPlayerWeaponId = weaponId;
        pendingPlayerAim = aim.LengthSquared() > 1e-6f ? Vector3.Normalize(aim) : -Vector3.UnitZ;
        pendingPlayerHolds = holds && action.HoldsReady;
        try
        {
            // Never freeze a melee target at windup start: live view aim + strike-time crosshair priority govern what lands.
            bool accepted = Strikes.Begin(actors.Player, action.Id, out started, aim: pendingPlayerAim, at: null, holds: pendingPlayerHolds);
            if (accepted && started != 0) lastPlayerStartedDeed = started;
            return accepted && started != 0;
        }
        finally
        {
            pendingPlayerWeaponId = null;
            pendingPlayerHolds = false;
        }
    }

    /// <summary>
    /// Releases a held-ready player cast (or queues release when still readying) or ends a channelled cast early via
    /// <see cref="Strikes.LetsGo"/>. Returns false when nothing can be released.
    /// </summary>
    internal bool ReleasePlayer(Vector3 aim)
    {
        if (actors.Disposed) return false;
        Doing doing = actors.PlayerDoing;
        Vector3? normalized = aim.LengthSquared() > 1e-6f ? Vector3.Normalize(aim) : null;
        ulong heldDeed = doing.Ready?.Deed
            ?? (doing.IsActing && doing.Attack is { } active && deeds.TryGetValue(active.Deed, out ActiveDeed? d) && d.StartedHeld ? active.Deed : 0);
        if (!Strikes.LetsGo(actors.Player, aim: normalized)) return false;
        if (heldDeed != 0) pendingPlayerReleaseDeed = heldDeed;
        if (normalized is Vector3 dir && heldDeed != 0 && deeds.TryGetValue(heldDeed, out ActiveDeed? deed))
            deed.Aim = dir;
        return true;
    }

    /// <summary>Cancels a held-ready or readying player cast (putting it away with 0 cost) or ends an active channel when keys are lost.</summary>
    internal bool CancelPlayerHeld()
    {
        if (actors.Disposed) return false;
        pendingPlayerReleaseDeed = 0;
        if (Strikes.PutsAway(actors.Player)) return true;
        if (actors.PlayerDoing.Is == DoingIs.Keeping) return Strikes.LetsGo(actors.Player);
        return false;
    }

    /// <summary>Updates the player's live aim during windup, held readiness, channel or strike so blows and casts follow the crosshair.</summary>
    internal void SyncPlayerAim(Vector3 aim)
    {
        if (actors.Disposed || (!actors.PlayerDoing.IsActing && actors.PlayerDoing.Ready is null) || aim.LengthSquared() <= 1e-6f) return;
        Vector3 normalized = Vector3.Normalize(aim);
        if (Strikes.Aim(actors.Player, normalized))
        {
            ulong deedId = actors.PlayerDoing.Attack?.Deed ?? actors.PlayerDoing.Ready?.Deed ?? 0;
            if (deedId != 0 && deeds.TryGetValue(deedId, out ActiveDeed? deed))
                deed.Aim = normalized;
        }
    }

    /// <summary>Notifies <see cref="Pressure"/> when the player looks about while waiting-world time is held.</summary>
    internal void LooksAbout()
    {
        if (!actors.Disposed) Strikes.LooksAbout(actors.Player);
    }

    /// <summary>Checks whether <paramref name="enemy"/> currently holds a <see cref="Pressure"/> turn to begin <paramref name="action"/> against <paramref name="target"/>.</summary>
    internal bool HasTurn(Enemy enemy, ActionDefinition action, ActorId target)
    {
        if (actors.Disposed || !enemy.Alive) return false;
        if (actors.Roster.PresenceOf(enemy.ActorId) == Presence.Away || actors.Roster.PresenceOf(target) == Presence.Away) return false;
        (string, string) key = (enemy.Kind.Id, action.Id);
        if (!enemyAttackPreviews.TryGetValue(key, out Attack? preview))
        {
            if (!actors.TryGetRider(enemy.ActorId, out RiderActor rider)) return false;
            preview = BuildAttack(rider, action, 1f);
            enemyAttackPreviews[key] = preview;
        }
        return Strikes.HasTurn(enemy.ActorId, preview, target);
    }

    /// <summary>Starts an enemy attack against <paramref name="target"/> through <see cref="Strikes"/> (respecting <see cref="Pressure"/> and <see cref="Lunge"/>).</summary>
    internal bool BeginEnemy(Enemy enemy, ActionDefinition action, ActorId target, Vector3? aim = null)
    {
        if (actors.Disposed || !enemy.Alive) return false;
        if (Cooldown(enemy.ActorId, action.Id) > 0f) return false;
        return Strikes.Begin(enemy.ActorId, action.Id, out ulong deed, aim: aim, at: target) && deed != 0;
    }

    /// <summary>Marks <paramref name="enemy"/> as actively hunting <paramref name="target"/> in <see cref="Pressure"/>.</summary>
    internal void MarkHostile(ActorId enemy, ActorId target)
    {
        if (!actors.Disposed) Strikes.IsAfter(enemy, target);
    }

    /// <summary>Projects an actor's live <see cref="Doing"/> state for animation and HUD readers.</summary>
    internal DoingView ViewOf(ActorId who, Doing doing, ulong started)
    {
        if (doing.Attack is not { } attack) return new DoingView(null, ActionPhase.Ready, 0f, 0f, 1f, started);
        ActionDefinition? definition = actions.Action(attack.Name);
        float scale = deeds.TryGetValue(attack.Deed, out ActiveDeed? deed) ? deed.Scale : 1f;
        return DoingView.From(doing, definition, scale, started);
    }

    /// <summary>Steps all active actor guards, cooldowns, <see cref="Strikes"/> (and <see cref="Blasts"/>), and mid-phase <see cref="ActionEvent"/> cues.</summary>
    internal void Step(float seconds)
    {
        if (actors.Disposed || seconds <= 0f) return;

        StepCooldowns(seconds);
        StepGuards(seconds);
        try
        {
            Strikes.Step(seconds);
        }
        finally
        {
            pendingMeleeCrosshairFocus = null;
        }
        AdvanceDeedsAndCues();
    }

    /// <summary>Clears any active player action (scene switch or reset).</summary>
    internal void InterruptPlayer()
    {
        if (actors.Disposed) return;
        pendingPlayerReleaseDeed = 0;
        pendingMeleeCrosshairFocus = null;
        Strikes.Drops(actors.Player);
        Strikes.PutsAway(actors.Player);
        actors.PlayerDoing.Stops();
        actors.PlayerDoing.Guard?.Drops();
        if (latestDeedByActor.Remove(actors.Player, out ulong deed)) deeds.Remove(deed);
    }

    /// <summary>Clears cooldowns and active deeds on full run reset.</summary>
    internal void ResetPlayerState()
    {
        InterruptPlayer();
        foreach ((ActorId actor, string actionId) key in cooldowns.Keys.ToArray())
            if (key.actor == actors.Player) cooldowns.Remove(key);
        if (actors.TryGetRider(actors.Player, out RiderActor player))
            player.GuardBreath = player.GuardMaxBreath;
    }

    private void StepCooldowns(float seconds)
    {
        if (cooldowns.Count == 0) return;
        expiredCooldowns.Clear();
        foreach (KeyValuePair<(ActorId Actor, string Action), float> entry in cooldowns)
        {
            float next = entry.Value - seconds;
            if (next <= 0f) expiredCooldowns.Add(entry.Key);
            else cooldowns[entry.Key] = next;
        }
        for (int i = 0; i < expiredCooldowns.Count; i++) cooldowns.Remove(expiredCooldowns[i]);
        expiredCooldowns.Clear();
    }

    private void StepGuards(float seconds)
    {
        ReadOnlySpan<ActorId> awake = actors.Roster.Awake;
        for (int i = 0; i < awake.Length; i++)
        {
            ActorId who = awake[i];
            if (actors.Ledger.FateOf(who) != Fate.Alive || !actors.TryGetRider(who, out RiderActor rider)) continue;
            if (rider.Doing.Guard is null) continue;
            GuardNow now = GuardNowFor(rider);
            GuardStep step = rider.Doing.Guards(seconds, now);
            if (step.Spends > 0f)
                rider.GuardBreath = MathF.Max(0f, rider.GuardBreath - step.Spends);
            else if (rider.GuardBreath < rider.GuardMaxBreath)
                rider.GuardBreath = MathF.Min(rider.GuardMaxBreath, rider.GuardBreath + GuardBreathRecoveryPerSecond * seconds);
        }
    }

    private void AdvanceDeedsAndCues()
    {
        if (deeds.Count == 0) return;
        finishedDeeds.Clear();
        foreach (KeyValuePair<ulong, ActiveDeed> pair in deeds)
        {
            ulong deedId = pair.Key;
            ActiveDeed deed = pair.Value;
            if (!actors.TryGetRider(deed.Actor, out RiderActor rider))
            {
                finishedDeeds.Add(deedId);
                continue;
            }

            Doing doing = rider.Doing;
            bool sameAttack = doing.IsActing && doing.Attack is { } active && active.Deed == deedId;
            bool isHeldReady = doing.Ready is { } ready && ready.Deed == deedId;
            if (sameAttack && doing.IsRelease) deed.Released = true;
            bool interrupted = !sameAttack && !isHeldReady && doing.Is is DoingIs.Flinch or DoingIs.Stagger or DoingIs.Down;
            bool stillInFlight = HasShotForDeed(deedId);

            if (deed.Actor == actors.Player)
            {
                if (pendingPlayerReleaseDeed == deedId && (deed.Released || (!sameAttack && !isHeldReady)))
                    pendingPlayerReleaseDeed = 0;

                bool emitCues = !deed.StartedHeld || deed.Released;
                if (emitCues && !isHeldReady)
                {
                    float currentInto = sameAttack
                        ? doing.Into
                        : interrupted ? deed.LastInto : deed.TotalDuration;

                    if (!interrupted) EmitPlayerCues(deed, currentInto);
                    deed.LastInto = currentInto;
                }

                // Report melee swing end (for wall-hit blocked feel / miss notice) once the strike phase completes.
                if (deed.Action.Delivery.Kind == DeliveryKind.Melee && !deed.SwingReported && !interrupted)
                {
                    float strikeEnd = (deed.Action.Timing.Windup + deed.Action.Timing.Commit) * deed.Scale;
                    if (!sameAttack || doing.Is == DoingIs.Recovery || deed.LastInto >= strikeEnd - Due)
                    {
                        deed.SwingReported = true;
                        CheckPlayerMeleeWallAndMiss(deed);
                    }
                }
            }

            if (!sameAttack && !isHeldReady && !stillInFlight)
                finishedDeeds.Add(deedId);
        }

        for (int i = 0; i < finishedDeeds.Count; i++)
        {
            ulong id = finishedDeeds[i];
            if (deeds.Remove(id, out ActiveDeed? removed) && latestDeedByActor.TryGetValue(removed.Actor, out ulong latest) && latest == id)
                latestDeedByActor.Remove(removed.Actor);
        }
        finishedDeeds.Clear();
    }

    private void EmitPlayerCues(ActiveDeed deed, float elapsed)
    {
        ActionDefinition action = deed.Action;
        float landingAt = action.Timing.Windup * deed.Scale;
        if (!deed.LandingCued && landingAt - Due <= elapsed)
        {
            deed.LandingCued = true;
            onPlayerMoment?.Invoke(action.Id, "Landing", landingAt);
            if (action.Delivery.Kind == DeliveryKind.Melee && actors.Roster.PresenceOf(actors.Player) != Presence.Away)
                onNoise?.Invoke(actors.Player, action, actors.Roster.StandingOf(actors.Player).Feet);
        }
        foreach (ActionEvent cue in action.Cues)
        {
            float at = cue.Time(action.Timing, deed.Scale);
            if (at - Due > deed.CuedTo && at <= elapsed + Due)
                onPlayerMoment?.Invoke(action.Id, cue.Cue.ToString(), at);
        }
        deed.CuedTo = MathF.Max(deed.CuedTo, elapsed);
    }

    private void CheckPlayerMeleeWallAndMiss(ActiveDeed deed)
    {
        if (deed.HitAny)
        {
            onPlayerSwingEnded?.Invoke(deed.Action, true, false);
            return;
        }
        Vector3 eye = playerEye();
        Vector3 aim = deed.Aim.LengthSquared() > 1e-6f ? deed.Aim : Vector3.UnitZ;
        actors.Barriers.Clear(Reaching.Blow, eye, eye + aim * deed.Action.Delivery.Range, out SpatialHit wall);
        if (wall.Present)
        {
            onWorldImpact?.Invoke(eye, wall.Point, aim, VoxelImpactKind.Melee);
            onBurst?.Invoke(wall.Point);
            onPlayerSwingEnded?.Invoke(deed.Action, false, true);
        }
        else
        {
            onWorldImpact?.Invoke(eye, eye + aim * deed.Action.Delivery.Range, aim, VoxelImpactKind.Melee);
            onPlayerSwingEnded?.Invoke(deed.Action, false, false);
        }
    }

    private bool HasShotForDeed(ulong deedId)
    {
        ReadOnlySpan<Shot> activeShots = Strikes.Shots;
        for (int i = 0; i < activeShots.Length; i++)
            if (activeShots[i].Attack.Deed == deedId) return true;
        return false;
    }

    /// <summary>
    /// Strike-time crosshair-first target finder for first-person player melee ("the view is the attack"): checks an
    /// exact gaze ray first, then a 10 cm graze cylinder along the live aim, filtering strictly to targets that satisfy
    /// <see cref="Strikes"/>'s reach, half-arc, attitude, and wall occlusion rules so <see cref="Strikes"/> always hits
    /// the returned focus first.
    /// </summary>
    private ActorId? CrosshairTarget(ActorId striker, Attack attack, Vector3 aim, HashSet<ActorId> alreadyStruck)
    {
        if (aim.LengthSquared() < 1e-6f || actors.Roster.PresenceOf(striker) == Presence.Away) return null;
        Vector3 way = Vector3.Normalize(aim);
        Vector3 from = playerEye();
        float wallClear = actors.Barriers.Clear(attack.As, from, from + way * attack.Reach);
        Vector3 to = from + way * wallClear;
        actors.Roster.Near(actors.Place, from, attack.Reach, crosshairNear);

        ActorId? exact = FindAlongGaze(striker, attack, from, to, way, 0f, alreadyStruck);
        return exact ?? FindAlongGaze(striker, attack, from, to, way, CrosshairGrazeRadius, alreadyStruck);
    }

    private ActorId? FindAlongGaze(ActorId striker, Attack attack, Vector3 from, Vector3 to, Vector3 aim, float thickness, HashSet<ActorId> alreadyStruck)
    {
        ActorId? best = null;
        float bestDistance = float.MaxValue;
        foreach (ref readonly Standing met in crosshairNear.All)
        {
            if (met.Who == striker || met.Fate != Fate.Alive || alreadyStruck.Contains(met.Who) || BaseSpares(striker, met.Who)) continue;
            if (met.From(from) > attack.Reach || !WithinHalfArc(attack, aim, met.Middle - from, met.Body.Radius)) continue;
            float near = Lines.Near(from, to, met.Feet, met.Body, out Vector3 on);
            if (near > met.Body.Radius + thickness) continue;
            float dist = Vector3.Distance(from, on);
            if (dist >= bestDistance) continue;
            if (actors.Barriers.Stops(attack.As, from, met.Middle)) continue;
            best = met.Who;
            bestDistance = dist;
        }
        return best;
    }

    private static bool WithinHalfArc(Attack attack, Vector3 aim, Vector3 way, float radius)
    {
        Vector2 flat = new(way.X, way.Z), aimed = new(aim.X, aim.Z);
        float far = flat.Length();
        if (far <= radius || aimed.LengthSquared() < 1e-6f) return true;
        float off = MathF.Acos(Math.Clamp(Vector2.Dot(flat / far, Vector2.Normalize(aimed)), -1f, 1f));
        float most = attack.HalfArc + MathF.Asin(MathF.Min(1f, radius / far));
        return off <= most;
    }

    private GuardNow GuardNowFor(RiderActor rider) => new()
    {
        Values = rider.GuardConfig?.ToGuardValues() ?? PlayerGuardValues,
        Breath = rider.GuardBreath,
        Hands = rider.Doing.IsUnderWay ? GuardHands.Taken : GuardHands.Free,
    };

    private string NameOf(ActorId who) => actors.NameOf(who);

    private Vector3? OriginOfDeed(ulong deedId) => deeds.TryGetValue(deedId, out ActiveDeed? deed) ? deed.Origin : null;

    private void HandleHitOutcome(HitOutcome outcome)
    {
        if (deeds.TryGetValue(outcome.Deed, out ActiveDeed? deed))
            deed.HitAny = true;
        onBurst?.Invoke(outcome.Point);
        onHit?.Invoke(outcome);
    }

    private sealed class ActiveDeed(ActorId actor, ActionDefinition action, float scale, Vector3 aim, string? weaponId, bool startedHeld)
    {
        internal ActorId Actor { get; } = actor;
        internal ActionDefinition Action { get; } = action;
        internal float Scale { get; } = scale;
        internal Vector3 Aim { get; set; } = aim;
        internal string? WeaponId { get; } = weaponId;
        internal bool StartedHeld { get; } = startedHeld;
        internal bool Released { get; set; }
        internal HashSet<ActorId> StruckActors { get; } = [];
        internal float TotalDuration => Action.Duration * Scale;
        internal Vector3? Origin { get; set; }
        internal float CuedTo { get; set; } = -1f;
        internal float LastInto { get; set; }
        internal bool LandingCued { get; set; }
        internal bool HitAny { get; set; }
        internal bool SwingReported { get; set; }
    }
}
