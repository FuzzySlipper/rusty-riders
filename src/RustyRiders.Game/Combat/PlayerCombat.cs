using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.FirstPerson;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Content;
using RustyRiders.Game.Held;
using RustyRiders.Game.Input;
using RustyRiders.Game.Items;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyWorlds.Actors;
using RustyWorlds.Holding;
using ActorHands = RustyWorlds.Actors.Hands;

namespace RustyRiders.Game.Combat;

/// <summary>
/// The player's fighting: one weapon at a time in the right hand (leaving <see cref="ActorHands.Left"/> ready for
/// future off-hand items), backed by <see cref="HeldHands"/> for lower/swap/raise transitions and resumable reload work,
/// <see cref="CombatStrikes"/> and <see cref="Doing"/> for real combat timing, <see cref="BodyMotion"/> for gait/landing
/// and resolved blow feedback, and <see cref="HeldView"/> for viewmodel presentation, projectiles and training dummies.
/// </summary>
internal sealed class PlayerCombat : IDisposable
{
    // The two held looks and the arms are the first objects; projectiles and dummies follow.
    private const ulong FirstObjectId = 3_000_000;
    private const float ProjectileRenderSpeedLimit = 500f;
    private const float Due = 1e-4f;

    private readonly IEngineContext engine;
    private readonly CombatDefinition definition;
    private readonly MechanicsDefinition mechanics;
    private readonly PlayerVitals vitals;
    private readonly Walker walker;
    private readonly Inventory inventory;
    private readonly List<(string Action, string Moment, float At)> moments = [];
    private readonly List<BlowCue> pendingStepCues = [];
    private readonly Dictionary<string, int> loaded = [];
    private readonly List<Appearance> appearances = [];
    private readonly HeldHands hands;
    private readonly HeldView held;
    private readonly Appearance projectile, dummy;
    private LevelRoster? actors;
    private CombatStrikes? combat;
    private ActiveReload? activeReload;
    private bool bufferingStepCues;
    private ulong actionCount;
    private ulong bursts;
    private string notice = "";
    private double noticeLeft;

    internal PlayerCombat(IEngineContext engine, CombatDefinition definition, MechanicsDefinition mechanics, PlayerVitals vitals, Walker walker,
        Inventory inventory)
    {
        this.inventory = inventory;
        this.engine = engine;
        this.definition = definition;
        this.mechanics = mechanics;
        this.vitals = vitals;
        this.walker = walker;
        walker.BindBodyMotion(definition.Held.BodyMotion, definition.Held.Motion);
        hands = new HeldHands(itemId => definition.Held.Holding.SpecOf(itemId, definition.Items));
        held = new HeldView(engine, definition.Held, FirstObjectId);
        projectile = Primitive(PrimitiveGeometry.Sphere, [1f, .7f, .35f]);
        dummy = Primitive(PrimitiveGeometry.Cube, definition.Dummy.Color);
        Reset();
    }

    internal ActionCatalog Actions => definition.Actions;
    internal IReadOnlyList<TrainingDummy> Dummies => actors?.Dummies ?? [];
    /// <summary>The player's single authoritative <see cref="RustyWorlds.Actors.Doing"/> in the active scene.</summary>
    internal Doing? Doing => actors?.PlayerDoing;
    /// <summary>The player's authoritative <see cref="HeldHands"/> transition and reload-work state.</summary>
    internal HeldHands Hands => hands;
    /// <summary>The shared <see cref="BodyMotion"/> driving camera <see cref="RustyWorlds.Moving.ViewOffset"/> and per-hand motion.</summary>
    internal BodyMotion Motion => walker.BodyMotion;
    /// <summary>Result of the most recent <see cref="StepHands"/> call.</summary>
    internal HeldStep LastHandStep { get; private set; }
    /// <summary>Whether any player weapon/spell action, held-ready cast or reload work is under way (<see cref="Doing.IsActing"/>, <see cref="Doing.Ready"/> or <see cref="HeldHands.IsWorking"/>).</summary>
    internal bool Busy => Doing?.IsActing == true || Doing?.Ready is not null || hands.IsWorking;
    /// <summary>Whether the player's combat action or reload needs waiting-world time to advance.</summary>
    internal bool WantsActionTime => Doing?.IsActing == true || hands.IsWorking || (combat is not null && combat.HasPendingPlayerRelease);
    /// <summary>Whether either hand is actively lowering/raising/regripping or holds a pending weapon swap whose blocker has cleared.</summary>
    internal bool ChangingHands =>
        hands.IsChanging
        || (!string.Equals(hands.RequestedOf(ActorHands.Right), hands.ShownOf(ActorHands.Right), StringComparison.Ordinal)
            && (Doing is null || Doing.Is == DoingIs.Free));
    /// <summary>Whether a gun reload is actively running on <see cref="HeldHands.BeginWork"/>.</summary>
    internal bool Reloading => activeReload is not null || hands.IsWorking;
    /// <summary>Whether the currently equipped weapon opts into <see cref="Guard"/>.</summary>
    internal bool CanGuard => RequestedWeapon.Weapon?.Guard is not null;
    /// <summary>Whether the equipped weapon's action uses press-and-release (<see cref="ActionDefinition.HoldsReady"/> or <see cref="ActionDefinition.IsChannel"/>).</summary>
    internal bool NeedsAttackRelease =>
        definition.Actions.Action(RequestedWeapon.Weapon!.Action) is { } action && (action.HoldsReady || action.IsChannel);
    /// <summary>Whether an active or requested player guard needs waiting-world time to advance.</summary>
    internal bool GuardWantsTime => Doing?.Guard?.WantsTime == true;
    /// <summary>How many weapon actions or reloads have begun since the last reset (for timing and buffering checks).</summary>
    internal ulong ActionCount => actionCount;
    /// <summary>Total impact particle bursts emitted since creation (diagnostics and tests).</summary>
    internal ulong BurstCount => bursts;
    internal HeldView View => held;
    internal ActionDefinition? Action(string id) => definition.Actions.Action(id);

    /// <summary>The scene's roster and shared <see cref="CombatStrikes"/> are where hits now resolve.</summary>
    internal void Enter(LevelRoster levelActors, CombatStrikes levelCombat)
    {
        combat?.BindPlayerCallbacks(null, null, null, null, null, null, null, null, null);
        actors = levelActors;
        combat = levelCombat;
        combat.BindPlayerCallbacks(
            HandleHit,
            Moment,
            Burst,
            HandleSwingEnded,
            HandlePropHit,
            HandleFired,
            HandleMissed,
            SpendRound,
            GetLoadedRounds);
        activeReload = null;
        pendingStepCues.Clear();
        bufferingStepCues = false;
        LastHandStep = default;
        hands.Equip(ActorHands.Right, RequestedWeapon.Id);
        hands.Equip(ActorHands.Left, null);
        walker.CutMotion();
        held.Reset();
        held.Unpublished(); // the old scene's disposal published a snapshot without the arms
        SyncShownWeaponState();
    }

    /// <summary>Detaches the current scene's roster and combat coordinator before disposal (run reset or shutdown).</summary>
    internal void Detach()
    {
        combat?.BindPlayerCallbacks(null, null, null, null, null, null, null, null, null);
        combat = null;
        actors = null;
        activeReload = null;
    }

    /// <summary>The kit as it starts: its weapon immediately ready in the right hand and every magazine full.</summary>
    internal void Reset()
    {
        combat?.ResetPlayerState();
        activeReload = null;
        pendingStepCues.Clear();
        bufferingStepCues = false;
        LastHandStep = default;
        hands.Equip(ActorHands.Right, definition.Kit.Hand);
        hands.Equip(ActorHands.Left, null);
        walker.CutMotion();
        held.Reset();
        loaded.Clear();
        moments.Clear();
        actionCount = 0;
        notice = "";
        noticeLeft = 0;
        SyncShownWeaponState();
    }

    /// <summary>Equips every authored weapon and refills health, ammunition, charge and magazines (combat range armory).</summary>
    internal void EquipAllAndRefill()
    {
        inventory.EquipAllWeapons();
        foreach (TrackDefinition track in mechanics.Tracks)
            vitals.Stats.Restore(track.Id, vitals.Stats.Track(track.Id).MaximumValue, "armory");
        loaded.Clear();
    }

    /// <summary>Whether the currently shown weapon takes both hands: the off hand holds its off grip too.</summary>
    internal bool TwoHanded => ShownWeapon.Weapon!.TwoHanded;

    /// <summary>Requests carried weapon <paramref name="index"/> in the right hand via <see cref="HeldHands.Select"/>, lowering the old weapon cleanly and interrupting any active reload or guard.</summary>
    internal void Select(int index)
    {
        if (index < 0 || index >= inventory.Weapons.Count) return;
        Select(inventory.Weapons[index].Id);
    }

    /// <summary>Requests carried weapon <paramref name="weaponId"/> in the right hand via <see cref="HeldHands.Select"/>.</summary>
    internal void Select(string weaponId)
    {
        if (inventory.Weapons.All(w => w.Id != weaponId)) return;
        string? requestedBefore = hands.RequestedOf(ActorHands.Right);
        bool interrupted = hands.Select(ActorHands.Right, weaponId);
        bool changed = !string.Equals(requestedBefore, weaponId, StringComparison.Ordinal);
        if (interrupted || changed)
        {
            activeReload = null;
            if (Doing?.Ready is not null) CancelHeld();
            ReleaseGuard();
            SyncShownWeaponState();
        }
    }

    /// <summary>Immediately puts carried weapon <paramref name="index"/> ready in the right hand with no swap transition (spawn or setup helpers).</summary>
    internal void Equip(int index)
    {
        if (index < 0 || index >= inventory.Weapons.Count) return;
        activeReload = null;
        CancelHeld();
        hands.Equip(ActorHands.Right, inventory.Weapons[index].Id);
        SyncShownWeaponState();
    }

    /// <summary>Whether <paramref name="item"/> is the weapon requested in the right hand.</summary>
    internal bool Holds(ItemDefinition item) => RequestedWeapon == item;

    /// <summary>The weapon requested in the right hand and, for a gun, its rounds loaded and magazine size.</summary>
    internal (ItemDefinition Item, int Loaded, int Size) Held
    {
        get
        {
            ItemDefinition active = RequestedWeapon;
            return (active, Loaded(active), active.Weapon!.Magazine?.Size ?? 0);
        }
    }

    /// <summary>The weapon's action or reload under way: its phase label and how far through it is (0 to 1), or none.</summary>
    internal (string Label, float Progress)? Acting
    {
        get
        {
            DoingView view = CurrentView();
            if (view.Current is { } current)
                return (view.Phase == ActionPhase.Windup ? current.WindupLabel : current.CommitLabel, view.PhaseProgress);
            if (Doing?.Ready is { } ready && definition.Actions.Action(ready.Name) is { } readyDef)
                return (readyDef.WindupLabel, 1f);
            return null;
        }
    }

    /// <summary>Checks whether the weapon in hand can start its action right now via <see cref="HeldHands.CanAct"/>, without spending costs or starting it.</summary>
    internal (ActionRefusal Kind, string? AuthoredNotice) CheckUse()
    {
        ItemDefinition active = RequestedWeapon;
        ActionDefinition action = definition.Actions.Action(active.Weapon!.Action)!;
        if (combat is null || actors is null || actors.Disposed) return (ActionRefusal.Busy, null);
        if (hands.IsWorking || !hands.CanAct(ActorHands.Right, Doing, NeedsHandsFor(active)))
            return (ActionRefusal.Busy, null);
        ActionRefusal readiness = combat.Readiness(actors.Player, action);
        if (readiness != ActionRefusal.None) return (readiness, null);
        if (action.Cost.Rounds > Loaded(active))
            return CheckReload().Kind == ActionRefusal.None ? (ActionRefusal.None, null) : (ActionRefusal.Cost, definition.Text.Empty);
        foreach ((string track, int amount) in action.Cost.Tracks)
            if (vitals.Stats.Track(track).ValueInt < amount)
                return (ActionRefusal.Cost, Template.Fill(definition.Text.Short, ("track", mechanics.Tracks.First(t => t.Id == track).Name)));
        return (ActionRefusal.None, null);
    }

    /// <summary>Checks whether the weapon in hand can reload right now via <see cref="HeldHands.CanAct"/>, without starting it.</summary>
    internal (ActionRefusal Kind, string? AuthoredNotice) CheckReload()
    {
        ItemDefinition active = RequestedWeapon;
        if (combat is null || actors is null || actors.Disposed) return (ActionRefusal.Busy, null);
        if (hands.IsWorking || !hands.CanAct(ActorHands.Right, Doing, ActorHands.Both))
            return (ActionRefusal.Busy, null);
        if (active.Weapon is not { Reload: not null, Magazine: { } magazine }) return (ActionRefusal.Cost, null);
        if (Loaded(active) >= magazine.Size) return (ActionRefusal.Cost, null);
        if (vitals.Stats.Track(magazine.Track).ValueInt <= 0)
            return (ActionRefusal.Cost, Template.Fill(definition.Text.Short, ("track", mechanics.Tracks.First(t => t.Id == magazine.Track).Name)));
        return (ActionRefusal.None, null);
    }

    /// <summary>Uses the weapon in hand. Returns the world seconds the action costs, or null when it could not start.</summary>
    internal float? Use(bool? holds = null)
    {
        if (combat is null || actors is null || actors.Disposed) return null;
        ItemDefinition active = RequestedWeapon;
        ActionDefinition action = definition.Actions.Action(active.Weapon!.Action)!;
        if (hands.IsWorking || !hands.CanAct(ActorHands.Right, Doing, NeedsHandsFor(active))) return null;
        if (combat.Readiness(actors.Player, action) != ActionRefusal.None) return null;
        if (action.Cost.Rounds > Loaded(active))
            return Reload() ?? Notice(definition.Text.Empty);
        foreach ((string track, int amount) in action.Cost.Tracks)
            if (vitals.Stats.Track(track).ValueInt < amount)
                return Notice(Template.Fill(definition.Text.Short, ("track", mechanics.Tracks.First(t => t.Id == track).Name)));
        return Begin(active, action, holds ?? action.HoldsReady);
    }

    /// <summary>Releases a held-ready cast or ends an active channelled cast early through <see cref="Strikes.LetsGo"/>.</summary>
    internal bool ReleaseAttack() => combat is not null && combat.ReleasePlayer(walker.Forward);

    /// <summary>Puts away any readied/readying cast or ends a channel cleanly when gameplay keys are lost.</summary>
    internal bool CancelHeld() => combat is not null && combat.CancelPlayerHeld();

    /// <summary>Reloads the gun in hand on <see cref="HeldHands.BeginWork"/>. Returns the world seconds it costs, or null when there is nothing to do.</summary>
    internal float? Reload()
    {
        if (combat is null || actors is null || actors.Disposed) return null;
        ItemDefinition active = RequestedWeapon;
        if (hands.IsWorking || !hands.CanAct(ActorHands.Right, Doing, ActorHands.Both)) return null;
        if (active.Weapon is not { Reload: { } reloadId, Magazine: { } magazine }) return null;
        if (Loaded(active) >= magazine.Size || vitals.Stats.Track(magazine.Track).ValueInt <= 0) return null;

        ActionDefinition reloadAction = definition.Actions.Action(reloadId)!;
        float scale = MathF.Max(0.25f, (float)vitals.Stats.Stat(ActorStats.ActionTimeStat).Value);
        actionCount++;
        activeReload = new ActiveReload(active.Id, reloadAction, scale, actionCount);
        hands.BeginWork(ActorHands.Right, needsHands: ActorHands.Both, regripSeconds: 0f);
        return reloadAction.Duration * scale;
    }

    /// <summary>Raises the player's guard on <see cref="Doing.Guard"/> when the equipped weapon opts in.</summary>
    internal bool PressGuard()
    {
        if (!CanGuard || Busy || ChangingHands || Doing?.Guard is not { } guard) return false;
        guard.Press();
        return true;
    }

    /// <summary>Releases the player's guard on <see cref="Doing.Guard"/>.</summary>
    internal void ReleaseGuard() => Doing?.Guard?.Release();

    private void SyncShownWeaponState()
    {
        ItemDefinition shown = ShownWeapon;
        actors?.ConfigurePlayerGuard(shown.Weapon?.Guard);
        string? motionId = shown.Weapon is { } w && definition.Held.Look(w.Look) is { } look ? look.Motion : null;
        walker.SelectMotionFamily(motionId);
    }

    /// <summary>Begins buffering <see cref="BlowCue"/>s during <see cref="CombatStrikes.Step"/> so they fire immediately after <see cref="Walker.Step"/> advances <see cref="BodyMotion"/> once.</summary>
    internal void BeginStepCues()
    {
        pendingStepCues.Clear();
        bufferingStepCues = true;
    }

    /// <summary>Flushes buffered same-step <see cref="BlowCue"/>s into <see cref="Walker.TriggerMotion"/> so freshly triggered impact hitstop takes effect on <see cref="RustyWorlds.Time.PlayTime.Rate"/>.</summary>
    internal void FlushStepCues()
    {
        bufferingStepCues = false;
        for (int i = 0; i < pendingStepCues.Count; i++)
            walker.TriggerMotion(pendingStepCues[i]);
        pendingStepCues.Clear();
    }

    /// <summary>A training dummy standing at <paramref name="feet"/> in the active <see cref="LevelRoster"/> (developer setups).</summary>
    internal TrainingDummy AddDummy(Vector3 feet)
    {
        if (actors is null || actors.Disposed)
            throw new InvalidOperationException("Cannot add a training dummy without an active level roster.");
        return actors.SpawnDummy(definition.Dummy, mechanics, feet);
    }

    /// <summary>Updates the player's live aim inside <see cref="Strikes"/> before stepping combat.</summary>
    internal void SyncAim() => combat?.SyncPlayerAim(walker.Forward);

    /// <summary>Notifies <see cref="Pressure"/> when the player turns while waiting-world time stands still.</summary>
    internal void LooksAbout() => combat?.LooksAbout();

    /// <summary>
    /// Steps <see cref="HeldHands"/> BEFORE <see cref="CombatStrikes.Step"/> on each admitted world step, advancing any
    /// active reload strictly by <see cref="HandStep.WorkAvailable"/> and cancelling cleanly on interruption.
    /// </summary>
    internal HeldStep StepHands(float seconds)
    {
        if (seconds <= 0f) return default;
        string? shownBefore = hands.ShownOf(ActorHands.Right);
        HeldStep step = hands.Step(seconds, Doing);
        LastHandStep = step;
        if (!string.Equals(shownBefore, hands.ShownOf(ActorHands.Right), StringComparison.Ordinal))
            SyncShownWeaponState();

        if (step.Right.Interrupted)
        {
            activeReload = null;
            return step;
        }

        if (activeReload is { } reload)
        {
            if (!hands.IsWorking || !string.Equals(hands.ShownOf(ActorHands.Right), reload.WeaponId, StringComparison.Ordinal))
            {
                activeReload = null;
            }
            else if (step.Right.WorkAvailable > 0f)
            {
                AdvanceReload(reload, step.Right.WorkAvailable);
            }
        }

        return step;
    }

    /// <summary>Advances clip-led arm timing on admitted world seconds.</summary>
    internal void StepHeld(float seconds) => held.Step(seconds);

    /// <summary>Builds <see cref="ActionCalm"/> for <see cref="BodyMotion"/> from live <see cref="HeldHands"/> and <see cref="Doing"/> state.</summary>
    internal ActionCalm CurrentCalm(bool usingThing, bool crouched)
    {
        float aiming = walker.Input.Controls.Held(RidersControls.FineAim) ? 1f : 0f;
        return ActionCalm.From(hands, Doing, aiming: aiming, usingThing: usingThing, crouched: crouched);
    }

    /// <summary>Reads and consumes any knockback/blow push owed to the player this step from <see cref="Doing.Goes"/>.</summary>
    internal Vector3 TakePush() => Doing?.Goes() ?? Vector3.Zero;

    /// <summary>The weapon's action moments (its landing and its events' cues) since this was last read, taken.</summary>
    internal IReadOnlyList<(string Action, string Moment, float At)> TakeMoments()
    {
        var taken = moments.ToArray();
        moments.Clear();
        return taken;
    }

    /// <summary>Counts down the hit notice in host seconds (it is presentation, not world state).</summary>
    internal void Present(double hostSeconds) => noticeLeft = Math.Max(0, noticeLeft - hostSeconds);

    /// <summary>Developer preview command (<c>riders.dev.held.feel</c>): plays weapon-led feedback and triggers the matching <see cref="BodyMotion"/> blow cue.</summary>
    internal void TriggerDeveloperFeel(int hand, FeedbackKind kind)
    {
        held.Feel(hand, kind);
        BlowOutcome outcome = kind switch
        {
            FeedbackKind.Struck => BlowOutcome.HitFlesh,
            FeedbackKind.Blocked => BlowOutcome.HitSolid,
            _ => BlowOutcome.Fired,
        };
        ActorHands targetHand = hand == HeldView.OffHand ? ActorHands.Left : ActorHands.Right;
        Vector3 localDir = outcome == BlowOutcome.Fired ? -Vector3.UnitZ : Vector3.Normalize(new(-1f, -0.15f, -0.2f));
        TriggerBlow(new BlowCue(outcome, targetHand, localDir, Weight: 1f));
    }

    /// <summary>Held weapons (camera space, viewmodel layer), player projectiles from <see cref="Strikes"/> and dummies as they stand now.</summary>
    internal IEnumerable<AppearanceFact> Facts()
    {
        CombatPresentation p = definition.Presentation;
        foreach (AppearanceFact fact in held.Facts(
            hands,
            LookOf,
            TwoHanded,
            !walker.Flying,
            Doing,
            CurrentView(),
            walker.BodyMotion.RightHand,
            walker.BodyMotion.LeftHand))
        {
            yield return fact;
        }
        ulong id = FirstObjectId + 4;
        if (combat is not null && actors is { Disposed: false })
        {
            foreach (Shot shot in combat.Strikes.Shots.ToArray())
            {
                if (shot.By != actors.Player || shot.Attack.Speed >= ProjectileRenderSpeedLimit) continue;
                yield return new AppearanceFact(id++, false, 0, new Transform(shot.At, Quaternion.Identity, new Vector3(p.ProjectileSize)),
                    projectile, true, RenderLayer.Scene);
            }
        }
        foreach (TrainingDummy target in Dummies)
            yield return new AppearanceFact(id++, false, 0, target.Transform, dummy, true, RenderLayer.Scene);
    }

    /// <summary>The weapon in hand and its load, the carried ammunition and charge, the action in progress and the latest hit.</summary>
    internal (string Hand, string Supplies, string Action, string Notice) Hud()
    {
        CombatMessages text = definition.Text;
        ItemDefinition active = RequestedWeapon;
        string hand = active.Weapon!.Magazine is { } magazine
            ? $"{active.Name} {Template.Fill(text.Loaded, ("loaded", Loaded(active)), ("size", magazine.Size))}"
            : active.Name;
        string supplies = string.Join("  ", mechanics.Tracks.Where(t => t.Id != ActorStats.HealthTrack).Select(t =>
            Template.Fill(text.Carried, ("name", t.Name), ("value", vitals.Stats.Track(t.Id).ValueInt))));
        return (hand, supplies, Acting?.Label ?? "", noticeLeft > 0 ? notice : "");
    }

    /// <summary>Each held look's actions, from the weapons that show it (the developer motion viewer's choices).</summary>
    internal IReadOnlyDictionary<string, string[]> LookUses() => definition.Items.Items.Where(i => i.Weapon is not null)
        .GroupBy(i => i.Weapon!.Look)
        .ToDictionary(g => g.Key, g => g.SelectMany(i => new[] { i.Weapon!.Action, i.Weapon.Reload }).OfType<string>().Distinct().ToArray());

    /// <summary>
    /// Under rusty dev an edited held-presentation file (declared live content) arrives here instead of a restart: the
    /// files are read again, validated as at load, and the changed ones' values taken into the catalog the view holds.
    /// Returns what needs a restart, or why the content did not load (the last usable values are kept).
    /// </summary>
    internal string[] ReloadHeld(IReadOnlySet<string> changed)
    {
        try
        {
            HeldCatalog fresh = HeldCatalog.Load(engine);
            CombatDefinition.ValidateHeld(fresh, definition.Items, definition.Actions);
            string[] problems = definition.Held.Refresh(fresh, changed);
            if (changed.Contains(BodyMotionDefinition.Path) || changed.Contains(HeldMotionCatalog.Path))
                walker.RefreshBodyMotion(definition.Held.BodyMotion, definition.Held.Motion);
            SyncShownWeaponState();
            return problems;
        }
        catch (Exception error) when (error is InvalidOperationException or EngineCallException)
        {
            return [$"not reloaded: {error.Message}"];
        }
    }

    /// <summary>
    /// Reconciles the equipped hand with <see cref="Inventory.Weapons"/> after a drop or container transfer: if the
    /// active weapon left the player's pack, immediately switches to a remaining carried weapon so attacks and
    /// viewmodels never keep using a removed weapon.
    /// </summary>
    internal void SyncWithInventory()
    {
        string? requested = hands.RequestedOf(ActorHands.Right);
        string? shown = hands.ShownOf(ActorHands.Right);
        bool requestedCarried = requested is not null && inventory.HasWeapon(requested);
        bool shownCarried = shown is not null && inventory.HasWeapon(shown);
        if (requestedCarried && shownCarried) return;

        ItemDefinition replacement = requestedCarried
            ? definition.Items.Item(requested!)!
            : inventory.Weapons.Count > 0 ? inventory.Weapons[0] : definition.Items.Item(definition.Kit.Hand)!;
        activeReload = null;
        if (hands.IsWorking) hands.EndWork(ActorHands.Right);
        hands.Equip(ActorHands.Right, replacement.Id);
        hands.Equip(ActorHands.Left, null);
        SyncShownWeaponState();
    }

    /// <summary>Once the held looks are in the published snapshot, their motion follows the authoritative <see cref="Doing"/> state.</summary>
    internal void Animate() => held.Animate(Doing, CurrentView());

    /// <summary>Converted weapon models that could not be opened (they fall back to their boxes).</summary>
    internal IReadOnlyList<string> Problems => held.Problems;

    public void Dispose()
    {
        Detach();
        held.Dispose();
        foreach (Appearance appearance in appearances) appearance.Dispose();
    }

    private ItemDefinition RequestedWeapon =>
        (hands.RequestedOf(ActorHands.Right) is string id && inventory.HasWeapon(id) ? definition.Items.Item(id) : null)
        ?? (inventory.Weapons.Count > 0 ? inventory.Weapons[0] : null)
        ?? definition.Items.Item(definition.Kit.Hand)!;

    private ItemDefinition ShownWeapon =>
        (hands.ShownOf(ActorHands.Right) is string id && inventory.HasWeapon(id) ? definition.Items.Item(id) : null)
        ?? RequestedWeapon;

    private string LookOf(string? itemId) =>
        itemId is not null && definition.Items.Item(itemId)?.Weapon is { } weapon ? weapon.Look : "";

    private static ActorHands NeedsHandsFor(ItemDefinition item) =>
        item.Weapon!.TwoHanded ? ActorHands.Both : ActorHands.Right;

    private static ActorHands HandFor(ItemDefinition item) =>
        item.Weapon!.TwoHanded ? ActorHands.Both : ActorHands.Right;

    private DoingView CurrentView()
    {
        if (activeReload is { } reload)
            return reload.ToDoingView();
        return combat is not null && actors is { Disposed: false }
            ? combat.ViewOf(actors.Player, actors.PlayerDoing, actionCount)
            : DoingView.Idle;
    }

    // A gun comes with a full magazine the first time it is held.
    private int Loaded(ItemDefinition item) =>
        loaded.TryGetValue(item.Id, out int rounds) ? rounds : loaded[item.Id] = item.Weapon!.Magazine?.Size ?? 0;

    private int GetLoadedRounds(string weaponId) =>
        definition.Items.Item(weaponId) is { } item ? Loaded(item) : 0;

    private bool SpendRound(string weaponId)
    {
        if (definition.Items.Item(weaponId) is not { } item) return false;
        int current = Loaded(item);
        if (current <= 0) return false;
        loaded[item.Id] = current - 1;
        return true;
    }

    private float? Begin(ItemDefinition active, ActionDefinition action, bool holds)
    {
        if (combat is null || !combat.BeginPlayer(action, walker.Forward, active.Id, out _, holds)) return null;
        actionCount++;
        float scale = MathF.Max(0.25f, (float)vitals.Stats.Stat(ActorStats.ActionTimeStat).Value);
        return action.Duration * scale;
    }

    private void AdvanceReload(ActiveReload reload, float workSeconds)
    {
        reload.Elapsed = MathF.Min(reload.TotalDuration, reload.Elapsed + workSeconds);
        float refillAt = reload.Action.Timing.Windup * reload.Scale;

        if (!reload.LandingCued && refillAt - Due <= reload.Elapsed)
        {
            reload.LandingCued = true;
            Moment(reload.Action.Id, "Landing", refillAt);
        }
        foreach (ActionEvent cue in reload.Action.Cues)
        {
            float at = cue.Time(reload.Action.Timing, reload.Scale);
            if (at - Due > reload.CuedTo && at <= reload.Elapsed + Due)
                Moment(reload.Action.Id, cue.Cue.ToString(), at);
        }
        reload.CuedTo = MathF.Max(reload.CuedTo, reload.Elapsed);

        if (!reload.Refilled && reload.Elapsed >= refillAt - Due)
        {
            reload.Refilled = true;
            HandleReload(reload.WeaponId);
        }

        if (reload.Elapsed >= reload.TotalDuration - Due)
        {
            hands.EndWork(ActorHands.Right);
            activeReload = null;
        }
    }

    private void HandleReload(string weaponId)
    {
        ItemDefinition target = definition.Items.Item(weaponId) ?? RequestedWeapon;
        if (target.Weapon?.Magazine is not { } magazine) return;
        Rusty.Engine.Mechanics.Track ammunition = vitals.Stats.Track(magazine.Track);
        int rounds = Math.Min(magazine.Size - Loaded(target), ammunition.ValueInt);
        ammunition.Spend(rounds);
        loaded[target.Id] = Loaded(target) + rounds;
    }

    private void HandleHit(HitOutcome outcome)
    {
        if (actors is null) return;

        if (outcome.Target == actors.Player)
        {
            Vector3 localDir = IncomingLocalDirection(outcome.Attacker);
            BlowWeights weights = definition.Held.BodyMotion.BlowWeights;
            float weight = outcome.Action.Delivery.Heavy ? weights.Heavy : weights.Hurt;
            if (outcome.TurnedAside)
                TriggerBlow(new BlowCue(BlowOutcome.Blocked, HandFor(ShownWeapon), localDir, weight));
            else if (outcome.Damage > 0)
                TriggerBlow(new BlowCue(BlowOutcome.Hurt, ActorHands.None, localDir, weight));
            return;
        }

        if (outcome.Attacker != actors.Player) return;
        if (outcome.Action.Delivery.Kind == DeliveryKind.Melee)
        {
            BlowOutcome blow = outcome.TurnedAside ? BlowOutcome.Parried : BlowOutcome.HitFlesh;
            TriggerBlow(new BlowCue(
                blow,
                HandFor(ShownWeapon),
                MeleeLocalDirection(outcome.Action),
                WeightForMelee(outcome.Action),
                Killing: outcome.Defeated));
        }
        CombatMessages text = definition.Text;
        Notice(outcome.TurnedAside ? Template.Fill(text.TurnedAside, ("target", outcome.TargetName))
            : outcome.Defeated ? Template.Fill(text.Defeated, ("target", outcome.TargetName))
            : Template.Fill(text.Hit, ("target", outcome.TargetName), ("damage", outcome.Damage)));
    }

    private void HandleSwingEnded(ActionDefinition action, bool hitAny, bool hitWall)
    {
        if (hitAny) return;
        BlowOutcome outcome = hitWall ? BlowOutcome.HitSolid : BlowOutcome.SwingAir;
        TriggerBlow(new BlowCue(outcome, HandFor(ShownWeapon), MeleeLocalDirection(action), WeightForMelee(action)));
        Notice(definition.Text.Missed);
    }

    private void HandlePropHit(ActionDefinition action, string propNotice)
    {
        if (action.Delivery.Kind == DeliveryKind.Melee)
            TriggerBlow(new BlowCue(BlowOutcome.HitLoose, HandFor(ShownWeapon), MeleeLocalDirection(action), WeightForMelee(action)));
        Notice(propNotice);
    }

    private void HandleFired(ActionDefinition action)
    {
        if (action.Delivery.Kind != DeliveryKind.Self)
            TriggerBlow(new BlowCue(BlowOutcome.Fired, HandFor(ShownWeapon), -Vector3.UnitZ, WeightForShot(action)));
    }

    private void TriggerBlow(in BlowCue cue)
    {
        if (bufferingStepCues) pendingStepCues.Add(cue);
        else walker.TriggerMotion(in cue);
    }

    private void HandleMissed(ActionDefinition action) => Notice(definition.Text.Missed);

    private float WeightForMelee(ActionDefinition action) =>
        action.Delivery.Heavy ? definition.Held.BodyMotion.BlowWeights.Heavy : definition.Held.BodyMotion.BlowWeights.Light;

    private float WeightForShot(ActionDefinition action) =>
        action.Delivery.Heavy ? definition.Held.BodyMotion.BlowWeights.HeavyShot : definition.Held.BodyMotion.BlowWeights.Shot;

    private static Vector3 MeleeLocalDirection(ActionDefinition action)
    {
        Vector3 way = action.Delivery.LocalWay;
        Vector3 cameraLocal = new(way.X, way.Y, -way.Z);
        return cameraLocal.LengthSquared() > 1e-6f ? Vector3.Normalize(cameraLocal) : -Vector3.UnitZ;
    }

    private Vector3 IncomingLocalDirection(ActorId attacker)
    {
        if (actors is null || attacker == ActorId.Nobody
            || actors.Roster.PresenceOf(attacker) == Presence.Away
            || actors.Roster.PresenceOf(actors.Player) == Presence.Away)
        {
            return Vector3.UnitZ;
        }
        Vector3 worldDir = actors.Roster.StandingOf(actors.Player).Middle - actors.Roster.StandingOf(attacker).Middle;
        if (worldDir.LengthSquared() <= 1e-6f) return Vector3.UnitZ;
        Vector3 d = Vector3.Normalize(worldDir);
        Vector3 forward = walker.Forward.LengthSquared() > 1e-6f ? Vector3.Normalize(walker.Forward) : -Vector3.UnitZ;
        Vector3 rawRight = Vector3.Cross(forward, Vector3.UnitY);
        Vector3 right = rawRight.LengthSquared() > 1e-6f ? Vector3.Normalize(rawRight) : Vector3.UnitX;
        Vector3 up = Vector3.Cross(right, forward);
        return new Vector3(Vector3.Dot(d, right), Vector3.Dot(d, up), -Vector3.Dot(d, forward));
    }

    private void Moment(string actionId, string moment, float at)
    {
        if (moments.Count >= 32) moments.RemoveAt(0);
        moments.Add((actionId, moment, at));
    }

    /// <summary>Shows a notice (an item found or used) in the hit notice's place.</summary>
    internal void Announce(string text) => Notice(text);

    private float? Notice(string text)
    {
        notice = text;
        noticeLeft = definition.Presentation.NoticeSeconds;
        return null;
    }

    private void Burst(Vector3 at)
    {
        CombatPresentation p = definition.Presentation;
        try
        {
            engine.Presentation.EmitParticles(new PresentationParticleDescriptor
            {
                SignalId = "impact",
                Visible = true,
                Anchor = new PresentationAnchor { Kind = PresentationAnchorKind.World, Position = at },
                Visual = PresentationParticleVisual.Cube,
                BurstCount = (uint)p.ImpactBurst,
                MaxParticles = (uint)p.ImpactBurst,
                LifetimeMinSeconds = p.ImpactSeconds * .6f,
                LifetimeMaxSeconds = p.ImpactSeconds,
                VelocityMin = new Vector3(-2, -1, -2),
                VelocityMax = new Vector3(2, 3, 2),
                SizeCurve = new PresentationParticleScalarKey[] { new() { Age = 0, Value = p.ImpactSize }, new() { Age = 1, Value = 0 } },
                ColorCurve = new PresentationParticleColorKey[]
                {
                    new() { Age = 0, Color = new Color(1, .85f, .5f, 1) }, new() { Age = 1, Color = new Color(1, .4f, .1f, 0) },
                },
                Seed = ++bursts,
            });
        }
        catch (EngineCallException)
        {
            // Over the shared particle budget: the hit still counts, it just shows no burst.
        }
    }

    private Appearance Primitive(PrimitiveGeometry geometry, float[] rgb)
    {
        Appearance made = engine.Graphics.CreatePrimitive(new PrimitiveAppearanceRequest(geometry, false, Authored.Color(rgb)));
        appearances.Add(made);
        return made;
    }

    private sealed class ActiveReload(string weaponId, ActionDefinition action, float scale, ulong started)
    {
        internal string WeaponId { get; } = weaponId;
        internal ActionDefinition Action { get; } = action;
        internal float Scale { get; } = scale;
        internal ulong Started { get; } = started;
        internal float TotalDuration => Action.Duration * Scale;
        internal float Elapsed { get; set; }
        internal float CuedTo { get; set; } = -1f;
        internal bool LandingCued { get; set; }
        internal bool Refilled { get; set; }

        internal DoingView ToDoingView()
        {
            float windup = Action.Timing.Windup * Scale;
            float commit = Action.Timing.Commit * Scale;
            float recovery = Action.Timing.Recovery * Scale;
            if (Elapsed < windup)
                return new DoingView(Action, ActionPhase.Windup, windup > 1e-4f ? Math.Clamp(Elapsed / windup, 0f, 1f) : 1f, Elapsed, Scale, Started);
            if (Elapsed < windup + commit)
                return new DoingView(Action, ActionPhase.Commit, commit > 1e-4f ? Math.Clamp((Elapsed - windup) / commit, 0f, 1f) : 1f, Elapsed, Scale, Started);
            return new DoingView(Action, ActionPhase.Recovery, recovery > 1e-4f ? Math.Clamp((Elapsed - windup - commit) / recovery, 0f, 1f) : 1f, Elapsed, Scale, Started);
        }
    }
}

/// <summary>An actor with a name the HUD can show (enemies, training dummies).</summary>
internal interface INamed
{
    string Name { get; }
}
