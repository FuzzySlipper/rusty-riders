using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.FirstPerson;
using Rusty.Engine.Input;
using RustyRiders.Game;
using RustyRiders.Game.Player;
using RustyRiders.Game.Ui;
using RustyWorlds.Between;
using RustyWorlds.Moving;
using RustyWorlds.Places;
using RustyWorlds.Playing;
using RustyWorlds.Time;

namespace RustyRiders.Tests;

/// <summary>
/// Headless tests over the real Engine for <see cref="OnFoot"/>, <see cref="FirstPersonView"/>,
/// <see cref="StickControl"/>, <see cref="RustyWorlds.Flying.FlyingView"/> and <see cref="BodyRecovery"/> (#13279).
/// </summary>
public sealed class MovingAndRecoveryTests
{
    private const float Step = 1f / 60f;

    [Fact]
    public void Deliberate_grounded_travel_earns_steps_while_wall_push_earns_zero_stride_and_bob()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            WalkerTuning tuning = WalkerTuning.Load(engine);
            HeadBobTuning bobbing = HeadBobFile.Load(engine);
            using TestWalkScene scene = new(engine,
            [
                Floor(),
                // Solid wall blocking -Z travel at z = -2.5..-2.0.
                (new(-5f, 0f, -2.5f), new(5f, 3f, -2.0f)),
            ], spawnFeet: new(0f, 0f, 4f));
            using Walker walker = new(engine, tuning, bobbing, scene);
            walker.SetFocus(ControlFocus.World);
            walker.Publish(0d);
            Assert.Equal((byte)1, walker.View.LastSample.Cut);

            // Settle onto open floor.
            for (int i = 0; i < 10; i++)
            {
                walker.Step(default, jumpPressed: false, Step, 1f, Vector3.Zero);
                walker.Present(Step);
            }
            Assert.True(walker.LastStep.Grounded);
            Assert.Equal(0L, walker.OnFoot.TotalSteps);

            // 1. Walk forward in open ground: earns deliberate Travelled, StepsEarned, and head bob without altering Gaze.
            FpsInputFrame forward = default(FpsInputFrame) with { Movement = new(0f, 1f) };
            float openTravelled = 0f;
            int openStepsEarned = 0;
            bool sawBob = false;
            for (int i = 0; i < 45; i++)
            {
                walker.Step(forward, jumpPressed: false, Step, 1f, Vector3.Zero);
                openTravelled += walker.LastStep.Travelled;
                openStepsEarned += walker.LastStep.StepsEarned;
                Assert.False(walker.LastStep.Blocked);
                walker.Present(Step);
                (float side, float up, float roll) = walker.Bob;
                if (MathF.Abs(side) > 1e-4f || MathF.Abs(up) > 1e-4f || MathF.Abs(roll) > 1e-3f)
                    sawBob = true;
                walker.Publish((i + 1) * Step);
                Assert.Equal((byte)0, walker.View.LastSample.Cut);
            }
            Assert.True(openTravelled > 2.5f, $"Expected deliberate grounded travel > 2.5 m, got {openTravelled:0.000}");
            Assert.True(openStepsEarned >= 2, $"Expected >= 2 StepsEarned, got {openStepsEarned}");
            Assert.Equal(openStepsEarned, walker.OnFoot.TotalSteps);
            Assert.True(sawBob, "Expected deliberate grounded walk to drive HeadBob.");

            // Authoritative Gaze stays strictly separated from visual head bob.
            Assert.Equal(walker.EyePosition, walker.Gaze.Eyes);
            Assert.Equal(walker.Forward, walker.Gaze.Forward);

            // 2. Place right against the solid wall and push straight into it: zero Travelled, Blocked == true, zero false head bob.
            walker.Place(new(0f, 0f, -1.65f), yawDegrees: 0f, onFloor: true);
            walker.Publish(1.0);
            Assert.Equal((byte)1, walker.View.LastSample.Cut);
            for (int i = 0; i < 15; i++)
                walker.Step(forward, jumpPressed: false, Step, 1f, Vector3.Zero);
            // Reset bob after pressing up against the wall face, then push continuously for 60 steps.
            walker.Place(walker.Feet, yawDegrees: 0f, onFloor: true);
            long stepsAtWall = walker.OnFoot.TotalSteps;
            float wallTravelled = 0f;
            int wallStepsEarned = 0;
            int blockedFrames = 0;
            for (int i = 0; i < 60; i++)
            {
                walker.Step(forward, jumpPressed: false, Step, 1f, Vector3.Zero);
                wallTravelled += walker.LastStep.Travelled;
                wallStepsEarned += walker.LastStep.StepsEarned;
                if (walker.LastStep.Blocked) blockedFrames++;
                walker.Present(Step);
                (float side, float up, float roll) = walker.Bob;
                Assert.Equal(0f, side, 4);
                Assert.Equal(0f, up, 4);
                Assert.Equal(0f, roll, 4);
            }
            Assert.Equal(0f, wallTravelled);
            Assert.Equal(0, wallStepsEarned);
            Assert.Equal(stepsAtWall, walker.OnFoot.TotalSteps);
            Assert.Equal(60, blockedFrames);

            // 3. Stun (movementScale == 0), slow (0.5), and knockback (externalVelocity) flow through IMoveRules / MovePlan.
            walker.Place(new(0f, 0f, 6f), yawDegrees: 0f, onFloor: true);
            for (int i = 0; i < 20; i++)
                walker.Step(forward, jumpPressed: false, Step, movementScale: 0f, Vector3.Zero);
            Assert.Equal(0f, walker.LastStep.Travelled);
            Assert.Equal(0f, walker.LastStep.Speed);

            for (int i = 0; i < 40; i++)
                walker.Step(forward, jumpPressed: false, Step, movementScale: 0.5f, Vector3.Zero);
            Assert.InRange(walker.LastStep.Speed, tuning.Speed * 0.45f, tuning.Speed * 0.55f);

            // Knockback displaces via Shoved without earning deliberate travel or steps, and stops when velocity clears.
            walker.Place(new(0f, 0f, 6f), yawDegrees: 0f, onFloor: true);
            float shovedTotal = 0f;
            for (int i = 0; i < 10; i++)
            {
                walker.Step(default, jumpPressed: false, Step, movementScale: 1f, externalVelocity: new(6f, 0f, 0f));
                shovedTotal += walker.LastStep.Shoved;
                Assert.Equal(0f, walker.LastStep.Travelled);
                Assert.Equal(0, walker.LastStep.StepsEarned);
            }
            Assert.True(shovedTotal > 0.5f, $"Expected knockback shove > 0.5 m, got {shovedTotal:0.000}");
            float xAfterKnockback = walker.Feet.X;
            walker.Step(default, jumpPressed: false, Step, movementScale: 1f, Vector3.Zero);
            Assert.Equal(xAfterKnockback, walker.Feet.X, 0.01f);
        });
    }

    [Fact]
    public void Crouching_under_low_ceiling_sets_StandWaits_rests_waiting_world_and_stands_when_clear()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            WalkerTuning tuning = WalkerTuning.Load(engine);
            HeadBobTuning bobbing = HeadBobFile.Load(engine);
            using TestWalkScene scene = new(engine,
            [
                Floor(),
                // Low ceiling at y = 1.35 m over z = -4..-1: crouched (1.1 m) fits, standing (1.8 m) does not.
                (new(-3f, 1.35f, -4f), new(3f, 2.8f, -1f)),
            ], spawnFeet: new(0f, 0f, 1.5f));
            using Walker walker = new(engine, tuning, bobbing, scene);
            walker.SetFocus(ControlFocus.World);

            float moveMag = 0f;
            PlayTime playTime = new() { Waits = true };
            playTime.Takes("movement", () => moveMag > 0f, canAct: true);
            playTime.Takes("stance", () => walker.OnFoot.AboutTo, canAct: true);
            playTime.Takes("airborne", () => walker.Airborne, canAct: true);

            // Settle onto floor.
            for (int i = 0; i < 10 && walker.Airborne; i++)
                walker.Step(default, false, Step, 1f, Vector3.Zero);
            Assert.False(walker.Airborne);
            Assert.False(playTime.Goes);

            // Hold crouch -> OnFoot.AboutTo wakes the waiting world!
            walker.Crouch(true, fromHold: true);
            Assert.True(walker.OnFoot.AboutTo);
            Assert.True(playTime.Goes);

            // Walk crouched under the low ceiling.
            StickFrame walkCrouched = walker.ReadInput([RidersHost.KeyDown(KeyboardControl.KeyW)], Step);
            moveMag = walkCrouched.WorldMovement.Length();
            for (int i = 0; i < 90 && walker.Feet.Z > -2.5f; i++)
            {
                StickFrame f = walker.ReadInput([], Step);
                walker.Step(f.WorldFrame, false, Step, 1f, Vector3.Zero);
            }
            Assert.Equal(CharacterStance.Crouched, walker.LastStep.Stance);
            Assert.Equal(tuning.CrouchedHeight, walker.Height, 0.001f);
            Assert.InRange(walker.Feet.Z, -3.5f, -1.5f);

            // Stop walking and release crouch while under the low ceiling.
            walker.ReadInput([RidersHost.KeyUp(KeyboardControl.KeyW)], Step);
            walker.Crouch(false, fromHold: true);
            moveMag = 0f;
            Assert.True(walker.OnFoot.AboutTo);
            Assert.True(playTime.Goes);

            // Attempt step: Engine refuses stand -> StandWaits == true, AboutTo == false -> waiting world RESTS!
            walker.Step(default, false, Step, 1f, Vector3.Zero);
            Assert.True(walker.LastStep.StandBlocked);
            Assert.Equal(CharacterStance.Crouched, walker.LastStep.Stance);
            Assert.True(walker.LastStep.StandWaits);
            Assert.True(walker.OnFoot.StandWaits);
            Assert.False(walker.OnFoot.AboutTo);
            Assert.False(playTime.Goes);

            // Subsequent zero-step frames while still crouched under the roof keep PlayTime resting.
            for (int i = 0; i < 5; i++)
            {
                walker.ReadInput([], Step, worldHeld: true);
                Assert.True(walker.OnFoot.StandWaits);
                Assert.False(walker.OnFoot.AboutTo);
                Assert.False(playTime.Goes);
            }

            // Walk out into clear headroom (with crouch still released) -> stands automatically without a camera cut.
            walker.Publish(0.0);
            walker.Publish(Step);
            Assert.Equal((byte)0, walker.View.LastSample.Cut);

            walker.ReadInput([RidersHost.KeyDown(KeyboardControl.KeyW)], Step);
            moveMag = 1f;
            int standTransitions = 0;
            for (int i = 0; i < 120; i++)
            {
                StickFrame f = walker.ReadInput([], Step);
                walker.Step(f.WorldFrame, false, Step, 1f, Vector3.Zero);
                walker.Publish((i + 2) * Step);
                Assert.Equal((byte)0, walker.View.LastSample.Cut);
                if (walker.LastStep.StanceChanged)
                {
                    standTransitions++;
                    Assert.Equal(CharacterStance.Standing, walker.LastStep.Stance);
                    Assert.False(walker.LastStep.StandWaits);
                    Assert.False(walker.LastStep.StandBlocked);
                }
            }
            Assert.Equal(1, standTransitions);
            Assert.Equal(CharacterStance.Standing, walker.LastStep.Stance);
            Assert.False(walker.OnFoot.StandWaits);
            Assert.Equal(tuning.Height, walker.Height, 0.001f);
        });
    }

    [Fact]
    public void Dropping_onto_floor_emits_single_landing_event_with_positive_speed_and_honors_camera_motion_and_clearance()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            WalkerTuning tuning = WalkerTuning.Load(engine);
            HeadBobTuning bobbing = HeadBobFile.Load(engine);
            using TestWalkScene scene = new(engine,
            [
                Floor(),
                // Wall on the right at x = 0.10 m for ViewClearance check.
                (new(0.10f, 0f, -5f), new(1.10f, 3f, 5f)),
            ], spawnFeet: new(-4f, 0f, 0f));
            using Walker walker = new(engine, tuning, bobbing, scene);
            walker.SetFocus(ControlFocus.World);

            // Drop from 2.5 m above the floor in open room.
            walker.Place(new(-4f, 2.5f, 0f), yawDegrees: 0f, onFloor: false);
            int landedCount = 0;
            float landingSpeed = 0f;
            for (int i = 0; i < 120; i++)
            {
                walker.Step(default, false, Step, 1f, Vector3.Zero);
                if (walker.LastStep.Landed)
                {
                    landedCount++;
                    landingSpeed = walker.LastStep.LandingSpeed;
                }
                else
                {
                    Assert.Equal(0f, walker.LastStep.LandingSpeed);
                }
                walker.Present(Step);
                walker.Publish((i + 1) * Step);
            }
            Assert.Equal(1, landedCount);
            Assert.True(landingSpeed > 4f, $"Expected strong landing speed from 2.5 m drop, got {landingSpeed:0.00}");
            Assert.True(walker.LastStep.Grounded);

            // Verify CameraMotion == 0 holds drawn pose bit-for-bit equal to authoritative Gaze.
            engine.PlayerOptions.Change(new PlayerOptionChangeRequest("cameraMotion", "0"));
            walker.ReadInput([], Step);
            Assert.Equal(0f, walker.Input.CameraMotion);
            FpsInputFrame forward = default(FpsInputFrame) with { Movement = new(0f, 1f) };
            for (int i = 0; i < 20; i++)
            {
                walker.Step(forward, false, Step, 1f, Vector3.Zero);
                walker.Present(Step);
                walker.Publish(3.0 + i * Step);
            }
            Assert.Equal(walker.EyePosition, walker.View.LastDrawnPose.Position);
            Assert.Equal(0d, walker.View.LastRollDegrees);

            // Verify ViewClearance shrinks purely visual lateral offset so bobbing never clips wall at x = 0.10.
            Barriers barriers = new(engine.Spatial, scene.Session);
            Gaze nearWall = walker.View.GazeAt(new(0f, 1.65f, 0f));
            CameraPose wallPose = walker.View.DrawnPose(in nearWall, new ViewOffset(new(0.05f, 0f, 0f)),
                cameraMotion: 1f, new ViewClearance(barriers), worldHeld: false, out _);
            Assert.True(wallPose.Position.X <= 0.025f, $"Visual offset clipped too close to wall at x=0.10: {wallPose.Position}");
        });
    }

    [Fact]
    public void Menu_transition_with_held_controller_stick_latches_and_Pause_Clear_drive_ControlFocus()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);

            // Menu starts in ControlFocus.Screen.
            Assert.True(product.InMenu);
            Assert.Equal(ControlFocus.Screen, product.Walker.Focus);

            driver.EnterPlayAndSettle();
            Assert.Equal(ControlFocus.World, product.Walker.Focus);

            // Walk forward with controller left stick.
            Vector3 beforeWalk = product.Walker.Feet;
            driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, -0.9f));
            for (int i = 0; i < 10; i++) driver.Tick();
            Assert.True(Vector3.Distance(beforeWalk, product.Walker.Feet) > 0.2f);

            // Open menu while left stick remains held: focus becomes Screen, world movement & look suppressed.
            driver.Tick(input: RidersHost.MenuIntent("openMenu"));
            Assert.True(product.InMenu);
            Assert.Equal(ControlFocus.Screen, product.Walker.Focus);
            Vector3 feetInMenu = product.Walker.Feet;
            LookState lookInMenu = product.Walker.LookState;
            double worldInMenu = product.WorldSeconds;

            for (int i = 0; i < 5; i++)
                driver.Tick(input: [RidersHost.ControllerAxis(ControllerAxis.Axis1, -0.9f), RidersHost.ControllerAxis(ControllerAxis.Axis2, 0.8f)]);
            Assert.Equal(feetInMenu, product.Walker.Feet);
            Assert.Equal(lookInMenu, product.Walker.LookState);
            Assert.Equal(worldInMenu, product.WorldSeconds);

            // Center right stick while keeping left stick pushed, then resume play:
            // left stick latches (zero ghost walking!), free right stick turns immediately!
            driver.Tick(input: [RidersHost.ControllerAxis(ControllerAxis.Axis1, -0.9f), RidersHost.ControllerAxis(ControllerAxis.Axis2, 0f)]);
            driver.Tick(input: RidersHost.MenuIntent("resume"));
            Assert.False(product.InMenu);
            Assert.Equal(ControlFocus.World, product.Walker.Focus);
            Assert.True(product.Walker.Stick.MoveStickLatched);
            Assert.False(product.Walker.Stick.LookStickLatched);

            float yawOnResume = product.Walker.LookState.YawRadians;
            for (int i = 0; i < 5; i++)
                driver.Tick(input: [RidersHost.ControllerAxis(ControllerAxis.Axis1, -0.9f), RidersHost.ControllerAxis(ControllerAxis.Axis2, 0.7f)]);
            Assert.True(product.Walker.Stick.MoveStickLatched);
            Assert.Equal(0d, driver.GameplayRate);
            Assert.Equal(feetInMenu, product.Walker.Feet);
            Assert.Equal(worldInMenu, product.WorldSeconds);
            Assert.NotEqual(yawOnResume, product.Walker.LookState.YawRadians);

            // Returning left stick below RestThreshold (0.35 post-deadzone) keeps spring-back suppressed until rest.
            driver.Tick(input: [RidersHost.ControllerAxis(ControllerAxis.Axis1, -0.30f), RidersHost.ControllerAxis(ControllerAxis.Axis2, 0f)]);
            Assert.True(product.Walker.Stick.MoveStickLatched);
            Assert.Equal(0d, driver.GameplayRate);
            Assert.Equal(feetInMenu, product.Walker.Feet);

            // Reaching rest releases the latch; a fresh push now walks cleanly.
            driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, 0f));
            Assert.False(product.Walker.Stick.MoveStickLatched);
            driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, -0.9f));
            for (int i = 0; i < 10; i++) driver.Tick();
            Assert.True(driver.GameplayRate > 0.5);
            Assert.True(Vector3.Distance(feetInMenu, product.Walker.Feet) > 0.15f);
            driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, 0f));

            // Pause() -> ControlFocus.Suspended; Resume() -> ControlFocus.World.
            product.Pause();
            Assert.Equal(ControlFocus.Suspended, product.Walker.Focus);
            product.Resume();
            Assert.Equal(ControlFocus.World, product.Walker.Focus);

            // InputEventKind.Clear -> ControlFocus.Suspended on that update, then restores ControlFocus.World cleanly.
            driver.Tick(input: RidersHost.Clear());
            Assert.Equal(ControlFocus.Suspended, product.Walker.Focus);
            driver.Tick();
            Assert.Equal(ControlFocus.World, product.Walker.Focus);
        });
    }

    [Fact]
    public void Toggling_flight_activates_FlyingView_flies_freely_and_returns_with_camera_cuts()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();
            driver.Tick();
            Assert.Equal((byte)0, product.Walker.View.LastSample.Cut);

            Vector3 groundFeet = product.Walker.Feet;
            LookState groundLook = product.Walker.LookState;

            // Toggle flight (F): activates FlyingView + ControlFocus.ExternalView + camera cut.
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyF));
            Assert.True(product.Walker.Flying);
            Assert.True(product.Walker.FlyingView.IsUp);
            Assert.Equal(ControlFocus.ExternalView, product.Walker.Focus);
            Assert.Equal((byte)1, product.Walker.View.LastSample.Cut);
            Assert.Equal(CameraInterpolation.Latest, product.Walker.View.LastSample.Interpolation);
            Assert.Equal(0d, product.Walker.View.LastSample.DelaySeconds);
            Vector3 liftedEyes = product.Walker.FlyingView.Eyes;

            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyF));
            Assert.Equal((byte)0, product.Walker.View.LastSample.Cut);

            // Fly forward, up, and turn with pointer delta: FlyingView moves freely while the ground body stays put.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyW), RidersHost.KeyDown(KeyboardControl.Space), RidersHost.PointerDelta(150f, -60f)]);
            for (int i = 0; i < 30; i++) driver.Tick();
            Assert.True(Vector3.Distance(liftedEyes, product.Walker.FlyingView.Eyes) > 2f,
                $"Expected FlyingView to fly > 2 m, moved {Vector3.Distance(liftedEyes, product.Walker.FlyingView.Eyes):0.00} m");
            Assert.True(product.Walker.FlyingView.Eyes.Y > liftedEyes.Y + 1f);
            Assert.Equal(groundFeet, product.Walker.Feet);
            Assert.Equal(groundLook, product.Walker.LookState);

            // Toggle flight off (F) while still holding W & Space: returns to on-foot walking with explicit cut,
            // restores ControlFocus.World, preserves original facing, and drops held flight keys (no ghost walk/jump).
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyF));
            Assert.False(product.Walker.Flying);
            Assert.False(product.Walker.FlyingView.IsUp);
            Assert.Equal(ControlFocus.World, product.Walker.Focus);
            Assert.Equal((byte)1, product.Walker.View.LastSample.Cut);
            Assert.Equal(CameraInterpolation.Position, product.Walker.View.LastSample.Interpolation);
            Assert.Equal(groundLook, product.Walker.LookState);
            Assert.Equal(groundFeet, product.Walker.Feet);

            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyF));
            Assert.Equal((byte)0, product.Walker.View.LastSample.Cut);
            Assert.False(product.Walker.Airborne);
            Assert.Equal(0d, driver.GameplayRate);
            Assert.Equal(groundFeet, product.Walker.Feet);
        });
    }

    [Fact]
    public void BodyRecovery_recovers_to_recent_trail_without_crossing_wall_and_invalidates_on_scene_switch()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            WalkerTuning tuning = WalkerTuning.Load(engine);
            HeadBobTuning bobbing = HeadBobFile.Load(engine);
            // Scene 1: a corridor (x = -0.55..+0.55) dead-ending at a solid wall at z = -2.2..-2.0,
            // with open floor directly behind the wall (z < -2.2) that recovery must never cross into.
            (Vector3 Min, Vector3 Max)[] baseBoxes =
            [
                Floor(),
                (new(-6f, 0f, -2.2f), new(6f, 3f, -2.0f)),
                (new(-2f, 0f, -2.0f), new(-0.55f, 3f, 4f)),
                (new(0.55f, 0f, -2.0f), new(2f, 3f, 4f)),
            ];
            using TestWalkScene scene1 = new(engine, baseBoxes, spawnFeet: new(0f, 0f, 2f));
            using Walker walker = new(engine, tuning, bobbing, scene1);
            walker.SetFocus(ControlFocus.World);

            // Walk forward up the corridor toward the wall so healthy steps record overlapping trail footprints on the +Z side.
            walker.Place(new(0f, 0f, 1.5f), yawDegrees: 0f, onFloor: true);
            FpsInputFrame forward = default(FpsInputFrame) with { Movement = new(0f, 1f) };
            for (int i = 0; i < 60 && walker.Feet.Z > -1.55f; i++)
                walker.Step(forward, false, Step, 1f, Vector3.Zero);

            Vector3 stuckFeet = walker.Feet;
            Assert.InRange(stuckFeet.Z, -1.75f, -1.4f);
            Assert.NotNull(walker.Recovery.LastSound);
            walker.Publish(0.5);
            walker.Publish(0.5 + Step);
            Assert.Equal((byte)0, walker.View.LastSample.Cut);

            // Close an engulfing static-mesh box right around the walker beside the wall (within capsule radius)
            // so all four vertical faces bury the capsule and trigger real unresolved-character-controller-penetration.
            scene1.ReplaceBoxes(
            [
                .. baseBoxes,
                (new(stuckFeet.X - 0.15f, 0f, stuckFeet.Z - 0.15f), new(stuckFeet.X + 0.15f, 2.2f, stuckFeet.Z + 0.15f)),
            ]);

            walker.Step(default, false, Step, 1f, Vector3.Zero, groundRevision: 1);
            Assert.NotNull(walker.LastRecovery);
            Assert.Equal(RecoveryOutcome.Recovered, walker.LastRecovery!.Outcome);
            Assert.Equal(RecoverySource.Remembered, walker.LastRecovery.Source);
            // Must recover back along the +Z approach trail, NEVER crossing the wall (z = -2.0) to the -Z side!
            Assert.True(walker.Feet.Z > stuckFeet.Z + 0.25f, $"Expected recovery back along +Z trail from {stuckFeet}, got {walker.Feet}");
            Assert.True(walker.Feet.Z > -1.9f, $"Recovery crossed the solid wall at z=-2.0: {walker.Feet}");
            Assert.True(walker.View.CutPending);
            walker.Publish(0.6);
            Assert.Equal((byte)1, walker.View.LastSample.Cut);

            // Follow-up step on the recovered clear spot succeeds cleanly and clears LastRecovery.
            walker.Step(default, false, Step, 1f, Vector3.Zero, groundRevision: 1);
            Assert.Null(walker.LastRecovery);
            Assert.True(walker.LastStep.Grounded);
            walker.Publish(0.6 + Step);
            Assert.Equal((byte)0, walker.View.LastSample.Cut);

            // Switching to another scene via Enter(...) calls BodyRecovery.Invalidate() and clears the trail from scene 1.
            using TestWalkScene scene2 = new(engine, [Floor()], spawnFeet: new(10f, 0f, 10f));
            walker.Enter(scene2);
            Assert.Null(walker.Recovery.LastSound);
            Assert.Null(walker.LastRecovery);
            Assert.True(walker.View.CutPending);

            // Trap walker at scene 2 spawn before walking: must NOT jump back to scene 1's remembered spot!
            scene2.ReplaceBoxes(
            [
                Floor(),
                (new(9.8f, 0f, 9.8f), new(10.2f, 2.2f, 10.2f)),
            ]);
            walker.Step(default, false, Step, 1f, Vector3.Zero, groundRevision: 1);
            Assert.NotNull(walker.LastRecovery);
            Assert.Equal(RecoveryOutcome.Recovered, walker.LastRecovery!.Outcome);
            Assert.NotEqual(RecoverySource.Remembered, walker.LastRecovery.Source);
            Assert.True(Vector3.Distance(new(10f, 0f, 10f), walker.Feet) < 2f,
                $"Expected local recovery near scene 2 spawn, got {walker.Feet}");
        });
    }

    [Fact]
    public void Separate_hand_lens_preserves_held_item_framing_when_world_FOV_changes()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            WalkerTuning tuning = WalkerTuning.Load(engine);
            HeadBobTuning bobbing = HeadBobFile.Load(engine);
            using TestWalkScene scene = new(engine, [Floor()], spawnFeet: Vector3.Zero);
            using Walker walker = new(engine, tuning, bobbing, scene);
            walker.SetFocus(ControlFocus.World);

            ViewLens defaultLens = walker.View.Lens(walker.Input);
            ViewFraming defaultFraming = walker.View.Framing(walker.Input, depth: 0.5f);
            Assert.Equal(tuning.FieldOfViewDegrees, defaultLens.WorldFovDegrees, 3);
            Assert.Equal(tuning.HandFieldOfViewDegrees, defaultLens.HandFovDegrees, 3);
            Assert.True(defaultLens.HandFovDegrees > 0d);

            walker.Publish(0.0);
            Assert.Equal(tuning.FieldOfViewDegrees, walker.View.LastSample.Descriptor.Projection.FovYDegrees, 3);
            Assert.Equal(tuning.HandFieldOfViewDegrees, walker.View.LastSample.Descriptor.ViewmodelFovYDegrees, 3);

            // Change world FOV widely: world projection and WorldHalfHeight/Width update while hand lens and framing stay fixed.
            walker.View.WorldFovOverride = 100d;
            ViewLens wideLens = walker.View.Lens(walker.Input);
            ViewFraming wideFraming = walker.View.Framing(walker.Input, depth: 0.5f);
            walker.Publish(Step);

            Assert.Equal(100d, wideLens.WorldFovDegrees, 3);
            Assert.Equal(tuning.HandFieldOfViewDegrees, wideLens.HandFovDegrees, 3);
            Assert.Equal(100d, walker.View.LastSample.Descriptor.Projection.FovYDegrees, 3);
            Assert.Equal(tuning.HandFieldOfViewDegrees, walker.View.LastSample.Descriptor.ViewmodelFovYDegrees, 3);
            Assert.True(wideFraming.WorldHalfHeight > defaultFraming.WorldHalfHeight + 0.1f);
            Assert.Equal(defaultFraming.HalfHeight, wideFraming.HalfHeight, 5);
            Assert.Equal(defaultFraming.HalfWidth, wideFraming.HalfWidth, 5);

            // Narrow world FOV via Engine player option too: hand lens still stays invariant.
            walker.View.WorldFovOverride = null;
            engine.PlayerOptions.Change(new PlayerOptionChangeRequest("fieldOfView", "60"));
            walker.ReadInput([], Step);
            ViewLens narrowLens = walker.View.Lens(walker.Input);
            ViewFraming narrowFraming = walker.View.Framing(walker.Input, depth: 0.5f);
            walker.Publish(2 * Step);

            Assert.Equal(60d, narrowLens.WorldFovDegrees, 3);
            Assert.Equal(tuning.HandFieldOfViewDegrees, narrowLens.HandFovDegrees, 3);
            Assert.Equal(tuning.HandFieldOfViewDegrees, walker.View.LastSample.Descriptor.ViewmodelFovYDegrees, 3);
            Assert.True(narrowFraming.WorldHalfHeight < defaultFraming.WorldHalfHeight - 0.05f);
            Assert.Equal(defaultFraming.HalfHeight, narrowFraming.HalfHeight, 5);
            Assert.Equal(defaultFraming.HalfWidth, narrowFraming.HalfWidth, 5);
        });
    }

    [Fact]
    public void Inventory_and_sheet_route_through_Screen_focus_and_latch_pushed_stick_until_rest()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            foreach ((KeyboardControl key, ActiveScreen expected, string heldName) in new[]
            {
                (KeyboardControl.KeyI, ActiveScreen.Inventory, "inventory"),
                (KeyboardControl.KeyC, ActiveScreen.Sheet, "sheet"),
            })
            {
                // Open screen: enters ControlFocus.Screen and holds gameplay via PlayTime.Screen.
                driver.Tick(input: [RidersHost.KeyDown(key), RidersHost.KeyUp(key)]);
                Assert.Equal(expected, product.OpenScreen);
                Assert.Equal(ControlFocus.Screen, product.Walker.Focus);
                Assert.Equal(heldName, product.PlayTime.HeldBy);
                Assert.Equal(0d, driver.GameplayRate);

                Vector3 feetBefore = product.Walker.Feet;
                double worldBefore = product.WorldSeconds;

                // Push left stick while browsing the screen: tracked in Screen focus without moving the body.
                for (int i = 0; i < 4; i++)
                    driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, -0.9f));
                Assert.Equal(feetBefore, product.Walker.Feet);
                Assert.Equal(worldBefore, product.WorldSeconds);

                // Close screen while left stick stays pushed: returns to World with MoveStickLatched (zero ghost walk).
                driver.Tick(input: [RidersHost.KeyDown(key), RidersHost.KeyUp(key)]);
                Assert.Equal(ActiveScreen.None, product.OpenScreen);
                Assert.Equal(ControlFocus.World, product.Walker.Focus);
                Assert.True(product.Walker.Stick.MoveStickLatched);

                for (int i = 0; i < 5; i++)
                    driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, -0.9f));
                Assert.True(product.Walker.Stick.MoveStickLatched);
                Assert.Equal(0d, driver.GameplayRate);
                Assert.Equal(feetBefore, product.Walker.Feet);
                Assert.Equal(worldBefore, product.WorldSeconds);

                // Returning stick to rest clears latch, and a fresh push walks normally.
                driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, 0f));
                Assert.False(product.Walker.Stick.MoveStickLatched);
                driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, -0.9f));
                for (int i = 0; i < 8; i++) driver.Tick();
                Assert.True(Vector3.Distance(feetBefore, product.Walker.Feet) > 0.1f);
                driver.Tick(input: RidersHost.ControllerAxis(ControllerAxis.Axis1, 0f));
            }
        });
    }

    [Fact]
    public void Stick_fine_look_and_fine_aim_slow_small_stick_turns_without_altering_mouse_deltas()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            WalkerTuning tuning = WalkerTuning.Load(engine);
            HeadBobTuning bobbing = HeadBobFile.Load(engine);
            using TestWalkScene scene = new(engine, [Floor()], spawnFeet: Vector3.Zero);
            using Walker walker = new(engine, tuning, bobbing, scene);
            walker.SetFocus(ControlFocus.World);

            Assert.True(walker.Stick.Tuning.FineLookScale < 1f);
            Assert.True(walker.Stick.Tuning.FineAimTurnScale < 1f);
            Assert.False(walker.Stick.Tuning.AssistEnabled);

            // 1. Small right-stick deflection slows strictly below raw unshaped Engine stick look via FineLookScale.
            StickFrame smallStick = walker.ReadInput([RidersHost.ControllerAxis(ControllerAxis.Axis2, 0.35f)], Step);
            float rawSmall = MathF.Abs(smallStick.Raw.ControllerLookRadians.X);
            float shapedSmall = MathF.Abs(smallStick.StickLookRadians.X);
            Assert.True(rawSmall > 1e-4f);
            Assert.True(shapedSmall < rawSmall * 0.85f, $"Expected FineLookScale to slow small stick turn: raw={rawSmall:0.0000}, shaped={shapedSmall:0.0000}");

            // 2. Full right-stick deflection reaches full turn rate without attenuation when FineAim is not held.
            StickFrame fullStick = walker.ReadInput([RidersHost.ControllerAxis(ControllerAxis.Axis2, 1.0f)], Step);
            float rawFull = MathF.Abs(fullStick.Raw.ControllerLookRadians.X);
            float shapedFull = MathF.Abs(fullStick.StickLookRadians.X);
            Assert.Equal(rawFull, shapedFull, 4);

            // 3. Holding FineAim (Button6) slows even full right-stick turns by FineAimTurnScale while leaving mouse PointerDelta untouched.
            walker.Place(Vector3.Zero, yawDegrees: 0f, onFloor: true);
            walker.ReadInput([RidersHost.ControllerAxis(ControllerAxis.Axis2, 0f)], Step);
            StickFrame mouseNormal = walker.ReadInput([RidersHost.PointerDelta(120f, -40f)], Step);
            float yawAfterMouseNormal = walker.LookState.YawRadians;
            float pitchAfterMouseNormal = walker.LookState.PitchRadians;

            walker.Place(Vector3.Zero, yawDegrees: 0f, onFloor: true);
            // Hold Button6 (FineAim) on one update so PlayerControls reports Held(FineAim) == true.
            walker.ReadInput([RidersHost.ControllerButtonDown(ControllerButton.Button6)], Step);
            StickFrame fineFullStick = walker.ReadInput([RidersHost.ControllerAxis(ControllerAxis.Axis2, 1.0f)], Step);
            Assert.InRange(MathF.Abs(fineFullStick.StickLookRadians.X),
                rawFull * tuning.FineAimTurnScale * 0.95f,
                rawFull * tuning.FineAimTurnScale * 1.05f);

            // Mouse delta while FineAim is held produces the exact same PointerDelta and look change as without FineAim.
            walker.Place(Vector3.Zero, yawDegrees: 0f, onFloor: true);
            walker.ReadInput([RidersHost.ControllerAxis(ControllerAxis.Axis2, 0f)], Step);
            StickFrame mouseWhileFineAim = walker.ReadInput([RidersHost.PointerDelta(120f, -40f)], Step);
            Assert.Equal(mouseNormal.PointerDelta, mouseWhileFineAim.PointerDelta);
            Assert.Equal(yawAfterMouseNormal, walker.LookState.YawRadians, 5);
            Assert.Equal(pitchAfterMouseNormal, walker.LookState.PitchRadians, 5);

            walker.ReadInput([RidersHost.ControllerButtonUp(ControllerButton.Button6)], Step);
        });
    }

    [Fact]
    public void Free_flight_uses_authored_sprint_speed_and_updates_hud_location_and_exhibit_from_observer()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            WalkerTuning tuning = WalkerTuning.Load(engine);
            HeadBobTuning bobbing = HeadBobFile.Load(engine);
            using TestWalkScene scene = new(engine, [Floor()], spawnFeet: new(0f, 0f, 0f))
            {
                DescribeAt = pos => pos.Z < -8f ? "North Exhibit" : "Start Exhibit",
            };
            using Walker walker = new(engine, tuning, bobbing, scene);
            walker.SetFocus(ControlFocus.World);
            Assert.Equal("Start Exhibit", scene.Describe(walker.ViewPosition));
            Assert.Equal(walker.Feet, walker.DisplayLocation);

            // Enter free flight facing -Z.
            walker.ToggleFlight();
            walker.SetFocus(ControlFocus.ExternalView);
            Vector3 takeoffFeet = walker.Feet;
            Vector3 startEyes = walker.FlyingView.Eyes;

            // Fly forward 30 frames (0.5 s) WITHOUT Shift -> FlySpeed (10 m/s => ~5 m).
            walker.ReadInput([RidersHost.KeyDown(KeyboardControl.KeyW)], Step);
            for (int i = 1; i < 30; i++) walker.ReadInput([], Step);
            float normalDist = Vector3.Distance(startEyes, walker.FlyingView.Eyes);
            Assert.InRange(normalDist, tuning.FlySpeed * 0.5f * 0.9f, tuning.FlySpeed * 0.5f * 1.1f);
            Assert.Equal(takeoffFeet, walker.Feet);

            // Fly forward another 30 frames (0.5 s) WITH Shift held -> FlySprintSpeed (30 m/s => ~15 m).
            Vector3 midEyes = walker.FlyingView.Eyes;
            walker.ReadInput([RidersHost.KeyDown(KeyboardControl.ShiftLeft)], Step);
            for (int i = 1; i < 30; i++) walker.ReadInput([], Step);
            float sprintDist = Vector3.Distance(midEyes, walker.FlyingView.Eyes);
            Assert.InRange(sprintDist, tuning.FlySprintSpeed * 0.5f * 0.9f, tuning.FlySprintSpeed * 0.5f * 1.1f);
            Assert.True(sprintDist > normalDist * 2.5f, $"Expected sprint flight ({sprintDist:0.00} m) to be ~3x normal ({normalDist:0.00} m).");

            // Observer location & exhibit lookup follow FlyingView.Eyes while body feet remain at takeoff.
            Assert.Equal(walker.FlyingView.Eyes, walker.ViewPosition);
            Assert.Equal(walker.FlyingView.Eyes, walker.DisplayLocation);
            Assert.Equal("North Exhibit", scene.Describe(walker.ViewPosition));
            Assert.Equal("Start Exhibit", scene.Describe(walker.Position));
            Assert.Equal(takeoffFeet, walker.Feet);

            // Releasing Shift returns flight speed to FlySpeed immediately.
            Vector3 afterSprintEyes = walker.FlyingView.Eyes;
            walker.ReadInput([RidersHost.KeyUp(KeyboardControl.ShiftLeft)], Step);
            for (int i = 1; i < 30; i++) walker.ReadInput([], Step);
            float resumedNormalDist = Vector3.Distance(afterSprintEyes, walker.FlyingView.Eyes);
            Assert.InRange(resumedNormalDist, tuning.FlySpeed * 0.5f * 0.9f, tuning.FlySpeed * 0.5f * 1.1f);

            // Verify Hud.Create uses observer ViewPosition & DisplayLocation while flying.
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            using UiFonts fonts = new(engine);
            UiValue hudValue = Hud.Create(scene, walker, product.PlayTime, 0d, product.Play, product.Run, fonts,
                new MenuFacts(false, true, "gallery", false));
            string hudText = System.Text.Encoding.UTF8.GetString(hudValue.Utf8.Span);
            Assert.Contains("North Exhibit", hudText, StringComparison.Ordinal);
            Assert.Contains(FormattableString.Invariant($"flying · {walker.FlyingView.Eyes.X:0.0}, {walker.FlyingView.Eyes.Y:0.0}, {walker.FlyingView.Eyes.Z:0.0}"), hudText, StringComparison.Ordinal);
        });
    }

    private static (Vector3 Min, Vector3 Max) Floor() => (new(-30f, -1f, -30f), new(30f, 0f, 30f));

    private sealed class TestWalkScene : IWalkScene
    {
        private readonly IEngineContext engine;

        internal TestWalkScene(IEngineContext engine, (Vector3 Min, Vector3 Max)[] boxes, Vector3 spawnFeet, float spawnYawDegrees = 0f)
        {
            this.engine = engine;
            SpawnFeet = spawnFeet;
            SpawnYawDegrees = spawnYawDegrees;
            Session = engine.Spatial.CreateSession(new SpatialSessionConfig(0.5, 16, VoxelSurfaceMode.GreedyCubes));
            ReplaceBoxes(boxes);
        }

        public SpatialSession Session { get; }
        public Vector3 SpawnFeet { get; }
        public float SpawnYawDegrees { get; }
        public string Status => "test";
        public IReadOnlyList<string> Problems => [];
        internal Func<Vector3, string>? DescribeAt { get; init; }
        public string Describe(Vector3 position) => DescribeAt?.Invoke(position) ?? "";
        public IEnumerable<AppearanceFact> Facts => [];
        public void Animate(double worldSeconds) { }

        internal void ReplaceBoxes((Vector3 Min, Vector3 Max)[] boxes)
        {
            List<Vector3> vertices = [];
            List<Triangle> triangles = [];
            int[][] faces =
            [
                [0, 2, 1], [0, 3, 2],
                [4, 5, 6], [4, 6, 7],
                [0, 1, 5], [0, 5, 4],
                [3, 7, 6], [3, 6, 2],
                [0, 4, 7], [0, 7, 3],
                [1, 2, 6], [1, 6, 5],
            ];
            foreach ((Vector3 min, Vector3 max) in boxes)
            {
                uint b = (uint)vertices.Count;
                vertices.AddRange([
                    new(min.X, min.Y, min.Z), new(max.X, min.Y, min.Z), new(max.X, max.Y, min.Z), new(min.X, max.Y, min.Z),
                    new(min.X, min.Y, max.Z), new(max.X, min.Y, max.Z), new(max.X, max.Y, max.Z), new(min.X, max.Y, max.Z),
                ]);
                foreach (int[] f in faces)
                    triangles.Add(new(b + (uint)f[0], b + (uint)f[1], b + (uint)f[2]));
            }
            engine.Spatial.ReplaceCollision(new CollisionReplaceRequest(
                Session,
                new[] { new StaticMeshAsset(1, 0, (uint)vertices.Count, 0, (uint)triangles.Count) },
                vertices.ToArray(),
                triangles.ToArray(),
                new[] { new StaticMeshInstance(1, 1, new Transform(Vector3.Zero, Quaternion.Identity, Vector3.One)) }));
        }

        public void Dispose() => Session.Dispose();
    }
}
