using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Input;
using RustyRiders.Game;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyRiders.Game.Range;
using RustyWorlds.Actors;
using RustyWorlds.Between;
using RustyWorlds.Playing;
using RustyWorlds.Walking;
using RiderEffect = RustyRiders.Game.Mechanics.EffectDefinition;

namespace RustyRiders.Tests;

/// <summary>
/// Headless behavioral tests over the real Engine verifying the RustyWorlds <see cref="Strikes"/>, <see cref="Doing"/>,
/// <see cref="HitSteps{TOf}"/>, <see cref="Lunge"/>, <see cref="Guard"/>, <see cref="Pressure"/> and <see cref="Blasts"/>
/// combat migration (#13281).
/// </summary>
public sealed class StrikesCombatTests
{
    private const float Dt = (float)RidersHost.FixedDelta;

    [Fact]
    public void Weapons_spells_blasts_wall_cover_and_range_props_execute_through_Strikes_and_Blasts()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // 1. Switch to Combat Range (K) so all weapons are equipped and PhysicsProps are registered as Breakables.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            Assert.True(product.Scenes.ShowingRange);
            RangeScene range = (RangeScene)product.Scenes.Current;
            LevelRoster rangeActors = product.Play.Actors!;
            CombatStrikes combat = product.Play.Strikes!;

            // Remove passive wanderers for controlled melee/gun/wand/blast checks.
            foreach (Enemy wanderer in product.Play.Enemies.Roster.ToArray())
                rangeActors.RemoveActor(wanderer.ActorId, "test-clear");
            rangeActors.Settle();

            // --- Blade (blade-slash): crosshair target + cleave hits two dummies within 2.2 m and moves a range PhysicsProp ---
            SelectWeapon(product, "rift-blade");
            product.Walker.Place(new Vector3(0f, 0f, 8f), yawDegrees: 0f, onFloor: true);
            TrainingDummy primaryDummy = product.Play.Combat.AddDummy(new Vector3(0f, 0f, 6.2f));
            TrainingDummy cleaveDummy = product.Play.Combat.AddDummy(new Vector3(0.75f, 0f, 6.4f));
            int primaryHp = primaryDummy.Stats.Health.ValueInt;
            int cleaveHp = cleaveDummy.Stats.Health.ValueInt;

            Assert.NotNull(product.Play.Combat.Use());
            Assert.True(rangeActors.PlayerDoing.IsActing);
            Assert.Equal("action", product.PlayTime.TakenBy);
            StepUntilFree(driver, product);
            Assert.True(primaryDummy.Stats.Health.ValueInt < primaryHp, "Expected blade crosshair target to take damage.");
            Assert.True(cleaveDummy.Stats.Health.ValueInt < cleaveHp, "Expected blade cleave to hit adjacent target.");

            // Strike a range PhysicsProp with the blade and verify Dynamics impulse moves it.
            PhysicsProp bladeProp = range.Props.All[0];
            Vector3 propFront = new(bladeProp.Position.X, 0f, bladeProp.Position.Z + 1.4f);
            product.Walker.Place(propFront, RustyRiders.Game.Player.Walker.YawDegreesToward(propFront, bladeProp.Position), onFloor: true);
            Assert.NotNull(product.Play.Combat.Use());
            float bladePropPeak = StepPropPeakSpeed(driver, product, bladeProp);
            Assert.True(bladePropPeak > 0.25f, $"Expected blade strike to impart velocity to range prop '{bladeProp.Name}', peak {bladePropPeak:0.000} m/s.");
            range.Props.Reset();

            // Clear blade dummies before testing single-target maul smash.
            rangeActors.RemoveActor(primaryDummy.ActorId, "test-clear");
            rangeActors.RemoveActor(cleaveDummy.ActorId, "test-clear");
            rangeActors.Settle();

            // --- Maul (maul-smash): heavy smash hurts, staggers, applies stunned + knocked-back ---
            SelectWeapon(product, "maul");
            product.Walker.Place(new Vector3(0f, 0f, 8f), yawDegrees: 0f, onFloor: true);
            TrainingDummy maulDummy = product.Play.Combat.AddDummy(new Vector3(0f, 0f, 6.0f));
            int maulHpBefore = maulDummy.Stats.Health.ValueInt;
            Assert.NotNull(product.Play.Combat.Use());
            bool sawKnockback = false, sawDummyStagger = false;
            for (int i = 0; i < 120 && product.Play.Combat.Busy; i++)
            {
                driver.Tick();
                if (maulDummy.Stats.Effects.Active.Any(e => e.Definition.Id == "knocked-back")) sawKnockback = true;
                if (maulDummy.Doing.Is == DoingIs.Stagger) sawDummyStagger = true;
            }
            Assert.False(product.Play.Combat.Busy);
            Assert.True(maulDummy.Stats.Health.ValueInt < maulHpBefore, "Expected maul smash to deal heavy damage.");
            Assert.True(maulDummy.Stats.Effects.Stunned, "Expected maul smash to apply stunned effect.");
            Assert.True(sawKnockback, "Expected maul smash to apply knocked-back effect on impact.");
            Assert.True(sawDummyStagger, "Expected heavy maul smash to stagger the target.");
            rangeActors.RemoveActor(maulDummy.ActorId, "test-clear");
            rangeActors.Settle();

            // --- Flintlock (flintlock-shot + flintlock-reload): Strikes shot hits target + prop, emits Eject/Cock + reload cues ---
            SelectWeapon(product, "laser-flintlock");
            product.Play.Combat.TakeMoments();
            product.Walker.Place(new Vector3(0f, 0f, 9f), yawDegrees: 0f, onFloor: true);
            TrainingDummy gunDummy = product.Play.Combat.AddDummy(new Vector3(0f, 0f, 0f));
            int gunHpBefore = gunDummy.Stats.Health.ValueInt;
            int magBefore = product.Play.Combat.Held.Loaded;
            Assert.NotNull(product.Play.Combat.Use());
            Assert.Equal(magBefore - 1, product.Play.Combat.Held.Loaded);
            StepUntilFree(driver, product);
            Assert.True(gunDummy.Stats.Health.ValueInt < gunHpBefore, "Expected flintlock shot through Strikes to hit distant dummy.");
            var shotMoments = product.Play.Combat.TakeMoments();
            Assert.Contains(shotMoments, m => m.Action == "flintlock-shot" && m.Moment == "Landing");
            Assert.Contains(shotMoments, m => m.Action == "flintlock-shot" && m.Moment == "Eject");
            Assert.Contains(shotMoments, m => m.Action == "flintlock-shot" && m.Moment == "Cock");

            // Shoot a PhysicsProp with the flintlock from across the clutter bay.
            PhysicsProp shotProp = range.Props.All[0];
            Vector3 shootFrom = new(shotProp.Position.X, 0f, shotProp.Position.Z + 4.5f);
            product.Walker.Place(shootFrom, RustyRiders.Game.Player.Walker.YawDegreesToward(shootFrom, shotProp.Position), 0f, onFloor: true);
            float pitchToProp = MathF.Atan2(shotProp.Position.Y - product.Walker.EyePosition.Y, 4.5f) * 180f / MathF.PI;
            product.Walker.Place(shootFrom, RustyRiders.Game.Player.Walker.YawDegreesToward(shootFrom, shotProp.Position), pitchToProp, onFloor: true);
            Assert.NotNull(product.Play.Combat.Use());
            float shotPropPeak = StepPropPeakSpeed(driver, product, shotProp);
            Assert.True(shotPropPeak > 0.25f, $"Expected flintlock shot to kick range prop '{shotProp.Name}', peak {shotPropPeak:0.000} m/s.");
            range.Props.Reset();

            // Reload flintlock and verify MagazineOut / Landing / MagazineIn cues and magazine refill.
            product.Play.Combat.TakeMoments();
            Assert.NotNull(product.Play.Combat.Reload());
            StepUntilFree(driver, product, maxTicks: 140);
            Assert.Equal(magBefore, product.Play.Combat.Held.Loaded);
            var reloadMoments = product.Play.Combat.TakeMoments();
            Assert.Contains(reloadMoments, m => m.Action == "flintlock-reload" && m.Moment == "MagazineOut");
            Assert.Contains(reloadMoments, m => m.Action == "flintlock-reload" && m.Moment == "Landing");
            Assert.Contains(reloadMoments, m => m.Action == "flintlock-reload" && m.Moment == "MagazineIn");

            // --- Ember wand (ember-bolt): CastTo.Line spends charge in LetsGo, flies as Strikes.Shots, applies burning ---
            SelectWeapon(product, "ember-wand");
            product.Walker.Place(new Vector3(0f, 0f, 8f), yawDegrees: 0f, onFloor: true);
            TrainingDummy wandDummy = product.Play.Combat.AddDummy(new Vector3(0f, 0f, 1f));
            int wandHpBefore = wandDummy.Stats.Health.ValueInt;
            int chargeBefore = product.Play.Vitals.Stats.Track("charge").ValueInt;
            Assert.NotNull(product.Play.Combat.Use());
            // Charge is NOT spent during windup (Cast pays in LetsGo).
            Assert.Equal(chargeBefore, product.Play.Vitals.Stats.Track("charge").ValueInt);
            bool sawProjectileInFlight = false;
            for (int i = 0; i < 90; i++)
            {
                driver.Tick();
                if (combat.Strikes.Shots.Length > 0) sawProjectileInFlight = true;
                if (!product.Play.Combat.Busy && combat.Strikes.Shots.Length == 0 && wandDummy.Stats.Health.ValueInt < wandHpBefore) break;
            }
            Assert.True(sawProjectileInFlight, "Expected ember-bolt to fly as a Strikes.Shots projectile.");
            Assert.True(product.Play.Vitals.Stats.Track("charge").ValueInt < chargeBefore, "Expected ember-bolt to spend charge in LetsGo.");
            Assert.True(wandDummy.Stats.Health.ValueInt < wandHpBefore, "Expected ember-bolt to deal burn damage.");
            Assert.Contains(wandDummy.Stats.Effects.Active, e => e.Definition.Id == "burning");

            // --- Frost sigil (frost-nova): Blasts hits open target + prop, enforces cooldown, and is blocked by solid walls ---
            SelectWeapon(product, "frost-sigil");
            PhysicsProp blastProp = range.Props.All[0];
            Vector3 blastOrigin = new(blastProp.Position.X, 0f, blastProp.Position.Z + 2.2f);
            product.Walker.Place(blastOrigin, yawDegrees: 0f, onFloor: true);
            TrainingDummy frostDummy = product.Play.Combat.AddDummy(blastOrigin + new Vector3(2.2f, 0f, 0f));
            int frostHpBefore = frostDummy.Stats.Health.ValueInt;
            int chargeBeforeNova = product.Play.Vitals.Stats.Track("charge").ValueInt;
            Assert.NotNull(product.Play.Combat.Use());
            float blastPropPeak = StepPropPeakSpeed(driver, product, blastProp, maxTicks: 100);
            Assert.True(product.Play.Vitals.Stats.Track("charge").ValueInt <= chargeBeforeNova - 10);
            Assert.True(frostDummy.Stats.Health.ValueInt < frostHpBefore, "Expected unobstructed frost-nova to damage nearby dummy.");
            Assert.Contains(frostDummy.Stats.Effects.Active, e => e.Definition.Id == "chilled");
            Assert.True(blastPropPeak > 0.25f, $"Expected frost-nova blast to push range prop '{blastProp.Name}', peak {blastPropPeak:0.000} m/s.");
            Assert.True(combat.Blasts.Count >= 1);
            // Cooldown (2 s) refuses immediate recast.
            Assert.Equal(ActionRefusal.Cooldown, product.Play.Combat.CheckUse().Kind);

            // Switch back to the generated dungeon level to verify solid wall cover blocks a frost-nova blast cleanly.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            Assert.True(product.Scenes.ShowingLevel);
            LevelScene level = product.Scenes.Level!;
            LevelRoster levelActors = product.Play.Actors!;
            product.Play.Enemies.SetChase(999f);
            foreach (Enemy e in product.Play.Enemies.Roster.ToArray())
                levelActors.RemoveActor(e.ActorId, "test-clear");
            levelActors.Settle();

            (Vector3 casterSpot, Vector3 behindWallSpot) = FindWallSeparatedPair(level, levelActors.Barriers, maxDistance: 4.5f);
            product.Play.Combat.EquipAllAndRefill();
            SelectWeapon(product, "frost-sigil");
            product.Walker.Place(casterSpot, yawDegrees: 0f, onFloor: true);

            Enemy covered = product.Play.Enemies.SpawnAt("brute", behindWallSpot, EnemyRole.Resident);
            int coveredHpBefore = covered.Health;
            Assert.NotNull(product.Play.Combat.Use());
            StepUntilFree(driver, product, maxTicks: 100);
            Assert.Equal(coveredHpBefore, covered.Health);
            Assert.DoesNotContain(covered.Stats.Effects.Active, e => e.Definition.Id == "chilled");
        });
    }

    [Fact]
    public void Action_time_scaling_and_HitSteps_packets_resistances_wards_effects_and_contributions_work_end_to_end()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            LevelScene level = product.Scenes.Level!;
            LevelRoster actors = product.Play.Actors!;
            CombatStrikes combat = product.Play.Strikes!;
            product.Play.Enemies.SetChase(999f);
            foreach (Enemy e in product.Play.Enemies.Roster.ToArray())
                actors.RemoveActor(e.ActorId, "test-clear");
            actors.Settle();

            // 1. action-time stat scaling: higher agility lowers action-time and shortens actual blade-slash duration in Doing.
            SelectWeapon(product, "rift-blade");
            float slowTime = MeasureSlashWorldSeconds(driver, product);
            var agility = product.Play.Vitals.Stats.Stat("agility");
            double baseAgility = agility.BaseValue;
            agility.BaseValue = 35; // action-time drops from ~1.0 to 0.5
            product.Play.Vitals.Stats.RefreshDerived();
            float fastTime = MeasureSlashWorldSeconds(driver, product);
            agility.BaseValue = baseAgility;
            product.Play.Vitals.Stats.RefreshDerived();
            Assert.True(fastTime < slowTime * 0.72f, $"Expected high agility to shorten action duration ({slowTime:0.000} s -> {fastTime:0.000} s).");

            // 2. Per-kind resistance: Gunner has 50% lightning resistance; Flintlock deals 22 lightning -> 11 damage.
            Vector3 playerFeet = level.Navigation.Nearest(level.Points.Arrival) ?? level.Points.Arrival;
            Vector3 enemyFeet = FindOpenNeighbor(level, actors.Barriers, playerFeet, 3.0f);
            product.Walker.Place(playerFeet, RustyRiders.Game.Player.Walker.YawDegreesToward(playerFeet, enemyFeet), onFloor: true);

            Enemy gunner = product.Play.Enemies.SpawnAt("gunner", enemyFeet, EnemyRole.Resident);
            int gunnerHpBefore = gunner.Health;
            SelectWeapon(product, "laser-flintlock");
            Assert.NotNull(product.Play.Combat.Use());
            StepUntilFree(driver, product);
            Assert.Equal(gunnerHpBefore - 11, gunner.Health);

            // 3. Ward absorption (ActorEffects.Absorb): shielded (20 absorb) absorbs an 11-damage lightning hit completely, leaving 9 ward.
            RiderEffect shielded = product.Play.Mechanics.Effect("shielded")!;
            LiveEffect ward = gunner.Stats.Effects.Apply(shielded, "test.ward")!;
            Assert.Equal(20, ward.WardLeft);
            int hpWithWard = gunner.Health;
            Assert.NotNull(product.Play.Combat.Use());
            StepUntilFree(driver, product);
            Assert.Equal(hpWithWard, gunner.Health);
            Assert.Equal(9, ward.WardLeft);

            // Next 11-damage hit drains the remaining 9 ward (expiring it) and deals 2 overflow damage through Harm!
            Assert.NotNull(product.Play.Combat.Use());
            StepUntilFree(driver, product);
            Assert.Equal(hpWithWard - 2, gunner.Health);
            Assert.DoesNotContain(gunner.Stats.Effects.Active, e => e.Definition.Id == "shielded");

            // 4. Multi-packet HitSteps test with DamageContribution guards (Hit prevent, Damage + Applying scaling, Defeating retain).
            ActionDefinition multiAction = new(
                "test-multi", "Multi",
                new ActionDelivery(DeliveryKind.Melee, Range: 3f, Width: 0.6f, Push: 0.3f),
                new ActionCost([]),
                new ActionTiming(0.05f, 0.05f, 0.1f, 0f),
                [
                    new DamageDefinition("physical", 10, [new StatScaling("might", 1f)], Power: "melee-power"),
                    new DamageDefinition("burn", 10, [], Power: "spell-power"),
                ],
                ["burning"],
                [],
                "Winding", "Strike");

            // Verify ContributionStage.Hit prevent turns a hit aside with 0 damage and no effects via HitSteps.
            RiderEffect preventEffect = new("test-evade", "Evade", "!", "test-evade", EffectStacking.Replace, 1, 1, 5f,
                Guard: new DamageContribution(ContributionStage.Hit, ContributionSide.Incoming, [], Prevent: true));
            RiderEffect damageBoostEffect = new("test-boost", "Boost", "+", "test-boost", EffectStacking.Replace, 1, 1, 5f,
                Guard: new DamageContribution(ContributionStage.Damage, ContributionSide.Outgoing, ["physical"], Add: 5, Multiply: 1f));
            RiderEffect lastStandEffect = new("test-last-stand", "Last stand", "*", "test-last-stand", EffectStacking.Replace, 1, 1, 5f,
                Guard: new DamageContribution(ContributionStage.Defeating, ContributionSide.Incoming, [], Retain: 5));

            MechanicsDefinition extendedMechanics = product.Play.Mechanics with
            {
                Effects = [.. product.Play.Mechanics.Effects, preventEffect, damageBoostEffect, lastStandEffect],
            };
            ActionCatalog extendedActions = new([.. product.Play.Combat.Actions.Actions, multiAction]);
            PlayerVitals testVitals = new(extendedMechanics, ActorStatFile.Load(engine, PlayerVitals.Path, extendedMechanics));
            using LevelRoster customRoster = new(LevelRoster.LevelPlace, engine.Spatial, level.Session, testVitals,
                playerFeet, RustyRiders.Game.Player.Walker.YawDegreesToward(playerFeet, enemyFeet) * MathF.PI / 180f, product.Walker.BodySize);
            CombatStrikes customCombat = new(
                customRoster,
                extendedActions,
                extendedMechanics,
                EnemyPressureTuning.Default.ToPressureValues(),
                () => playerFeet + Vector3.UnitY * 1.6f,
                () => Vector3.Zero,
                (_, _, _) => { });

            EnemyKind bruteKind = product.Play.Enemies.Catalog.Kind("brute"); // 25% physical resistance, 0% burn resistance
            Enemy target = customRoster.SpawnEnemy(bruteKind, extendedMechanics, enemyFeet, 0f, EnemyRole.Resident, new BodySize(0.6f, 2.4f));

            // 4a. Incoming Hit prevent turns the blow aside: 0 damage, no burning effect.
            LiveEffect evade = target.Stats.Effects.Apply(preventEffect, "test.evade")!;
            int targetHp0 = target.Health;
            Assert.True(customCombat.BeginPlayer(multiAction, Vector3.Normalize(enemyFeet - playerFeet), null, out _));
            for (int i = 0; i < 20; i++) customCombat.Step(Dt);
            Assert.Equal(targetHp0, target.Health);
            Assert.DoesNotContain(target.Stats.Effects.Active, e => e.Definition.Id == "burning");
            target.Stats.Effects.End(evade, EffectEnd.Cleared);

            // 4b. Multi-packet (physical + burn) with outgoing Damage boost (+5 physical), power scaling, resistance, and burning applied.
            testVitals.Stats.Effects.Apply(damageBoostEffect, "test.boost");
            int might = (int)testVitals.Stats.Stat("might").Value;
            double meleePower = testVitals.Stats.Stat("melee-power").Value;
            double spellPower = testVitals.Stats.Stat("spell-power").Value;
            int expectedPhys = (int)Math.Round(((10 + might) * meleePower + 5) * 0.75, MidpointRounding.AwayFromZero);
            int expectedBurn = (int)Math.Round(10 * spellPower, MidpointRounding.AwayFromZero);
            int hpBeforeMulti = target.Health;
            Assert.True(customCombat.BeginPlayer(multiAction, Vector3.Normalize(enemyFeet - playerFeet), null, out _));
            for (int i = 0; i < 20; i++) customCombat.Step(Dt);
            Assert.Equal(hpBeforeMulti - (expectedPhys + expectedBurn), target.Health);
            Assert.Contains(target.Stats.Effects.Active, e => e.Definition.Id == "burning");

            // 4c. Incoming Defeating retain keeps target alive at 5 HP on a lethal hit and spends the guard effect.
            target.Stats.Effects.Clear();
            customRoster.Harm.Hurt(target.ActorId, new Blow(target.Health - 10, "setup"));
            Assert.Equal(10, target.Health);
            target.Stats.Effects.Apply(lastStandEffect, "test.laststand");
            Assert.True(customCombat.BeginPlayer(multiAction, Vector3.Normalize(enemyFeet - playerFeet), null, out _));
            for (int i = 0; i < 20; i++) customCombat.Step(Dt);
            Assert.Equal(5, target.Health);
            Assert.True(target.Alive);
            Assert.DoesNotContain(target.Stats.Effects.Active, e => e.Definition.Id == "test-last-stand");
        });
    }

    [Fact]
    public void Stepping_out_of_enemy_Lunge_lane_after_commitment_in_waiting_world_avoids_hit_while_standing_still_gets_struck()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // Use the open Range courtyard (walking + waiting-world mode) with a hostile brute for clean lane geometry.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            Assert.True(product.Scenes.ShowingRange);
            LevelRoster actors = product.Play.Actors!;
            CombatStrikes combat = product.Play.Strikes!;

            // Helper: run one brute overhead slam lunge from 2.4 m ahead; either wait in place or sidestep right after Committed.
            (int DamageTaken, DoingIs PlayerDoingAfter, float PlayerPushedDist) RunLunge(bool sidestepAfterCommit)
            {
                foreach (Enemy e in product.Play.Enemies.Roster.ToArray())
                    actors.RemoveActor(e.ActorId, "reset");
                actors.Settle();
                combat.ResetPlayerState();
                product.Play.Vitals.Reset();

                Vector3 playerStart = new(0f, 0f, 3f);
                Vector3 bruteStart = new(0f, 0f, 0.6f); // 2.4 m straight ahead along -Z
                product.Walker.Place(playerStart, yawDegrees: 0f, onFloor: true);
                Enemy brute = product.Play.Enemies.SpawnAt("brute", bruteStart, EnemyRole.Chaser, yaw: MathF.PI); // facing +Z toward player

                int hpBefore = product.Play.Vitals.Health.ValueInt;
                ActionDefinition slam = product.Play.Combat.Action("brute-slam")!;
                Assert.True(combat.BeginEnemy(brute, slam, actors.Player));
                Assert.Equal(DoingIs.Warning, brute.Doing.Is);
                Assert.True(brute.Doing.IsComing);

                // In waiting-world mode, advance time via Wait (T) until the brute commits its lane!
                bool sawCommitted = false;
                for (int i = 0; i < 60 && !sawCommitted; i++)
                {
                    if (!product.PlayTime.ByHand)
                    {
                        driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyT), RidersHost.KeyUp(KeyboardControl.KeyT)]);
                    }
                    else
                    {
                        driver.Tick();
                    }
                    if (brute.Doing.Is == DoingIs.Committed) sawCommitted = true;
                }
                Assert.True(sawCommitted, $"Expected brute to enter DoingIs.Committed, saw {brute.Doing.Is}.");

                // Now either sidestep right (KeyD) out of the 0.50 m overhead lane, or stand still waiting!
                if (sidestepAfterCommit)
                {
                    driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyD));
                    for (int i = 0; i < 65 && brute.Doing.IsActing; i++)
                        driver.Tick();
                    driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyD));
                }
                else
                {
                    for (int i = 0; i < 90 && brute.Doing.IsActing; i++)
                    {
                        if (!product.PlayTime.ByHand)
                            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyT), RidersHost.KeyUp(KeyboardControl.KeyT)]);
                        else
                            driver.Tick();
                    }
                }

                // Finish one more brief wait so any Doing.Goes() push runs through Walker.Step.
                DoingIs stateAfterHit = actors.PlayerDoing.Is;
                float pushed = Vector2.Distance(new(playerStart.X, playerStart.Z), new(product.Walker.Feet.X, product.Walker.Feet.Z));
                return (hpBefore - product.Play.Vitals.Health.ValueInt, stateAfterHit, pushed);
            }

            var stoodStill = RunLunge(sidestepAfterCommit: false);
            Assert.True(stoodStill.DamageTaken > 0, "Expected standing still in brute's committed overhead lane to take damage.");
            Assert.True(stoodStill.PlayerPushedDist > 0.25f, $"Expected brute slam push to move player through OnFoot, moved {stoodStill.PlayerPushedDist:0.00} m.");

            var dodged = RunLunge(sidestepAfterCommit: true);
            Assert.Equal(0, dodged.DamageTaken);
        });
    }

    [Fact]
    public void Pressure_prevents_simultaneous_dogpile_hits_and_applies_first_shot_misses_for_unseen_gunners()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // Use open Range courtyard for clean multi-enemy Pressure and unseen gunner verification.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            LevelRoster actors = product.Play.Actors!;
            CombatStrikes combat = product.Play.Strikes!;
            foreach (Enemy e in product.Play.Enemies.Roster.ToArray())
                actors.RemoveActor(e.ActorId, "reset");
            actors.Settle();

            // Part A: 4 rippers surrounding the player all trying to strike every step -> Pressure caps AtOnce (2) and enforces Apart (0.35 s).
            Vector3 playerSpot = new(0f, 0f, 0f);
            product.Walker.Place(playerSpot, yawDegrees: 0f, onFloor: true);
            Enemy[] pack =
            [
                product.Play.Enemies.SpawnAt("ripper", new Vector3(-1.4f, 0f, -1.7f), EnemyRole.Chaser),
                product.Play.Enemies.SpawnAt("ripper", new Vector3(1.4f, 0f, -1.7f), EnemyRole.Chaser),
                product.Play.Enemies.SpawnAt("ripper", new Vector3(-1.5f, 0f, 1.6f), EnemyRole.Chaser),
                product.Play.Enemies.SpawnAt("ripper", new Vector3(1.5f, 0f, 1.6f), EnemyRole.Chaser),
            ];
            ActionDefinition claw = product.Play.Combat.Action("ripper-claw")!;
            List<float> hitTimes = [];
            int maxSimultaneous = 0;

            for (int step = 0; step < 360; step++) // 6 world seconds
            {
                product.Play.Vitals.Health.SetCurrent(product.Play.Vitals.Health.MaximumValue, clamp: true);
                double hpBefore = product.Play.Vitals.Health.Current;
                for (int i = 0; i < pack.Length; i++)
                    if (pack[i].Doing.Is == DoingIs.Free) combat.BeginEnemy(pack[i], claw, actors.Player);

                int underWay = pack.Count(e => e.Doing.Is is DoingIs.Warning or DoingIs.Committed or DoingIs.Strike);
                if (underWay > maxSimultaneous) maxSimultaneous = underWay;

                combat.Step(Dt);
                if (product.Play.Vitals.Health.Current < hpBefore)
                    hitTimes.Add(step * Dt);
            }

            Assert.InRange(maxSimultaneous, 1, 2);
            Assert.True(hitTimes.Count >= 4, $"Expected multiple staggered melee hits over 6 s, got {hitTimes.Count}.");
            float apart = product.Play.Enemies.Catalog.Chase.EffectivePressure.Apart;
            for (int i = 1; i < hitTimes.Count; i++)
            {
                float gap = hitTimes[i] - hitTimes[i - 1];
                Assert.True(gap >= apart - 3f * Dt, $"Simultaneous dogpile hit detected: gap {gap:0.000} s < {apart:0.000} s.");
            }

            // Part B: Unseen gunner behind the player -> stretched unseen windup + first shot misses (Spared.First) + second shot hits.
            foreach (Enemy e in pack) actors.RemoveActor(e.ActorId, "reset");
            actors.Settle();
            combat.Strikes.FightIsOver(actors.Player);
            // Drain any remaining post-hit pressure pause from Part A so Part B tests Spared.First cleanly.
            for (int i = 0; i < 180; i++) combat.Step(Dt);

            product.Play.Vitals.Health.SetCurrent(product.Play.Vitals.Health.MaximumValue, clamp: true);
            product.Walker.Place(new Vector3(0f, 0f, -2f), yawDegrees: 0f, onFloor: true); // facing -Z
            Enemy gunner = product.Play.Enemies.SpawnAt("gunner", new Vector3(0f, 0f, 9f), EnemyRole.Chaser, yaw: 0f); // 11 m behind player (+Z), facing -Z toward player
            ActionDefinition bolt = product.Play.Combat.Action("gunner-bolt")!;

            int hpBeforeFirst = product.Play.Vitals.Health.ValueInt;
            Assert.True(combat.BeginEnemy(gunner, bolt, actors.Player));
            Assert.True(gunner.Doing.Longer > 0f, "Expected unseen gunner windup to be stretched by Pressure.FromBehind.");

            Spared? firstShotSpared = null;
            for (int i = 0; i < 320; i++)
            {
                combat.Step(Dt);
                if (firstShotSpared is null && combat.Strikes.Shots.Length > 0)
                    firstShotSpared = combat.Strikes.Shots[0].Spared;
                if (firstShotSpared is not null && combat.Strikes.Shots.Length == 0 && gunner.Doing.Is == DoingIs.Free)
                    break;
            }
            Assert.Equal(Spared.First, firstShotSpared);
            Assert.Equal(0, combat.Strikes.Shots.Length);
            Assert.Equal(hpBeforeFirst, product.Play.Vitals.Health.ValueInt);

            // Wait out gunner-bolt cooldown (0.8 s) and fire the second shot: now HasShot is true, so it aims true and hits!
            for (int i = 0; i < 60 && combat.Readiness(gunner.ActorId, bolt) != ActionRefusal.None; i++)
                combat.Step(Dt);
            Assert.True(combat.BeginEnemy(gunner, bolt, actors.Player));
            Spared? secondShotSpared = null;
            for (int i = 0; i < 200; i++)
            {
                combat.Step(Dt);
                if (secondShotSpared is null && combat.Strikes.Shots.Length > 0)
                    secondShotSpared = combat.Strikes.Shots[0].Spared;
                if (product.Play.Vitals.Health.ValueInt < hpBeforeFirst) break;
            }
            Assert.Equal(Spared.No, secondShotSpared);
            Assert.True(product.Play.Vitals.Health.ValueInt < hpBeforeFirst, "Expected gunner's second shot to hit the stationary player.");
        });
    }

    [Fact]
    public void Flinch_and_stagger_break_enemy_telegraph_push_along_Way_and_guard_or_interrupt_works_cleanly()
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
            CombatStrikes combat = product.Play.Strikes!;
            foreach (Enemy e in product.Play.Enemies.Roster.ToArray())
                actors.RemoveActor(e.ActorId, "reset");
            actors.Settle();

            // 1. Light blade-slash (Way = [-0.85, 0, 0.5], right-to-left) flinches Ripper (weight 0.85, flinchStops = true),
            //    breaks its Lunge telegraph, and pushes it to the player's left (-X) and forward (-Z)!
            Vector3 playerSpot = new(0f, 0f, 4f);
            Vector3 ripperSpot = new(0f, 0f, 2.3f); // 1.7 m straight ahead along -Z
            product.Walker.Place(playerSpot, yawDegrees: 0f, onFloor: true);
            Enemy ripper = product.Play.Enemies.SpawnAt("ripper", ripperSpot, EnemyRole.Chaser, yaw: MathF.PI);
            Assert.True(combat.BeginEnemy(ripper, product.Play.Combat.Action("ripper-claw")!, actors.Player));
            Assert.Equal(DoingIs.Warning, ripper.Doing.Is);

            SelectWeapon(product, "rift-blade");
            int playerHpBefore = product.Play.Vitals.Health.ValueInt;
            Assert.NotNull(product.Play.Combat.Use());
            bool sawFlinch = false;
            for (int i = 0; i < 40; i++)
            {
                driver.Tick();
                if (ripper.Doing.Is == DoingIs.Flinch) sawFlinch = true;
            }
            Assert.True(sawFlinch, "Expected blade-slash to flinch the ripper out of its claw telegraph.");
            Assert.Equal(playerHpBefore, product.Play.Vitals.Health.ValueInt);
            Vector3 ripperDisplacement = ripper.Feet - ripperSpot;
            Assert.True(ripperDisplacement.X < -0.15f, $"Expected right-to-left blade Way to push ripper left (-X), got dx={ripperDisplacement.X:0.000} m.");
            Assert.True(ripperDisplacement.Z < -0.05f, $"Expected blade Way forward component to push ripper along -Z, got dz={ripperDisplacement.Z:0.000} m.");

            // 2. Brute (weight 2.2, flinchStops = false): light blade jolts without breaking slam, while heavy maul STAGGERS,
            //    breaks its telegraph, and pushes it back along -Z!
            actors.RemoveActor(ripper.ActorId, "reset");
            actors.Settle();
            Vector3 bruteSpot = new(0f, 0f, 2.1f); // 1.9 m straight ahead along -Z
            Enemy brute = product.Play.Enemies.SpawnAt("brute", bruteSpot, EnemyRole.Chaser, yaw: MathF.PI);
            Assert.True(combat.BeginEnemy(brute, product.Play.Combat.Action("brute-slam")!, actors.Player));
            Assert.Equal(DoingIs.Warning, brute.Doing.Is);

            // Heavy maul smash (windup 0.55 s < brute slam hitsAt 1.15 s) lands mid-telegraph and staggers the brute!
            SelectWeapon(product, "maul");
            Assert.NotNull(product.Play.Combat.Use());
            bool sawStagger = false;
            for (int i = 0; i < 90; i++)
            {
                driver.Tick();
                if (brute.Doing.Is == DoingIs.Stagger) sawStagger = true;
            }
            Assert.True(sawStagger, "Expected heavy maul-smash to stagger the brute and break its slam telegraph.");
            Assert.Equal(playerHpBefore, product.Play.Vitals.Health.ValueInt);
            Assert.True(brute.Feet.Z < bruteSpot.Z - 0.25f, $"Expected maul Way to push brute back along -Z ({bruteSpot.Z:0.00} -> {brute.Feet.Z:0.00}).");

            // 3. Player Guard (Doing.Guard) stops a brute slam with 0 damage and opens the attacker on a fresh block!
            actors.RemoveActor(brute.ActorId, "reset");
            actors.Settle();
            product.Play.Vitals.Health.SetCurrent(product.Play.Vitals.Health.MaximumValue, clamp: true);
            Enemy guardTestBrute = product.Play.Enemies.SpawnAt("brute", new Vector3(0f, 0f, 1.6f), EnemyRole.Chaser, yaw: MathF.PI);
            Assert.True(combat.BeginEnemy(guardTestBrute, product.Play.Combat.Action("brute-slam")!, actors.Player));
            // Advance close to hit point (brute HitsAt ~1.15 s * 1.14 = ~1.31 s), then raise a fresh guard!
            for (int i = 0; i < 66; i++) combat.Step(Dt);
            int hpBeforeGuard = product.Play.Vitals.Health.ValueInt;
            product.Play.Combat.PressGuard();
            Assert.True(product.Play.Combat.GuardWantsTime);
            for (int i = 0; i < 30; i++) combat.Step(Dt);
            product.Play.Combat.ReleaseGuard();
            Assert.Equal(hpBeforeGuard, product.Play.Vitals.Health.ValueInt);
            Assert.True(guardTestBrute.Doing.IsOpen, "Expected fresh timed guard to leave the brute open.");

            // 4. Interrupted player cast (ember-bolt) breaks cleanly on stagger, stops waiting-world time, and keeps charge unspent!
            actors.RemoveActor(guardTestBrute.ActorId, "reset");
            actors.Settle();
            SelectWeapon(product, "ember-wand");
            int chargeBeforeInterrupt = product.Play.Vitals.Stats.Track("charge").ValueInt;
            Assert.NotNull(product.Play.Combat.Use());
            Assert.True(actors.PlayerDoing.IsActing);
            driver.Tick(); // 1 tick into ember-bolt windup (0.25 s): still winding up, charge unspent, PlayTime running.
            Assert.Equal(1d, driver.GameplayRate);
            Assert.Equal(chargeBeforeInterrupt, product.Play.Vitals.Stats.Track("charge").ValueInt);

            // Stagger the player via Doing.Takes (as a heavy enemy blow does): breaks cast immediately and stops PlayTime!
            actors.PlayerDoing.Takes(HitDoes.Stagger, Vector3.Zero, RiderActor.PlayerReels);
            Assert.False(actors.PlayerDoing.IsActing);
            Assert.Equal(DoingIs.Stagger, actors.PlayerDoing.Is);
            driver.Tick();
            Assert.Equal(0d, driver.GameplayRate);
            Assert.Equal(chargeBeforeInterrupt, product.Play.Vitals.Stats.Track("charge").ValueInt);
        });
    }

    private static void SelectWeapon(RustyRidersProduct product, string itemId)
    {
        int index = product.Play.Inventory.Weapons
            .Select((item, i) => (item, i))
            .First(entry => entry.item.Id == itemId).i;
        product.Play.Combat.Select(index);
        Assert.Equal(itemId, product.Play.Combat.Held.Item.Id);
    }

    private static void StepUntilFree(RidersHost.Driver driver, RustyRidersProduct product, int maxTicks = 120)
    {
        for (int i = 0; i < maxTicks && (product.Play.Combat.Busy || product.Play.Strikes!.Strikes.Shots.Length > 0); i++)
            driver.Tick();
        Assert.False(product.Play.Combat.Busy, "Expected player action to finish within allotted ticks.");
    }

    private static float StepPropPeakSpeed(RidersHost.Driver driver, RustyRidersProduct product, PhysicsProp prop, int maxTicks = 120)
    {
        float peak = 0f;
        for (int i = 0; i < maxTicks && (product.Play.Combat.Busy || product.Play.Strikes!.Strikes.Shots.Length > 0); i++)
        {
            driver.Tick();
            if (prop.Speed > peak) peak = prop.Speed;
        }
        Assert.False(product.Play.Combat.Busy, "Expected player action to finish within allotted ticks.");
        return peak;
    }

    private static float MeasureSlashWorldSeconds(RidersHost.Driver driver, RustyRidersProduct product)
    {
        double before = product.WorldSeconds;
        Assert.NotNull(product.Play.Combat.Use());
        StepUntilFree(driver, product, maxTicks: 100);
        return (float)(product.WorldSeconds - before);
    }

    private static Vector3 FindOpenNeighbor(LevelScene level, Barriers barriers, Vector3 origin, float distance)
    {
        Vector3[] dirs = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ,
            Vector3.Normalize(new(1, 0, 1)), Vector3.Normalize(new(-1, 0, 1)),
            Vector3.Normalize(new(1, 0, -1)), Vector3.Normalize(new(-1, 0, -1))];
        foreach (Vector3 dir in dirs)
        {
            if (level.Navigation.Nearest(origin + dir * distance) is not Vector3 snapped) continue;
            float actual = Vector2.Distance(new(origin.X, origin.Z), new(snapped.X, snapped.Z));
            if (actual < distance * 0.7f || actual > distance * 1.3f) continue;
            if (!barriers.Stops(Reaching.Look, origin + Vector3.UnitY * 1.4f, snapped + Vector3.UnitY * 1.4f))
                return snapped;
        }
        return origin + new Vector3(0f, 0f, -distance);
    }

    // Finds two walkable floor points within maxDistance metres separated by solid level geometry (all 3 blast heights blocked).
    private static (Vector3 A, Vector3 B) FindWallSeparatedPair(LevelScene level, Barriers barriers, float maxDistance)
    {
        List<Vector3> seeds =
        [
            level.Points.Arrival,
            .. level.Points.Residents,
            .. level.Points.Caches,
            .. level.Plan.Rooms.Select(r => new Vector3(-(r.Min.X + r.Max.X) * 0.5f, 0f, (r.Min.Y + r.Max.Y) * 0.5f)),
        ];
        Vector3[] dirs = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ];
        foreach (Vector3 seed in seeds)
        {
            for (float offset = 0.5f; offset <= 5.5f; offset += 1f)
            {
                foreach (Vector3 dir in dirs)
                {
                    if (level.Navigation.Nearest(seed + dir * offset) is not Vector3 a) continue;
                    foreach (float gap in new[] { 2.0f, 2.8f, 3.6f, 4.2f })
                    {
                        if (gap > maxDistance) continue;
                        if (level.Navigation.Nearest(a + dir * gap) is not Vector3 b) continue;
                        float dist = Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
                        if (dist > maxDistance || dist < 1.2f) continue;
                        Vector3 from = a + Vector3.UnitY * 1.0f;
                        bool headBlocked = barriers.Stops(Reaching.Spell, from, b + Vector3.UnitY * 2.2f);
                        bool chestBlocked = barriers.Stops(Reaching.Spell, from, b + Vector3.UnitY * 1.2f);
                        bool feetBlocked = barriers.Stops(Reaching.Spell, from, b + Vector3.UnitY * 0.15f);
                        if (headBlocked && chestBlocked && feetBlocked)
                            return (a, b);
                    }
                }
            }
        }
        throw new InvalidOperationException("Could not find a wall-separated pair within frost-nova radius on the generated level.");
    }
}
