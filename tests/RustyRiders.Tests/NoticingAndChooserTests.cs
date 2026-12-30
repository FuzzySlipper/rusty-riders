using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Entities;
using Rusty.Engine.Input;
using RustyRiders.Game;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Levels.Kit;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyWorlds.Actors;
using RustyWorlds.Between;
using RustyWorlds.Developing;
using RustyWorlds.Noticing;
using RustyWorlds.Walking;

namespace RustyRiders.Tests;

/// <summary>
/// Headless behavioral tests over the real Engine and generated levels verifying <see cref="RustyWorlds.Noticing.Noticing"/>,
/// <see cref="Knowledge"/>, <see cref="Chooser{T}"/>, <see cref="EnemyMind"/> (<see cref="IMind"/>), and optional
/// <see cref="Courage"/> integration (#13283).
/// </summary>
public sealed class NoticingAndChooserTests
{
    private const float Dt = (float)RidersHost.FixedDelta;

    [Fact]
    public void Held_waiting_world_freezes_Noticing_awareness_buildup_and_Chooser_timers()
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
            ClearEnemies(actors, enemies);

            (Vector3 playerFeet, Vector3 nearSpot, Vector3 farSpot) = FindOpenSightline(level, actors.Barriers);
            product.Walker.Place(playerFeet, yawDegrees: 0f, onFloor: true);

            // Resident looking straight at the player in open light (~5 m away), plus a chaser in combat with a live Chooser timer.
            Enemy resident = enemies.SpawnAt("ripper", nearSpot, EnemyRole.Resident, yaw: Facing.Yaw(playerFeet - nearSpot));
            Enemy chaser = enemies.SpawnAt("brute", farSpot, EnemyRole.Chaser, yaw: Facing.Yaw(playerFeet - farSpot));

            // Admit a brief movement burst (~0.17 s) so resident enters Uneasy (inside its 0.48 s Warns window)
            // and chaser takes its first Chooser look, then release movement so PlayTime returns to held (rate == 0).
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyW));
            for (int i = 0; i < 10; i++)
            {
                driver.Tick();
                if (resident.Awareness == Awareness.Uneasy && chaser.Mind.Chosen is not null && chaser.Mind.LooksIn > 0.05f)
                    break;
            }
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyW));
            driver.Tick();
            Assert.Equal(0d, driver.GameplayRate);
            Assert.Equal(Awareness.Uneasy, resident.Awareness);
            Assert.NotNull(chaser.Mind.Chosen);

            double clockBefore = enemies.Perception!.Clock;
            Aware? awareBefore = enemies.Noticing!.Of(resident.WatcherId, EnemyNoticing.PlayerSubjectId);
            Assert.NotNull(awareBefore);
            double sumBefore = awareBefore.Sum;
            Awareness howBefore = resident.Awareness;
            float looksInBefore = chaser.Mind.LooksIn;
            Assert.True(looksInBefore > 0f, "Expected chaser Chooser to have positive time remaining until next look.");

            // Run 60 held host frames while looking around with mouse deltas: world time does not admit any step.
            for (int i = 0; i < 60; i++)
            {
                driver.Tick(input: RidersHost.PointerDelta(2f, 0f));
                Assert.Equal(0d, driver.GameplayRate);
            }

            Assert.Equal(clockBefore, enemies.Perception.Clock);
            Assert.Equal(sumBefore, enemies.Noticing.Of(resident.WatcherId, EnemyNoticing.PlayerSubjectId)!.Sum);
            Assert.Equal(howBefore, resident.Awareness);
            Assert.Equal(looksInBefore, chaser.Mind.LooksIn);

            // Verify Noticing.Explain probes active scene lights cleanly for residents.
            Assert.NotNull(enemies.Noticing.Explain(resident.WatcherId, EnemyNoticing.PlayerSubjectId));

            // Now admit world time via Wait (T): clock advances, resident progresses Uneasy -> Knows, and Chooser timer moves.
            bool sawKnows = false;
            bool chooserMoved = false;
            for (int burst = 0; burst < 4 && !sawKnows; burst++)
            {
                driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyT));
                driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyT));
                for (int i = 0; i < 45 && product.PlayTime.ByHand; i++)
                {
                    driver.Tick();
                    if (chaser.Mind.LooksIn != looksInBefore) chooserMoved = true;
                    if (resident.Awareness == Awareness.Knows)
                    {
                        sawKnows = true;
                        break;
                    }
                }
            }

            Assert.True(enemies.Perception.Clock > clockBefore, "Expected admitted wait steps to advance Noticing clock.");
            Assert.True(chooserMoved, "Expected admitted wait steps to advance Chooser look-again timer.");
            Assert.True(sawKnows, $"Expected resident to progress Uneasy -> Knows once world time resumed, got {resident.Awareness}.");
            Assert.True(resident.Aware);
            Assert.NotEmpty(enemies.Knowledge!.Of(resident.WatcherId, enemies.Perception.Clock));
        });
    }

    [Fact]
    public void Stepping_behind_corner_while_uneasy_prevents_Knows_and_triggers_last_seen_investigation()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            product.Start();

            LevelScene level = product.Scenes.Level!;
            LevelRoster actors = product.Play.Actors!;
            EnemyDirector enemies = product.Play.Enemies;
            enemies.SetChase(999f);
            ClearEnemies(actors, enemies);

            (Vector3 residentSpot, Vector3 peekSpot, Vector3 hiddenSpot) = FindDoorwayPeekCorner(level, actors.Barriers);
            Assert.False(actors.Barriers.Stops(Reaching.Look, residentSpot + Vector3.UnitY * 1.4f, peekSpot + Vector3.UnitY * 1.4f));
            Assert.True(actors.Barriers.Stops(Reaching.Look, residentSpot + Vector3.UnitY * 1.4f, hiddenSpot + Vector3.UnitY * 1.4f));

            // Player steps into the doorway peek spot in view of the resident.
            product.Walker.Place(peekSpot, yawDegrees: 0f, onFloor: true);
            Enemy resident = enemies.SpawnAt("ripper", residentSpot, EnemyRole.Resident, yaw: Facing.Yaw(peekSpot - residentSpot));
            Assert.Equal(Awareness.Unaware, resident.Awareness);

            // Step in fixed ticks until the resident becomes Uneasy (first glimpse inside Warns window).
            bool becameUneasy = false;
            for (int step = 0; step < 60; step++)
            {
                enemies.Step(Dt);
                if (resident.Awareness == Awareness.Uneasy)
                {
                    becameUneasy = true;
                    break;
                }
            }
            Assert.True(becameUneasy, $"Expected resident to become Uneasy on doorway peek, got {resident.Awareness}.");
            Assert.False(resident.Aware, "Resident must stay Uneasy (not Knows) during the warning window.");
            Assert.NotNull(resident.InvestigateAt);
            Assert.True(PlanarDistance(resident.InvestigateAt.Value, peekSpot) < 1.0f);

            // Player ducks back behind the corner out of sight before Warns completes.
            product.Walker.Place(hiddenSpot, yawDegrees: 0f, onFloor: true);
            Vector3 residentStart = resident.Feet;
            bool everKnew = false;
            bool sawSearch = false;
            float closestToPeek = PlanarDistance(residentStart, peekSpot);

            // Step 2.5 s: resident must NOT reach Knows, and must investigate toward the last-seen peek spot via Pursuit.
            for (int step = 0; step < 150; step++)
            {
                enemies.Step(Dt);
                if (resident.Awareness == Awareness.Knows) everKnew = true;
                if (resident.Pursuit.State == PursuitState.Search) sawSearch = true;
                float distToPeek = PlanarDistance(resident.Feet, peekSpot);
                if (distToPeek < closestToPeek) closestToPeek = distToPeek;
                // Stop once the resident reaches the peek area (before rounding far enough to stumble upon hiddenSpot).
                if (distToPeek < 1.8f) break;
            }

            Assert.False(everKnew, "Stepping back behind the corner while Uneasy should prevent full Knows detection.");
            Assert.True(sawSearch, $"Expected uneasy resident to investigate LastSeen via PursuitState.Search, got {resident.Pursuit.State}.");
            Assert.True(closestToPeek < PlanarDistance(residentStart, peekSpot) - 1.0f,
                $"Expected resident to move toward last-seen peek spot ({PlanarDistance(residentStart, peekSpot):0.0} m -> {closestToPeek:0.0} m).");
        });
    }

    [Fact]
    public void Firing_gun_alerts_resident_around_doorway_via_Noticing_sound_and_crouch_stays_quiet()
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
            ClearEnemies(actors, enemies);

            (Vector3 residentSpot, Vector3 aroundCornerSpot, Vector3 doorwayCentre) = FindDoorwaySoundPair(level, actors.Barriers);
            // Confirm solid wall blocks direct line of sight between shooter and resident, while WalkGrid routes through the doorway.
            Assert.True(actors.Barriers.Stops(Reaching.Look, residentSpot + Vector3.UnitY * 1.4f, aroundCornerSpot + Vector3.UnitY * 1.4f));
            Assert.Equal(NavigationPathOutcome.Reached, level.Navigation.Route(aroundCornerSpot, residentSpot).Outcome);

            // Spawn resident inside the room facing away from the doorway so sight cannot trigger it.
            float awayYaw = Facing.Yaw(residentSpot - doorwayCentre);
            Enemy resident = enemies.SpawnAt("gunner", residentSpot, EnemyRole.Resident, yaw: awayYaw);

            // 1. Crouched quiet movement around the corner does not alert the resident.
            product.Walker.Place(aroundCornerSpot, yawDegrees: 0f, onFloor: true, crouched: true);
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyW));
            for (int i = 0; i < 20; i++) driver.Tick();
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyW));
            Assert.Equal(Awareness.Unaware, resident.Awareness);

            // 2. Stand back at the corridor spot around the doorway and fire the laser flintlock.
            product.Walker.Place(aroundCornerSpot, RustyRiders.Game.Player.Walker.YawDegreesToward(aroundCornerSpot, aroundCornerSpot - Vector3.UnitZ), onFloor: true);
            product.Play.Combat.EquipAllAndRefill();
            SelectWeapon(product, "laser-flintlock");
            Assert.NotNull(product.Play.Combat.Use());

            bool heardAroundCorner = false;
            bool usedRoundCornerPath = false;
            bool enteredSearch = false;
            bool recordedInKnowledge = false;
            Vector3 residentStart = resident.Feet;
            for (int i = 0; i < 120; i++)
            {
                if (product.Play.Combat.Busy || product.PlayTime.ByHand)
                {
                    driver.Tick();
                }
                else
                {
                    driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyT));
                    driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyT));
                }

                Aware? aware = enemies.Noticing!.Of(resident.WatcherId, EnemyNoticing.PlayerSubjectId);
                if (resident.Awareness >= Awareness.Uneasy && aware?.Why?.How == How.Heard)
                {
                    heardAroundCorner = true;
                    if (aware.Why.Each.Any(inf => inf.Name == "round the corner"))
                        usedRoundCornerPath = true;
                }
                if (resident.Pursuit.State == PursuitState.Search)
                    enteredSearch = true;
                if (enemies.Knowledge!.Of(resident.WatcherId, enemies.Perception!.Clock).Any(l => l.How == How.Heard && l.Account.What == "flintlock-shot"))
                    recordedInKnowledge = true;

                if (heardAroundCorner && usedRoundCornerPath && enteredSearch && recordedInKnowledge
                    && PlanarDistance(resident.Feet, residentStart) > 0.6f)
                    break;
            }

            Assert.True(heardAroundCorner,
                $"Expected gunshot around doorway to alert resident via Noticing sound (awareness={resident.Awareness}, why={resident.AwarenessWhy}).");
            Assert.True(usedRoundCornerPath,
                $"Expected sound behind solid wall to propagate via WalkGrid 'round the corner' path (why={resident.AwarenessWhy}).");
            Assert.True(enteredSearch,
                $"Expected alerted resident to walk toward gunshot via PursuitState.Search (state={resident.Pursuit.State}).");
            Assert.True(recordedInKnowledge,
                "Expected Noticing Dawn to record the heard flintlock-shot in Knowledge.");
            Assert.True(PlanarDistance(resident.Feet, residentStart) > 0.5f,
                "Expected resident to move toward the doorway gunshot location.");

            // 3. Verify sprinting footsteps propagate sound through Noticing when close behind an out-of-sight resident.
            ClearEnemies(actors, enemies);
            Enemy listener = enemies.SpawnAt("ripper", residentSpot, EnemyRole.Resident, yaw: awayYaw);
            Vector3 sprintOrigin = level.Navigation.Nearest(residentSpot - Facing.Forward(awayYaw) * 4.5f) ?? residentSpot;
            product.Walker.Place(sprintOrigin, yawDegrees: 0f, onFloor: true);
            // Drive admitted steps with sprinting cue over 2 m of travel so sprint footsteps emit through Noticing.
            PlayerSenseCue sprintCue = new(new Vector3(0f, 0f, -6.5f), Crouched: false, Sprinting: true);
            for (int i = 0; i < 30; i++)
                enemies.Perception!.Step(Dt, in sprintCue);
            Assert.True(listener.Awareness >= Awareness.Uneasy,
                $"Expected sprinting footsteps behind resident to alert it via Noticing (awareness={listener.Awareness}, share={listener.AwarenessShare:0.00}).");
        });
    }

    [Fact]
    public void Chasers_spawn_aware_and_pursue_immediately_while_range_wanderers_stay_unalerted()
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
            ClearEnemies(actors, enemies);

            // Trigger an escalating chase wave at the entry portal.
            enemies.SetChase(0f);
            enemies.Step(Dt);

            Assert.NotEmpty(enemies.Roster);
            Enemy[] wave = [.. enemies.Roster];
            Assert.All(wave, chaser =>
            {
                Assert.Equal(EnemyRole.Chaser, chaser.Role);
                Assert.Equal(Awareness.Knows, chaser.Awareness);
                Assert.True(chaser.Aware);
                Assert.NotNull(chaser.Mind.Chosen);
                Assert.False(string.IsNullOrWhiteSpace(chaser.Mind.DecisionReason));
            });

            // Place the player away from the entry portal and step: chasers immediately pursue without any Noticing buildup.
            Vector3 distantSpot = level.Points.Rifts
                .Select(r => r.Feet)
                .OrderByDescending(r => PlanarDistance(r, level.Points.Entry))
                .First();
            product.Walker.Place(distantSpot, yawDegrees: 0f, onFloor: true);
            Vector3[] startFeet = [.. wave.Select(c => c.Feet)];
            for (int i = 0; i < 45; i++) enemies.Step(Dt);
            Assert.True(wave.Zip(startFeet).Any(p => PlanarDistance(p.First.Feet, p.Second) > 0.8f),
                "Expected newly spawned chasers to pursue the player immediately.");

            // Switch to the Combat Range (K): passive wanderers stay Unaware even when stared at and shot beside.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            Assert.True(product.Scenes.ShowingRange);
            Assert.NotEmpty(enemies.Roster);

            Enemy wanderer = enemies.Roster[0];
            Assert.Equal(EnemyRole.Wanderer, wanderer.Role);
            Vector3 frontOfWanderer = wanderer.Feet + Facing.Forward(wanderer.Yaw) * 2.5f;
            product.Walker.Place(frontOfWanderer, RustyRiders.Game.Player.Walker.YawDegreesToward(frontOfWanderer, wanderer.Feet), onFloor: true);
            SelectWeapon(product, "laser-flintlock");
            // Aim slightly beside the wanderer and fire so sound propagates without killing it.
            product.Walker.Place(frontOfWanderer, RustyRiders.Game.Player.Walker.YawDegreesToward(frontOfWanderer, wanderer.Feet) + 30f, onFloor: true);
            Assert.NotNull(product.Play.Combat.Use());
            for (int i = 0; i < 60; i++)
            {
                if (product.Play.Combat.Busy) driver.Tick();
                else enemies.Step(Dt);
            }

            Assert.All(enemies.Roster, w =>
            {
                Assert.Equal(EnemyRole.Wanderer, w.Role);
                Assert.Equal(Awareness.Unaware, w.Awareness);
                Assert.False(w.Aware);
                Assert.Equal(DoingIs.Free, w.Doing.Is);
            });
        });
    }

    [Fact]
    public void Chooser_picks_valid_moves_by_distance_LOS_turn_and_blast_and_exposes_Inspector_reasons()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // Use open Range courtyard for exact distance, turn, blast, and IMind inspection checks.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            LevelRoster actors = product.Play.Actors!;
            CombatStrikes combat = product.Play.Strikes!;
            EnemyDirector enemies = product.Play.Enemies;
            ClearEnemies(actors, enemies);

            Vector3 playerSpot = new(0f, 0f, 6f);
            product.Walker.Place(playerSpot, yawDegrees: 0f, onFloor: true);

            // 1. Far Ripper (10 m away): picks 'chase', records why attacks couldn't run ('too far').
            Enemy farRipper = enemies.SpawnAt("ripper", new Vector3(0f, 0f, -4f), EnemyRole.Chaser, yaw: MathF.PI);
            Assert.True(actors.Roster.TryGet(farRipper.ActorId, out Actor? farActor));
            Assert.True(farActor.TryGet(out IMind? attachedMind));
            Assert.Same(farRipper.Mind, attachedMind);

            enemies.Step(Dt);
            Assert.Equal("chase", farRipper.Mind.Chosen?.Name);
            Assert.Contains("too far", farRipper.Mind.DecisionReason, StringComparison.Ordinal);

            // 2. Mid-close Ripper (3.0 m away, clear LOS, has turn): picks 'pounce-lunge' over 'quick-claw' (too far) and 'chase'.
            ClearEnemies(actors, enemies);
            Enemy pouncer = enemies.SpawnAt("ripper", new Vector3(0f, 0f, 3.0f), EnemyRole.Chaser, yaw: MathF.PI);
            enemies.Step(Dt);
            Assert.Equal("pounce-lunge", pouncer.Mind.Chosen?.Name);
            Assert.Contains("quick-claw", pouncer.Mind.DecisionReason, StringComparison.Ordinal);
            Assert.Contains("too far", pouncer.Mind.DecisionReason, StringComparison.Ordinal);

            // 3. Up-close Ripper (1.7 m away, clear LOS, has turn): picks 'quick-claw' and delivers Strikes News ('Began') into IMind.
            ClearEnemies(actors, enemies);
            Enemy slasher = enemies.SpawnAt("ripper", new Vector3(0f, 0f, 4.3f), EnemyRole.Chaser, yaw: MathF.PI);
            enemies.Step(Dt);
            Assert.Equal("quick-claw", slasher.Mind.Chosen?.Name);
            Assert.True(slasher.Mind.NewsCount > 0, "Expected Strikes.Begin to deliver News to enemy IMind.");

            // 4. Turn-denied Ripper (~3.0 m away while Pressure's AtOnce (2) slots are occupied by 2 brutes): picks 'flank' with 'not their turn'!
            ClearEnemies(actors, enemies);
            Enemy bruteA = enemies.SpawnAt("brute", new Vector3(-1.4f, 0f, 4.3f), EnemyRole.Chaser, yaw: MathF.PI);
            Enemy bruteB = enemies.SpawnAt("brute", new Vector3(1.4f, 0f, 4.3f), EnemyRole.Chaser, yaw: MathF.PI);
            ActionDefinition slam = product.Play.Combat.Action("brute-slam")!;
            Assert.True(combat.BeginEnemy(bruteA, slam, actors.Player));
            // Advance past Pressure.Apart (0.35 s) so the second brute can legitimately claim the 2nd AtOnce slot!
            for (int i = 0; i < 24; i++) combat.Step(Dt);
            Assert.True(combat.BeginEnemy(bruteB, slam, actors.Player));
            Enemy flanker = enemies.SpawnAt("ripper", new Vector3(0f, 0f, 3.0f), EnemyRole.Chaser, yaw: MathF.PI);
            enemies.Step(Dt);
            Assert.Equal("flank", flanker.Mind.Chosen?.Name);
            Assert.Contains("not their turn", flanker.Mind.DecisionReason, StringComparison.Ordinal);

            // 5. Harm.Hurt and Blasts.AboutToGoOff deliver News directly to IMind on the roster actor.
            int newsBeforeHurt = flanker.Mind.NewsCount;
            actors.Harm.Hurt(flanker.ActorId, new Blow(5, "test-poke", actors.Player));
            Assert.True(flanker.Mind.NewsCount > newsBeforeHurt);
            Assert.Equal(NewsKind.Hurt, flanker.Mind.LastNews?.Kind);

            Charge testBomb = new(new Attack("test-bomb", 5f, 0f, 0f) { Push = 1f, As = Reaching.Spell });
            Assert.True(combat.Blasts.Lights(new Lit(testBomb, actors.Place, flanker.Feet + new Vector3(1f, 0.2f, 0f), actors.Player) { Fuse = 1.0f }));
            for (int i = 0; i < 15 && !flanker.Mind.HasBlastThreat; i++)
                combat.Step(Dt);
            Assert.True(flanker.Mind.HasBlastThreat, "Expected Blasts.Warns to deliver NewsKind.AboutToGoOff to enemy IMind.");
            Assert.Equal(NewsKind.AboutToGoOff, flanker.Mind.LastNews?.Kind);

            // 6. Describe() and RustyWorlds.Developing.Inspector expose plain-text decision + perception lines (ready for #13284).
            string[] lines = [.. enemies.Describe(playerSpot)];
            Assert.Contains(lines, l => l.Contains("[flank:", StringComparison.Ordinal) && l.Contains("not their turn", StringComparison.Ordinal));

            Inspector inspector = new(
                actors.Roster,
                actors.Ledger,
                id => actors.TryGetRider(id, out RiderActor r) ? r.Name : id.ToString(),
                at => string.Create(CultureInfo.InvariantCulture, $"{at:0.0} s"),
                () => actors.Player,
                new WhatTheySense(enemies.Noticing!, id => actors.TryGetRider(id, out RiderActor r) && r.Enemy is { } e ? e.WatcherId : null, EnemyNoticing.PlayerSubjectId),
                new WhatTheyKnow(enemies.Knowledge!, id => actors.TryGetRider(id, out RiderActor r) && r.Enemy is { } e ? e.WatcherId : null));
            Inspected report = inspector.Of(flanker.ActorId);
            Assert.Contains(report.Lines, line => line.About == About.Why && line.Line.Contains("circling for an opening", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Already_facing_resident_emits_visible_uneasy_warning_cue_before_Knows()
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
            EnemyDirector enemies = product.Play.Enemies;
            ClearEnemies(actors, enemies);

            Vector3 playerSpot = new(0f, 0f, 6f);
            Vector3 residentSpot = new(0f, 0f, -2f);
            product.Walker.Place(playerSpot, yawDegrees: 0f, onFloor: true);

            // Spawn resident ALREADY facing straight toward the player (no turn needed during Uneasy).
            float facingPlayerYaw = Facing.Yaw(playerSpot - residentSpot);
            Enemy resident = enemies.SpawnAt("ripper", residentSpot, EnemyRole.Resident, yaw: facingPlayerYaw);
            ulong alertId = EnemyView.AlertObjectId(resident.ActorId);

            Assert.Equal(Awareness.Unaware, resident.Awareness);
            Assert.DoesNotContain(enemies.Facts(), f => f.ObjectId == alertId);

            // Step until the resident crosses into Uneasy (before Knows) and verify the overhead warning marker publishes.
            bool sawUneasyMarker = false;
            float firstScale = 0f;
            float laterScale = 0f;
            for (int i = 0; i < 600 && resident.Awareness != Awareness.Knows; i++)
            {
                enemies.Step(Dt);
                if (resident.Awareness == Awareness.Uneasy)
                {
                    AppearanceFact[] facts = [.. enemies.Facts()];
                    AppearanceFact marker = Assert.Single(facts, f => f.ObjectId == alertId);
                    Assert.True(marker.Visible);
                    Assert.True(marker.Transform.Translation.Y > resident.Feet.Y + resident.Body.Height,
                        "Expected Uneasy warning marker above the resident's head.");
                    if (!sawUneasyMarker)
                    {
                        sawUneasyMarker = true;
                        firstScale = marker.Transform.Scale.X;
                    }
                    else
                    {
                        laterScale = marker.Transform.Scale.X;
                    }
                }
            }

            Assert.True(sawUneasyMarker, "Expected already-facing resident to publish visible Uneasy warning marker before Knows.");
            Assert.True(laterScale >= firstScale, "Expected Uneasy marker to grow as suspicion rises.");
            Assert.Equal(Awareness.Knows, resident.Awareness);
            Assert.DoesNotContain(enemies.Facts(), f => f.ObjectId == alertId);
        });
    }

    [Fact]
    public void Sight_rule_enforces_authored_field_of_view_for_shipped_kinds()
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
            EnemyDirector enemies = product.Play.Enemies;
            ClearEnemies(actors, enemies);

            // Quiet standing player 6 m away at 65° off the resident's forward axis (-Z, yaw 0):
            // outside gunner & brute 120° FOV (±60° half-angle), inside ripper 140° FOV (±70° half-angle).
            Vector3 residentSpot = new(0f, 0f, 2f);
            float offAxisRad = 65f * MathF.PI / 180f;
            Vector3 playerSpot = residentSpot + new Vector3(MathF.Sin(offAxisRad) * 6f, 0f, -MathF.Cos(offAxisRad) * 6f);
            product.Walker.Place(playerSpot, yawDegrees: 0f, onFloor: true);

            Enemy gunner = enemies.SpawnAt("gunner", residentSpot, EnemyRole.Resident, yaw: 0f);
            Enemy brute = enemies.SpawnAt("brute", residentSpot + new Vector3(-2f, 0f, 0f), EnemyRole.Resident, yaw: 0f);
            for (int i = 0; i < 180; i++) enemies.Step(Dt);

            Assert.Equal(Awareness.Unaware, gunner.Awareness);
            Assert.Equal(0f, gunner.AwarenessShare);
            Assert.Equal(Awareness.Unaware, brute.Awareness);
            Assert.Equal(0f, brute.AwarenessShare);
            string? gunnerWhy = enemies.Noticing!.Explain(gunner.WatcherId, EnemyNoticing.PlayerSubjectId)?.ToString();
            Assert.NotNull(gunnerWhy);
            Assert.Contains("outside field of view", gunnerWhy, StringComparison.Ordinal);

            // Same 65° angle for a ripper (140° FOV -> ±70° half-angle): sees the player in peripheral vision and progresses to Knows.
            ClearEnemies(actors, enemies);
            Enemy ripper = enemies.SpawnAt("ripper", residentSpot, EnemyRole.Resident, yaw: 0f);
            enemies.Step(Dt);
            Reason? ripperReason = enemies.Noticing.Explain(ripper.WatcherId, EnemyNoticing.PlayerSubjectId);
            Assert.NotNull(ripperReason);
            Assert.True(ripperReason.Comes > 0f, $"Expected ripper (140° FOV) to gain sight at 65° off axis; got '{ripperReason}'.");
            bool sawUneasy = false;
            for (int i = 0; i < 600 && ripper.Awareness != Awareness.Knows; i++)
            {
                enemies.Step(Dt);
                if (ripper.Awareness == Awareness.Uneasy) sawUneasy = true;
            }
            Assert.True(sawUneasy, "Expected ripper at 65° off axis to pass through Uneasy.");
            Assert.Equal(Awareness.Knows, ripper.Awareness);
        });
    }

    [Fact]
    public void Chooser_rejects_in_range_attack_when_wall_blocks_line_of_sight_and_picks_alternative()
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
            ClearEnemies(actors, enemies);

            (Vector3 shooterSpot, Vector3 clearPlayer, Vector3 blockedPlayer) = FindGunnerLosPair(level, actors.Barriers);

            // 1. Clear-LOS counterpart (> 9 m keepAway, <= 22 m attackRange): turn-eligible gunner picks 'bolt'.
            product.Walker.Place(clearPlayer, yawDegrees: 0f, onFloor: true);
            Enemy clearGunner = enemies.SpawnAt("gunner", shooterSpot, EnemyRole.Chaser, yaw: Facing.Yaw(clearPlayer - shooterSpot));
            enemies.Step(Dt);
            Assert.Equal("bolt", clearGunner.Mind.Chosen?.Name);

            // 2. Wall-blocked counterpart at an in-range, turn-eligible spot: Chooser rejects 'bolt' for lack of sight and picks 'advance'.
            ClearEnemies(actors, enemies);
            product.Walker.Place(blockedPlayer, yawDegrees: 0f, onFloor: true);
            Enemy blockedGunner = enemies.SpawnAt("gunner", shooterSpot, EnemyRole.Chaser, yaw: Facing.Yaw(blockedPlayer - shooterSpot));
            Assert.True(actors.Barriers.Stops(Reaching.Look, blockedGunner.Eye, product.Walker.EyePosition),
                "Expected solid level wall to block LOS between gunner and player.");
            Assert.True(PlanarDistance(shooterSpot, blockedPlayer) <= blockedGunner.Kind.AttackRange,
                "Expected blocked player to remain within gunner AttackRange.");

            enemies.Step(Dt);
            Assert.NotEqual("bolt", blockedGunner.Mind.Chosen?.Name);
            Assert.Equal("advance", blockedGunner.Mind.Chosen?.Name);
            Assert.Contains("bolt", blockedGunner.Mind.DecisionReason, StringComparison.Ordinal);
            Assert.Contains("no clear line", blockedGunner.Mind.DecisionReason, StringComparison.Ordinal);
        });
    }

    private static (Vector3 Shooter, Vector3 ClearPlayer, Vector3 BlockedPlayer) FindGunnerLosPair(LevelScene level, Barriers barriers)
    {
        foreach (PlanDoorway doorway in level.Plan.Doorways)
        {
            Vector3 rawDoor = new(-doorway.Centre.X, 0f, doorway.Centre.Y);
            Vector3 intoRoom = Vector3.Normalize(new(-doorway.IntoRoom.X, 0f, doorway.IntoRoom.Y));
            Vector3 perp = new(-intoRoom.Z, 0f, intoRoom.X);
            if (level.Navigation.Nearest(rawDoor) is not Vector3 doorCentre || PlanarDistance(doorCentre, rawDoor) > 1.5f)
                continue;

            foreach (float roomDepth in new[] { 4.5f, 5.5f, 6.5f, 3.5f })
            {
                if (level.Navigation.Nearest(doorCentre + intoRoom * roomDepth) is not Vector3 shooter) continue;
                if (PlanarDistance(shooter, doorCentre + intoRoom * roomDepth) > 0.8f) continue;

                // Clear player 9.5..20 m away along the open doorway sightline (beyond gunner KeepAway 9 m, within AttackRange 22 m).
                Vector3? clearSpot = null;
                foreach (float corrDepth in new[] { 5.5f, 6.5f, 7.5f, 8.5f, 4.5f })
                {
                    if (level.Navigation.Nearest(doorCentre - intoRoom * corrDepth) is not Vector3 candidate) continue;
                    float dist = PlanarDistance(shooter, candidate);
                    if (dist < 9.5f || dist > 20.0f) continue;
                    if (!barriers.Stops(Reaching.Look, shooter + Vector3.UnitY * 1.4f, candidate + Vector3.UnitY * 1.4f))
                    {
                        clearSpot = candidate;
                        break;
                    }
                }
                if (clearSpot is not Vector3 clear) continue;

                // Blocked player within gunner AttackRange (9.5..20 m) behind the flanking wall.
                foreach (float sideSign in new[] { 1f, -1f })
                {
                    foreach (float corrDepth in new[] { 4.5f, 5.5f, 6.5f, 7.5f, 3.5f })
                    {
                        foreach (float side in new[] { 3.5f, 4.5f, 5.5f, 6.5f, 7.5f })
                        {
                            Vector3 probe = doorCentre - intoRoom * corrDepth + perp * (sideSign * side);
                            if (level.Navigation.Nearest(probe) is not Vector3 blocked) continue;
                            if (PlanarDistance(blocked, probe) > 0.9f) continue;
                            float dist = PlanarDistance(shooter, blocked);
                            if (dist < 9.5f || dist > 20.0f) continue;
                            if (barriers.Stops(Reaching.Look, shooter + Vector3.UnitY * 1.4f, blocked + Vector3.UnitY * 1.4f))
                                return (shooter, clear, blocked);
                        }
                    }
                }
            }
        }
        throw new InvalidOperationException("Could not find clear vs wall-blocked in-range gunner positions on the generated level.");
    }

    [Fact]
    public void Optional_Courage_wavers_then_flees_via_Fleeing_Refuge_while_chasers_and_brutes_stay_fearless()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            // Open Range courtyard gives plenty of room for Refuge flee vectors in every direction.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            LevelRoster actors = product.Play.Actors!;
            EnemyDirector enemies = product.Play.Enemies;
            ClearEnemies(actors, enemies);

            Vector3 playerSpot = new(0f, 0f, 6f);
            product.Walker.Place(playerSpot, yawDegrees: 0f, onFloor: true);

            // 1. Resident gunner has Courage configured in kinds.json (appliesToChasers: false).
            Enemy residentGunner = enemies.SpawnAt("gunner", new Vector3(0f, 0f, -2f), EnemyRole.Resident, yaw: MathF.PI);
            Assert.NotNull(residentGunner.Mind.Courage);
            Assert.Equal(Heart.Steady, residentGunner.Mind.Heart);

            // Wound resident gunner heavily (leaving ~10% HP) -> wakes it via Harm.Hurt + drops Courage sum below Breaks (20).
            int heavyDamage = residentGunner.Health - Math.Max(1, (int)(residentGunner.MaxHealth * 0.1f));
            actors.Harm.Hurt(residentGunner.ActorId, new Blow(heavyDamage, "heavy-shot", actors.Player));
            Assert.True(residentGunner.Aware);

            // Must waver first (WaversFor = 0.8 s) before breaking!
            enemies.Step(Dt);
            Assert.Equal(Heart.Wavering, residentGunner.Mind.Heart);
            Assert.NotNull(residentGunner.Mind.HeartReason);
            Assert.Contains("wavering", residentGunner.Mind.HeartReason, StringComparison.Ordinal);

            // Advance past WaversFor (0.8 s) -> breaks, Chooser picks 'flee', Pursuit runs Fleeing.Refuge away from player!
            float distAtBreak = PlanarDistance(residentGunner.Feet, playerSpot);
            bool sawBroken = false;
            bool sawFleeState = false;
            for (int step = 0; step < 140; step++)
            {
                enemies.Step(Dt);
                if (residentGunner.Mind.Heart == Heart.Broken) sawBroken = true;
                if (residentGunner.Pursuit.State == PursuitState.Flee) sawFleeState = true;
            }
            float distAfterFlee = PlanarDistance(residentGunner.Feet, playerSpot);
            Assert.True(sawBroken, $"Expected badly wounded resident gunner to break after wavering (heart={residentGunner.Mind.Heart}, why={residentGunner.Mind.HeartReason}).");
            Assert.True(sawFleeState, $"Expected broken gunner to enter PursuitState.Flee (state={residentGunner.Pursuit.State}, chosen={residentGunner.Mind.Chosen?.Name}).");
            Assert.Equal("flee", residentGunner.Mind.Chosen?.Name);
            Assert.Contains("heart broken", residentGunner.Mind.DecisionReason, StringComparison.Ordinal);
            Assert.True(distAfterFlee > distAtBreak + 2.0f,
                $"Expected fleeing gunner to run away toward Refuge ({distAtBreak:0.0} m -> {distAfterFlee:0.0} m).");

            // 2. Chase-wave gunner (EnemyRole.Chaser) stays fearless even at 10% HP.
            Enemy chaserGunner = enemies.SpawnAt("gunner", new Vector3(-3f, 0f, -2f), EnemyRole.Chaser, yaw: MathF.PI);
            Assert.Null(chaserGunner.Mind.Courage);
            actors.Harm.Hurt(chaserGunner.ActorId, new Blow(chaserGunner.Health - 2, "heavy-shot", actors.Player));

            // 3. Resident brute (no courage authored) stays fearless even at 10% HP.
            Enemy residentBrute = enemies.SpawnAt("brute", new Vector3(3f, 0f, 1f), EnemyRole.Resident, yaw: MathF.PI);
            Assert.Null(residentBrute.Mind.Courage);
            actors.Harm.Hurt(residentBrute.ActorId, new Blow(residentBrute.Health - 5, "heavy-shot", actors.Player));

            for (int step = 0; step < 90; step++)
                enemies.Step(Dt);

            Assert.Equal(Heart.Steady, chaserGunner.Mind.Heart);
            Assert.NotEqual(PursuitState.Flee, chaserGunner.Pursuit.State);
            Assert.Equal(Heart.Steady, residentBrute.Mind.Heart);
            Assert.NotEqual(PursuitState.Flee, residentBrute.Pursuit.State);
        });
    }

    [Fact]
    public void Authored_tactics_courage_and_noticing_validation_is_strict_and_backwards_compatible()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            MechanicsDefinition mechanics = MechanicsDefinition.Load(engine);
            ActionCatalog actions = ActionCatalog.Load(engine, mechanics);

            // Legacy EnemyKind JSON without tactics/chooser/courage/noticing deserializes cleanly and synthesizes default tactics.
            const string legacyKindJson = """
            {
              "kinds": [
                {
                  "id": "legacy-stalker",
                  "name": "Stalker",
                  "look": { "size": [0.8, 1.7, 0.8], "color": [0.5, 0.5, 0.5], "windupColor": [1, 1, 1] },
                  "stats": { "attributes": { "might": 5, "agility": 5, "focus": 1, "grit": 5 }, "bases": {}, "resistances": {}, "initial": {} },
                  "action": "ripper-claw",
                  "attackRange": 2.0,
                  "keepAway": 0,
                  "speed": 4.0,
                  "sight": 20,
                  "fieldOfViewDegrees": 120,
                  "hearing": 8
                }
              ]
            }
            """;
            EnemyKindFile? legacy = JsonSerializer.Deserialize(legacyKindJson, EnemyJson.Default.EnemyKindFile);
            Assert.NotNull(legacy);
            EnemyKind kind = Assert.Single(legacy.Kinds);
            kind.Validate("kinds[0]", mechanics, actions);
            Assert.Null(kind.Tactics);
            Assert.Null(kind.Courage);
            Assert.True(kind.EffectiveTactics.Length >= 2);

            // Invalid courage (breaks > wavers) fails strict Authored validation.
            EnemyKind badCourage = kind with { Courage = new EnemyCourageTuning(Wavers: 25f, Breaks: 35f) };
            Assert.Throws<InvalidOperationException>(() => badCourage.Validate("kinds[0]", mechanics, actions));

            // Attack tactic referencing unknown action fails strict validation.
            EnemyKind badAction = kind with { Tactics = [new EnemyTactic("bogus", TacticKind.Attack, 50f, Action: "no-such-action")] };
            Assert.Throws<InvalidOperationException>(() => badAction.Validate("kinds[0]", mechanics, actions));

            // Unknown JSON field is rejected by UnmappedMemberHandling.Disallow.
            const string unknownFieldJson = """
            {
              "ambientLightFloor": 0.5,
              "bogusNoticingField": 123
            }
            """;
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(unknownFieldJson, EnemyJson.Default.EnemyPerceptionTuning));
        });
    }

    // --- Level Geometry Helpers ---

    private static void ClearEnemies(LevelRoster actors, EnemyDirector enemies)
    {
        foreach (Enemy existing in enemies.Roster.ToArray())
            actors.RemoveActor(existing.ActorId, "test-clear");
        actors.Settle();
        enemies.TakeFallen();
    }

    private static void SelectWeapon(RustyRidersProduct product, string itemId)
    {
        int index = product.Play.Inventory.Weapons
            .Select((item, i) => (item, i))
            .First(entry => entry.item.Id == itemId).i;
        product.Play.Combat.Select(index);
        Assert.Equal(itemId, product.Play.Combat.Held.Item.Id);
    }

    private static float PlanarDistance(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    private static (Vector3 Player, Vector3 Near, Vector3 Far) FindOpenSightline(LevelScene level, Barriers barriers)
    {
        List<Vector3> origins =
        [
            level.Points.Arrival,
            .. level.Points.Residents,
            .. level.Points.Caches,
            .. level.Plan.Rooms.Select(r => new Vector3(-(r.Min.X + r.Max.X) * 0.5f, 0f, (r.Min.Y + r.Max.Y) * 0.5f)),
        ];
        Vector3[] dirs = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ];
        foreach (Vector3 raw in origins)
        {
            if (level.Navigation.Nearest(raw) is not Vector3 start) continue;
            foreach (Vector3 dir in dirs)
            {
                if (level.Navigation.Nearest(start + dir * 5.0f) is not Vector3 near
                    || PlanarDistance(near, start + dir * 5.0f) > 0.8f) continue;
                if (level.Navigation.Nearest(start + dir * 9.5f) is not Vector3 far
                    || PlanarDistance(far, start + dir * 9.5f) > 0.8f) continue;
                if (!barriers.Stops(Reaching.Look, start + Vector3.UnitY * 1.4f, far + Vector3.UnitY * 1.4f)
                    && level.Navigation.Route(start, far).Outcome == NavigationPathOutcome.Reached)
                    return (start, near, far);
            }
        }
        throw new InvalidOperationException("Could not find a 9.5 m clear sightline on the generated level.");
    }

    // Finds a doorway where the resident stands inside the room looking out through the aperture, peekSpot is right in
    // the doorway/corridor line of sight (~5–7 m away), and hiddenSpot is tucked behind the flanking wall out of sight.
    private static (Vector3 Resident, Vector3 Peek, Vector3 Hidden) FindDoorwayPeekCorner(LevelScene level, Barriers barriers)
    {
        foreach (PlanDoorway doorway in level.Plan.Doorways)
        {
            Vector3 rawDoor = new(-doorway.Centre.X, 0f, doorway.Centre.Y);
            Vector3 intoRoom = Vector3.Normalize(new(-doorway.IntoRoom.X, 0f, doorway.IntoRoom.Y));
            Vector3 perp = new(-intoRoom.Z, 0f, intoRoom.X);
            if (level.Navigation.Nearest(rawDoor) is not Vector3 doorCentre || PlanarDistance(doorCentre, rawDoor) > 0.9f)
                continue;

            foreach (float roomDepth in new[] { 4.5f, 5.5f, 3.8f })
            {
                if (level.Navigation.Nearest(doorCentre + intoRoom * roomDepth) is not Vector3 resident) continue;
                if (PlanarDistance(resident, doorCentre + intoRoom * roomDepth) > 0.8f) continue;

                foreach (float corrDepth in new[] { 1.8f, 2.5f, 1.0f })
                {
                    if (level.Navigation.Nearest(doorCentre - intoRoom * corrDepth) is not Vector3 peek) continue;
                    if (PlanarDistance(peek, doorCentre - intoRoom * corrDepth) > 0.8f) continue;
                    if (barriers.Stops(Reaching.Look, resident + Vector3.UnitY * 1.4f, peek + Vector3.UnitY * 1.4f)) continue;
                    if (level.Navigation.Route(resident, peek).Outcome != NavigationPathOutcome.Reached) continue;

                    // Look for a hidden spot tucked around the wall behind the doorway (far enough that arriving at peek won't immediately reveal it).
                    foreach (float sideSign in new[] { 1f, -1f })
                    {
                        foreach (float back in new[] { 4.0f, 5.5f, 3.0f })
                        {
                            foreach (float side in new[] { 3.5f, 4.5f, 2.8f })
                            {
                                Vector3 probe = doorCentre - intoRoom * back + perp * (sideSign * side);
                                if (level.Navigation.Nearest(probe) is not Vector3 hidden) continue;
                                if (PlanarDistance(hidden, probe) > 0.8f) continue;
                                if (!barriers.Stops(Reaching.Look, resident + Vector3.UnitY * 1.4f, hidden + Vector3.UnitY * 1.4f)) continue;
                                if (!barriers.Stops(Reaching.Look, peek + Vector3.UnitY * 1.4f, hidden + Vector3.UnitY * 1.4f)) continue;
                                return (resident, peek, hidden);
                            }
                        }
                    }
                }
            }
        }
        throw new InvalidOperationException("Could not find a doorway peek-and-hide corner on the generated level.");
    }

    // Finds a doorway where a solid wall blocks direct sight between resident and shooter while WalkGrid routes through
    // the doorway within 24 m (so a 28 m gunshot propagates around the doorway via INoticingRules.Round).
    private static (Vector3 Resident, Vector3 AroundCorner, Vector3 DoorwayCentre) FindDoorwaySoundPair(LevelScene level, Barriers barriers)
    {
        float cell = (float)level.Navigation.Grid.Config.CellSize;
        (Vector3 Resident, Vector3 Shooter, Vector3 Door, float Path)? best = null;

        foreach (PlanDoorway doorway in level.Plan.Doorways)
        {
            Vector3 rawDoor = new(-doorway.Centre.X, 0f, doorway.Centre.Y);
            Vector3 intoRoom = Vector3.Normalize(new(-doorway.IntoRoom.X, 0f, doorway.IntoRoom.Y));
            Vector3 perp = new(-intoRoom.Z, 0f, intoRoom.X);
            if (level.Navigation.Nearest(rawDoor) is not Vector3 doorCentre || PlanarDistance(doorCentre, rawDoor) > 1.5f)
                continue;

            // Gather open walkable candidates on both sides of the doorway, including offsets tucked behind the flanking walls.
            List<Vector3> roomSide = [];
            List<Vector3> corridorSide = [];
            foreach (float depth in new[] { 1.5f, 2.5f, 3.5f, 5.0f, 6.5f })
            {
                foreach (float lateral in new[] { 0f, -1.5f, 1.5f, -3.0f, 3.0f, -4.5f, 4.5f, -6.0f, 6.0f })
                {
                    Vector3 rProbe = doorCentre + intoRoom * depth + perp * lateral;
                    if (level.Navigation.Nearest(rProbe) is Vector3 rSnap && PlanarDistance(rSnap, rProbe) <= 0.9f
                        && HasWallClearance(barriers, rSnap, 0.55f))
                        roomSide.Add(rSnap);

                    Vector3 cProbe = doorCentre - intoRoom * depth + perp * lateral;
                    if (level.Navigation.Nearest(cProbe) is Vector3 cSnap && PlanarDistance(cSnap, cProbe) <= 0.9f
                        && HasWallClearance(barriers, cSnap, 0.55f))
                        corridorSide.Add(cSnap);
                }
            }

            foreach (Vector3 resident in roomSide)
            {
                foreach (Vector3 shooter in corridorSide)
                {
                    // Keep straight-line distance >= 4.6 m so attenuated wall distance (> 18.4 m) exceeds half gunner gunshot carry
                    // (17.5 m) and Noticing.Sounds resolves the shorter WalkGrid 'round the corner' path through the doorway.
                    float straight = PlanarDistance(resident, shooter);
                    if (straight < 4.6f) continue;
                    if (!barriers.Stops(Reaching.Look, resident + Vector3.UnitY * 1.4f, shooter + Vector3.UnitY * 1.4f))
                        continue;

                    NavigationStepResult route = level.Navigation.Route(shooter, resident);
                    if (route.Outcome != NavigationPathOutcome.Reached || route.Path.Length == 0) continue;
                    float pathMetres = PathMetres(route.Path.Span, cell);
                    if (pathMetres < straight / 0.25f && (best is null || pathMetres < best.Value.Path))
                        best = (resident, shooter, doorCentre, pathMetres);
                }
            }
        }

        if (best is { } found && found.Path <= 24f)
            return (found.Resident, found.Shooter, found.Door);

        throw new InvalidOperationException(
            $"Could not find a doorway-separated sound propagation pair <= 24 m (doorways={level.Plan.Doorways.Count}, bestPath={best?.Path.ToString("0.0", CultureInfo.InvariantCulture) ?? "none"}).");
    }

    private static bool HasWallClearance(Barriers barriers, Vector3 feet, float radius)
    {
        Vector3 mid = feet + Vector3.UnitY * 0.9f;
        return !barriers.Stops(Reaching.Body, mid, mid + Vector3.UnitX * radius)
            && !barriers.Stops(Reaching.Body, mid, mid - Vector3.UnitX * radius)
            && !barriers.Stops(Reaching.Body, mid, mid + Vector3.UnitZ * radius)
            && !barriers.Stops(Reaching.Body, mid, mid - Vector3.UnitZ * radius);
    }

    private static float PathMetres(ReadOnlySpan<PlanarNavCell> path, float cell)
    {
        float total = 0f;
        for (int i = 1; i < path.Length; i++)
        {
            long dx = path[i].X - path[i - 1].X;
            long dy = path[i].Y - path[i - 1].Y;
            long dz = path[i].Z - path[i - 1].Z;
            total += MathF.Sqrt(dx * dx + dy * dy + dz * dz) * cell;
        }
        return total;
    }
}
