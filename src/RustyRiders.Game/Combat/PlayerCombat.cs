using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.FirstPerson;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Content;
using RustyRiders.Game.Held;
using RustyRiders.Game.Items;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyWorlds.Actors;

namespace RustyRiders.Game.Combat;

/// <summary>
/// The player's fighting: one weapon at a time in the right hand, taken from those the inventory carries, driving its
/// actions, spells, reloads and optional guard through the scene's shared <see cref="CombatStrikes"/> and authoritative
/// <see cref="Doing"/>, managing gun magazines and HUD notices, and presenting held weapons (<see cref="HeldView"/>),
/// flying projectiles, impact bursts and training dummies.
/// </summary>
internal sealed class PlayerCombat : IDisposable
{
    // The two held looks and the arms are the first objects; projectiles and dummies follow.
    private const ulong FirstObjectId = 3_000_000;
    private const float ProjectileRenderSpeedLimit = 500f;

    private readonly IEngineContext engine;
    private readonly CombatDefinition definition;
    private readonly MechanicsDefinition mechanics;
    private readonly PlayerVitals vitals;
    private readonly Walker walker;
    private readonly Inventory inventory;
    private readonly List<(string Action, string Moment, float At)> moments = [];
    private readonly Dictionary<string, int> loaded = [];
    private readonly List<Appearance> appearances = [];
    private readonly HeldView held;
    private readonly Appearance projectile, dummy;
    private ItemDefinition weapon = null!;
    private LevelRoster? actors;
    private CombatStrikes? combat;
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
        held = new HeldView(engine, definition.Held, FirstObjectId);
        projectile = Primitive(PrimitiveGeometry.Sphere, [1f, .7f, .35f]);
        dummy = Primitive(PrimitiveGeometry.Cube, definition.Dummy.Color);
        Reset();
    }

    internal ActionCatalog Actions => definition.Actions;
    internal IReadOnlyList<TrainingDummy> Dummies => actors?.Dummies ?? [];
    /// <summary>The player's single authoritative <see cref="RustyWorlds.Actors.Doing"/> in the active scene.</summary>
    internal Doing? Doing => actors?.PlayerDoing;
    /// <summary>Whether any player weapon/spell/reload action is under way or held ready in hand.</summary>
    internal bool Busy => Doing?.IsActing == true || Doing?.Ready is not null;
    /// <summary>Whether the player's action needs waiting-world time to advance (active action or pending held-cast release).</summary>
    internal bool WantsActionTime => Doing?.IsActing == true || (combat is not null && combat.HasPendingPlayerRelease);
    /// <summary>Whether the currently equipped weapon opts into <see cref="Guard"/>.</summary>
    internal bool CanGuard => weapon.Weapon?.Guard is not null;
    /// <summary>Whether the equipped weapon's action uses press-and-release (<see cref="ActionDefinition.HoldsReady"/> or <see cref="ActionDefinition.IsChannel"/>).</summary>
    internal bool NeedsAttackRelease =>
        definition.Actions.Action(weapon.Weapon!.Action) is { } action && (action.HoldsReady || action.IsChannel);
    /// <summary>Whether an active or requested player guard needs waiting-world time to advance.</summary>
    internal bool GuardWantsTime => Doing?.Guard?.WantsTime == true;
    /// <summary>How many weapon actions have begun since the last reset (for timing and buffering checks).</summary>
    internal ulong ActionCount => actionCount;
    /// <summary>Total impact particle bursts emitted since creation (diagnostics and tests).</summary>
    internal ulong BurstCount => bursts;
    internal HeldView View => held;
    internal ActionDefinition? Action(string id) => definition.Actions.Action(id);

    /// <summary>The scene's roster and shared <see cref="CombatStrikes"/> are where hits now resolve.</summary>
    internal void Enter(LevelRoster levelActors, CombatStrikes levelCombat)
    {
        combat?.BindPlayerCallbacks(null, null, null, null, null, null, null, null, null, null);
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
            HandleReload,
            SpendRound,
            GetLoadedRounds);
        held.Reset();
        held.Unpublished(); // the old scene's disposal published a snapshot without the arms
        SyncWeaponGuard();
    }

    /// <summary>Detaches the current scene's roster and combat coordinator before disposal (run reset or shutdown).</summary>
    internal void Detach()
    {
        combat?.BindPlayerCallbacks(null, null, null, null, null, null, null, null, null, null);
        combat = null;
        actors = null;
    }

    /// <summary>The kit as it starts: its weapon in hand and every magazine full.</summary>
    internal void Reset()
    {
        combat?.ResetPlayerState();
        held.Reset();
        weapon = definition.Items.Item(definition.Kit.Hand)!;
        loaded.Clear();
        moments.Clear();
        actionCount = 0;
        notice = "";
        noticeLeft = 0;
        SyncWeaponGuard();
    }

    /// <summary>Equips every authored weapon and refills health, ammunition, charge and magazines (combat range armory).</summary>
    internal void EquipAllAndRefill()
    {
        inventory.EquipAllWeapons();
        foreach (TrackDefinition track in mechanics.Tracks)
            vitals.Stats.Restore(track.Id, vitals.Stats.Track(track.Id).MaximumValue, "armory");
        loaded.Clear();
    }

    /// <summary>Whether the weapon in hand takes both hands: the off hand holds it too (otherwise it holds nothing).</summary>
    internal bool TwoHanded => weapon.Weapon!.TwoHanded;

    /// <summary>Takes carried weapon <paramref name="index"/> in hand, putting away the one held.</summary>
    internal void Select(int index)
    {
        if (index < 0 || index >= inventory.Weapons.Count || Busy) return;
        weapon = inventory.Weapons[index];
        SyncWeaponGuard();
    }

    /// <summary>Whether <paramref name="item"/> is the weapon in hand.</summary>
    internal bool Holds(ItemDefinition item) => weapon == item;

    /// <summary>The weapon in hand and, for a gun, its rounds loaded and magazine size.</summary>
    internal (ItemDefinition Item, int Loaded, int Size) Held => (weapon, Loaded(weapon), weapon.Weapon!.Magazine?.Size ?? 0);

    /// <summary>The weapon's action under way: its phase label and how far through it is (0 to 1), or none.</summary>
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

    /// <summary>Checks whether the weapon in hand can start its action right now, without spending costs or starting it.</summary>
    internal (ActionRefusal Kind, string? AuthoredNotice) CheckUse()
    {
        ActionDefinition action = definition.Actions.Action(weapon.Weapon!.Action)!;
        if (combat is null || actors is null || actors.Disposed) return (ActionRefusal.Busy, null);
        ActionRefusal readiness = combat.Readiness(actors.Player, action);
        if (readiness != ActionRefusal.None) return (readiness, null);
        if (action.Cost.Rounds > Loaded(weapon))
            return CheckReload().Kind == ActionRefusal.None ? (ActionRefusal.None, null) : (ActionRefusal.Cost, definition.Text.Empty);
        foreach ((string track, int amount) in action.Cost.Tracks)
            if (vitals.Stats.Track(track).ValueInt < amount)
                return (ActionRefusal.Cost, Template.Fill(definition.Text.Short, ("track", mechanics.Tracks.First(t => t.Id == track).Name)));
        return (ActionRefusal.None, null);
    }

    /// <summary>Checks whether the weapon in hand can reload right now, without starting it.</summary>
    internal (ActionRefusal Kind, string? AuthoredNotice) CheckReload()
    {
        if (Busy || combat is null || actors is null || actors.Disposed) return (ActionRefusal.Busy, null);
        if (weapon.Weapon is not { Reload: not null, Magazine: { } magazine }) return (ActionRefusal.Cost, null);
        if (Loaded(weapon) >= magazine.Size) return (ActionRefusal.Cost, null);
        if (vitals.Stats.Track(magazine.Track).ValueInt <= 0)
            return (ActionRefusal.Cost, Template.Fill(definition.Text.Short, ("track", mechanics.Tracks.First(t => t.Id == magazine.Track).Name)));
        return (ActionRefusal.None, null);
    }

    /// <summary>Uses the weapon in hand. Returns the world seconds the action costs, or null when it could not start.</summary>
    internal float? Use(bool? holds = null)
    {
        if (combat is null || actors is null || actors.Disposed) return null;
        ActionDefinition action = definition.Actions.Action(weapon.Weapon!.Action)!;
        if (combat.Readiness(actors.Player, action) != ActionRefusal.None) return null;
        if (action.Cost.Rounds > Loaded(weapon))
            return Reload() ?? Notice(definition.Text.Empty);
        foreach ((string track, int amount) in action.Cost.Tracks)
            if (vitals.Stats.Track(track).ValueInt < amount)
                return Notice(Template.Fill(definition.Text.Short, ("track", mechanics.Tracks.First(t => t.Id == track).Name)));
        return Begin(action, holds ?? action.HoldsReady);
    }

    /// <summary>Releases a held-ready cast or ends an active channelled cast early through <see cref="Strikes.LetsGo"/>.</summary>
    internal bool ReleaseAttack() => combat is not null && combat.ReleasePlayer(walker.Forward);

    /// <summary>Puts away any readied/readying cast or ends a channel cleanly when gameplay keys are lost.</summary>
    internal bool CancelHeld() => combat is not null && combat.CancelPlayerHeld();

    /// <summary>Reloads the gun in hand from its ammunition. Returns the world seconds it costs, or null when there is nothing to do.</summary>
    internal float? Reload()
    {
        if (combat is null || actors is null || actors.Disposed) return null;
        if (weapon.Weapon is not { Reload: { } reload, Magazine: { } magazine } || Busy) return null;
        if (Loaded(weapon) >= magazine.Size || vitals.Stats.Track(magazine.Track).ValueInt <= 0) return null;
        return Begin(definition.Actions.Action(reload)!, holds: false);
    }

    /// <summary>Raises the player's guard on <see cref="Doing.Guard"/> when the equipped weapon opts in.</summary>
    internal bool PressGuard()
    {
        if (!CanGuard || Doing?.Guard is not { } guard) return false;
        guard.Press();
        return true;
    }

    /// <summary>Releases the player's guard on <see cref="Doing.Guard"/>.</summary>
    internal void ReleaseGuard() => Doing?.Guard?.Release();

    private void SyncWeaponGuard() => actors?.ConfigurePlayerGuard(weapon.Weapon?.Guard);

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

    /// <summary>Advances clip-led arm timing on admitted world seconds.</summary>
    internal void StepHeld(float seconds) => held.Step(seconds);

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
    internal void Present(double hostSeconds)
    {
        noticeLeft = Math.Max(0, noticeLeft - hostSeconds);
        Vector3 velocity = walker.Motion.ControlledVelocity;
        held.Present(hostSeconds, walker.Feet, new Vector2(velocity.X, velocity.Z).Length(), !walker.Airborne && !walker.Flying, walker.Speeds);
    }

    /// <summary>Held weapons (camera space, viewmodel layer), player projectiles from <see cref="Strikes"/> and dummies as they stand now.</summary>
    internal IEnumerable<AppearanceFact> Facts()
    {
        CombatPresentation p = definition.Presentation;
        foreach (AppearanceFact fact in held.Facts(weapon.Weapon!.Look, TwoHanded, walker.Flying is false, CurrentView()))
            yield return fact;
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
        string hand = weapon.Weapon!.Magazine is { } magazine
            ? $"{weapon.Name} {Template.Fill(text.Loaded, ("loaded", Loaded(weapon)), ("size", magazine.Size))}"
            : weapon.Name;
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
            return definition.Held.Refresh(fresh, changed);
        }
        catch (Exception error) when (error is InvalidOperationException or EngineCallException)
        {
            return [$"not reloaded: {error.Message}"];
        }
    }

    /// <summary>Once the held looks are in the published snapshot, their motion follows the authoritative <see cref="Doing"/> state.</summary>
    internal void Animate() => held.Animate(CurrentView());

    /// <summary>Converted weapon models that could not be opened (they fall back to their boxes).</summary>
    internal IReadOnlyList<string> Problems => held.Problems;

    public void Dispose()
    {
        Detach();
        held.Dispose();
        foreach (Appearance appearance in appearances) appearance.Dispose();
    }

    private DoingView CurrentView() =>
        combat is not null && actors is { Disposed: false }
            ? combat.ViewOf(actors.Player, actors.PlayerDoing, actionCount)
            : DoingView.Idle;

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

    private float? Begin(ActionDefinition action, bool holds)
    {
        if (combat is null || !combat.BeginPlayer(action, walker.Forward, weapon.Id, out _, holds)) return null;
        actionCount++;
        float scale = MathF.Max(0.25f, (float)vitals.Stats.Stat(ActorStats.ActionTimeStat).Value);
        return action.Duration * scale;
    }

    private void HandleReload(string? weaponId)
    {
        ItemDefinition target = (weaponId is not null ? definition.Items.Item(weaponId) : null) ?? weapon;
        if (target.Weapon?.Magazine is not { } magazine) return;
        Rusty.Engine.Mechanics.Track ammunition = vitals.Stats.Track(magazine.Track);
        int rounds = Math.Min(magazine.Size - Loaded(target), ammunition.ValueInt);
        ammunition.Spend(rounds);
        loaded[target.Id] = Loaded(target) + rounds;
    }

    private void HandleHit(HitOutcome outcome)
    {
        if (actors is null || outcome.Attacker != actors.Player) return;
        if (outcome.Action.Delivery.Kind == DeliveryKind.Melee)
            held.Feel(HeldView.MainHand, FeedbackKind.Struck);
        CombatMessages text = definition.Text;
        Notice(outcome.TurnedAside ? Template.Fill(text.TurnedAside, ("target", outcome.TargetName))
            : outcome.Defeated ? Template.Fill(text.Defeated, ("target", outcome.TargetName))
            : Template.Fill(text.Hit, ("target", outcome.TargetName), ("damage", outcome.Damage)));
    }

    private void HandleSwingEnded(ActionDefinition action, bool hitAny, bool hitWall)
    {
        if (hitAny) return;
        if (hitWall) held.Feel(HeldView.MainHand, FeedbackKind.Blocked);
        Notice(definition.Text.Missed);
    }

    private void HandlePropHit(ActionDefinition action, string propNotice)
    {
        if (action.Delivery.Kind == DeliveryKind.Melee)
            held.Feel(HeldView.MainHand, FeedbackKind.Struck);
        Notice(propNotice);
    }

    private void HandleFired(ActionDefinition action)
    {
        if (action.Delivery.Kind != DeliveryKind.Self)
            held.Feel(HeldView.MainHand, FeedbackKind.Fired);
    }

    private void HandleMissed(ActionDefinition action) => Notice(definition.Text.Missed);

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
}

/// <summary>An actor with a name the HUD can show (enemies, training dummies).</summary>
internal interface INamed
{
    string Name { get; }
}
