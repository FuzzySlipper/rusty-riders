using Rusty.Engine;
using RustyRiders.Game;
using RustyRiders.Game.Input;
using RustyRiders.Game.Ui;
using RustyWorlds.Moving;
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

            // Select Rift Blade (slot 2), let HeldHands finish raising, and start a swing while moving forward.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit2), RidersHost.KeyUp(KeyboardControl.Digit2)]);
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);
            WaitForSwap(driver, product);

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

            // Select Rift Blade (blade-slash: 0.45 s = 27 steps total) and finish weapon swap.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit2), RidersHost.KeyUp(KeyboardControl.Digit2)]);
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);
            WaitForSwap(driver, product);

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
            WaitForSwap(driver, product);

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

            // Gamepad NextWeapon (Button15) and WheelUp cycle weapons smoothly via HeldHands ("changing hands") and re-hold on completion.
            double beforeCycle = product.WorldSeconds;
            driver.Tick(input: RidersHost.ControllerButtonDown(ControllerButton.Button15));
            driver.Tick(input: RidersHost.ControllerButtonUp(ControllerButton.Button15));
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);
            Assert.True(product.Play.Combat.ChangingHands);
            Assert.Equal(RidersActions.ChangingHandsTakes, product.PlayTime.TakenBy);
            Assert.Equal(1d, driver.GameplayRate);
            driver.Tick(input: RidersHost.Wheel(WheelDirection.Up));
            Assert.Equal("laser-flintlock", product.Play.Combat.Held.Item.Id);
            WaitForSwap(driver, product);
            Assert.True(product.WorldSeconds > beforeCycle);
            Assert.Equal(0d, driver.GameplayRate);

            // PackPage (worlds.pack.v1) routes weapon selection through Playing.Actions and finishes raising through HeldHands.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyI), RidersHost.KeyUp(KeyboardControl.KeyI)]);
            string bladeKey = product.Play.Handling!.Search.Mine.Places[1]!.Value.Lot.Key;
            driver.Tick(input: RidersHost.PackIntent($"{{\"act\":\"use\",\"own\":true,\"place\":1,\"key\":\"{bladeKey}\",\"verb\":\"hold\",\"words\":\"Hold\"}}"));
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyI), RidersHost.KeyUp(KeyboardControl.KeyI)]);
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);
            WaitForSwap(driver, product);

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
            WaitForSwap(driver, product);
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
            WaitForSwap(driver, product);
            var charge = product.Play.Vitals.Stats.Track("charge");
            charge.Spend(charge.ValueInt);

            driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
            Assert.Equal(RefusalKind.AgainstTheRules, product.Play.LastRefusal?.Kind);
            Assert.Contains("Charge", product.Play.Combat.Hud().Notice, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0d, driver.GameplayRate);
        });
    }

    [Fact]
    public void Jump_crouch_and_sprint_route_through_shared_actions_and_respect_rebinding()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // 1. Direct shared Actions requests drive jump, crouch and sprint on the walker without raw keys.
            Assert.Null(product.Input.Ask(new Asked("crouch", "down")));
            Assert.True(product.Walker.OnFoot.WantsCrouch);
            Assert.True(product.Walker.OnFoot.AboutTo);
            for (int i = 0; i < 4; i++) driver.Tick();
            Assert.Equal(CharacterStance.Crouched, product.Walker.Motion.Stance);

            Assert.Null(product.Input.Ask(new Asked("crouch", "up")));
            for (int i = 0; i < 4; i++) driver.Tick();
            Assert.Equal(CharacterStance.Standing, product.Walker.Motion.Stance);

            Assert.Null(product.Input.Ask(new Asked("sprint", "on")));
            Assert.True(product.Walker.OnFoot.SprintOn);
            Assert.Null(product.Input.Ask(new Asked("sprint", "off")));
            Assert.False(product.Walker.OnFoot.SprintOn);

            Assert.Null(product.Input.Ask(new Asked("jump")));
            Assert.True(product.Walker.JumpPending);
            driver.Tick();
            driver.Tick();
            Assert.True(product.Walker.Airborne);
            for (int i = 0; i < 120 && product.Walker.Airborne; i++) driver.Tick();
            Assert.False(product.Walker.Airborne);

            // 2. Rebind jump, crouch and sprint in PlayerControls: new keys drive the walker, old defaults do not fire.
            string jumpName = product.Walker.Input.Jump!.Name;
            string crouchName = product.Walker.Input.Crouch!.Name;
            string sprintName = product.Walker.Input.Sprint!.Name;

            Assert.True(product.Input.Controls.TryBind(jumpName, "key-j", PlayerBindingClash.Refuse, out string? jumpErr), jumpErr);
            Assert.True(product.Input.Controls.TryBind(crouchName, "key-z", PlayerBindingClash.Refuse, out string? crouchErr), crouchErr);
            Assert.True(product.Input.Controls.TryBind(sprintName, "key-x", PlayerBindingClash.Refuse, out string? sprintErr), sprintErr);

            // Old defaults (Space, ControlLeft, ShiftLeft) must no longer fire.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Space), RidersHost.KeyDown(KeyboardControl.ControlLeft), RidersHost.KeyDown(KeyboardControl.ShiftLeft)]);
            driver.Tick(input: [RidersHost.KeyUp(KeyboardControl.Space), RidersHost.KeyUp(KeyboardControl.ControlLeft), RidersHost.KeyUp(KeyboardControl.ShiftLeft)]);
            Assert.False(product.Walker.Airborne);
            Assert.False(product.Walker.JumpPending);
            Assert.False(product.Walker.OnFoot.WantsCrouch);
            Assert.False(product.Walker.OnFoot.SprintOn);
            Assert.Equal(0d, driver.GameplayRate);

            // New crouch binding (KeyZ) crouches while held and stands on release.
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyZ));
            Assert.True(product.Walker.OnFoot.WantsCrouch);
            for (int i = 0; i < 4; i++) driver.Tick();
            Assert.Equal(CharacterStance.Crouched, product.Walker.Motion.Stance);
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyZ));
            for (int i = 0; i < 4; i++) driver.Tick();
            Assert.Equal(CharacterStance.Standing, product.Walker.Motion.Stance);

            // New sprint binding (KeyX) toggles sprint while held and clears on release.
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyX));
            Assert.True(product.Walker.OnFoot.SprintOn);
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyX));
            Assert.False(product.Walker.OnFoot.SprintOn);

            // New jump binding (KeyJ) jumps and lands cleanly.
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyJ));
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyJ));
            Assert.True(product.Walker.Airborne);
            for (int i = 0; i < 120 && product.Walker.Airborne; i++) driver.Tick();
            Assert.False(product.Walker.Airborne);
            Assert.Equal(0d, driver.GameplayRate);
        });
    }

    [Fact]
    public void Menu_inventory_and_sheet_use_shared_actions_gamepad_defaults_and_PlayTime_Screen()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);

            // Initial menu registers as a PlayTime.Screen ("menu", Behind.Held).
            Assert.True(product.InMenu);
            Assert.Equal("menu", product.PlayTime.HeldBy);
            Assert.Equal("menu", product.PlayTime.HeldFast);
            Assert.Equal(0d, driver.GameplayRate);

            driver.EnterPlayAndSettle();
            Assert.False(product.InMenu);
            Assert.Equal(ActiveScreen.None, product.OpenScreen);
            Assert.Null(product.PlayTime.HeldBy);

            // 1. Open and close Inventory via keyboard (KeyI) and gamepad (Button8), registering PlayTime.Screen("inventory").
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyW));
            Assert.Equal(1d, driver.GameplayRate);

            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyI), RidersHost.KeyUp(KeyboardControl.KeyI)]);
            Assert.Equal(ActiveScreen.Inventory, product.OpenScreen);
            Assert.Equal("inventory", product.OpenScreenId);
            Assert.Equal("inventory", product.PlayTime.HeldBy);
            Assert.Equal("inventory", product.PlayTime.HeldFast);
            Assert.Equal(ControlFocus.Screen, product.Walker.Focus);
            Assert.Equal(0d, driver.GameplayRate);

            double worldFrozenInInventory = product.WorldSeconds;
            // PackPage (worlds.pack.v1) intent routes weapon selection through Playing.Actions while pack holds the world.
            string bladeKey = product.Play.Handling!.Search.Mine.Places[1]!.Value.Lot.Key;
            driver.Tick(input: RidersHost.PackIntent($"{{\"act\":\"use\",\"own\":true,\"place\":1,\"key\":\"{bladeKey}\",\"verb\":\"hold\",\"words\":\"Hold\"}}"));
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);
            Assert.Equal(worldFrozenInInventory, product.WorldSeconds);
            Assert.Equal(0d, driver.GameplayRate);

            // Gamepad Inventory button (Button8) closes Inventory cleanly; previously held KeyW does not ghost-walk
            // (HeldHands finishes raising the weapon selected in inventory and then re-holds at 0).
            System.Numerics.Vector3 feetInInventory = product.Walker.Feet;
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button8), RidersHost.ControllerButtonUp(ControllerButton.Button8)]);
            Assert.Equal(ActiveScreen.None, product.OpenScreen);
            Assert.Null(product.PlayTime.HeldBy);
            Assert.Equal(ControlFocus.World, product.Walker.Focus);
            WaitForSwap(driver, product);
            Assert.Equal(feetInInventory, product.Walker.Feet);
            Assert.Equal(0d, driver.GameplayRate);
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyW));

            // 2. Open Character Sheet via gamepad default (Button12), verify PlayTime.Screen("sheet"), close via Menu (Button9 / Esc).
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button12), RidersHost.ControllerButtonUp(ControllerButton.Button12)]);
            Assert.Equal(ActiveScreen.Sheet, product.OpenScreen);
            Assert.Equal("sheet", product.OpenScreenId);
            Assert.Equal("sheet", product.PlayTime.HeldBy);
            Assert.Equal("sheet", product.PlayTime.HeldFast);
            Assert.Equal(ControlFocus.Screen, product.Walker.Focus);
            Assert.Equal(0d, driver.GameplayRate);

            // Gamepad Menu (Button9) closes the open overlay screen first rather than opening the menu underneath.
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button9), RidersHost.ControllerButtonUp(ControllerButton.Button9)]);
            Assert.Equal(ActiveScreen.None, product.OpenScreen);
            Assert.False(product.InMenu);
            Assert.Equal(ControlFocus.World, product.Walker.Focus);

            // 3. Open and close Game Menu via shared Menu action (Escape & gamepad Button9) and via v1 intent.
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button9), RidersHost.ControllerButtonUp(ControllerButton.Button9)]);
            Assert.True(product.InMenu);
            Assert.Equal("menu", product.PlayTime.HeldBy);
            Assert.Equal(ControlFocus.Screen, product.Walker.Focus);
            Assert.Equal(0d, driver.GameplayRate);

            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Escape), RidersHost.KeyUp(KeyboardControl.Escape)]);
            Assert.False(product.InMenu);
            Assert.Equal(ControlFocus.World, product.Walker.Focus);

            // Keyboard KeyC opens Sheet and v1 menu intent closeScreen closes it cleanly.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyC), RidersHost.KeyUp(KeyboardControl.KeyC)]);
            Assert.Equal(ActiveScreen.Sheet, product.OpenScreen);
            driver.Tick(input: RidersHost.MenuIntent("closeScreen"));
            Assert.Equal(ActiveScreen.None, product.OpenScreen);
            Assert.Equal(ControlFocus.World, product.Walker.Focus);
        });
    }

    [Fact]
    public void Background_build_hold_freezes_time_clears_held_and_buffered_inputs_and_restores_on_entry()
    {
        using RidersHost.Session host = RidersHost.Create();
        (RustyRidersProduct product, RidersHost.Driver driver) = host.Call(engine =>
        {
            PreparationJobs jobs = new();
            RustyRidersProduct created = new(engine, jobs);
            RidersHost.Driver d = new(engine, created);
            d.EnterPlayAndSettle();
            return (created, d);
        });

        try
        {
            int initialSeed = host.Call(_ =>
            {
                // Select Rift Blade, finish swap, hold W (walking), start a swing, and buffer a follow-up attack during recovery.
                driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit2), RidersHost.KeyUp(KeyboardControl.Digit2)]);
                WaitForSwap(driver, product);
                driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyW), RidersHost.PointerDown(PointerButton.Primary)]);
                driver.Tick(input: RidersHost.PointerUp(PointerButton.Primary));
                for (int i = 0; i < 20; i++) driver.Tick();
                driver.Tick(input: RidersHost.PointerDown(PointerButton.Primary));
                Assert.Equal(new Asked("attack"), product.Input.Presses.Kept);
                Assert.True(product.Walker.Input.Physical.Held(KeyboardControl.KeyW));

                int seedBefore = product.Scenes.Seed;

                // Press N (next-seed) while W is still held: background build starts, world holds, and ALL gameplay input clears immediately.
                driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyN), RidersHost.KeyUp(KeyboardControl.KeyN)]);
                Assert.True(product.Scenes.Building);
                Assert.Equal("building", product.PlayTime.HeldBy);
                Assert.Equal(0d, driver.GameplayRate);
                Assert.Equal(ControlFocus.Suspended, product.Walker.Focus);
                Assert.False(product.Walker.Input.Physical.Held(KeyboardControl.KeyW));
                Assert.Null(product.Input.Presses.Kept);
                Assert.False(product.Walker.JumpPending);
                return seedBefore;
            });

            double frozenWorld = product.WorldSeconds;
            ulong actionsAtBuildStart = product.Play.Combat.ActionCount;

            // Pump across separate Engine host calls so Engine deferred WalkGrid derivation publishes between calls,
            // injecting gameplay inputs while the build is pending to verify time stays frozen and nothing accumulates.
            int buildingTicks = 0;
            System.Diagnostics.Stopwatch wait = System.Diagnostics.Stopwatch.StartNew();
            while (product.Scenes.Building && wait.Elapsed < TimeSpan.FromSeconds(30))
            {
                bool stillBuilding = host.Call(_ =>
                {
                    buildingTicks++;
                    driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyW), RidersHost.KeyDown(KeyboardControl.Space), RidersHost.PointerDown(PointerButton.Primary), RidersHost.KeyDown(KeyboardControl.KeyT)]);
                    if (product.Scenes.Building)
                    {
                        Assert.Equal("building", product.PlayTime.HeldBy);
                        Assert.Equal(0d, driver.GameplayRate);
                        Assert.Equal(frozenWorld, product.WorldSeconds);
                        Assert.Equal(ControlFocus.Suspended, product.Walker.Focus);
                        Assert.False(product.Walker.JumpPending);
                        Assert.Null(product.Input.Presses.Kept);
                        Assert.Equal(actionsAtBuildStart, product.Play.Combat.ActionCount);
                    }
                    return product.Scenes.Building;
                });
                if (stillBuilding) Thread.Sleep(10);
            }

            host.Call(_ =>
            {
                Assert.True(buildingTicks > 0, "Expected at least one frame while background build was pending.");
                Assert.False(product.Scenes.Building, "Background build should finish and enter the next level.");
                Assert.NotEqual(initialSeed, product.Scenes.Seed);

                // Controls restore cleanly on entry; settle landing onto floor and verify zero ghost walk or buffered input.
                Assert.Equal(ControlFocus.World, product.Walker.Focus);
                for (int i = 0; i < 20 && product.Walker.Airborne; i++) driver.Tick();
                driver.Tick();
                Assert.Equal(0d, driver.GameplayRate);
                Assert.Null(product.Input.Presses.Kept);
                Assert.Equal(actionsAtBuildStart, product.Play.Combat.ActionCount);

                // Fresh gameplay input works normally after the build completes.
                driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyW)]);
                Assert.Equal(1d, driver.GameplayRate);
                driver.Tick(input: [RidersHost.KeyUp(KeyboardControl.KeyW)]);
                Assert.Equal(0d, driver.GameplayRate);
            });
        }
        finally
        {
            host.Call(_ => product.Dispose());
        }
    }

    [Fact]
    public void Buffered_world_use_late_in_weapon_recovery_executes_on_first_free_step()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // Place a medkit pickup directly within reach at the player's feet and record initial inventory count.
            int countBefore = product.Play.Inventory.Ready?.Count ?? 0;
            product.Play.Pickups.Place(product.Play.Items.Item("medkit")!, 1, product.Walker.Feet);
            Assert.True(product.Play.Prompt(product.Walker.Feet, product.Walker.EyePosition, product.Walker.Forward).Length > 0);

            // Select Rift Blade (blade-slash: 0.45 s = 27 steps), finish swap, and start a swing.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit2), RidersHost.KeyUp(KeyboardControl.Digit2)]);
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);
            WaitForSwap(driver, product);
            driver.Tick(input: [RidersHost.PointerDown(PointerButton.Primary), RidersHost.PointerUp(PointerButton.Primary)]);
            Assert.True(product.Play.Combat.Busy);

            // Advance to 3 steps before weapon recovery ends (~0.05 s left, inside the 0.30 s buffer window).
            for (int i = 0; i < 23; i++) driver.Tick();
            Assert.True(product.Play.Combat.Busy);

            // Tap and release Use (KeyE) late in recovery: pickup remains untaken while buffered in Presses.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyE), RidersHost.KeyUp(KeyboardControl.KeyE)]);
            Assert.True(product.Play.Combat.Busy);
            Assert.False(product.Play.Using);
            Assert.Equal(countBefore, product.Play.Inventory.Ready?.Count ?? 0);
            Assert.True(product.Play.Prompt(product.Walker.Feet, product.Walker.EyePosition, product.Walker.Forward).Length > 0);
            Assert.Equal(new Asked("use"), product.Input.Presses.Kept);

            // Step without any further press: pickup stays on the ground until recovery finishes, then is taken on the exact first free step.
            bool takenOnFirstFreeStep = false;
            for (int i = 0; i < 10; i++)
            {
                driver.Tick();
                Assert.Equal(1d, driver.GameplayRate);
                if (product.Play.Combat.Busy)
                {
                    Assert.Equal(countBefore, product.Play.Inventory.Ready?.Count ?? 0);
                    Assert.True(product.Play.Prompt(product.Walker.Feet, product.Walker.EyePosition, product.Walker.Forward).Length > 0);
                    Assert.Equal(new Asked("use"), product.Input.Presses.Kept);
                }
                else
                {
                    Assert.Equal(countBefore + 1, product.Play.Inventory.Ready?.Count ?? 0);
                    Assert.Equal("", product.Play.Prompt(product.Walker.Feet, product.Walker.EyePosition, product.Walker.Forward));
                    Assert.True(product.Play.Using);
                    Assert.Null(product.Input.Presses.Kept);
                    takenOnFirstFreeStep = true;
                    break;
                }
            }
            Assert.True(takenOnFirstFreeStep, "Expected buffered Use to take the pickup on the exact first free step after weapon recovery.");

            // Let the pickup use duration finish -> world re-holds cleanly at 0.
            for (int i = 0; i < 50 && product.Play.Using; i++) driver.Tick();
            Assert.False(product.Play.Using);
            Assert.Equal(0d, driver.GameplayRate);
        });
    }

    private static void WaitForSwap(RidersHost.Driver driver, RustyRidersProduct product, int maxTicks = 60)
    {
        for (int i = 0; i < maxTicks && product.Play.Combat.ChangingHands; i++) driver.Tick();
        Assert.False(product.Play.Combat.ChangingHands, "Expected weapon swap to finish within allotted ticks.");
    }
}
