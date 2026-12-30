using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.FirstPerson;
using Rusty.Engine.Input;
using RustyRiders.Game;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Developer.Workbench;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Held;
using RustyRiders.Game.Input;
using RustyRiders.Game.Player;
using RustyRiders.Game.Range;
using RustyWorlds.Actors;
using RustyWorlds.Holding;
using RustyWorlds.Moving;
using RustyWorlds.Playing;
using ActorHands = RustyWorlds.Actors.Hands;

namespace RustyRiders.Tests;

/// <summary>
/// Headless behavioral tests over the real Engine verifying <see cref="HeldHands"/>, <see cref="HeldTimeline"/>, and
/// <see cref="BodyMotion"/> wired beneath <see cref="HeldView"/> and <see cref="Walker"/> (#13282).
/// </summary>
public sealed class HoldingAndBodyMotionTests
{
    private const float Step = (float)RidersHost.FixedDelta;

    [Fact]
    public void Weapon_swap_lowers_and_raises_across_waiting_world_steps_and_blocks_premature_firing_via_HeldHands_CanAct()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            PlayerCombat combat = product.Play.Combat;
            Assert.Equal("laser-flintlock", combat.Held.Item.Id);
            Assert.Equal(HeldPhase.Ready, combat.Hands.Sample(ActorHands.Right, combat.Doing).Phase);
            Assert.Equal(ActorHands.Right, combat.Hands.Sample(ActorHands.Right, combat.Doing).Occupies);
            Assert.False(combat.ChangingHands);
            Assert.Equal(0d, driver.GameplayRate);

            // 1. Request Rift Blade (slot 2): HeldHands enters Lowering, PlayTime runs "changing hands", and CanAct blocks premature firing.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit2), RidersHost.KeyUp(KeyboardControl.Digit2)]);
            Assert.Equal("rift-blade", combat.Held.Item.Id);
            Assert.True(combat.ChangingHands);
            Assert.Equal(RidersActions.ChangingHandsTakes, product.PlayTime.TakenBy);
            Assert.Equal(1d, driver.GameplayRate);

            HeldSample loweringSample = combat.Hands.Sample(ActorHands.Right, combat.Doing);
            Assert.Equal("laser-flintlock", loweringSample.Shown);
            Assert.Equal("rift-blade", loweringSample.Requested);
            Assert.Equal(HeldPhase.Lowering, loweringSample.Phase);
            Assert.False(combat.Hands.CanAct(ActorHands.Right, combat.Doing, ActorHands.Right));
            Assert.Equal(ActionRefusal.Busy, combat.CheckUse().Kind);
            Assert.Null(combat.Use());
            Assert.Equal(0ul, combat.ActionCount);

            // Step through lowering -> swap at Lowered == 1 -> raising -> Ready, tracking every phase cleanly.
            bool sawLowering = loweringSample.Phase == HeldPhase.Lowering;
            bool sawSwapped = false;
            bool sawRaising = false;
            for (int i = 0; i < 60 && combat.ChangingHands; i++)
            {
                driver.Tick();
                HeldSample s = combat.Hands.Sample(ActorHands.Right, combat.Doing);
                if (s.Phase == HeldPhase.Lowering) sawLowering = true;
                if (combat.LastHandStep.Right.Swapped)
                {
                    sawSwapped = true;
                    Assert.Equal("laser-flintlock", combat.LastHandStep.Right.From);
                    Assert.Equal("rift-blade", combat.LastHandStep.Right.To);
                }
                if (s.Phase == HeldPhase.Raising)
                {
                    sawRaising = true;
                    Assert.Equal("rift-blade", s.Shown);
                    Assert.False(combat.Hands.CanAct(ActorHands.Right, combat.Doing, ActorHands.Right));
                    Assert.Null(combat.Use());
                }
            }

            Assert.True(sawLowering, "Expected weapon swap to pass through HeldPhase.Lowering.");
            Assert.True(sawSwapped, "Expected weapon swap to swap Shown at Lowered == 1.");
            Assert.True(sawRaising, "Expected weapon swap to pass through HeldPhase.Raising.");
            Assert.False(combat.ChangingHands);
            Assert.Equal(HeldPhase.Ready, combat.Hands.Sample(ActorHands.Right, combat.Doing).Phase);
            Assert.Equal("rift-blade", combat.Hands.ReadyOf(ActorHands.Right));
            Assert.True(combat.Hands.CanAct(ActorHands.Right, combat.Doing, ActorHands.Right));
            Assert.Equal(0d, driver.GameplayRate);

            // 2. Two-handed weapon (Maul) reports Occupies == Hands.Both and respects SwitchWhen.AfterRecovery when switched mid-swing.
            combat.EquipAllAndRefill();
            int maulSlot = product.Play.Inventory.Weapons
                .Select((item, index) => (item, index))
                .First(entry => entry.item.Id == "maul").index;
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit1 + (uint)maulSlot), RidersHost.KeyUp(KeyboardControl.Digit1 + (uint)maulSlot)]);
            for (int i = 0; i < 60 && combat.ChangingHands; i++) driver.Tick();
            Assert.False(combat.ChangingHands);
            Assert.Equal("maul", combat.Hands.ReadyOf(ActorHands.Right));
            Assert.Equal(ActorHands.Both, combat.Hands.Sample(ActorHands.Right, combat.Doing).Occupies);
            Assert.True(combat.TwoHanded);

            // Start a maul swing and request Rift Blade during windup: HeldHands waits (SwitchWhen.AfterRecovery) until the smash finishes before lowering.
            Assert.NotNull(combat.Use());
            driver.Tick();
            Assert.True(combat.Doing!.IsActing);
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit2), RidersHost.KeyUp(KeyboardControl.Digit2)]);
            Assert.Equal("maul", combat.Hands.ShownOf(ActorHands.Right));
            Assert.Equal("rift-blade", combat.Hands.RequestedOf(ActorHands.Right));
            Assert.Equal(HeldPhase.Waiting, combat.Hands.Sample(ActorHands.Right, combat.Doing).Phase);

            // While maul Doing is still active, Shown stays maul; once recovery finishes, HeldHands lowers maul and raises rift-blade.
            for (int i = 0; i < 160 && (combat.Busy || combat.ChangingHands); i++)
            {
                if (combat.Doing.IsActing)
                    Assert.Equal("maul", combat.Hands.ShownOf(ActorHands.Right));
                driver.Tick();
            }
            Assert.False(combat.Busy);
            Assert.False(combat.ChangingHands);
            Assert.Equal("rift-blade", combat.Hands.ReadyOf(ActorHands.Right));
            Assert.Equal(0d, driver.GameplayRate);
        });
    }

    [Fact]
    public void Reload_interrupted_by_weapon_switch_or_stagger_emits_Interrupted_with_zero_leaked_WorkAvailable()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            PlayerCombat combat = product.Play.Combat;
            Assert.Equal("laser-flintlock", combat.Held.Item.Id);
            int fullMag = combat.Held.Loaded;
            int ammoTrackStart = product.Play.Vitals.Stats.Track("tech-ammo").ValueInt;

            // Fire one round so magazine is 5 / 6 and wait for shot recovery to finish.
            Assert.NotNull(combat.Use());
            for (int i = 0; i < 40 && combat.Busy; i++) driver.Tick();
            Assert.Equal(fullMag - 1, combat.Held.Loaded);
            Assert.Equal(0d, driver.GameplayRate);

            // Part A: Interrupt reload mid-way by switching weapons (Digit2 -> rift-blade).
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyR), RidersHost.KeyUp(KeyboardControl.KeyR)]);
            Assert.True(combat.Reloading);
            Assert.True(combat.Hands.IsWorking);
            Assert.Equal(1d, driver.GameplayRate);

            float workSumBeforeSwitch = 0f;
            for (int i = 0; i < 15; i++)
            {
                driver.Tick();
                workSumBeforeSwitch += combat.LastHandStep.Right.WorkAvailable;
                Assert.False(combat.LastHandStep.Right.Interrupted);
            }
            Assert.True(workSumBeforeSwitch > 0.2f);
            Assert.Equal(fullMag - 1, combat.Held.Loaded);

            // Switch to Rift Blade: immediately marks WorkInterrupted, next step emits Interrupted=true with WorkAvailable=0.
            combat.Select(1);
            Assert.True(combat.Hands.Sample(ActorHands.Right, combat.Doing).WorkInterrupted);
            Assert.False(combat.Hands.IsWorking);
            Assert.False(combat.Reloading);
            HeldStep interruptStep = combat.StepHands(Step);
            Assert.True(interruptStep.Right.Interrupted);
            Assert.Equal(0f, interruptStep.Right.WorkAvailable);

            // Finish swap to blade, then switch back to flintlock: magazine remains unrefilled and ammo unspent.
            for (int i = 0; i < 60 && combat.ChangingHands; i++) driver.Tick();
            Assert.Equal("rift-blade", combat.Hands.ReadyOf(ActorHands.Right));
            combat.Select(0);
            for (int i = 0; i < 60 && combat.ChangingHands; i++) driver.Tick();
            Assert.Equal("laser-flintlock", combat.Hands.ReadyOf(ActorHands.Right));
            Assert.Equal(fullMag - 1, combat.Held.Loaded);
            Assert.Equal(ammoTrackStart, product.Play.Vitals.Stats.Track("tech-ammo").ValueInt);

            // Part B: Interrupt reload mid-way by player stagger (DoingIs.Stagger).
            Assert.NotNull(combat.Reload());
            Assert.True(combat.Hands.IsWorking);
            for (int i = 0; i < 15; i++) driver.Tick();
            Assert.Equal(fullMag - 1, combat.Held.Loaded);

            combat.Doing!.Takes(HitDoes.Stagger, Vector3.Zero, RiderActor.PlayerReels);
            Assert.Equal(DoingIs.Stagger, combat.Doing.Of(ActorHands.Right).Is);
            HeldStep staggerStep = combat.StepHands(Step);
            Assert.True(staggerStep.Right.Interrupted);
            Assert.Equal(0f, staggerStep.Right.WorkAvailable);
            Assert.False(combat.Hands.IsWorking);
            Assert.False(combat.Reloading);
            Assert.Equal(fullMag - 1, combat.Held.Loaded);
            Assert.Equal(ammoTrackStart, product.Play.Vitals.Stats.Track("tech-ammo").ValueInt);

            // Clear stagger via Doing steps before Part C.
            for (int i = 0; i < 60 && !combat.Doing.IsFree(ActorHands.Both); i++)
                product.Play.Strikes!.Step(Step);

            // Part C: Reload queued during weapon draw and interrupted on a coarse step leaks zero leftover draw time.
            combat.Select(1); // start lowering flintlock toward blade
            combat.StepHands(0.16f); // swapped to blade and partway through raising
            Assert.Equal("rift-blade", combat.Hands.ShownOf(ActorHands.Right));
            combat.Select(0); // switch back to flintlock
            combat.StepHands(0.16f); // now raising flintlock
            Assert.Equal(HeldPhase.Raising, combat.Hands.Sample(ActorHands.Right, combat.Doing).Phase);
            combat.Hands.BeginWork(ActorHands.Right, ActorHands.Both);
            Assert.True(combat.Hands.IsWorking);
            Assert.True(combat.Hands.Select(ActorHands.Right, "rift-blade")); // interrupt before raise completes
            HeldStep coarseStep = combat.StepHands(1.0f); // large enough to finish lower + swap + raise
            Assert.True(coarseStep.Right.Interrupted);
            Assert.Equal(0f, coarseStep.Right.WorkAvailable);
            combat.Equip(0);
            Assert.Equal(fullMag - 1, combat.Held.Loaded);
        });
    }

    [Fact]
    public void Wall_push_yields_zero_gait_and_bob_while_ledge_drop_emits_one_landing_dip()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            WalkerTuning tuning = WalkerTuning.Load(engine);
            BodyMotionDefinition motionDef = BodyMotionDefinition.Load(engine);
            using LedgeWalkScene scene = new(engine,
            [
                // Lower main floor at y = 0.
                (new(-20f, -1f, -20f), new(20f, 0f, 20f)),
                // Solid north wall at z = -2.5..-2.0 for wall-push test.
                (new(-5f, 0f, -2.5f), new(5f, 3f, -2.0f)),
                // Elevated 1.5 m ledge on the east side (x = 4..8, z = 2..8, top at y = 1.5).
                (new(4f, 0f, 2f), new(8f, 1.5f, 8f)),
            ], spawnFeet: new(0f, 0f, -1.65f));
            using Walker walker = new(engine, tuning, motionDef, scene);
            walker.SetFocus(ControlFocus.World);

            // Turn off IdleBreath so gait/bob and landing dip are measured purely.
            walker.BodyMotion.Amounts = walker.BodyMotion.Amounts with { IdleBreath = 0f };

            // 1. Press flush against the solid wall, cut motion, and push forward for 60 steps: zero gait, zero bob, zero hand sway.
            FpsInputFrame forward = default(FpsInputFrame) with { Movement = new(0f, 1f) };
            for (int i = 0; i < 15; i++)
                walker.Step(forward, jumpPressed: false, Step, 1f, Vector3.Zero);
            walker.Place(walker.Feet, yawDegrees: 0f, onFloor: true);
            float gaitBeforeWall = walker.BodyMotion.GaitDistance;

            for (int i = 0; i < 60; i++)
            {
                walker.Step(forward, jumpPressed: false, Step, 1f, Vector3.Zero);
                Assert.True(walker.LastStep.Blocked);
                Assert.Equal(0f, walker.LastStep.Travelled);
                Assert.Equal(gaitBeforeWall, walker.BodyMotion.GaitDistance);
                Assert.Equal(ViewOffset.None, walker.BodyMotion.ViewOffset);
                Assert.Equal(HandOffset.None, walker.BodyMotion.RightHand);
                Assert.Equal((0f, 0f, 0f), walker.Bob);
            }

            // 2. Stand on the 1.5 m elevated ledge and walk off the west edge (facing -X -> yaw = -90 deg) onto the y = 0 floor.
            walker.Place(new(5.2f, 1.5f, 5f), yawDegrees: -90f, onFloor: true);
            long landingsBefore = walker.BodyMotion.LandingCount;
            bool walkedOffLedge = false;
            float minEyeDipY = 0f;
            float minHandDipY = 0f;

            for (int i = 0; i < 120; i++)
            {
                FpsInputFrame move = walkedOffLedge ? default : forward;
                walker.Step(move, jumpPressed: false, Step, 1f, Vector3.Zero);
                if (!walker.LastStep.Grounded) walkedOffLedge = true;
                if (walker.BodyMotion.LandingCount > landingsBefore)
                {
                    minEyeDipY = MathF.Min(minEyeDipY, walker.BodyMotion.ViewOffset.LocalPosition.Y);
                    minHandDipY = MathF.Min(minHandDipY, walker.BodyMotion.RightHand.Position.Y);
                }
            }

            Assert.True(walkedOffLedge, "Expected walker to step off the elevated ledge and become airborne.");
            Assert.True(walker.LastStep.Grounded, "Expected walker to land on the lower floor.");
            Assert.True(walker.Feet.Y < 0.2f, $"Expected walker on lower floor y=0, got y={walker.Feet.Y:0.00}.");
            Assert.Equal(landingsBefore + 1, walker.BodyMotion.LandingCount);
            Assert.True(minEyeDipY < -0.005f, $"Expected eye landing dip < -0.005 m, got {minEyeDipY:0.0000}.");
            Assert.True(minHandDipY < -0.005f, $"Expected hand landing dip < -0.005 m, got {minHandDipY:0.0000}.");
        });
    }

    [Fact]
    public void CameraMotion_zero_zeros_ViewOffset_while_hand_recoil_still_fires_and_Gaze_is_unchanged()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            Walker walker = product.Walker;
            PlayerCombat combat = product.Play.Combat;
            Assert.Equal("laser-flintlock", combat.Held.Item.Id);
            Assert.Equal(1f, walker.Input.CameraMotion);

            // Set Engine CameraMotion option to 0.
            engine.PlayerOptions.Change(new PlayerOptionChangeRequest("cameraMotion", "0"));
            driver.Tick();
            Assert.Equal(0f, walker.Input.CameraMotion);

            Gaze gazeBefore = walker.Gaze;
            Assert.NotNull(combat.Use());

            // Advance through windup (0.06s) + release + first recoil steps while stationary.
            float peakHandShift = 0f;
            float peakHandTurn = 0f;
            bool sawRawViewBlow = false;
            for (int i = 0; i < 15; i++)
            {
                driver.Tick();
                if (walker.BodyMotion.ViewOffset != ViewOffset.None) sawRawViewBlow = true;
                peakHandShift = MathF.Max(peakHandShift, walker.BodyMotion.RightHand.Position.Length());
                peakHandTurn = MathF.Max(peakHandTurn, walker.BodyMotion.RightHand.Rotation.Length());

                // Effective ViewOffset, Bob readout, and drawn FirstPersonView camera pose stay exact zero offset!
                Assert.Equal(ViewOffset.None, walker.EffectiveViewOffset);
                Assert.Equal((0f, 0f, 0f), walker.Bob);
                Assert.Equal(walker.EyePosition, walker.View.LastDrawnPose.Position);
                Assert.Equal(walker.View.YawDegrees, walker.View.LastDrawnPose.YawDegrees, 6);
                Assert.Equal(walker.View.PitchDegrees, walker.View.LastDrawnPose.PitchDegrees, 6);
                Assert.Equal(0d, walker.View.LastRollDegrees);
                Assert.Equal(gazeBefore, walker.Gaze);
            }

            Assert.True(sawRawViewBlow, "Expected firing flintlock to trigger a BlowOutcome.Fired view impulse in BodyMotion.");
            Assert.True(peakHandShift > 0.002f || peakHandTurn > 0.5f,
                $"Expected hand recoil to fire even with CameraMotion=0 (shift={peakHandShift:0.0000} m, turn={peakHandTurn:0.00} deg).");
        });
    }

    [Fact]
    public void HeldTimeline_keeps_ArmClips_aligned_with_Doing_when_action_time_scales_attack()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            PlayerCombat combat = product.Play.Combat;
            combat.Equip(1); // rift-blade (motion "sns")
            driver.Tick();

            // Read the authored "painted" rig's sns clip (checked-in content/held/clips.json; headless tests fall back
            // to the "generated" rig because ignored content/art/fp-arms/ is absent) and drive ArmsLead directly.
            MotionClips? snsClips = combat.View.Catalog.Clips.For("painted", "sns");
            Assert.NotNull(snsClips);
            ArmClip slashClip = snsClips.Actions["blade-slash"];
            Assert.True(slashClip.Marks.Strike > 0f);
            Assert.True(slashClip.Marks.Recover > slashClip.Marks.Strike);
            ArmsLead lead = new();

            // Raise agility so action-time scales blade-slash down to 0.5x (windup 0.12 -> 0.06 s, commit 0.08 -> 0.04 s, recovery 0.25 -> 0.125 s).
            var agility = product.Play.Vitals.Stats.Stat("agility");
            agility.BaseValue = 35;
            product.Play.Vitals.Stats.RefreshDerived();
            float actionTime = (float)product.Play.Vitals.Stats.Stat("action-time").Value;
            Assert.InRange(actionTime, 0.45f, 0.55f);

            ActionDefinition slashDef = combat.Action("blade-slash")!;
            float expectedWindup = slashDef.Timing.Windup * actionTime;
            float expectedCommit = slashDef.Timing.Commit * actionTime;

            Assert.NotNull(combat.Use());
            Doing doing = combat.Doing!;

            // Verify initial scaled timing from HeldTimeline directly.
            Assert.True(HeldTimeline.TryPhaseTiming(doing, ActorHands.Right, out PhaseTiming timing0, out float elapsed0, out MotionPhase phase0));
            Assert.Equal(expectedWindup, timing0.Windup, 3);
            Assert.Equal(expectedCommit, timing0.Commit, 3);
            Assert.Equal(0f, elapsed0, 4);
            Assert.Equal(MotionPhase.Windup, phase0);

            bool sawWindupBeforeStrike = false;
            bool sawCommitOnStrikeMark = false;
            bool sawRecoveryAfterRecoverMark = false;

            for (int tick = 0; tick < 30 && doing.IsActing; tick++)
            {
                driver.Tick();
                lead.Step(Step);
                if (!HeldTimeline.TryPhaseTiming(doing, ActorHands.Right, out _, out _, out MotionPhase phase))
                    continue;

                ArmClipFrame? timelineFrame = HeldTimeline.ClipAt(doing, ActorHands.Right, slashClip);
                Assert.NotNull(timelineFrame);
                // ArmsLead.Frame delegates active Doing actions directly to HeldTimeline.ClipAt.
                ArmClipFrame? leadFrame = lead.Frame(snsClips, doing, DoingView.Idle);
                Assert.NotNull(leadFrame);
                Assert.Equal(slashClip.Clip, leadFrame.Value.Clip);
                Assert.Equal(timelineFrame.Value.Phase, leadFrame.Value.Phase);
                Assert.Equal(timelineFrame.Value.Time, leadFrame.Value.Time, 4);

                if (phase == MotionPhase.Windup)
                {
                    sawWindupBeforeStrike = true;
                    Assert.True(leadFrame.Value.Time < slashClip.Marks.Strike + 1e-4f);
                }
                else if (phase == MotionPhase.Commit)
                {
                    Assert.Equal(DoingIs.Strike, doing.Of(ActorHands.Right).Is);
                    Assert.InRange(leadFrame.Value.Time, slashClip.Marks.Strike - 1e-3f, slashClip.Marks.Recover + 1e-3f);
                    sawCommitOnStrikeMark = true;
                }
                else if (phase == MotionPhase.Recovery)
                {
                    Assert.True(leadFrame.Value.Time >= slashClip.Marks.Recover - 1e-3f);
                    sawRecoveryAfterRecoverMark = true;
                }
            }

            Assert.True(sawWindupBeforeStrike, "Expected Windup clip frame strictly before Marks.Strike.");
            Assert.True(sawCommitOnStrikeMark, "Expected Commit clip frame aligned with Marks.Strike on real Strikes contact under action-time scaling.");
            Assert.True(sawRecoveryAfterRecoverMark, "Expected Recovery clip frame past Marks.Recover.");
        });
    }

    [Fact]
    public void Blow_outcomes_hitstop_PlayTime_Changes_and_live_held_reload_work_end_to_end()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // Switch to Combat Range for open space, walls, PhysicsProps, dummies and enemies.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            Assert.True(product.Scenes.ShowingRange);
            RangeScene range = (RangeScene)product.Scenes.Current;
            LevelRoster actors = product.Play.Actors!;
            CombatStrikes strikes = product.Play.Strikes!;
            PlayerCombat combat = product.Play.Combat;
            BodyMotion motion = product.Walker.BodyMotion;

            foreach (Enemy wanderer in product.Play.Enemies.Roster.ToArray())
                actors.RemoveActor(wanderer.ActorId, "test-clear");
            actors.Settle();

            // 1. Default HitstopScale == 0 leaves PlayTime.Speed at exact 1.0 even on HitFlesh.
            Assert.Equal(0f, motion.Amounts.HitstopScale);
            combat.Equip(1); // rift-blade
            product.Walker.Place(new Vector3(0f, 0f, 8f), yawDegrees: 0f, onFloor: true);
            TrainingDummy dummy = combat.AddDummy(new Vector3(0f, 0f, 6.2f));
            Assert.NotNull(combat.Use());
            for (int i = 0; i < 40 && combat.Busy; i++)
            {
                driver.Tick();
                Assert.Equal(1d, product.PlayTime.Speed);
            }
            Assert.Equal(BlowOutcome.HitFlesh, motion.LastCue?.Outcome);

            // 2. Enabling HitstopScale == 1 slows PlayTime.Speed via "impact catch" on HitFlesh and recovers to 1.0 cleanly.
            motion.Amounts = motion.Amounts with { HitstopScale = 1f };
            Assert.NotNull(combat.Use());
            bool sawHitstopSlow = false;
            for (int i = 0; i < 40 && combat.Busy; i++)
            {
                driver.Tick();
                if (product.PlayTime.Speed < 0.5d)
                {
                    sawHitstopSlow = true;
                    Assert.Equal(motion.Tuning.HitstopSlowSpeed, product.PlayTime.Speed, 4);
                }
            }
            Assert.True(sawHitstopSlow, "Expected HitFlesh with HitstopScale=1 to trigger PlayTime.Changes(\"impact catch\").");
            Assert.Equal(1d, product.PlayTime.Speed);
            motion.Amounts = motion.Amounts with { HitstopScale = 0f };

            // 3. SwingAir in open space.
            actors.RemoveActor(dummy.ActorId, "test-clear");
            actors.Settle();
            product.Walker.Place(new Vector3(0f, 0f, 8f), yawDegrees: 0f, onFloor: true);
            Assert.NotNull(combat.Use());
            for (int i = 0; i < 40 && combat.Busy; i++) driver.Tick();
            Assert.Equal(BlowOutcome.SwingAir, motion.LastCue?.Outcome);

            // 4. HitLoose on a range PhysicsProp.
            PhysicsProp prop = range.Props.All[0];
            Vector3 propFront = new(prop.Position.X, 0f, prop.Position.Z + 1.4f);
            product.Walker.Place(propFront, Walker.YawDegreesToward(propFront, prop.Position), onFloor: true);
            Assert.NotNull(combat.Use());
            for (int i = 0; i < 40 && combat.Busy; i++) driver.Tick();
            Assert.Equal(BlowOutcome.HitLoose, motion.LastCue?.Outcome);

            // 4b. HitSolid against the solid perimeter wall of the range.
            Vector3 wallSpot = new(0f, 0f, -range.Definition.Arena.Depth * 0.5f + 0.9f);
            product.Walker.Place(wallSpot, yawDegrees: 0f, onFloor: true); // facing north wall (-Z)
            Assert.NotNull(combat.Use());
            for (int i = 0; i < 40 && combat.Busy; i++) driver.Tick();
            Assert.Equal(BlowOutcome.HitSolid, motion.LastCue?.Outcome);

            // 5. Blocked (player guard) and Hurt (unblocked enemy hit) trigger distinct BlowOutcomes.
            product.Walker.Place(new Vector3(0f, 0f, 3f), yawDegrees: 0f, onFloor: true);
            Enemy brute = product.Play.Enemies.SpawnAt("brute", new Vector3(0f, 0f, 1.4f), EnemyRole.Chaser, yaw: MathF.PI);
            Assert.True(strikes.BeginEnemy(brute, combat.Action("brute-slam")!, actors.Player));
            for (int i = 0; i < 66; i++) strikes.Step(Step);
            combat.PressGuard();
            for (int i = 0; i < 30; i++) strikes.Step(Step);
            combat.ReleaseGuard();
            Assert.Equal(BlowOutcome.Blocked, motion.LastCue?.Outcome);

            for (int i = 0; i < 80 && !brute.Doing.IsFree(ActorHands.Both); i++) strikes.Step(Step);
            product.Walker.Place(new Vector3(0f, 0f, 3f), yawDegrees: 0f, onFloor: true);
            Assert.True(strikes.BeginEnemy(brute, combat.Action("brute-slam")!, actors.Player));
            for (int i = 0; i < 120 && motion.LastCue?.Outcome != BlowOutcome.Hurt; i++) strikes.Step(Step);
            Assert.Equal(BlowOutcome.Hurt, motion.LastCue?.Outcome);

            // 6. Live reload of hands.json and body-motion.json succeeds cleanly with zero restart warnings.
            string[] problems = combat.ReloadHeld(new HashSet<string>(StringComparer.Ordinal)
            {
                HoldingDefinition.Path,
                BodyMotionDefinition.Path,
            });
            Assert.Empty(problems);
        });
    }

    [Fact]
    public void Workbench_sway_controls_and_motion_reload_change_BodyMotion_at_the_same_gait_phase()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            PlayerCombat combat = product.Play.Combat;
            Walker walker = product.Walker;
            HeldCatalog held = combat.View.Catalog;

            // Equip rift-blade (motion family "sns"), isolate walk sway (IdleBreath = 0), and walk mid-stride.
            int bladeIndex = product.Play.Inventory.Weapons.ToList().FindIndex(w => w.Id == "rift-blade");
            combat.Equip(bladeIndex);
            walker.Place(new Vector3(0f, 0f, 8f), yawDegrees: 0f, onFloor: true);
            walker.BodyMotion.Amounts = walker.BodyMotion.Amounts with { IdleBreath = 0f, HandSway = 1f };

            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyW));
            for (int i = 0; i < 30; i++) driver.Tick();
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyW));

            float gaitAtSample = walker.BodyMotion.GaitDistance;
            Assert.True(gaitAtSample > 1f, $"Expected deliberate grounded walk gait, got {gaitAtSample:0.000} m.");
            HandOffset baseline = walker.BodyMotion.RightHand;
            Assert.True(baseline.Position.Length() > 1e-4f || baseline.Rotation.Length() > 1e-3f,
                $"Expected authored sns walk loop to produce non-zero hand sway, got {baseline}.");

            // 1. Workbench sway sliders: setting walk size to 0 zeros walk sway at the exact same gait phase.
            var groups = HeldTunables.For(held, "rift-blade", combat.Action("blade-slash")!, -1, () => { });
            Tunable walkScale = groups.SelectMany(g => g.Tunables).First(t => t.Control.Id == "sway.walk.scale");
            Tunable walkCycle = groups.SelectMany(g => g.Tunables).First(t => t.Control.Id == "sway.walk.cycle");

            walkScale.Set(0f);
            Assert.Equal(gaitAtSample, walker.BodyMotion.GaitDistance);
            Assert.Equal(HandOffset.None, walker.BodyMotion.RightHand);

            // Restoring walk size and changing walk cycle shifts the sampled offset at the exact same gait phase.
            walkScale.Set(1.5f);
            HandOffset scaled = walker.BodyMotion.RightHand;
            Assert.Equal(gaitAtSample, walker.BodyMotion.GaitDistance);
            Assert.True(scaled.Position.Length() > baseline.Position.Length() * 1.2f,
                $"Expected walk scale slider (1.5) to amplify sway ({baseline.Position.Length():0.0000} -> {scaled.Position.Length():0.0000}).");

            float originalCycle = walkCycle.Control.Value;
            walkCycle.Set(originalCycle * 0.5f);
            HandOffset cycled = walker.BodyMotion.RightHand;
            Assert.Equal(gaitAtSample, walker.BodyMotion.GaitDistance);
            Assert.NotEqual(scaled, cycled);

            // 2. Live reload of held/motion.json mutates live loops in place and updates BodyMotion at the same gait phase.
            HeldCatalog fresh = HeldCatalog.Load(engine);
            fresh.Motion.Motions["sns"].Loops!.Walk!.Scale = 0.25f;
            fresh.Motion.Motions["sns"].Loops!.Walk!.Cycle = originalCycle;
            string[] problems = held.Refresh(fresh, new HashSet<string>(StringComparer.Ordinal) { HeldMotionCatalog.Path });
            Assert.Empty(problems);
            walker.RefreshBodyMotion(held.BodyMotion, held.Motion);

            HandOffset reloaded = walker.BodyMotion.RightHand;
            Assert.Equal(gaitAtSample, walker.BodyMotion.GaitDistance);
            Assert.NotEqual(cycled, reloaded);
            Assert.True(reloaded.Position.Length() < baseline.Position.Length() * 0.4f,
                $"Expected live reload (scale 0.25) to reduce sway ({baseline.Position.Length():0.0000} -> {reloaded.Position.Length():0.0000}).");
        });
    }

    [Fact]
    public void Airborne_combat_shove_uses_one_character_step_and_preserves_landing_dip()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            LevelRoster actors = product.Play.Actors!;
            Walker walker = product.Walker;
            foreach (Enemy wanderer in product.Play.Enemies.Roster.ToArray())
                actors.RemoveActor(wanderer.ActorId, "test-clear");
            actors.Settle();

            // First measure pure single-step free-fall vertical displacement from height 2.5 m (well clear of floor).
            walker.Place(new Vector3(0f, 2.5f, 4f), yawDegrees: 0f, onFloor: false);
            driver.Tick(); // establish falling velocity
            float yBeforePure = walker.Feet.Y;
            float vyBeforePure = walker.Motion.ControlledVelocity.Y;
            driver.Tick();
            float pureDrop = yBeforePure - walker.Feet.Y;
            float pureVyDelta = vyBeforePure - walker.Motion.ControlledVelocity.Y;

            // Now repeat from the same airborne state with an active combat shove (Doing.Takes) during Play.Step:
            // vertical drop & gravity delta must match a single character step (NOT 2x!).
            walker.Place(new Vector3(0f, 2.5f, 4f), yawDegrees: 0f, onFloor: false);
            driver.Tick();
            float yBeforeShove = walker.Feet.Y;
            float xBeforeShove = walker.Feet.X;
            float vyBeforeShove = walker.Motion.ControlledVelocity.Y;
            actors.PlayerDoing.Takes(HitDoes.Flinch, new Vector3(1.2f, 0f, 0f), RiderActor.PlayerReels);
            driver.Tick();
            float shovedDrop = yBeforeShove - walker.Feet.Y;
            float shovedVyDelta = vyBeforeShove - walker.Motion.ControlledVelocity.Y;
            Assert.True(MathF.Abs(shovedDrop - pureDrop) < 0.02f,
                $"Airborne combat shove advanced vertical drop abnormally: pure={pureDrop:0.0000} m vs shoved={shovedDrop:0.0000} m.");
            Assert.True(MathF.Abs(shovedVyDelta - pureVyDelta) < 0.05f,
                $"Airborne combat shove applied extra gravity: pure dVy={pureVyDelta:0.000} vs shoved dVy={shovedVyDelta:0.000}.");
            Assert.True(walker.Feet.X > xBeforeShove + 0.03f,
                $"Expected horizontal combat shove to displace player on the same step (x: {xBeforeShove:0.000} -> {walker.Feet.X:0.000}).");

            // Drop from 1.6 m so the player falls fast (> Softest=3.0 m/s) and takes a combat shove on the exact steps approaching the floor:
            // landing must be preserved with exactly one BodyMotion landing dip!
            walker.Place(new Vector3(0f, 1.6f, 4f), yawDegrees: 0f, onFloor: false);
            long landingsBefore = walker.BodyMotion.LandingCount;
            bool landed = false;
            int ticksSinceLanding = 0;
            float minEyeDipY = 0f;
            for (int i = 0; i < 80; i++)
            {
                if (!walker.Motion.Grounded && walker.Feet.Y < 0.35f)
                    actors.PlayerDoing.Takes(HitDoes.Flinch, new Vector3(0.6f, 0f, 0f), RiderActor.PlayerReels);
                // Once grounded in waiting-world mode, hold T (wait) so world time advances through the landing dip curve.
                driver.Tick(input: landed ? [RidersHost.KeyDown(KeyboardControl.KeyT), RidersHost.KeyUp(KeyboardControl.KeyT)] : []);
                if (walker.LastStep.Landed) landed = true;
                if (walker.BodyMotion.LandingCount > landingsBefore)
                    minEyeDipY = MathF.Min(minEyeDipY, walker.BodyMotion.ViewOffset.LocalPosition.Y);
                if (landed && ++ticksSinceLanding >= 12) break;
            }
            Assert.True(landed, "Expected player to land on the floor while taking an airborne shove.");
            Assert.Equal(landingsBefore + 1, walker.BodyMotion.LandingCount);
            Assert.True(minEyeDipY < -0.002f, $"Expected preserved landing dip on BodyMotion.ViewOffset, got minY={minEyeDipY:0.0000}.");
        });
    }

    [Fact]
    public void Switching_weapon_from_guard_finishes_without_getting_stuck_in_Waiting()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            PlayerCombat combat = product.Play.Combat;
            LevelRoster actors = product.Play.Actors!;
            foreach (Enemy wanderer in product.Play.Enemies.Roster.ToArray())
                actors.RemoveActor(wanderer.ActorId, "test-clear");
            actors.Settle();

            int bladeIndex = product.Play.Inventory.Weapons.ToList().FindIndex(w => w.Id == "rift-blade");
            int flintlockIndex = product.Play.Inventory.Weapons.ToList().FindIndex(w => w.Id == "laser-flintlock");
            KeyboardControl flintlockKey = KeyboardControl.Digit1 + (uint)flintlockIndex;

            // Case 1: Raise blade guard while stationary, request flintlock, and release guard — flintlock must reach Ready with NO extra input.
            combat.Equip(bladeIndex);
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Secondary));
            for (int i = 0; i < 20 && actors.PlayerDoing.Guard?.Does != GuardIs.Up; i++) driver.Tick();
            Assert.Equal(GuardIs.Up, actors.PlayerDoing.Guard?.Does);

            driver.Tick(input: [RidersHost.KeyDown(flintlockKey), RidersHost.KeyUp(flintlockKey)]);
            driver.Tick(input: RidersHost.PointerUp(PointerButton.Secondary));

            for (int i = 0; i < 80 && combat.Hands.ReadyOf(ActorHands.Right) != "laser-flintlock"; i++)
                driver.Tick();

            Assert.Equal("laser-flintlock", combat.Hands.ReadyOf(ActorHands.Right));
            Assert.Equal(HeldPhase.Ready, combat.Hands.Sample(ActorHands.Right, actors.PlayerDoing).Phase);
            Assert.False(combat.ChangingHands);

            // Case 2: Release guard JUST BEFORE selecting flintlock (both immediately after release and while actively Falling)
            //         — must reach Ready with NO extra input.
            combat.Equip(bladeIndex);
            driver.Tick(input: RidersHost.PointerDown(PointerButton.Secondary));
            for (int i = 0; i < 25; i++) driver.Tick(); // past Least (0.3 s) so releasing transitions straight to Falling
            Assert.Equal(GuardIs.Up, actors.PlayerDoing.Guard?.Does);

            driver.Tick(input: RidersHost.PointerUp(PointerButton.Secondary));
            Assert.Equal(GuardIs.Falling, actors.PlayerDoing.Guard?.Does);
            driver.Tick(input: [RidersHost.KeyDown(flintlockKey), RidersHost.KeyUp(flintlockKey)]);

            for (int i = 0; i < 80 && combat.Hands.ReadyOf(ActorHands.Right) != "laser-flintlock"; i++)
                driver.Tick();

            Assert.Equal("laser-flintlock", combat.Hands.ReadyOf(ActorHands.Right));
            Assert.Equal(HeldPhase.Ready, combat.Hands.Sample(ActorHands.Right, actors.PlayerDoing).Phase);
            Assert.False(combat.ChangingHands);
        });
    }

    private sealed class LedgeWalkScene : IWalkScene
    {
        internal LedgeWalkScene(IEngineContext engine, (Vector3 Min, Vector3 Max)[] boxes, Vector3 spawnFeet)
        {
            SpawnFeet = spawnFeet;
            Session = engine.Spatial.CreateSession(new SpatialSessionConfig(0.5, 16, VoxelSurfaceMode.GreedyCubes));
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

        public SpatialSession Session { get; }
        public Vector3 SpawnFeet { get; }
        public float SpawnYawDegrees => 0f;
        public string Status => "ledge-test";
        public IReadOnlyList<string> Problems => [];
        public string Describe(Vector3 position) => "";
        public IEnumerable<AppearanceFact> Facts => [];
        public void Animate(double worldSeconds) { }
        public void Dispose() => Session.Dispose();
    }
}
