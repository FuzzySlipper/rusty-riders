using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Entities;
using Rusty.Engine.Input;
using Rusty.Engine.Mechanics;
using RustyRiders.Game;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Developer;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyWorlds.Actors;
using RustyWorlds.Walking;
using RiderEffect = RustyRiders.Game.Mechanics.EffectDefinition;

namespace RustyRiders.Tests;

/// <summary>
/// Headless tests over the real Engine verifying the per-level <see cref="LevelRoster"/> backbone (#13280):
/// uniform <see cref="Roster"/> actors for player/enemies/wanderers/dummies, single <see cref="Harm"/> and
/// <see cref="IHarmRules.FateChanged"/> path, clean per-level disposal across scene switches and rift travel,
/// and zero-allocation stepping of 100 awake actors.
/// </summary>
public sealed class LevelRosterTests
{
    private const float Dt = (float)RidersHost.FixedDelta;

    [Fact]
    public void Uniform_roster_presence_and_transform_sync_cover_player_enemies_wanderers_and_dummies()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            LevelRoster actors = product.Play.Actors!;
            Assert.NotNull(actors);
            Assert.Equal(LevelRoster.LevelPlace, actors.Place);
            Assert.Same(actors.Barriers, product.Walker.Barriers);

            // 1. Player is a Roster actor with Body, Side(Player), Doing, persistent StatsComponent, and RiderActor.
            Assert.True(actors.Roster.TryGet(actors.Player, out Actor? playerActor));
            Assert.Equal(Presence.Awake, actors.Roster.PresenceOf(actors.Player));
            Assert.Equal(RiderSides.Player, playerActor.Get<Side>().Name);
            Assert.True(playerActor.Has<Body>());
            Assert.True(playerActor.Has<Doing>());
            Assert.Same(product.Play.Vitals.Stats.Stats, playerActor.Get<StatsComponent>());
            Assert.Equal(RiderRole.Player, playerActor.Get<RiderActor>().Role);

            // Placing and walking syncs Walker's feet and yaw into Roster.StandingOf(Player).
            LevelScene level = product.Scenes.Level!;
            Vector3 placedFeet = level.Navigation.Nearest(level.Points.Arrival) ?? level.Points.Arrival;
            product.Walker.Place(placedFeet, yawDegrees: 45f, onFloor: true);
            Standing placedStanding = actors.Roster.StandingOf(actors.Player);
            Assert.True(Vector3.Distance(product.Walker.Feet, placedStanding.Feet) < 1e-4f);
            Assert.Equal(product.Walker.LookState.YawRadians, placedStanding.Yaw, 3);

            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyW));
            for (int i = 0; i < 8; i++) driver.Tick();
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyW));
            Standing walkedStanding = actors.Roster.StandingOf(actors.Player);
            Assert.True(Vector3.Distance(product.Walker.Feet, walkedStanding.Feet) < 1e-4f);
            Assert.Equal(product.Walker.LookState.YawRadians, walkedStanding.Yaw, 3);

            // 2. Spawned level residents exist as uniform Roster actors on the Hostile side.
            Assert.NotEmpty(product.Play.Enemies.Roster);
            Enemy resident = product.Play.Enemies.Roster[0];
            Assert.True(actors.Roster.TryGet(resident.ActorId, out Actor? residentActor));
            Assert.Equal(Presence.Awake, actors.Roster.PresenceOf(resident.ActorId));
            Assert.Equal(RiderSides.Hostile, residentActor.Get<Side>().Name);
            Assert.Equal(resident.Body, residentActor.Get<Body>().Size);
            Assert.True(residentActor.Has<Doing>());
            Assert.Same(resident.Stats.Stats, residentActor.Get<StatsComponent>());
            Assert.Equal(RiderRole.Enemy, residentActor.Get<RiderActor>().Role);
            Assert.Same(resident, residentActor.Get<RiderActor>().Enemy);
            Assert.Equal(Attitude.Hostile, actors.Sides.Of(actors.Player, resident.ActorId));
            Assert.Equal(Attitude.Hostile, actors.Sides.Of(resident.ActorId, actors.Player));
            Assert.True(Vector3.Distance(resident.Feet, actors.Roster.StandingOf(resident.ActorId).Feet) < 1e-4f);

            // 3. Chasers also register as Hostile Roster actors and sync transforms as they move.
            Enemy chaser = product.Play.Enemies.SpawnAt("ripper", placedFeet + new Vector3(1.5f, 0f, 0f), EnemyRole.Chaser, yaw: 1.2f);
            Assert.True(actors.Roster.TryGet(chaser.ActorId, out Actor? chaserActor));
            Assert.Equal(RiderSides.Hostile, chaserActor.Get<Side>().Name);
            Assert.Equal(1.2f, actors.Roster.StandingOf(chaser.ActorId).Yaw, 2);
            product.Play.Enemies.Step(Dt, product.Play.Combat.Actor, advanceEffects: false);
            Standing movedChaser = actors.Roster.StandingOf(chaser.ActorId);
            Assert.True(Vector3.Distance(chaser.Feet, movedChaser.Feet) < 1e-4f);
            Assert.Equal(chaser.Yaw, movedChaser.Yaw, 3);

            // 4. Training dummies live in LevelRoster on the Target side and remain exposed through Combat.Dummies.
            Vector3 dummyFeet = product.Walker.Feet + new Vector3(0f, 0f, -2.5f);
            TrainingDummy dummy = product.Play.Combat.AddDummy(dummyFeet);
            Assert.Contains(dummy, product.Play.Combat.Dummies);
            Assert.Contains(dummy, actors.Dummies);
            Assert.True(actors.Roster.TryGet(dummy.ActorId, out Actor? dummyActor));
            Assert.Equal(Presence.Awake, actors.Roster.PresenceOf(dummy.ActorId));
            Assert.Equal(RiderSides.Target, dummyActor.Get<Side>().Name);
            Assert.Equal(dummy.BodySize, dummyActor.Get<Body>().Size);
            Assert.True(dummyActor.Has<Doing>());
            Assert.Same(dummy.Stats.Stats, dummyActor.Get<StatsComponent>());
            Assert.Equal(RiderRole.Dummy, dummyActor.Get<RiderActor>().Role);
            Assert.Same(dummy, dummyActor.Get<RiderActor>().Dummy);
            Assert.Equal(Attitude.Neutral, actors.Sides.Of(actors.Player, dummy.ActorId));
            Assert.Equal(Attitude.Neutral, actors.Sides.Of(dummy.ActorId, actors.Player));
            Assert.True(Vector3.Distance(dummy.Feet, actors.Roster.StandingOf(dummy.ActorId).Feet) < 1e-4f);

            // 5. Combat range wanderers register as Target Roster actors and sync transforms while strolling.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            Assert.True(product.Scenes.ShowingRange);
            LevelRoster rangeActors = product.Play.Actors!;
            Assert.Equal(LevelRoster.RangePlace, rangeActors.Place);
            Assert.NotEmpty(product.Play.Enemies.Roster);
            Enemy wanderer = product.Play.Enemies.Roster[0];
            Assert.True(rangeActors.Roster.TryGet(wanderer.ActorId, out Actor? wandererActor));
            Assert.Equal(Presence.Awake, rangeActors.Roster.PresenceOf(wanderer.ActorId));
            Assert.Equal(RiderSides.Target, wandererActor.Get<Side>().Name);
            Assert.True(wandererActor.Has<Body>());
            Assert.True(wandererActor.Has<Doing>());
            Assert.Same(wanderer.Stats.Stats, wandererActor.Get<StatsComponent>());
            Assert.Equal(RiderRole.Enemy, wandererActor.Get<RiderActor>().Role);
            Assert.Equal(Attitude.Neutral, rangeActors.Sides.Of(rangeActors.Player, wanderer.ActorId));
            Assert.Equal(Attitude.Neutral, rangeActors.Sides.Of(wanderer.ActorId, rangeActors.Player));
            Assert.True(Vector3.Distance(wanderer.Feet, rangeActors.Roster.StandingOf(wanderer.ActorId).Feet) < 1e-4f);
        });
    }

    [Fact]
    public void Resident_hurt_and_death_flow_through_Harm_and_fire_FateChanged_once()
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
            EnemyDirector enemies = product.Play.Enemies;
            enemies.SetChase(999f);

            // Clear existing residents cleanly via Roster removal (no death callbacks).
            foreach (Enemy existing in enemies.Roster.ToArray())
                actors.RemoveActor(existing.ActorId, "test-setup");
            enemies.Enter(level, runDepth: 0, seed: 9);
            enemies.SetChase(999f);
            foreach (Enemy existing in enemies.Roster.ToArray())
                actors.Harm.KillOnPurpose(existing.ActorId, "test-clear");
            enemies.TakeFallen();
            actors.Settle();

            Vector3 playerFeet = level.Navigation.Nearest(level.Points.Arrival) ?? level.Points.Arrival;
            product.Walker.Place(playerFeet, yawDegrees: 0f, onFloor: true);

            // Spawn a calm resident nearby, facing away, with high health so we can test non-lethal hit first.
            Vector3 residentFeet = level.Navigation.Nearest(playerFeet + new Vector3(0f, 0f, -1.8f)) ?? playerFeet;
            Enemy resident = enemies.SpawnAt("brute", residentFeet, EnemyRole.Resident, yaw: 0f);
            Assert.False(resident.Aware);
            Assert.Equal(0f, resident.HurtFor);

            List<(ActorId Who, Blow Blow, double Lost)> hurts = [];
            List<FateChange> fates = [];
            actors.OnHurt += (who, blow, lost) => hurts.Add((who, blow, lost));
            actors.OnFateChanged += change => fates.Add(change);

            // 1. Non-lethal hit through ActionResolution routes through Harm.Hurt -> flinch + aggro without polling LastHealth.
            ActionResolution resolution = new(engine, level.Session, product.Play.Mechanics, actors.Barriers);
            ActionDefinition blade = product.Play.Combat.Action("blade-slash")!;
            int healthBefore = resident.Health;
            int? dealt = resolution.Hit(blade, product.Play.Combat.Actor, resident);
            Assert.NotNull(dealt);
            Assert.True(dealt.Value > 0);
            Assert.Equal(healthBefore - dealt.Value, resident.Health);
            Assert.Single(hurts);
            Assert.Equal(resident.ActorId, hurts[0].Who);
            Assert.Equal(actors.Player, hurts[0].Blow.By);
            Assert.Equal(blade.Id, hurts[0].Blow.Cause);
            Assert.Equal(dealt.Value, hurts[0].Lost);
            Assert.True(resident.HurtFor > 0f, "Expected Harm.Hurt to set flinch timer.");
            Assert.True(resident.Aware, "Expected Harm.Hurt to wake resident.");
            Assert.Empty(fates);

            // Step so the alerted resident claims a MeleeCircle slot around the player.
            for (int i = 0; i < 60; i++)
                enemies.Step(Dt, product.Play.Combat.Actor, advanceEffects: false);
            MeleeCircle circle = enemies.MeleeCircle!;
            Assert.True(circle.Holds(resident.Entity, product.Play.Combat.Actor.Entity),
                "Expected aware melee resident to hold a MeleeCircle slot.");

            // 2. Killing blow fires FateChanged once, releases MeleeCircle slot, queues loot drop, and records corpse.
            HarmDone lethal = actors.Harm.Hurt(resident.ActorId, new Blow(resident.Health + 50, "finish", actors.Player));
            Assert.True(lethal.Died);
            Assert.Equal(Fate.Dead, actors.Ledger.FateOf(resident.ActorId));
            Assert.Single(fates);
            Assert.Equal(resident.ActorId, fates[0].Who);
            Assert.Equal(Fate.Alive, fates[0].Was);
            Assert.Equal(Fate.Dead, fates[0].Is);
            Assert.Equal(actors.Player, fates[0].By);
            Assert.False(resident.Alive);
            Assert.DoesNotContain(resident, enemies.Roster);
            Assert.DoesNotContain(resident.Entity, circle.HoldersOf(product.Play.Combat.Actor.Entity));
            Assert.DoesNotContain(resident.Entity, circle.WaitingFor(product.Play.Combat.Actor.Entity));
            Assert.Contains(resident, enemies.Corpses);
            Assert.Contains(resident, enemies.TakeFallen());

            // 3. Further Harm.Hurt on the dead resident is a complete no-op.
            int hurtCountBefore = hurts.Count;
            HarmDone overkill = actors.Harm.Hurt(resident.ActorId, new Blow(100, "overkill", actors.Player));
            Assert.Equal(0d, overkill.Amount);
            Assert.Equal(Fate.Dead, overkill.Was);
            Assert.Equal(Fate.Dead, overkill.Is);
            Assert.Equal(hurtCountBefore, hurts.Count);
            Assert.Single(fates);

            // 4. Range wanderer death updates RangeScene target count immediately without queuing loot drop.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            LevelRoster rangeActors = product.Play.Actors!;
            int initialRangeTargets = product.Play.Enemies.AliveCount;
            Enemy wanderer = product.Play.Enemies.Roster[0];
            int rangeDeaths = 0;
            rangeActors.OnFateChanged += c => { if (c.Who == wanderer.ActorId && c.Is == Fate.Dead) rangeDeaths++; };

            rangeActors.Harm.Hurt(wanderer.ActorId, new Blow(wanderer.Health + 10, "range-shot", rangeActors.Player));
            Assert.Equal(1, rangeDeaths);
            Assert.Equal(initialRangeTargets - 1, product.Play.Enemies.AliveCount);
            Assert.Contains((initialRangeTargets - 1).ToString(), product.Scenes.Current.Status, StringComparison.Ordinal);
            Assert.Empty(product.Play.Enemies.TakeFallen());
        });
    }

    [Fact]
    public void Dummy_death_and_player_defeat_fire_FateChanged_once_and_trigger_Expedition_Fell_once()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            LevelRoster actors = product.Play.Actors!;
            List<(ActorId Who, Blow Blow, double Lost)> hurts = [];
            List<FateChange> fates = [];
            actors.OnHurt += (who, blow, lost) => hurts.Add((who, blow, lost));
            actors.OnFateChanged += change => fates.Add(change);

            // 1. Killing a training dummy fires FateChanged once and removes it from Dummies and Roster.
            TrainingDummy dummy = product.Play.Combat.AddDummy(product.Walker.Feet + new Vector3(0f, 0f, -3f));
            ActorId dummyId = dummy.ActorId;
            Assert.Contains(dummy, product.Play.Combat.Dummies);

            HarmDone dummyKill = actors.Harm.Hurt(dummyId, new Blow(dummy.Stats.Health.ValueInt + 20, "dummy-test", actors.Player));
            Assert.True(dummyKill.Died);
            Assert.Single(fates);
            Assert.Equal(dummyId, fates[0].Who);
            Assert.DoesNotContain(dummy, product.Play.Combat.Dummies);
            Assert.DoesNotContain(dummy, actors.Dummies);

            // Further hurt before settle is a no-op; settling removes the cleared dummy from Roster cleanly.
            HarmDone dummyAgain = actors.Harm.Hurt(dummyId, new Blow(10, "dummy-again", actors.Player));
            Assert.Equal(0d, dummyAgain.Amount);
            Assert.Single(fates);
            actors.Settle();
            Assert.Equal(Presence.Away, actors.Roster.PresenceOf(dummyId));
            Assert.False(actors.Ledger.Knows(dummyId));

            // 2. PlayerDebugCommands (riders.dev.damage) and Inventory medkit route through Harm.Hurt / Harm.Heal.
            PlayerDebugCommands debug = new(product.Play.Vitals, product.Walker, () => { });
            int maxHealth = product.Play.Vitals.Health.ValueInt;
            debug.Damage(25, "physical");
            Assert.Equal(maxHealth - 25, product.Play.Vitals.Health.ValueInt);
            Assert.Contains(hurts, h => h.Who == actors.Player && h.Blow.Cause == "developer" && h.Lost == 25d);

            Assert.NotNull(product.Play.Inventory.Use(product.Play.Mechanics));
            Assert.True(product.Play.Vitals.Health.ValueInt > maxHealth - 25);

            // 3. Lethal damage to player fires FateChanged once and triggers Expedition.Fell() exactly once.
            fates.Clear();
            int runsBefore = product.Run.Bank.Runs;
            HarmDone playerKill = actors.Harm.Hurt(actors.Player, new Blow(999, "lethal-blow"));
            Assert.True(playerKill.Died);
            Assert.True(actors.PlayerDefeated);
            Assert.True(product.Play.Vitals.Defeated);
            Assert.Single(fates);
            Assert.Equal(actors.Player, fates[0].Who);
            Assert.Equal(Fate.Dead, fates[0].Is);

            // Second lethal hit while dead is a no-op and does not fire FateChanged again.
            HarmDone secondKill = actors.Harm.Hurt(actors.Player, new Blow(999, "second-blow"));
            Assert.Equal(0d, secondKill.Amount);
            Assert.Single(fates);

            // Next product update triggers Defeated() -> Expedition.Fell() once and disposes the old LevelRoster.
            driver.Tick();
            Assert.Equal(runsBefore + 1, product.Run.Bank.Runs);
            Assert.True(actors.Disposed);
            Assert.False(product.Play.Vitals.Defeated);

            // Subsequent updates while the next run builds never trigger Fell() a second time.
            for (int i = 0; i < 5; i++) driver.Tick();
            Assert.Equal(runsBefore + 1, product.Run.Bank.Runs);
        });
    }

    [Fact]
    public void Burning_DoT_and_mending_HoT_route_health_ticks_through_Harm_and_kill_cleanly_via_FateChanged()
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
            EnemyDirector enemies = product.Play.Enemies;
            enemies.SetChase(999f);

            Vector3 spot = level.Navigation.Nearest(level.Points.Arrival + new Vector3(2f, 0f, 0f)) ?? level.Points.Arrival;
            Enemy victim = enemies.SpawnAt("ripper", spot, EnemyRole.Resident);

            // Bring victim down to 3 HP so burning (2 burn every 0.5 s) takes 2 ticks to kill.
            int trim = victim.Health - 3;
            Assert.True(trim > 0);
            actors.Harm.Hurt(victim.ActorId, new Blow(trim, "setup", actors.Player));
            Assert.Equal(3, victim.Health);

            List<(ActorId Who, Blow Blow, double Lost)> burnHurts = [];
            List<FateChange> deaths = [];
            actors.OnHurt += (who, blow, lost) => { if (who == victim.ActorId) burnHurts.Add((who, blow, lost)); };
            actors.OnFateChanged += change => { if (change.Who == victim.ActorId) deaths.Add(change); };

            RiderEffect burning = product.Play.Mechanics.Effect("burning")!;
            Assert.NotNull(victim.Stats.Effects.Apply(burning, "test.burn", product.Walker.Position, actors.Player));

            // Advance 1.5 s in fixed steps through LevelRoster.Step: ticks at 0.5 s (3 -> 1) and 1.0 s (1 -> 0, dead).
            for (int i = 0; i < 90; i++)
                actors.Step(Dt);

            Assert.Equal(2, burnHurts.Count);
            Assert.All(burnHurts, h =>
            {
                Assert.Equal("effect.burning", h.Blow.Cause);
                Assert.Equal(actors.Player, h.Blow.By);
            });
            Assert.Single(deaths);
            Assert.Equal(Fate.Dead, deaths[0].Is);
            Assert.Equal("effect.burning", deaths[0].Cause);
            Assert.Equal(actors.Player, deaths[0].By);
            Assert.False(victim.Alive);
            Assert.DoesNotContain(victim, enemies.Roster);
            Assert.Contains(victim, enemies.Corpses);
            Assert.Contains(victim, enemies.TakeFallen());
            Assert.Equal(Presence.Asleep, actors.Roster.PresenceOf(victim.ActorId));

            // Stepping beyond the burn duration produces zero additional ticks or fate changes.
            for (int i = 0; i < 150; i++)
                actors.Step(Dt);
            Assert.Equal(2, burnHurts.Count);
            Assert.Single(deaths);

            // Mending HoT heals the player through Harm.Heal on world steps.
            int fullHealth = product.Play.Vitals.Health.ValueInt;
            actors.Harm.Hurt(actors.Player, new Blow(15, "setup"));
            Assert.Equal(fullHealth - 15, product.Play.Vitals.Health.ValueInt);
            RiderEffect mending = product.Play.Mechanics.Effect("mending")!;
            Assert.NotNull(product.Play.Vitals.Stats.Effects.Apply(mending, "test.mend"));
            for (int i = 0; i < 70; i++) actors.Step(Dt);
            Assert.Equal(fullHealth - 12, product.Play.Vitals.Health.ValueInt);
        });
    }

    [Fact]
    public void Per_level_lifecycle_carries_player_across_rift_travel_and_rebuilds_cleanly_on_scene_switches()
    {
        using RidersHost.Session host = RidersHost.Create();

        // Set up on TilesBuild so background rift travel completes deterministically in headless mode.
        (RustyRidersProduct product, RidersHost.Driver driver, LevelRoster firstActors, int expectedHealth, ActorId[] oldEnemyIds, ActorId oldDummyId) = host.Call(engine =>
        {
            PreparationJobs jobs = new();
            RustyRidersProduct created = new(engine, jobs);
            RidersHost.Driver drv = new(engine, created);
            drv.EnterPlayAndSettle();

            created.Scenes.SetBuild(LevelSettings.TilesBuild);
            created.Run.EnterScene();
            drv.Tick();

            LevelRoster initial = created.Play.Actors!;
            Assert.Equal(LevelRoster.LevelPlace, initial.Place);

            // Damage player (non-lethal), collect haul, and add a training dummy in level 1.
            int startHp = created.Play.Vitals.Health.ValueInt;
            initial.Harm.Hurt(initial.Player, new Blow(25, "level1-hit"));
            int damagedHp = startHp - 25;
            Assert.Equal(damagedHp, created.Play.Vitals.Health.ValueInt);
            Assert.True(created.Play.Inventory.Take(created.Play.Items.Item("scrap")!, 7));
            Assert.Equal(7, created.Play.Inventory.Haul);

            TrainingDummy dummy = created.Play.Combat.AddDummy(created.Walker.Feet + new Vector3(0f, 0f, -2f));
            ActorId[] enemiesBefore = [.. created.Play.Enemies.Roster.Select(e => e.ActorId)];
            Assert.NotEmpty(enemiesBefore);

            // Initiate real rift travel to a destination world (depth 0 -> 1).
            LevelScene level1 = created.Scenes.Level!;
            RiftPoint destRift = level1.Points.Rifts.First(r => r.Destination is not null);
            created.Run.Travel(level1, destRift);
            Assert.True(created.Scenes.Building);
            Assert.Equal(1, created.Run.Depth);

            return (created, drv, initial, damagedHp, enemiesBefore, dummy.ActorId);
        });

        try
        {
            // Poll across host calls so Engine worker navigation derivation settles and switches to level 2.
            bool switched = false;
            for (int i = 0; i < 600 && !switched; i++)
            {
                switched = host.Call(_ =>
                {
                    driver.Tick();
                    return !product.Scenes.Building;
                });
                if (!switched) Thread.Sleep(5);
            }
            Assert.True(switched, "Background rift travel did not finish within timeout.");

            host.Call(_ =>
            {
                LevelRoster secondActors = product.Play.Actors!;
                Assert.NotNull(secondActors);
                Assert.NotSame(firstActors, secondActors);
                Assert.NotSame(firstActors.Store, secondActors.Store);
                Assert.NotSame(firstActors.Ledger, secondActors.Ledger);
                Assert.NotSame(firstActors.Roster, secondActors.Roster);
                Assert.Equal(LevelRoster.LevelPlace, secondActors.Place);

                // Previous level's LevelRoster is completely disposed with zero live or stale actor IDs.
                Assert.True(firstActors.Disposed);
                Assert.Empty(firstActors.Roster.Here);
                Assert.Equal(0, firstActors.Roster.Awake.Length);
                Assert.Empty(firstActors.Dummies);
                Assert.False(firstActors.Ledger.Knows(oldDummyId));
                foreach (ActorId oldId in oldEnemyIds)
                    Assert.False(firstActors.Ledger.Knows(oldId));

                // Run-persistent player stats, health, inventory, and depth carried cleanly into level 2.
                Assert.Equal(1, product.Run.Depth);
                Assert.Equal(expectedHealth, product.Play.Vitals.Health.ValueInt);
                Assert.Equal(7, product.Play.Inventory.Haul);
                Assert.Empty(product.Play.Combat.Dummies);
                Assert.Equal(Fate.Alive, secondActors.Ledger.FateOf(secondActors.Player));
                Assert.True(secondActors.Roster.TryGet(secondActors.Player, out Actor? p2));
                Assert.Same(product.Play.Vitals.Stats.Stats, p2.Get<StatsComponent>());

                // Player health routing is wired to the new LevelRoster's Harm (not the disposed one).
                int newHurts = 0;
                secondActors.OnHurt += (who, _, _) => { if (who == secondActors.Player) newHurts++; };
                product.Play.Vitals.Stats.TakeDamage(new DamagePacket(5, "physical"), ActorStats.HealthTrack, "level2-hit");
                Assert.Equal(1, newHurts);
                Assert.Equal(expectedHealth - 5, product.Play.Vitals.Health.ValueInt);

                // Switch to Combat Range (K), then Gallery (G), then back to Level (G): each rebuilds LevelRoster cleanly.
                driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
                Assert.True(product.Scenes.ShowingRange);
                Assert.True(secondActors.Disposed);
                Assert.Empty(secondActors.Roster.Here);
                LevelRoster rangeActors = product.Play.Actors!;
                Assert.NotSame(secondActors, rangeActors);
                Assert.Equal(LevelRoster.RangePlace, rangeActors.Place);
                Assert.Equal(Presence.Awake, rangeActors.Roster.PresenceOf(rangeActors.Player));
                Assert.True(product.Play.Enemies.AliveCount > 0);

                driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyG), RidersHost.KeyUp(KeyboardControl.KeyG)]);
                Assert.True(product.Scenes.ShowingGallery);
                Assert.True(rangeActors.Disposed);
                Assert.Empty(rangeActors.Roster.Here);
                LevelRoster galleryActors = product.Play.Actors!;
                Assert.NotSame(rangeActors, galleryActors);
                Assert.Equal(LevelRoster.GalleryPlace, galleryActors.Place);
                Assert.Equal(Presence.Awake, galleryActors.Roster.PresenceOf(galleryActors.Player));
                Assert.Equal(0, product.Play.Enemies.AliveCount);
                Assert.Equal(1, galleryActors.Roster.Awake.Length);

                driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyG), RidersHost.KeyUp(KeyboardControl.KeyG)]);
                Assert.True(product.Scenes.ShowingLevel);
                Assert.True(galleryActors.Disposed);
                Assert.Empty(galleryActors.Roster.Here);
                LevelRoster returnedActors = product.Play.Actors!;
                Assert.NotSame(galleryActors, returnedActors);
                Assert.Equal(LevelRoster.LevelPlace, returnedActors.Place);
                Assert.Equal(Presence.Awake, returnedActors.Roster.PresenceOf(returnedActors.Player));
                Assert.True(product.Play.Enemies.AliveCount > 0);
                Assert.Equal(7, product.Play.Inventory.Haul);

                // Restart disposes the current LevelRoster and rebuilds a fresh one with restored player vitals and kit.
                product.Restart();
                Assert.True(returnedActors.Disposed);
                Assert.Empty(returnedActors.Roster.Here);
                LevelRoster restartedActors = product.Play.Actors!;
                Assert.NotSame(returnedActors, restartedActors);
                Assert.Equal(LevelRoster.LevelPlace, restartedActors.Place);
                Assert.Equal(Fate.Alive, restartedActors.Ledger.FateOf(restartedActors.Player));
                Assert.Equal(product.Play.Vitals.Health.MaximumValue, product.Play.Vitals.Health.Current);
                Assert.Equal(0, product.Play.Inventory.Haul);
            });
        }
        finally
        {
            host.Call(_ => product.Dispose());
        }
    }

    [Fact]
    public void Stepping_100_awake_actors_in_LevelRoster_allocates_zero_bytes_per_step()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            product.Start();

            LevelScene level = product.Scenes.Level!;
            MechanicsDefinition mechanics = product.Play.Mechanics;
            EnemyCatalog catalog = EnemyCatalog.Load(engine, mechanics, CombatDefinition.Load(engine, mechanics).Actions);
            EnemyKind ripper = catalog.Kind("ripper");
            BodySize enemyBody = new(0.35f, 1.7f);
            BodySize playerBody = product.Walker.BodySize;

            PlayerVitals vitals = new(mechanics, ActorStatFile.Load(engine, PlayerVitals.Path, mechanics));
            using LevelRoster actors = new(LevelRoster.LevelPlace, engine.Spatial, level.Session, vitals, Vector3.Zero, 0f, playerBody);

            const int totalAwake = 100;
            Enemy[] crowd = new Enemy[totalAwake - 1];
            Vector3[] origins = new Vector3[crowd.Length];
            for (int i = 0; i < crowd.Length; i++)
            {
                origins[i] = new Vector3((i % 10) * 1.5f - 7.5f, 0f, (i / 10) * 1.5f - 7.5f);
                crowd[i] = actors.SpawnEnemy(ripper, mechanics, origins[i], 0f, EnemyRole.Resident, enemyBody, settle: false);
            }
            actors.Settle();
            Assert.Equal(totalAwake, actors.Roster.Awake.Length);

            // Give 10 actors an active slow effect (non-expiring over the measurement window) to verify effect stepping stays allocation-free.
            RiderEffect chilled = mechanics.Effect("chilled")!;
            for (int i = 0; i < 10; i++)
                crowd[i].Stats.Effects.Apply(chilled, "bench.chill");

            float phase = 0f;
            void StepAll()
            {
                phase += Dt;
                float dx = MathF.Sin(phase) * 0.25f;
                float dz = MathF.Cos(phase) * 0.25f;
                actors.SyncPlayer(new Vector3(dx, 0f, dz), phase, playerBody);
                for (int i = 0; i < crowd.Length; i++)
                {
                    Vector3 origin = origins[i];
                    actors.SyncTransform(crowd[i].ActorId, new Vector3(origin.X + dx, origin.Y, origin.Z + dz), phase);
                }
                actors.Step(Dt);
            }

            // Warm up JIT, spatial squares, and caches.
            for (int i = 0; i < 30; i++) StepAll();

            const int measuredSteps = 60;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < measuredSteps; i++) StepAll();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(0L, allocated);
            Assert.Equal(totalAwake, actors.Roster.Awake.Length);
        });
    }
}
