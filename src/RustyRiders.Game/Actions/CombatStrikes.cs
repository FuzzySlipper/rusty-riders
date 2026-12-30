using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Entities;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Enemies;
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
    private readonly Nearby crosshairNear = new();

    private PhysicsProps? props;
    private Action<HitOutcome>? onHit;
    private Action<string, string, float>? onPlayerMoment;
    private Action<Vector3>? onBurst;
    private Action<ActionDefinition, bool, bool>? onPlayerSwingEnded;
    private Action<ActionDefinition, string>? onPlayerPropHit;
    private Action<ActionDefinition>? onPlayerFired;
    private Action<ActionDefinition>? onPlayerMissed;
    private Action<string?>? onPlayerReload;
    private Func<string, bool>? spendPlayerRounds;
    private Func<string, int>? getPlayerRounds;
    private string? pendingPlayerWeaponId;
    private Vector3 pendingPlayerAim = -Vector3.UnitZ;
    private ulong lastPlayerStartedDeed;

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

    internal void AttachProps(PhysicsProps? rangeProps) => props = rangeProps;

    internal void BindPlayerCallbacks(
        Action<HitOutcome>? hit,
        Action<string, string, float>? moment,
        Action<Vector3>? burst,
        Action<ActionDefinition, bool, bool>? swingEnded,
        Action<ActionDefinition, string>? propHit,
        Action<ActionDefinition>? fired,
        Action<ActionDefinition>? missed,
        Action<string?>? reload,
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
        onPlayerReload = reload;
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

    /// <summary>Starts a player weapon or spell action through <see cref="Strikes"/>, prioritising any crosshair target for melee.</summary>
    internal bool BeginPlayer(ActionDefinition action, Vector3 aim, string? weaponId, out ulong started, bool holds = false)
    {
        started = 0;
        if (actors.Disposed) return false;
        ActorId? crosshairTarget = action.Delivery.Kind == DeliveryKind.Melee
            ? CrosshairTarget(actors.Player, action.Delivery.Range, aim)
            : null;
        pendingPlayerWeaponId = weaponId;
        pendingPlayerAim = aim.LengthSquared() > 1e-6f ? Vector3.Normalize(aim) : -Vector3.UnitZ;
        try
        {
            bool accepted = Strikes.Begin(actors.Player, action.Id, out started, aim: pendingPlayerAim, at: crosshairTarget, holds: holds);
            if (accepted && started != 0) lastPlayerStartedDeed = started;
            return accepted && started != 0;
        }
        finally
        {
            pendingPlayerWeaponId = null;
        }
    }

    /// <summary>Updates the player's live aim during windup/strike so blows and shots go where the crosshair points.</summary>
    internal void SyncPlayerAim(Vector3 aim)
    {
        if (actors.Disposed || !actors.PlayerDoing.IsActing || aim.LengthSquared() <= 1e-6f) return;
        Vector3 normalized = Vector3.Normalize(aim);
        if (Strikes.Aim(actors.Player, normalized)
            && actors.PlayerDoing.Attack is { } attack
            && deeds.TryGetValue(attack.Deed, out ActiveDeed? deed))
        {
            deed.Aim = normalized;
        }
    }

    /// <summary>Notifies <see cref="Pressure"/> when the player looks about while waiting-world time is held.</summary>
    internal void LooksAbout()
    {
        if (!actors.Disposed) Strikes.LooksAbout(actors.Player);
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
        Strikes.Step(seconds);
        AdvanceDeedsAndCues();
    }

    /// <summary>Clears any active player action (scene switch or reset).</summary>
    internal void InterruptPlayer()
    {
        if (actors.Disposed) return;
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
            bool interrupted = !sameAttack && doing.Is is DoingIs.Flinch or DoingIs.Stagger or DoingIs.Down;
            bool stillInFlight = HasShotForDeed(deedId);

            if (deed.Actor == actors.Player)
            {
                float currentInto = sameAttack
                    ? doing.Into
                    : interrupted ? deed.LastInto : deed.TotalDuration;

                if (!interrupted) EmitPlayerCues(deed, currentInto);
                deed.LastInto = currentInto;

                // Report melee swing end (for wall-hit blocked feel / miss notice) once the strike phase completes.
                if (deed.Action.Delivery.Kind == DeliveryKind.Melee && !deed.SwingReported && !interrupted)
                {
                    float strikeEnd = (deed.Action.Timing.Windup + deed.Action.Timing.Commit) * deed.Scale;
                    if (!sameAttack || doing.Is == DoingIs.Recovery || currentInto >= strikeEnd - Due)
                    {
                        deed.SwingReported = true;
                        CheckPlayerMeleeWallAndMiss(deed);
                    }
                }
            }

            if (!sameAttack && !stillInFlight)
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
            onBurst?.Invoke(wall.Point);
            onPlayerSwingEnded?.Invoke(deed.Action, false, true);
        }
        else
        {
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
    /// Crosshair-first target finder for first-person player melee ("the view is the attack"): checks an exact gaze ray
    /// first, then a 10 cm graze cylinder along the gaze line, both occluded by walls via <see cref="Barriers"/>.
    /// </summary>
    private ActorId? CrosshairTarget(ActorId striker, float range, Vector3 aim)
    {
        if (aim.LengthSquared() < 1e-6f || actors.Roster.PresenceOf(striker) == Presence.Away) return null;
        Vector3 way = Vector3.Normalize(aim);
        Vector3 from = playerEye();
        float wallClear = actors.Barriers.Clear(Reaching.Blow, from, from + way * range);
        Vector3 to = from + way * wallClear;
        actors.Roster.Near(actors.Place, (from + to) * 0.5f, wallClear * 0.5f + 1.5f, crosshairNear);

        ActorId? exact = FindAlongGaze(striker, from, to, 0f);
        return exact ?? FindAlongGaze(striker, from, to, CrosshairGrazeRadius);
    }

    private ActorId? FindAlongGaze(ActorId striker, Vector3 from, Vector3 to, float thickness)
    {
        ActorId? best = null;
        float bestDistance = float.MaxValue;
        foreach (ref readonly Standing met in crosshairNear.All)
        {
            if (met.Who == striker || met.Fate != Fate.Alive || Spares(striker, met.Who)) continue;
            float near = Lines.Near(from, to, met.Feet, met.Body, out Vector3 on);
            if (near > met.Body.Radius + thickness) continue;
            float dist = Vector3.Distance(from, on);
            if (dist >= bestDistance) continue;
            if (actors.Barriers.Stops(Reaching.Blow, from, met.Middle)) continue;
            best = met.Who;
            bestDistance = dist;
        }
        return best;
    }

    private GuardNow GuardNowFor(RiderActor rider) => new()
    {
        Values = rider.GuardConfig?.ToGuardValues() ?? PlayerGuardValues,
        Breath = rider.GuardBreath,
        Hands = rider.Doing.IsUnderWay ? GuardHands.Taken : GuardHands.Free,
    };

    private string NameOf(ActorId who) => actors.TryGetRider(who, out RiderActor rider) ? rider.Name : who.ToString();

    private Vector3? OriginOfDeed(ulong deedId) => deeds.TryGetValue(deedId, out ActiveDeed? deed) ? deed.Origin : null;

    private void HandleHitOutcome(HitOutcome outcome)
    {
        if (deeds.TryGetValue(outcome.Deed, out ActiveDeed? deed))
            deed.HitAny = true;
        onBurst?.Invoke(outcome.Point);
        onHit?.Invoke(outcome);
    }

    private sealed class ActiveDeed(ActorId actor, ActionDefinition action, float scale, Vector3 aim, string? weaponId)
    {
        internal ActorId Actor { get; } = actor;
        internal ActionDefinition Action { get; } = action;
        internal float Scale { get; } = scale;
        internal Vector3 Aim { get; set; } = aim;
        internal string? WeaponId { get; } = weaponId;
        internal float TotalDuration => Action.Duration * Scale;
        internal Vector3? Origin { get; set; }
        internal float CuedTo { get; set; } = -1f;
        internal float LastInto { get; set; }
        internal bool LandingCued { get; set; }
        internal bool HitAny { get; set; }
        internal bool SwingReported { get; set; }
    }
}
