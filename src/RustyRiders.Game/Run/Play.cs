using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Input;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Content;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Items;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyRiders.Game.Range;

namespace RustyRiders.Game.Run;

/// <summary>
/// Playing in a level: the player's vitals, inventory and combat, the level's enemies and pickups, and the controls
/// that act on them. Composes those owners for each world step and each update; the run decides which level, at what
/// depth and reward, and what a fall costs.
/// </summary>
internal sealed class Play : IDisposable
{
    private readonly Walker walker;
    private readonly MechanicsDefinition mechanics;
    private RangeScene? range;

    internal Play(IEngineContext engine, Walker walker, float bodyRadius)
    {
        this.walker = walker;
        mechanics = MechanicsDefinition.Load(engine);
        Vitals = new PlayerVitals(mechanics, ActorStatFile.Load(engine, PlayerVitals.Path, mechanics));
        CombatDefinition combat = CombatDefinition.Load(engine, mechanics);
        Items = combat.Items;
        Inventory = new Inventory(combat.Items, combat.Kit, Vitals.Stats);
        Combat = new PlayerCombat(engine, combat, mechanics, Vitals, walker, bodyRadius, Inventory);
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
    internal MechanicsDefinition Mechanics => mechanics;
    internal MechanicsMessages MechanicsText => mechanics.Text;

    /// <summary>Takes up a scene: a level's chase and caches, the combat range's wanderers and physics clutter, or the gallery.</summary>
    internal void Enter(IWalkScene scene, string tileset, int seed, int depth, float rewardMultiplier)
    {
        Combat.Enter(scene.Session);
        if (scene is LevelScene level)
        {
            range = null;
            Enemies.Enter(level, depth, seed);
            Pickups.Enter(level.Points.Caches, tileset, seed, rewardMultiplier);
        }
        else if (scene is RangeScene rangeScene)
        {
            range = rangeScene;
            Enemies.EnterRange(rangeScene.Session, rangeScene.Definition.ToWanderArea(), seed);
            rangeScene.SetTargetCount(Enemies.AliveCount);
            Pickups.Leave();
            Combat.EquipAllAndRefill();
        }
        else
        {
            range = null;
            Enemies.Leave();
            Pickups.Leave();
        }
    }

    /// <summary>The player as they start a run: whole, with the kit.</summary>
    internal void ResetPlayer()
    {
        Vitals.Reset();
        Inventory.Reset();
        Combat.Reset();
    }

    /// <summary>
    /// The player's controls this update: number keys take a carried weapon into the main hand; E uses a focused range
    /// console button or opens/takes nearby pickups, Q uses the ready consumable, primary uses the main hand, R reloads.
    /// Nothing acts in the gallery, in flight or while stunned. Returns the world seconds what began now costs.
    /// </summary>
    internal float Act(PhysicalInputState physical, bool combatActive)
    {
        KeyboardControl[] slots = [KeyboardControl.Digit1, KeyboardControl.Digit2, KeyboardControl.Digit3, KeyboardControl.Digit4,
            KeyboardControl.Digit5, KeyboardControl.Digit6, KeyboardControl.Digit7, KeyboardControl.Digit8, KeyboardControl.Digit9];
        for (int i = 0; i < slots.Length; i++)
            if (physical.Pressed(slots[i])) Combat.Select(i);
        if (!combatActive || walker.Flying || Vitals.Stats.Effects.Stunned) return 0;
        if (!Combat.Busy && physical.Pressed(KeyboardControl.KeyE))
        {
            if (range?.UseButton(walker.Feet, walker.EyePosition, walker.Forward) is { } button)
            {
                TriggerRangeButton(button);
                return 0;
            }
            if (Pickups.Use(walker.Feet, Inventory) is { } taken)
            {
                Combat.Announce(taken.Notice);
                return taken.Seconds;
            }
        }
        if (!Combat.Busy && physical.Pressed(KeyboardControl.KeyQ) && Inventory.Use(mechanics) is { } used)
        {
            Combat.Announce(Template.Fill(Pickups.Text.Used, ("item", used.Name)));
            return used.Consumable!.Seconds;
        }
        float? cost = physical.Pressed(PointerButton.Primary) ? Combat.Use()
            : physical.Pressed(KeyboardControl.KeyR) ? Combat.Reload()
            : null;
        return cost ?? 0;
    }

    /// <summary>
    /// The inventory screen's claims (intent <c>riders.inventory</c>, contract <c>riders.inventory.v1</c>): hold a carried
    /// weapon in hand, wear spare armour, take off a worn piece, or use a consumable stack. They apply while running and
    /// while paused alike; a claim that no longer fits the inventory does nothing. Returns whether anything changed.
    /// </summary>
    internal bool HandleIntents(ReadOnlySpan<ProductInputEvent> intents)
    {
        bool changed = false;
        foreach (ProductInputEvent input in intents)
        {
            if (input.Kind is not (InputEventKind.DirectProductPayload or InputEventKind.MappedProductPayload)
                || !input.Intent.Span.SequenceEqual("riders.inventory"u8) || !input.PayloadContract.Span.SequenceEqual("riders.inventory.v1"u8)) continue;
            try
            {
                using JsonDocument payload = JsonDocument.Parse(input.PayloadData);
                JsonElement root = payload.RootElement;
                if (!root.TryGetProperty("action", out JsonElement action) || !root.TryGetProperty("index", out JsonElement at)
                    || !at.TryGetInt32(out int index)) continue;
                switch (action.GetString())
                {
                    case "hold": Combat.Select(index); changed = true; break;
                    case "wear": changed |= Inventory.Wear(index); break;
                    case "takeOff": changed |= Inventory.TakeOff(index); break;
                    case "use" when Inventory.UseAt(mechanics, index) is { } used:
                        Combat.Announce(Template.Fill(Pickups.Text.Used, ("item", used.Name)));
                        changed = true;
                        break;
                }
            }
            catch (JsonException)
            {
                // A malformed claim changes nothing.
            }
        }
        return changed;
    }

    /// <summary>What the E use key would activate right now, for the HUD prompt.</summary>
    internal string Prompt(Vector3 feet, Vector3 eye, Vector3 forward) =>
        range?.Prompt(feet, eye, forward) is { Length: > 0 } buttonPrompt ? buttonPrompt : Pickups.Prompt(feet);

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

    private string RefillArmory(string notice)
    {
        Combat.EquipAllAndRefill();
        return notice;
    }

    /// <summary>One world step: effects, enemies, range physics, the player's action and shots, then the body. Returns whether the player fell.</summary>
    internal bool Step(float seconds, FpsInputFrame frame, bool jump)
    {
        Vitals.Step(seconds);
        Enemies.Step(seconds, Combat.Actor);
        if (range is { } r)
        {
            Combat.Step(seconds, [.. Enemies.Living, .. r.Props.Targets]);
            r.Step(seconds);
            r.SetTargetCount(Enemies.AliveCount);
        }
        else
        {
            Combat.Step(seconds, Enemies.Living);
        }
        walker.Step(frame, jump, seconds, Vitals.MovementScale, Vitals.Knockback(walker.Feet));
        return Vitals.Defeated;
    }

    /// <summary>After the update's steps: fallen enemies drop their loot and walk-over items are taken.</summary>
    internal void Settle()
    {
        foreach (Enemy fallen in Enemies.TakeFallen()) Pickups.Drop(fallen.Feet);
        if (Pickups.WalkOver(walker.Feet, Inventory) is { } took) Combat.Announce(took);
    }

    internal IEnumerable<AppearanceFact> Facts() => [.. Pickups.Facts(), .. Enemies.Facts(), .. Combat.Facts()];

    public void Dispose()
    {
        Combat.Dispose();
        Enemies.Dispose();
        Pickups.Dispose();
    }
}
