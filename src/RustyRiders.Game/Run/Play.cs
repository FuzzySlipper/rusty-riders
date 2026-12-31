using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Input;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Content;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Gallery;
using RustyRiders.Game.Items;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyRiders.Game.Range;
using RustyWorlds.Developing;
using RustyWorlds.Moving;
using RustyWorlds.Playing;
using RustyWorlds.Time;

namespace RustyRiders.Game.Run;

/// <summary>
/// Playing in a level: the player's vitals, Engine-backed inventory and combat, per-scene <see cref="WorldHandling"/>
/// (<see cref="RustyWorlds.Handling"/> containers, pointing, use-key, search and hotbar), the level's enemies and
/// pickups, and the shared per-scene <see cref="CombatStrikes"/> pipeline. Composes those owners for each world step
/// and each update; the run decides which level, at what depth and reward, and what a fall costs.
/// </summary>
internal sealed class Play : IDisposable
{
    private const float UseDue = 1e-4f;
    private static readonly Part stepPart = new("play-step");
    private static readonly Part strikesPart = new("combat-strikes");
    private static readonly Part walkerPart = new("walker-step");

    private readonly IEngineContext engine;
    private readonly Walker walker;
    private readonly MechanicsDefinition mechanics;
    private PlayTime? playTime;
    private Action<LevelScene, RiftPoint>? onRiftTravel;
    private Func<RiftPoint, string>? describeRift;
    private LevelRoster? actors;
    private CombatStrikes? strikes;
    private WorldHandling? handling;
    private LevelScene? currentLevel;
    private RangeScene? range;
    private float useRemaining;

    internal Play(IEngineContext engine, Walker walker)
    {
        this.engine = engine;
        this.walker = walker;
        mechanics = MechanicsDefinition.Load(engine);
        Vitals = new PlayerVitals(mechanics, ActorStatFile.Load(engine, PlayerVitals.Path, mechanics));
        CombatDefinition combat = CombatDefinition.Load(engine, mechanics);
        Items = combat.Items;
        Inventory = new Inventory(combat.Items, combat.Kit, Vitals.Stats);
        Combat = new PlayerCombat(engine, combat, mechanics, Vitals, walker, Inventory);
        Loot = LootTables.Load(engine, combat.Items);
        PickupTuning pickupTuning = Authored.Read(engine, PickupTuning.Path, PickupJson.Default.PickupTuning);
        pickupTuning.Validate();
        PickupMessages pickupText = Authored.Read(engine, PickupMessages.Path, PickupJson.Default.PickupMessages);
        pickupText.Validate();
        Pickups = new Pickups(engine, combat.Items, Loot, pickupTuning, pickupText);
        Enemies = new EnemyDirector(engine, EnemyCatalog.Load(engine, mechanics, combat.Actions), combat.Actions, mechanics);
    }

    internal PlayerVitals Vitals { get; }
    internal Inventory Inventory { get; }
    internal PlayerCombat Combat { get; }
    internal EnemyDirector Enemies { get; }
    internal Pickups Pickups { get; }
    internal LootTables Loot { get; }
    internal ItemCatalog Items { get; }
    internal LevelRoster? Actors => actors;
    internal CombatStrikes? Strikes => strikes;
    internal WorldHandling? Handling => handling;
    internal bool Defeated => actors?.PlayerDefeated == true || Vitals.Defeated;
    internal MechanicsDefinition Mechanics => mechanics;
    internal MechanicsMessages MechanicsText => mechanics.Text;
    /// <summary>Whether a timed non-weapon use (taking a pickup or consuming an item) is under way.</summary>
    internal bool Using => useRemaining > 0f || handling?.IsUsing == true;
    /// <summary>Whether the player's hands are busy with either a weapon action or a timed item use.</summary>
    internal bool Busy => Combat.Busy || Using;
    /// <summary>The most recent refused gameplay action, if any.</summary>
    internal Refusal? LastRefusal { get; private set; }

    /// <summary>Binds shared <see cref="PlayTime"/> and rift-travel callbacks once the product entry has constructed them.</summary>
    internal void BindRun(PlayTime time, Action<LevelScene, RiftPoint> riftTravel, Func<RiftPoint, string> riftLabel)
    {
        playTime = time;
        onRiftTravel = riftTravel;
        describeRift = riftLabel;
    }

    /// <summary>Records the latest refusal (or clears it on an accepted action).</summary>
    internal void RecordRefusal(Refusal? refusal) => LastRefusal = refusal;

    /// <summary>Takes up a scene: disposes the previous per-level roster and handling, builds fresh ones, and populates level, range or gallery.</summary>
    internal void Enter(IWalkScene scene, string tileset, int seed, int depth, float rewardMultiplier)
    {
        useRemaining = 0f;
        LastRefusal = null;
        DisposeActors();

        string place = scene switch
        {
            RangeScene => LevelRoster.RangePlace,
            GalleryScene => LevelRoster.GalleryPlace,
            _ => LevelRoster.LevelPlace,
        };
        actors = new LevelRoster(place, engine.Spatial, scene.Session, Vitals,
            scene.SpawnFeet, scene.SpawnYawDegrees * MathF.PI / 180f, walker.BodySize,
            audio: engine.Audio,
            barrierRules: new LevelBarrierRules(Enemies.Catalog.Chase.EffectiveNoticing.WallSoundLeft));
        strikes = new CombatStrikes(
            actors,
            Combat.Actions,
            mechanics,
            Enemies.Catalog.Chase.EffectivePressure.ToPressureValues(),
            () => walker.EyePosition,
            () => walker.Motion.ControlledVelocity,
            (enemy, lungeStep, dt) => Enemies.MoveLungeStep(enemy, in lungeStep, dt));
        strikes.BindNoise((by, action, at) => Enemies.ReportCombatNoise(by, action, at));
        strikes.BindWorldImpact((origin, point, direction, kind) => currentLevel?.ImpactWorld(origin, point, direction, kind));

        handling = new WorldHandling(
            actors,
            Inventory,
            Combat,
            Pickups,
            mechanics,
            playTime ?? new PlayTime(),
            (level, rift) => onRiftTravel?.Invoke(level, rift),
            TriggerRangeButton,
            Combat.Announce);

        Func<PlayerSenseCue> playerCue = () => new PlayerSenseCue(
            walker.Motion.ControlledVelocity,
            walker.Motion.Stance == CharacterStance.Crouched,
            walker.OnFoot.SprintOn);

        walker.BindActors(actors);
        Combat.Enter(actors, strikes);

        if (scene is LevelScene level)
        {
            currentLevel = level;
            range = null;
            Enemies.Attach(actors, strikes, playerSenseCue: playerCue);
            Enemies.Enter(level, depth, seed);
            Pickups.Enter(level.Points.Caches, tileset, seed, rewardMultiplier);
            handling.RegisterLevelRifts(level, rift => describeRift?.Invoke(rift) ?? "Enter rift");
        }
        else if (scene is RangeScene rangeScene)
        {
            currentLevel = null;
            range = rangeScene;
            strikes.AttachProps(rangeScene.Props);
            Enemies.Attach(actors, strikes, rangeScene.SetTargetCount, playerCue);
            Enemies.EnterRange(rangeScene.Session, rangeScene.Definition.ToWanderArea(), seed, rangeScene.Atmosphere.ToLightDescriptors());
            rangeScene.SetTargetCount(Enemies.AliveCount);
            Pickups.Leave();
            handling.RegisterRangeButtons(rangeScene);
            Combat.EquipAllAndRefill();
        }
        else
        {
            currentLevel = null;
            range = null;
            Enemies.Attach(actors, strikes, playerSenseCue: playerCue);
            Enemies.Leave();
            Pickups.Leave();
        }
        Look();
    }

    /// <summary>The player as they start a run: disposes the current per-level roster and returns vitals and kit to whole.</summary>
    internal void ResetPlayer()
    {
        useRemaining = 0f;
        LastRefusal = null;
        DisposeActors();
        Vitals.Reset();
        Inventory.Reset();
        Combat.Reset();
    }

    /// <summary>Updates crosshair pointing against the active scene's <see cref="RustyWorlds.Handling.Things"/>.</summary>
    internal void Look() => handling?.Look(new Gaze(walker.EyePosition, walker.Forward));

    /// <summary>Whether a pointed-at usable thing, supply cache, or ground pickup is currently in reach to use.</summary>
    internal bool CanUseInWorld()
    {
        Look();
        return handling?.CanUseInWorld(walker.Feet) == true;
    }

    /// <summary>Uses the pointed-at console button, cache, rift, or ground pickup through <see cref="RustyWorlds.Handling.UseKey"/> and <see cref="RustyWorlds.Handling.Pointing"/>.</summary>
    internal Refusal? UseInWorld()
    {
        Look();
        return handling is not null
            ? handling.UseInWorld(walker.Feet)
            : new Refusal(RefusalKind.TooFar, "Nothing in reach to use.");
    }

    /// <summary>Uses the ready consumable from the inventory and starts its world-time duration.</summary>
    internal void UseReadyConsumable()
    {
        if (Inventory.Use(mechanics) is { } used)
        {
            Combat.Announce(Template.Fill(Pickups.Text.Used, ("item", used.Name)));
            BeginUse(used.Consumable!.Seconds);
        }
    }

    /// <summary>Activates 1-based hotbar slot through <see cref="RustyWorlds.Hotbars.Hotbar"/> and <see cref="RustyWorlds.Playing.Actions"/>.</summary>
    internal Refusal? PressHotbar(int slot) =>
        handling is not null
            ? handling.PressHotbar(slot)
            : slot >= 1 && slot <= Inventory.Weapons.Count ? SelectWeaponSlot(slot - 1) : new Refusal(RefusalKind.AgainstTheRules, "No item in that slot.");

    private Refusal? SelectWeaponSlot(int index)
    {
        Combat.Select(index);
        return null;
    }

    /// <summary>Cycles the weapon in hand forward or backward through carried weapons.</summary>
    internal void CycleWeapon(int delta)
    {
        int count = Inventory.Weapons.Count;
        if (count <= 1 || Using) return;
        int current = 0;
        for (int i = 0; i < count; i++)
            if (Combat.Holds(Inventory.Weapons[i])) { current = i; break; }
        Combat.Select((current + delta % count + count) % count);
    }

    private void BeginUse(float seconds)
    {
        if (seconds > 0f) useRemaining = MathF.Max(useRemaining, seconds);
    }

    /// <summary>
    /// Handles shared Worlds UI intents (<c>worlds.pack</c> and <c>worlds.hotbar</c>), routing equip, wear, take-off,
    /// consume, drop, cache looting and hotbar arrangement through <see cref="RustyWorlds.Playing.Actions"/>.
    /// </summary>
    internal bool HandleUiIntents(ReadOnlySpan<ProductInputEvent> intents) =>
        handling?.HandleUiIntents(intents) == true;

    /// <summary>What the E use key would activate right now, for the HUD prompt.</summary>
    internal string Prompt(Vector3 feet, Vector3 eye, Vector3 forward)
    {
        handling?.Look(new Gaze(eye, forward));
        return handling?.Prompt(feet) ?? "";
    }

    /// <summary>Triggers a combat range console button action and announces its authored notice.</summary>
    internal string TriggerRangeButton(RangeButtonDefinition button)
    {
        string notice = button.Action switch
        {
            RangeButtonAction.RespawnEnemies => RespawnRangeTargets(button.Notice),
            RangeButtonAction.ResetProps => ResetRangeProps(button.Notice),
            RangeButtonAction.Armory => RefillArmory(button.Notice),
            _ => "",
        };
        if (notice.Length > 0) Combat.Announce(notice);
        return notice;
    }

    internal string RespawnRangeTargets(string? template = null)
    {
        if (range is null) return "Not in the combat range.";
        int count = Enemies.RespawnRange();
        range.SetTargetCount(count);
        string msg = Template.Fill(template ?? range.Definition.Buttons.First(b => b.Action == RangeButtonAction.RespawnEnemies).Notice, ("count", count));
        Combat.Announce(msg);
        return msg;
    }

    internal string ResetRangeProps(string? template = null)
    {
        if (range is null) return "Not in the combat range.";
        int count = range.Props.Reset();
        string msg = Template.Fill(template ?? range.Definition.Buttons.First(b => b.Action == RangeButtonAction.ResetProps).Notice, ("count", count));
        Combat.Announce(msg);
        return msg;
    }

    internal string RefillRangeArmory()
    {
        if (range is null) return "Not in the combat range.";
        string notice = RefillArmory(range.Definition.Buttons.First(b => b.Action == RangeButtonAction.Armory).Notice);
        if (notice.Length > 0) Combat.Announce(notice);
        return notice;
    }

    private string RefillArmory(string notice)
    {
        Combat.EquipAllAndRefill();
        return notice;
    }

    /// <summary>One world step: awake effects, <see cref="RustyWorlds.Holding.HeldHands"/>, handling uses, enemy decisions, unified <see cref="CombatStrikes"/> step, single player character &amp; <see cref="RustyWorlds.Holding.BodyMotion"/> step, buffered blow cues, range physics, and roster settle. Returns whether the player fell.</summary>
    internal bool Step(float seconds, FpsInputFrame frame, bool jump)
    {
        using Timing timed = stepPart.Time();
        if (useRemaining > 0f)
        {
            useRemaining -= seconds;
            if (useRemaining <= UseDue) useRemaining = 0f;
        }

        if (actors is not null)
        {
            actors.AdvanceEffects(seconds);
            actors.CheckVitals();
        }
        else
        {
            Vitals.Step(seconds);
        }

        handling?.StepWorld(seconds);

        Combat.BeginStepCues();
        try
        {
            Combat.SyncAim();
            Combat.StepHands(seconds);
            Enemies.StepDecisions(seconds);
            using (strikesPart.Time()) strikes?.Step(seconds);
            Combat.StepHeld(seconds);
            Enemies.StepBodies(seconds);
        }
        catch
        {
            Combat.FlushStepCues();
            throw;
        }

        using (walkerPart.Time())
            walker.Step(frame, jump, seconds, Vitals.MovementScale, Vitals.Knockback(walker.Feet), push: Combat.TakePush(),
                calm: Combat.CurrentCalm(Using, walker.OnFoot.Crouched));
        Combat.FlushStepCues();

        currentLevel?.Step(seconds);

        if (range is { } r)
        {
            r.Step(seconds);
            r.SetTargetCount(Enemies.AliveCount);
        }

        actors?.FinishStep(seconds);
        return Defeated;
    }

    /// <summary>After the update's steps: fallen enemies drop their loot and walk-over items are taken.</summary>
    internal void Settle()
    {
        foreach (Enemy fallen in Enemies.TakeFallen()) Pickups.Drop(fallen.Feet);
        if (Pickups.WalkOver(walker.Feet, Inventory) is { } took) Combat.Announce(took);
        Look();
    }

    internal IEnumerable<AppearanceFact> Facts() => [.. Pickups.Facts(), .. Enemies.Facts(), .. Combat.Facts()];

    public void Dispose()
    {
        DisposeActors();
        Combat.Dispose();
        Enemies.Dispose();
        Pickups.Dispose();
    }

    private void DisposeActors()
    {
        handling?.Dispose();
        handling = null;
        walker.BindActors(null);
        Combat.Detach();
        Enemies.Leave();
        Enemies.Attach(null, null);
        strikes?.BindNoise(null);
        strikes?.AttachProps(null);
        strikes = null;
        actors?.Dispose();
        actors = null;
    }
}
