using Rusty.Engine;
using RustyRiders.Game;
using RustyRiders.Game.Input;
using RustyWorlds.Playing;

namespace RustyRiders.Tests;

/// <summary>
/// Headless tests for waiting-world <see cref="RustyWorlds.Time.PlayTime"/> and unified
/// <see cref="Rusty.Engine.Input.PlayerControls"/> + <see cref="RustyWorlds.Playing.Actions"/> +
/// <see cref="RustyWorlds.Pressing.Presses"/> input handling (#13277).
/// </summary>
public sealed class TimeAndControlsTests
{
    [Fact]
    public void Idle_grounded_holds_world_while_mouse_look_turns_on_host_time()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            Assert.False(product.Walker.Airborne);
            Assert.Equal(0d, driver.GameplayRate);
            Assert.False(product.PlayTime.Goes);

            double worldBefore = product.WorldSeconds;
            LookState lookBefore = product.Walker.LookState;

            for (int i = 0; i < 5; i++)
                driver.Tick(input: RidersHost.PointerDelta(80f, -25f));

            Assert.Equal(0d, driver.GameplayRate);
            Assert.Equal(worldBefore, product.WorldSeconds);
            Assert.NotEqual(lookBefore.YawRadians, product.Walker.LookState.YawRadians);
            Assert.NotEqual(lookBefore.PitchRadians, product.Walker.LookState.PitchRadians);
        });
    }

    [Fact]
    public void Movement_airborne_wait_consumable_and_weapon_actions_advance_and_rehold()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // 1. Movement runs world time while held and stops immediately on release.
            double beforeMove = product.WorldSeconds;
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyW));
            Assert.Equal(1d, driver.GameplayRate);
            Assert.Equal("movement", product.PlayTime.TakenBy);
            for (int i = 0; i < 10; i++) driver.Tick();
            Assert.True(product.WorldSeconds > beforeMove + 0.1);
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyW));
            Assert.Equal(0d, driver.GameplayRate);
            double afterMove = product.WorldSeconds;
            for (int i = 0; i < 5; i++) driver.Tick();
            Assert.Equal(afterMove, product.WorldSeconds);

            // 2. Jumping keeps world time running while airborne and re-holds upon landing.
            double beforeJump = product.WorldSeconds;
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.Space));
            Assert.Equal(1d, driver.GameplayRate);
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.Space));
            Assert.True(product.Walker.Airborne);
            for (int i = 0; i < 120 && product.Walker.Airborne; i++) driver.Tick();
            Assert.False(product.Walker.Airborne);
            Assert.True(product.WorldSeconds > beforeJump + 0.2);
            Assert.Equal(0d, driver.GameplayRate);

            // 3. Wait (T) advances by WaitSeconds and re-holds cleanly.
            double beforeWait = product.WorldSeconds;
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyT));
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyT));
            Assert.True(product.PlayTime.ByHand);
            Assert.Equal(1d, driver.GameplayRate);
            for (int i = 0; i < 45; i++) driver.Tick();
            Assert.False(product.PlayTime.ByHand);
            Assert.Equal(0d, driver.GameplayRate);
            Assert.InRange(product.WorldSeconds - beforeWait, product.TimeTuning.WaitSeconds - 0.03, product.TimeTuning.WaitSeconds + 0.03);

            // 4. Weapon action advances through windup/commit/recovery and re-holds on completion.
            double beforeShot = product.WorldSeconds;
            int loadedBefore = product.Play.Combat.Held.Loaded;
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
            Assert.True(product.Play.Combat.Busy);
            Assert.Equal(loadedBefore - 1, product.Play.Combat.Held.Loaded);
            Assert.Equal(1d, driver.GameplayRate);
            for (int i = 0; i < 40 && product.Play.Combat.Busy; i++) driver.Tick();
            Assert.False(product.Play.Combat.Busy);
            Assert.True(product.WorldSeconds > beforeShot + 0.25);
            Assert.Equal(0d, driver.GameplayRate);

            // 5. Consumable (Q, starting medkit) takes its authored world duration and re-holds.
            double beforeConsumable = product.WorldSeconds;
            Assert.NotNull(product.Play.Inventory.Ready);
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyQ));
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyQ));
            Assert.True(product.Play.Using);
            Assert.Equal(1d, driver.GameplayRate);
            for (int i = 0; i < 70 && product.Play.Using; i++) driver.Tick();
            Assert.False(product.Play.Using);
            Assert.True(product.WorldSeconds > beforeConsumable + 0.7);
            Assert.Equal(0d, driver.GameplayRate);
        });
    }

    [Fact]
    public void Gallery_and_free_flight_run_realtime_while_range_waits()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            Assert.True(product.PlayTime.Waits);
            Assert.Equal(0d, driver.GameplayRate);

            // Toggle free flight (F) -> realtime even while standing still.
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyF));
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyF));
            Assert.True(product.Walker.Flying);
            Assert.False(product.PlayTime.Waits);
            Assert.Equal(1d, driver.GameplayRate);

            // Leave free flight -> waiting-world again once back on floor.
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyF));
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyF));
            for (int i = 0; i < 20 && product.Walker.Airborne; i++) driver.Tick();
            Assert.True(product.PlayTime.Waits);
            Assert.Equal(0d, driver.GameplayRate);

            // Toggle gallery (G) -> realtime.
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyG));
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyG));
            Assert.True(product.Scenes.ShowingGallery);
            Assert.False(product.PlayTime.Waits);
            Assert.Equal(1d, driver.GameplayRate);

            // Toggle combat range (K) -> waiting-world during combat range play.
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyK));
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyK));
            Assert.True(product.Scenes.ShowingRange);
            Assert.True(product.PlayTime.Waits);
            for (int i = 0; i < 20 && product.Walker.Airborne; i++) driver.Tick();
            Assert.Equal(0d, driver.GameplayRate);
        });
    }

    [Fact]
    public void Partial_analog_stick_movement_scales_play_time_rate_proportionally()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // Halfway push past standard deadzone (0.15..1.0): Axis1 = -0.575 yields magnitude ~0.5.
            driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, -0.575f));
            double halfRate = product.PlayTime.Rate;
            Assert.InRange(halfRate, 0.45, 0.55);
            Assert.Equal(halfRate, driver.GameplayRate, 6);

            // Stronger stick push scales rate higher, still below 1.
            driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, -0.7875f));
            double threeQuarterRate = product.PlayTime.Rate;
            Assert.InRange(threeQuarterRate, 0.70, 0.80);
            Assert.True(threeQuarterRate > halfRate);

            // Starting an action overrides partial-stick bullet time to full speed.
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            Assert.True(product.Play.Combat.Busy);
            Assert.Equal(1d, product.PlayTime.Rate);
            Assert.Equal(1d, driver.GameplayRate);
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
            for (int i = 0; i < 40 && product.Play.Combat.Busy; i++) driver.Tick();
            Assert.InRange(product.PlayTime.Rate, 0.70, 0.80);

            // Returning stick to centre re-holds the world at 0.
            driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, 0f));
            Assert.Equal(0d, product.PlayTime.Rate);
            Assert.Equal(0d, driver.GameplayRate);
        });
    }

    [Fact]
    public void Menu_hold_stops_world_time_and_clears_buffered_and_held_presses()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // Select Rift Blade (slot 2) and start a swing while moving forward.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit2), RidersHost.KeyUp(KeyboardControl.Digit2)]);
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);

            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyW), RidersHost.PointerDown(PointerButton.Primary)]);
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
            for (int i = 0; i < 20; i++) driver.Tick();
            Assert.True(product.Play.Combat.Busy);
            ulong countBeforeBuffer = product.Play.Combat.ActionCount;

            // Buffer a follow-up attack during recovery.
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            Assert.Equal(new Asked("attack"), product.Input.Presses.Kept);

            // Open menu: world time holds immediately and buffered + held presses are dropped.
            driver.Tick(input: RidersHost.MenuIntent("openMenu"));
            Assert.True(product.InMenu);
            Assert.Equal("menu", product.PlayTime.HeldBy);
            Assert.Equal(0d, driver.GameplayRate);
            Assert.Null(product.Input.Presses.Kept);

            double frozenWorld = product.WorldSeconds;
            for (int i = 0; i < 15; i++)
                driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyT), RidersHost.PointerDown(PointerButton.Primary)]);
            Assert.Equal(frozenWorld, product.WorldSeconds);
            Assert.Equal(0d, driver.GameplayRate);

            // Resuming finishes only the interrupted swing; neither the dropped buffer nor the dropped W hold resumes.
            driver.Tick(input: RidersHost.MenuIntent("resume"));
            driver.Tick();
            Assert.False(product.InMenu);
            for (int i = 0; i < 40; i++) driver.Tick();
            Assert.Equal(countBeforeBuffer, product.Play.Combat.ActionCount);
            Assert.Equal(0d, driver.GameplayRate);

            // Focus loss (InputEventKind.Clear) also drops buffered presses cleanly.
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
            for (int i = 0; i < 22; i++) driver.Tick();
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            Assert.Equal(new Asked("attack"), product.Input.Presses.Kept);
            driver.Tick(input: RidersHost.Clear());
            Assert.Null(product.Input.Presses.Kept);
            ulong countAfterClear = product.Play.Combat.ActionCount;
            for (int i = 0; i < 20; i++) driver.Tick();
            Assert.Equal(countAfterClear, product.Play.Combat.ActionCount);
        });
    }

    [Fact]
    public void Early_attack_during_recovery_buffers_via_presses_and_fires_on_first_free_step()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // Select Rift Blade (blade-slash: 0.45 s = 27 steps total).
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit2), RidersHost.KeyUp(KeyboardControl.Digit2)]);
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);

            // Start first swing.
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
            ulong firstCount = product.Play.Combat.ActionCount;
            Assert.Equal(1ul, firstCount);

            // Advance to 3 steps before recovery ends (~0.05 s left, well inside the 0.30 s buffer window).
            for (int i = 0; i < 23; i++) driver.Tick();
            Assert.True(product.Play.Combat.Busy);

            // Press attack early: buffered in Presses, not started yet.
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
            Assert.Equal(firstCount, product.Play.Combat.ActionCount);
            Assert.Equal(new Asked("attack"), product.Input.Presses.Kept);

            // Step until the first swing ends: the buffered attack fires on that exact first free step without dropping rate to 0.
            bool firedWithoutStall = false;
            for (int i = 0; i < 10; i++)
            {
                driver.Tick();
                Assert.Equal(1d, driver.GameplayRate);
                if (product.Play.Combat.ActionCount == firstCount + 1)
                {
                    firedWithoutStall = true;
                    break;
                }
            }
            Assert.True(firedWithoutStall, "Expected buffered attack to fire on the first free step.");
            Assert.Null(product.Input.Presses.Kept);
            Assert.True(product.Play.Combat.Busy);

            // Let the second swing finish -> world re-holds at 0.
            for (int i = 0; i < 40 && product.Play.Combat.Busy; i++) driver.Tick();
            Assert.False(product.Play.Combat.Busy);
            Assert.Equal(0d, driver.GameplayRate);

            // Conversely, an attack pressed much too early on a slow weapon (Maul: 1.40 s) expires and records a refusal.
            product.Play.Combat.EquipAllAndRefill();
            int maulSlot = product.Play.Inventory.Weapons
                .Select((item, index) => (item, index))
                .First(entry => entry.item.Id == "maul").index;
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit1 + (uint)maulSlot), RidersHost.KeyUp(KeyboardControl.Digit1 + (uint)maulSlot)]);
            Assert.Equal("maul", product.Play.Combat.Held.Item.Id);

            ulong beforeMaul = product.Play.Combat.ActionCount;
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
            Assert.Equal(beforeMaul + 1, product.Play.Combat.ActionCount);

            // Press again right at the beginning of the 1.4 s smash (> 0.3 s before recovery finishes).
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
            Assert.Equal(new Asked("attack"), product.Input.Presses.Kept);

            // After the 0.3 s buffer expires, the early press is dropped with RefusalKind.NotReady and never fires later.
            for (int i = 0; i < 100 && product.Play.Combat.Busy; i++) driver.Tick();
            Assert.Equal(beforeMaul + 1, product.Play.Combat.ActionCount);
            Assert.Equal(RefusalKind.NotReady, product.Play.LastRefusal?.Kind);
            Assert.Equal(0d, driver.GameplayRate);
        });
    }

    [Fact]
    public void Gamepad_buttons_wheel_and_inventory_intents_drive_shared_actions()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // Verify all gameplay controls (plus FpsInput's 7 walking/stance actions) registered with PlayerControls cleanly.
            HashSet<string> registered = product.Input.Controls.All.ToArray().Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(RidersControls.All.Length + 7, registered.Count);
            foreach (Rusty.Engine.Input.InputAction action in RidersControls.All)
                Assert.Contains(action.Name, registered);
            Assert.Equal("laser-flintlock", product.Play.Combat.Held.Item.Id);
            int fullMag = product.Play.Combat.Held.Loaded;

            // Gamepad Attack (Button7) fires the flintlock through the exact same Actions entry.
            driver.Tick(input: RidersHost.ControllerButtonDown(ControllerButton.Button7));
            driver.Tick(input: RidersHost.ControllerButtonUp(ControllerButton.Button7));
            Assert.Equal(fullMag - 1, product.Play.Combat.Held.Loaded);
            Assert.True(product.Play.Combat.Busy);

            // Gamepad Reload (Button3) pressed during shot recovery buffers and reloads on the first free step.
            for (int i = 0; i < 12; i++) driver.Tick();
            driver.Tick(input: RidersHost.ControllerButtonDown(ControllerButton.Button3));
            driver.Tick(input: RidersHost.ControllerButtonUp(ControllerButton.Button3));
            Assert.Equal(new Asked("reload"), product.Input.Presses.Kept);
            for (int i = 0; i < 120 && (product.Play.Combat.Busy || product.Input.Presses.Kept is not null); i++) driver.Tick();
            Assert.Equal(fullMag, product.Play.Combat.Held.Loaded);
            Assert.Equal(0d, driver.GameplayRate);

            // Gamepad Wait (Button13) advances world time and re-holds.
            double beforeWait = product.WorldSeconds;
            driver.Tick(input: RidersHost.ControllerButtonDown(ControllerButton.Button13));
            driver.Tick(input: RidersHost.ControllerButtonUp(ControllerButton.Button13));
            Assert.True(product.PlayTime.ByHand);
            for (int i = 0; i < 45; i++) driver.Tick();
            Assert.True(product.WorldSeconds > beforeWait + 0.4);
            Assert.Equal(0d, driver.GameplayRate);

            // Gamepad NextWeapon (Button15) and WheelUp cycle weapons cleanly without advancing world time.
            double beforeCycle = product.WorldSeconds;
            driver.Tick(input: RidersHost.ControllerButtonDown(ControllerButton.Button15));
            driver.Tick(input: RidersHost.ControllerButtonUp(ControllerButton.Button15));
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);
            driver.Tick(input: RidersHost.Wheel(WheelDirection.Up));
            Assert.Equal("laser-flintlock", product.Play.Combat.Held.Item.Id);
            Assert.Equal(beforeCycle, product.WorldSeconds);
            Assert.Equal(0d, driver.GameplayRate);

            // Existing riders.inventory.v1 intents still work untouched.
            driver.Tick(input: RidersHost.InventoryIntent("hold", 1));
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);

            // Gamepad UseConsumable (Button4) consumes the starting medkit through Actions and advances world time.
            Assert.NotNull(product.Play.Inventory.Ready);
            driver.Tick(input: RidersHost.ControllerButtonDown(ControllerButton.Button4));
            driver.Tick(input: RidersHost.ControllerButtonUp(ControllerButton.Button4));
            Assert.True(product.Play.Using);
            for (int i = 0; i < 70 && product.Play.Using; i++) driver.Tick();
            Assert.False(product.Play.Using);
            Assert.Null(product.Play.Inventory.Ready);
            Assert.Equal(0d, driver.GameplayRate);

            // Gamepad Use (Button2) with nothing in reach records RefusalKind.TooFar; with a placed item takes it.
            driver.Tick(input: RidersHost.ControllerButtonDown(ControllerButton.Button2));
            driver.Tick(input: RidersHost.ControllerButtonUp(ControllerButton.Button2));
            Assert.Equal(RefusalKind.TooFar, product.Play.LastRefusal?.Kind);

            product.Play.Pickups.Place(product.Play.Items.Item("medkit")!, 1, product.Walker.Feet);
            driver.Tick(input: RidersHost.ControllerButtonDown(ControllerButton.Button2));
            driver.Tick(input: RidersHost.ControllerButtonUp(ControllerButton.Button2));
            Assert.NotNull(product.Play.Inventory.Ready);
            Assert.True(product.Play.Using);
            for (int i = 0; i < 50 && product.Play.Using; i++) driver.Tick();
            Assert.False(product.Play.Using);
            Assert.Equal(0d, driver.GameplayRate);
        });
    }

    [Fact]
    public void Pause_holds_world_drops_buffered_presses_and_cost_refusals_announce_authored_notice()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // Select Rift Blade and buffer an attack during recovery, then Pause().
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit2), RidersHost.KeyUp(KeyboardControl.Digit2)]);
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
            for (int i = 0; i < 20; i++) driver.Tick();
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            Assert.Equal(new Asked("attack"), product.Input.Presses.Kept);
            ulong swingsBeforePause = product.Play.Combat.ActionCount;

            product.Pause();
            Assert.Equal("paused", product.PlayTime.HeldBy);
            Assert.Equal(0d, driver.GameplayRate);
            Assert.Null(product.Input.Presses.Kept);

            product.Resume();
            for (int i = 0; i < 40; i++) driver.Tick();
            Assert.Equal(swingsBeforePause, product.Play.Combat.ActionCount);
            Assert.Equal(0d, driver.GameplayRate);

            // Empty charge on Ember Wand surfaces authored HUD notice and AgainstTheRules refusal.
            product.Play.Combat.EquipAllAndRefill();
            int wandSlot = product.Play.Inventory.Weapons
                .Select((item, index) => (item, index))
                .First(entry => entry.item.Id == "ember-wand").index;
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit1 + (uint)wandSlot), RidersHost.KeyUp(KeyboardControl.Digit1 + (uint)wandSlot)]);
            var charge = product.Play.Vitals.Stats.Track("charge");
            charge.Spend(charge.ValueInt);

            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
            Assert.Equal(RefusalKind.AgainstTheRules, product.Play.LastRefusal?.Kind);
            Assert.Contains("Charge", product.Play.Combat.Hud().Notice, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0d, driver.GameplayRate);
        });
    }
}
