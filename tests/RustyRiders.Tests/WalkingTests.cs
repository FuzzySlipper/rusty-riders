using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyRiders.Game;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Between;
using RustyWorlds.Walking;

namespace RustyRiders.Tests;

/// <summary>
/// Headless tests over the real Engine and real generated levels verifying <see cref="LevelNavigation"/>'s
/// <see cref="WalkGrid"/> backing and <see cref="EnemyDirector"/>'s <see cref="Wayfinder"/>, <see cref="BodiesApart"/>,
/// <see cref="Pursuit"/>, and <see cref="MeleeCircle"/> integration (#13278).
/// </summary>
public sealed class WalkingTests
{
    private const float Dt = (float)RidersHost.FixedDelta;

    [Fact]
    public void LevelNavigation_derives_usable_WalkGrid_immediately_and_deferred_and_answers_queries()
    {
        using RidersHost.Session host = RidersHost.Create();

        // Immediate derivation (initial level built synchronously).
        LevelBuild build = host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            product.Start();

            LevelScene? immediate = product.Scenes.Level;
            Assert.NotNull(immediate);
            LevelNavigation nav = immediate.Navigation;
            Assert.Equal(LevelNavigation.DefaultGridId, nav.GridId);
            Assert.True(nav.Grid.Usable);
            Assert.False(nav.Grid.Pending);
            Assert.True(nav.Installed());
            Assert.True(nav.Receipt.WalkableCellCount > 0);
            Assert.Contains("nav ", nav.Summary, StringComparison.Ordinal);

            Vector3? snapped = nav.Nearest(immediate.Points.Arrival);
            Assert.NotNull(snapped);
            Assert.True(PlanarDistance(snapped.Value, immediate.Points.Arrival) < 1f);
            Assert.Null(nav.Nearest(new Vector3(500f, 0f, 500f)));

            NavigationStepResult route = nav.Route(immediate.Points.Arrival, immediate.Points.Rifts[0].Feet);
            Assert.Equal(NavigationPathOutcome.Reached, route.Outcome);
            Assert.True(route.Path.Length > 0);

            // Start a deferred/background LevelBuild (WalkGrid.Derive(..., deferred: true) + Installed/Update polling).
            // Use TilesBuild so headless LevelBuild completes once navigation settles without waiting on GPU mesh draw.
            LevelRules rules = LevelRules.Load(engine);
            LevelSettings settings = LevelSettings.Load(engine) with { Build = LevelSettings.TilesBuild };
            return new LevelBuild(engine, jobs, rules, settings, seed: 2);
        });

        // Poll across separate Engine host calls so the Engine's worker derivation can publish between calls.
        LevelScene? built = null;
        try
        {
            for (int tick = 0; tick < 600 && built is null; tick++)
            {
                built = host.Call(_ => build.Advance(0.05));
                if (built is null) Thread.Sleep(5);
            }
            Assert.NotNull(built);
            host.Call(_ =>
            {
                Assert.True(built.Playable);
                Assert.True(built.Navigation.Grid.Usable);
                Assert.False(built.Navigation.Grid.Pending);
                Assert.True(built.Navigation.Receipt.WalkableCellCount > 0);
                Assert.NotNull(built.Navigation.Nearest(built.Points.Arrival));
                Assert.Equal(NavigationPathOutcome.Reached,
                    built.Navigation.Route(built.Points.Arrival, built.Points.Rifts[0].Feet).Outcome);
                built.Dispose();
            });
        }
        finally
        {
            host.Call(_ => build.Dispose());
        }
    }

    [Fact]
    public void Melee_chasers_route_through_corridors_keep_apart_and_distribute_via_MeleeCircle()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            product.Start();

            LevelScene level = product.Scenes.Level!;
            EnemyDirector enemies = product.Play.Enemies;
            enemies.Enter(level, runDepth: 0, seed: 7);
            enemies.SetChase(999f); // freeze automatic waves so only our controlled wave is present

            // Locate a verified corridor-to-room doorway bottleneck on the real generated level:
            // walls flank both sides of the doorway, the wave spawns on the corridor side, and the target waits inside the room.
            (Vector3 doorCentre, Vector3 intoRoom, Vector3[] spawnSpots, Vector3 targetFeet) = FindDoorwayBottleneck(engine, level);

            // Clear initial residents so our wave of 6 melee chasers (4 rippers + 2 brutes) is tested cleanly.
            foreach (Enemy existing in enemies.Roster) Kill(existing);
            TargetActor target = new(CombatGroups.PlayerEntity, targetFeet, radius: 0.3f, height: 1.8f, product.Play.Mechanics);
            enemies.Step(Dt, target);
            Assert.Equal(0, enemies.AliveCount);

            string[] waveKinds = ["ripper", "ripper", "ripper", "ripper", "brute", "brute"];
            List<Enemy> wave = [];
            for (int i = 0; i < waveKinds.Length; i++)
            {
                Enemy spawned = enemies.SpawnAt(waveKinds[i], spawnSpots[i], EnemyRole.Chaser);
                Assert.True(Vector3.Dot(spawned.Feet - doorCentre, intoRoom) < -1.0f,
                    $"Chaser {i} ({waveKinds[i]}) did not start on the corridor side of the doorway.");
                wave.Add(spawned);
            }
            Assert.True(Vector3.Dot(targetFeet - doorCentre, intoRoom) > 3.0f,
                "Target must stand beyond the doorway inside the room.");

            int[] crossedAtStep = Enumerable.Repeat(-1, wave.Count).ToArray();
            int[,] consecutiveOverlap = new int[wave.Count, wave.Count];
            int maxConsecutiveOverlap = 0;
            float worstOverlapRatio = float.MaxValue;
            string worstOverlapDetail = "";

            // Advance up to 14 world seconds so every chaser (including the slower 2.8 m/s brutes) passes through the doorway
            // and settles into MeleeCircle slots/waiters while checking per-step body-size separation during passage.
            for (int step = 0; step < 840; step++)
            {
                target.RestoreHealth();
                enemies.Step(Dt, target);

                for (int i = 0; i < wave.Count; i++)
                {
                    if (crossedAtStep[i] < 0 && Vector3.Dot(wave[i].Feet - doorCentre, intoRoom) > 1.0f)
                        crossedAtStep[i] = step;
                }

                for (int i = 0; i < wave.Count; i++)
                {
                    for (int j = i + 1; j < wave.Count; j++)
                    {
                        float touching = wave[i].Body.Radius + wave[j].Body.Radius;
                        float dist = PlanarDistance(wave[i].Feet, wave[j].Feet);
                        float ratio = dist / touching;
                        if (ratio < worstOverlapRatio)
                        {
                            worstOverlapRatio = ratio;
                            worstOverlapDetail = $"step {step}: {wave[i].Kind.Id}#{i} & {wave[j].Kind.Id}#{j} dist={dist:0.00} m vs touching={touching:0.00} m";
                        }
                        if (dist < touching * 0.72f)
                        {
                            consecutiveOverlap[i, j]++;
                            if (consecutiveOverlap[i, j] > maxConsecutiveOverlap)
                                maxConsecutiveOverlap = consecutiveOverlap[i, j];
                        }
                        else
                        {
                            consecutiveOverlap[i, j] = 0;
                        }
                    }
                }
            }

            // Every single chaser (6/6) must cross through the doorway into the room within the bounded window and reach the fight.
            for (int i = 0; i < wave.Count; i++)
            {
                float roomDepth = Vector3.Dot(wave[i].Feet - doorCentre, intoRoom);
                float distToTarget = PlanarDistance(wave[i].Feet, targetFeet);
                Assert.True(crossedAtStep[i] >= 0,
                    $"Chaser {i} ({wave[i].Kind.Id}) never crossed the doorway (depth={roomDepth:0.00} m, dist={distToTarget:0.00} m): {string.Join(" | ", enemies.Describe(targetFeet))}");
                Assert.True(roomDepth > 1.0f,
                    $"Chaser {i} ({wave[i].Kind.Id}) did not remain past the doorway (depth={roomDepth:0.00} m): {string.Join(" | ", enemies.Describe(targetFeet))}");
                Assert.True(distToTarget < 6.0f,
                    $"Chaser {i} ({wave[i].Kind.Id}) stalled away from target after crossing (dist={distToTarget:0.00} m): {string.Join(" | ", enemies.Describe(targetFeet))}");
            }

            // No sustained stacking during doorway passage (using combined body radii) and clean final body-size separation.
            Assert.True(maxConsecutiveOverlap <= 15,
                $"Sustained body-size stacking during doorway passage ({maxConsecutiveOverlap} consecutive steps < 72% touching; worst {worstOverlapDetail}).");
            Assert.True(worstOverlapRatio > 0.50f,
                $"Severe body overlap during doorway passage ({worstOverlapDetail}).");

            for (int i = 0; i < wave.Count; i++)
            {
                for (int j = i + 1; j < wave.Count; j++)
                {
                    float touching = wave[i].Body.Radius + wave[j].Body.Radius;
                    float dist = PlanarDistance(wave[i].Feet, wave[j].Feet);
                    Assert.True(dist >= touching * 0.80f,
                        $"Final separation violated body sizes for {wave[i].Kind.Id}#{i} & {wave[j].Kind.Id}#{j}: dist={dist:0.00} m vs touching={touching:0.00} m: {string.Join(" | ", enemies.Describe(targetFeet))}");
                }
            }

            // Verify MeleeCircle distributed attackers across slots and placed remaining chasers on the waiting ring.
            MeleeCircle circle = enemies.MeleeCircle!;
            int holders = circle.HoldersOf(target.Entity).Count;
            int waiters = circle.WaitingFor(target.Entity).Count;
            Assert.InRange(holders, 2, 4);
            Assert.True(waiters >= wave.Count - holders,
                $"Expected all non-holding chasers on the waiting ring (holders={holders}, waiters={waiters}, wave={wave.Count}): {string.Join(" | ", enemies.Describe(targetFeet))}");

            // Verify slot holders occupy distinct bearings around the target (not stacked on one spot).
            List<float> angles = [];
            foreach (ulong holderId in circle.HoldersOf(target.Entity))
            {
                Enemy holder = wave.First(e => e.Entity == holderId);
                Vector3 off = (holder.Feet - targetFeet) with { Y = 0f };
                angles.Add(MathF.Atan2(off.Z, off.X));
            }
            float maxSpread = 0f;
            for (int i = 0; i < angles.Count; i++)
            {
                for (int j = i + 1; j < angles.Count; j++)
                    maxSpread = MathF.Max(maxSpread, MathF.Abs(MathF.IEEERemainder(angles[i] - angles[j], MathF.Tau)));
            }
            Assert.True(maxSpread > 0.45f, $"Slot holders did not spread around target (max angular spread {maxSpread:0.00} rad).");

            // Verify Describe() stays informative for riders.enemies.inspect.
            string[] lines = [.. enemies.Describe(targetFeet)];
            Assert.Equal(wave.Count, lines.Length);
            Assert.Contains(lines, l => l.Contains("[Slot]", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.Contains("[Wait]", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Gunner_retreats_when_player_closes_in_and_holds_preferred_range_and_searches_when_sight_breaks()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            product.Start();

            LevelScene level = product.Scenes.Level!;
            EnemyDirector enemies = product.Play.Enemies;
            enemies.Enter(level, runDepth: 0, seed: 11);
            enemies.SetChase(999f);

            // Clear residents.
            TargetActor dummy = new(CombatGroups.PlayerEntity, level.Points.Arrival, 0.3f, 1.8f, product.Play.Mechanics);
            foreach (Enemy existing in enemies.Roster) Kill(existing);
            enemies.Step(Dt, dummy);

            // Find an open sightline corridor/room span of at least 12 m on the real generated level.
            (Vector3 playerFeet, Vector3 closeGunnerFeet, Vector3 midGunnerFeet) = FindOpenLine(engine, level);

            // 1) Gunner close in (< KeepAway = 9 m) with clear LOS retreats away from player.
            TargetActor target = new(CombatGroups.PlayerEntity, playerFeet, 0.3f, 1.8f, product.Play.Mechanics);
            Enemy gunner = enemies.SpawnAt("gunner", closeGunnerFeet, EnemyRole.Resident,
                yaw: Facing.Yaw(playerFeet - closeGunnerFeet));
            float startDistance = PlanarDistance(gunner.Feet, playerFeet);
            Assert.True(startDistance < gunner.Kind.KeepAway - 2f, $"Expected close start (< {gunner.Kind.KeepAway - 2f} m), got {startDistance:0.00} m.");

            bool sawRetreat = false;
            for (int step = 0; step < 300; step++)
            {
                target.RestoreHealth();
                enemies.Step(Dt, target);
                if (gunner.Pursuit.State == PursuitState.Retreat) sawRetreat = true;
            }
            float afterRetreat = PlanarDistance(gunner.Feet, playerFeet);
            Assert.True(sawRetreat, "Gunner never entered PursuitState.Retreat when player closed in.");
            Assert.True(afterRetreat > startDistance + 2.5f,
                $"Gunner did not back away from close player: {startDistance:0.00} m -> {afterRetreat:0.00} m.");

            // 2) Gunner already in preferred firing band [KeepAway, AttackRange] with clear LOS holds distance.
            Kill(gunner);
            enemies.Step(Dt, target);

            Enemy holder = enemies.SpawnAt("gunner", midGunnerFeet, EnemyRole.Resident,
                yaw: Facing.Yaw(playerFeet - midGunnerFeet));
            float holdStart = PlanarDistance(holder.Feet, playerFeet);
            Assert.InRange(holdStart, holder.Kind.KeepAway, holder.Kind.AttackRange);
            for (int step = 0; step < 120; step++)
            {
                target.RestoreHealth();
                enemies.Step(Dt, target);
            }
            float holdEnd = PlanarDistance(holder.Feet, playerFeet);
            Assert.InRange(holdEnd, holder.Kind.KeepAway - 0.5f, holder.Kind.AttackRange + 0.5f);
            Assert.True(MathF.Abs(holdEnd - holdStart) < 1f,
                $"Gunner in preferred range drifted unexpectedly: {holdStart:0.00} m -> {holdEnd:0.00} m.");

            // 3) When LOS breaks and target moves beyond hearing, resident enters Search toward LastSeen.
            // Place target far behind walls (at a distant rift out of sight & hearing) after resident noticed target.
            Vector3 hiddenTarget = level.Points.Rifts
                .Select(r => r.Feet)
                .OrderByDescending(r => PlanarDistance(r, holder.Feet))
                .First();
            TargetActor vanished = new(CombatGroups.PlayerEntity, hiddenTarget, 0.3f, 1.8f, product.Play.Mechanics);
            // Step until attack recovery ends so resident is free to search.
            bool sawSearch = false;
            for (int step = 0; step < 180; step++)
            {
                enemies.Step(Dt, vanished);
                if (holder.Pursuit.State == PursuitState.Search)
                {
                    sawSearch = true;
                    break;
                }
            }
            Assert.True(sawSearch, $"Resident gunner did not search LastSeen after LOS broke (state={holder.Pursuit.State}).");
        });
    }

    [Fact]
    public void Unreachable_goal_degrades_cleanly_without_walking_into_walls_or_throwing()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            product.Start();

            LevelScene level = product.Scenes.Level!;
            EnemyDirector enemies = product.Play.Enemies;
            enemies.Enter(level, runDepth: 0, seed: 3);
            enemies.SetChase(999f);

            // Clear residents.
            TargetActor cleanup = new(CombatGroups.PlayerEntity, level.Points.Arrival, 0.3f, 1.8f, product.Play.Mechanics);
            foreach (Enemy existing in enemies.Roster) Kill(existing);
            enemies.Step(Dt, cleanup);

            Vector3 start = level.Navigation.Nearest(level.Points.Arrival) ?? level.Points.Arrival;
            Enemy chaser = enemies.SpawnAt("ripper", start, EnemyRole.Chaser);

            // Target stands completely off the level's WalkGrid, unreachable from any walkable cell.
            Vector3 unreachable = new(500f, 0f, 500f);
            TargetActor target = new(CombatGroups.PlayerEntity, unreachable, 0.3f, 1.8f, product.Play.Mechanics);

            for (int step = 0; step < 90; step++)
                enemies.Step(Dt, target);

            Assert.Equal(PursuitState.Blocked, chaser.Pursuit.State);
            Assert.Equal(WalkKind.Stay, chaser.WalkKind);
            Assert.True(PlanarDistance(chaser.Feet, start) < 0.5f,
                $"Chaser with unreachable goal wandered off its floor ({PlanarDistance(chaser.Feet, start):0.00} m from start).");
            Assert.NotNull(level.Navigation.Nearest(chaser.Feet));
        });
    }

    [Fact]
    public void Dead_enemy_releases_MeleeCircle_slot_and_walking_steps_allocate_cleanly()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            product.Start();

            LevelScene level = product.Scenes.Level!;
            EnemyDirector enemies = product.Play.Enemies;
            enemies.Enter(level, runDepth: 0, seed: 5);
            enemies.SetChase(999f);

            Vector3 targetFeet = FindOpenSpot(level, minClearance: 3.0f) ?? level.Points.Arrival;
            TargetActor target = new(CombatGroups.PlayerEntity, targetFeet, 0.3f, 1.8f, product.Play.Mechanics);

            // Clear residents.
            foreach (Enemy existing in enemies.Roster) Kill(existing);
            enemies.Step(Dt, target);

            // Spawn 6 rippers around the target so 4 hold slots and 2 wait on the outer ring.
            List<Enemy> pack = [];
            for (int i = 0; i < 6; i++)
            {
                float angle = i * MathF.Tau / 6f;
                Vector3 at = targetFeet + new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * (i < 4 ? 1.8f : 3.2f);
                Vector3 feet = level.Navigation.Nearest(at) ?? targetFeet;
                pack.Add(enemies.SpawnAt("ripper", feet, EnemyRole.Chaser));
            }

            for (int step = 0; step < 120; step++)
            {
                target.RestoreHealth();
                enemies.Step(Dt, target);
            }

            MeleeCircle circle = enemies.MeleeCircle!;
            ulong[] holdersBefore = [.. circle.HoldersOf(target.Entity)];
            ulong[] waitersBefore = [.. circle.WaitingFor(target.Entity)];
            Assert.True(holdersBefore.Length >= 2, $"Expected multiple slot holders, got {holdersBefore.Length}.");
            Assert.NotEmpty(waitersBefore);

            // Kill one active slot holder and step: its slot must release immediately and a waiter must take it.
            ulong killedId = holdersBefore[0];
            Enemy killed = pack.First(e => e.Entity == killedId);
            Kill(killed);

            for (int step = 0; step < 15; step++)
            {
                target.RestoreHealth();
                enemies.Step(Dt, target);
            }

            Assert.DoesNotContain(killedId, circle.HoldersOf(target.Entity));
            Assert.DoesNotContain(killedId, circle.WaitingFor(target.Entity));
            Assert.DoesNotContain(enemies.Roster, e => e.Entity == killedId);
            Assert.Contains(enemies.TakeFallen(), e => e.Entity == killedId);
            Assert.True(waitersBefore.Any(id => circle.Holds(id, target.Entity)),
                "Expected a waiting enemy to claim the slot freed by the fallen holder.");

            // Direct zero-allocation check on the RustyWorlds.Walking stack over the real level's WalkGrid:
            WalkGrid grid = level.Navigation.Grid;
            WalkGround ground = new(new Barriers(engine.Spatial, level.Session));
            ulong[] grids = [grid.Id];
            Enemy[] snap = [.. enemies.Roster];
            EnemyCrowd crowd = new(() => snap);
            crowd.SetPlayer(new Walker(target.Entity, targetFeet, 0f, new BodySize(0.3f, 1.8f)));
            Wayfinder ways = new(ground, new WalkRules
            {
                KeepApart = new BodiesApart(crowd, new BodiesApartTuning(Gap: 0.15f)),
                Footing = new Footing(ground, [grid], new StandInSearch(Rings: 6, Level: 1.5f), within: 0f, againAfter: 0),
                Backoff = new WalkBackoff(First: 8, Most: 64),
            });
            MeleeCircle benchCircle = new(EnemyWalkingTuning.Default.ToMeleeCircle(),
                (t, place, r) => ways.Reaches(t.Feet, place, new BodySize(r, level.Navigation.Tuning.AgentHeight), grids));
            Pursuit benchPursuit = new(ways, benchCircle);
            Enemy[] live = [.. enemies.Roster];
            PursuitMemory[] memories = new PursuitMemory[live.Length];
            PursuitOrder order = new(PursuitMove.Chase, 1.6f) { TakesTurn = true };
            ulong benchStep = 0;

            void StepWalking()
            {
                benchStep++;
                for (int i = 0; i < live.Length; i++)
                {
                    Enemy e = live[i];
                    Quarry q = new(target.Entity, targetFeet, 0.3f, true, true, PlanarDistance(e.Feet, targetFeet));
                    benchPursuit.Step(EnemyCrowd.Of(e), ref memories[i], q, order,
                        new Gait(e.Kind.Speed * Dt, Dt, grids, level.Navigation.QueryVisitedCells, benchStep));
                }
            }

            // Warm up caches & JIT.
            for (int i = 0; i < 60; i++) StepWalking();

            int zeroAllocSteps = 0;
            const int sampleSteps = 120;
            long[] samples = new long[sampleSteps];
            for (int i = 0; i < sampleSteps; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                StepWalking();
                long delta = GC.GetAllocatedBytesForCurrentThread() - before;
                samples[i] = delta;
                if (delta == 0) zeroAllocSteps++;
            }
            Array.Sort(samples);
            string states = string.Join(", ", live.Select((e, idx) => $"{e.Entity}:{memories[idx].State}/{e.Route}/{e.WalkKind}"));
            Assert.True(zeroAllocSteps > sampleSteps / 2,
                $"Expected zero-allocation walking steps over real level WalkGrid; only {zeroAllocSteps}/{sampleSteps} were 0 B (median {samples[sampleSteps / 2]} B, states: {states}).");

            // Leave() cleanly releases every remaining enemy and slot.
            enemies.Leave();
            Assert.Equal(0, enemies.AliveCount);
            Assert.Null(enemies.MeleeCircle);
        });
    }

    [Fact]
    public void Pace_slow_stun_knockback_and_range_wanderers_are_preserved()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            product.Start();

            LevelScene level = product.Scenes.Level!;
            EnemyDirector enemies = product.Play.Enemies;
            MechanicsDefinition mechanics = product.Play.Mechanics;

            (Vector3 targetFeet, _, Vector3 farStart) = FindOpenLine(engine, level);
            TargetActor target = new(CombatGroups.PlayerEntity, targetFeet, 0.3f, 1.8f, mechanics);

            float Travel(bool chilled, bool stunned, bool knockedBack)
            {
                enemies.Enter(level, runDepth: 0, seed: 13);
                enemies.SetChase(999f);
                foreach (Enemy existing in enemies.Roster) Kill(existing);
                enemies.Step(Dt, target);

                Enemy runner = enemies.SpawnAt("ripper", farStart, EnemyRole.Chaser);
                Vector3 origin = runner.Feet;
                if (chilled) runner.Stats.Effects.Apply(mechanics.Effect("chilled")!, "test.chill");
                if (stunned) runner.Stats.Effects.Apply(mechanics.Effect("stunned")!, "test.stun");
                if (knockedBack) runner.Stats.Effects.Apply(mechanics.Effect("knocked-back")!, "test.kb", targetFeet);

                for (int step = 0; step < 30; step++) enemies.Step(Dt, target);
                return PlanarDistance(runner.Feet, origin);
            }

            float normal = Travel(chilled: false, stunned: false, knockedBack: false);
            float slowed = Travel(chilled: true, stunned: false, knockedBack: false);
            float frozen = Travel(chilled: false, stunned: true, knockedBack: false);
            float pushed = Travel(chilled: false, stunned: true, knockedBack: true);

            Assert.True(normal > 2f, $"Normal chaser barely moved ({normal:0.00} m).");
            Assert.True(slowed > 0.5f && slowed < normal * 0.8f,
                $"Chilled chaser should move noticeably slower than normal ({slowed:0.00} m vs {normal:0.00} m).");
            Assert.True(frozen < 0.05f, $"Stunned chaser moved voluntarily ({frozen:0.00} m).");
            Assert.True(pushed > 0.5f, $"Stunned chaser with knockback was not pushed ({pushed:0.00} m).");

            // Range wanderers move calmly on the range WalkGrid and keep apart without stacking.
            product.Scenes.EnterRange(mechanics);
            product.Play.Enter(product.Scenes.Current, "", seed: 17, depth: 0, rewardMultiplier: 1f);
            Assert.True(enemies.AliveCount >= 4);
            Vector3[] before = [.. enemies.Roster.Select(e => e.Feet)];
            TargetActor rangePlayer = new(CombatGroups.PlayerEntity, product.Scenes.Current.SpawnFeet, 0.3f, 1.8f, mechanics);
            for (int step = 0; step < 240; step++) enemies.Step(Dt, rangePlayer);

            Assert.True(enemies.Roster.Zip(before).Any(pair => PlanarDistance(pair.First.Feet, pair.Second) > 0.5f),
                "Expected range wanderers to stroll across the range.");
            float minWanderPair = float.MaxValue;
            for (int i = 0; i < enemies.Roster.Count; i++)
            {
                for (int j = i + 1; j < enemies.Roster.Count; j++)
                    minWanderPair = MathF.Min(minWanderPair, PlanarDistance(enemies.Roster[i].Feet, enemies.Roster[j].Feet));
            }
            Assert.True(minWanderPair > 0.5f, $"Range wanderers stacked too closely ({minWanderPair:0.00} m).");
        });
    }

    [Fact]
    public void ChaseTuning_remains_strict_and_backwards_compatible_without_walking_section()
    {
        const string legacyJson = """
        {
          "chaseSeconds": { "base": 30, "perDepth": -3, "minimum": 8 },
          "waveSize": { "base": 2, "perDepth": 1, "minimum": 1 },
          "waveGrowth": 1,
          "waveSeconds": { "base": 12, "perDepth": -1, "minimum": 4 },
          "waveShrink": 1,
          "maximumAlive": 24,
          "waveKinds": [ { "kind": "ripper", "weight": 5 } ],
          "residentsPerSpot": 2,
          "residentKinds": [ { "kind": "ripper", "weight": 3 } ],
          "spawnSpread": 2.5,
          "repathSeconds": 0.3,
          "separation": 1.2,
          "warningSeconds": 5
        }
        """;
        ChaseTuning? parsed = JsonSerializer.Deserialize(legacyJson, EnemyJson.Default.ChaseTuning);
        Assert.NotNull(parsed);
        Assert.Null(parsed.Walking);
        Assert.Equal(4, parsed.EffectiveWalking.MeleeSlots);
        Assert.True(parsed.EffectiveWalking.SearchDistance > 0f);
    }

    private static float PlanarDistance(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    // Finds a verified corridor-to-room PlanDoorway flanked by solid walls on both sides, with 6 non-overlapping
    // corridor-side spawn points behind the doorway and an open target spot inside the room beyond it.
    private static (Vector3 DoorCentre, Vector3 IntoRoom, Vector3[] Spawns, Vector3 Target) FindDoorwayBottleneck(
        IEngineContext engine, LevelScene level)
    {
        Barriers barriers = new(engine.Spatial, level.Session);
        foreach (RustyRiders.Game.Levels.Kit.PlanDoorway doorway in level.Plan.Doorways)
        {
            Vector3 rawDoor = new(-doorway.Centre.X, 0f, doorway.Centre.Y);
            Vector3 intoRoom = Vector3.Normalize(new(-doorway.IntoRoom.X, 0f, doorway.IntoRoom.Y));
            Vector3 perp = new(-intoRoom.Z, 0f, intoRoom.X);

            if (level.Navigation.Nearest(rawDoor) is not Vector3 doorCentre || PlanarDistance(doorCentre, rawDoor) > 0.9f)
                continue;

            // Confirm solid flanking walls bound both sides of the doorway aperture (genuine bottleneck, not open floor).
            Vector3 doorEye = doorCentre + Vector3.UnitY * 1.2f;
            float leftClear = barriers.Clear(Reaching.Body, doorEye, doorEye - perp * 4.5f);
            float rightClear = barriers.Clear(Reaching.Body, doorEye, doorEye + perp * 4.5f);
            if (leftClear >= 4.2f || rightClear >= 4.2f)
                continue;

            // Pick an open target spot inside the room beyond the doorway.
            Vector3? targetSpot = null;
            foreach (float depth in new[] { 5.5f, 4.5f, 6.5f })
            {
                Vector3 candidate = doorCentre + intoRoom * depth;
                if (level.Navigation.Nearest(candidate) is not Vector3 snapped
                    || PlanarDistance(snapped, candidate) > 1.0f
                    || Vector3.Dot(snapped - doorCentre, intoRoom) < 3.5f)
                    continue;
                int openDirs = 0;
                for (int k = 0; k < 8; k++)
                {
                    float a = k * MathF.Tau / 8f;
                    Vector3 ring = snapped + new Vector3(MathF.Cos(a), 0f, MathF.Sin(a)) * 2.2f;
                    if (level.Navigation.Nearest(ring) is Vector3 rs && PlanarDistance(rs, ring) < 0.7f
                        && level.Navigation.Route(snapped, rs).Outcome == NavigationPathOutcome.Reached)
                        openDirs++;
                }
                if (openDirs >= 6)
                {
                    targetSpot = snapped;
                    break;
                }
            }
            if (targetSpot is not Vector3 target) continue;

            // Gather 6 well-separated walkable spawn points strictly on the corridor side of the doorway.
            List<Vector3> spawns = [];
            float[] backDepths = [2.2f, 3.6f, 5.0f, 6.4f, 7.8f, 9.2f];
            float[] sideOffsets = [0f, -0.9f, 0.9f, -1.6f, 1.6f];
            foreach (float back in backDepths)
            {
                foreach (float side in sideOffsets)
                {
                    if (spawns.Count >= 6) break;
                    Vector3 probe = doorCentre - intoRoom * back + perp * side;
                    if (level.Navigation.Nearest(probe) is not Vector3 snapped) continue;
                    if (PlanarDistance(snapped, probe) > 0.75f) continue;
                    if (Vector3.Dot(snapped - doorCentre, intoRoom) > -1.5f) continue;
                    if (spawns.Any(existing => PlanarDistance(existing, snapped) < 1.35f)) continue;
                    if (level.Navigation.Route(snapped, target).Outcome != NavigationPathOutcome.Reached) continue;
                    spawns.Add(snapped);
                }
                if (spawns.Count >= 6) break;
            }
            if (spawns.Count == 6)
                return (doorCentre, intoRoom, [.. spawns], target);
        }
        throw new InvalidOperationException("Could not find a verified corridor-to-room doorway bottleneck on the generated level.");
    }

    // Finds a navigable point in the generated level that has unobstructed walkable space around it.
    private static Vector3? FindOpenSpot(LevelScene level, float minClearance)
    {
        List<Vector3> candidates =
        [
            level.Points.Arrival,
            .. level.Points.Residents,
            .. level.Points.Caches,
            .. level.Points.Rifts.Select(r => r.Feet),
            .. level.Plan.Rooms.Select(r => new Vector3(-(r.Min.X + r.Max.X) * 0.5f, 0f, (r.Min.Y + r.Max.Y) * 0.5f)),
        ];

        Vector3? best = null;
        int bestClear = -1;
        foreach (Vector3 raw in candidates)
        {
            if (level.Navigation.Nearest(raw) is not Vector3 centre) continue;
            if (level.Navigation.Route(level.Points.Arrival, centre).Outcome != NavigationPathOutcome.Reached) continue;
            int clear = 0;
            for (int i = 0; i < 8; i++)
            {
                float angle = i * MathF.Tau / 8f;
                Vector3 ring = centre + new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * minClearance;
                if (level.Navigation.Nearest(ring) is Vector3 snapped && PlanarDistance(snapped, ring) < 0.75f
                    && level.Navigation.Route(centre, snapped).Outcome == NavigationPathOutcome.Reached)
                    clear++;
            }
            if (clear > bestClear)
            {
                bestClear = clear;
                best = centre;
                if (clear == 8) break;
            }
        }
        return best;
    }

    // Finds three collinear navigable points with clear sightlines: player, close gunner (~3.5 m, with room to back up),
    // and mid-range gunner (~11 m, inside [KeepAway=9, AttackRange=22]).
    private static (Vector3 Player, Vector3 CloseGunner, Vector3 MidGunner) FindOpenLine(IEngineContext engine, LevelScene level)
    {
        ActionResolution sight = new(engine, level.Session, MechanicsDefinition.Load(engine));
        List<Vector3> origins =
        [
            level.Points.Arrival,
            .. level.Points.Residents,
            .. level.Points.Caches,
            .. level.Plan.Rooms.Select(r => new Vector3(-(r.Min.X + r.Max.X) * 0.5f, 0f, (r.Min.Y + r.Max.Y) * 0.5f)),
        ];
        Vector3[] directions =
        [
            Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ,
            Vector3.Normalize(new Vector3(1, 0, 1)), Vector3.Normalize(new Vector3(-1, 0, 1)),
            Vector3.Normalize(new Vector3(1, 0, -1)), Vector3.Normalize(new Vector3(-1, 0, -1)),
        ];

        foreach (Vector3 raw in origins)
        {
            if (level.Navigation.Nearest(raw) is not Vector3 start) continue;
            foreach (Vector3 dir in directions)
            {
                if (level.Navigation.Nearest(start + dir * 3.5f) is not Vector3 close
                    || PlanarDistance(close, start + dir * 3.5f) > 0.75f) continue;
                if (level.Navigation.Nearest(start + dir * 7.5f) is not Vector3 retreatRoom
                    || PlanarDistance(retreatRoom, start + dir * 7.5f) > 0.75f) continue;
                if (level.Navigation.Nearest(start + dir * 11f) is not Vector3 mid
                    || PlanarDistance(mid, start + dir * 11f) > 0.75f) continue;
                if (sight.Clear(start + Vector3.UnitY * 1.5f, mid + Vector3.UnitY * 1.5f)
                    && level.Navigation.Route(start, mid).Outcome == NavigationPathOutcome.Reached)
                    return (start, close, mid);
            }
        }
        throw new InvalidOperationException("Could not find a 11 m clear navigable sightline on the generated level.");
    }

    private static void Kill(Enemy enemy)
    {
        var health = enemy.Stats.Track(ActorStats.HealthTrack);
        if (health.ValueInt > 0) health.Spend(health.ValueInt);
    }

    // Controllable target actor for headless enemy walking tests (keeps health topped up so combat doesn't interrupt movement).
    private sealed class TargetActor(ulong entity, Vector3 feet, float radius, float height, MechanicsDefinition mechanics) : IActionActor
    {
        public ActorStats Stats { get; } = new(mechanics, new ActorStatBlock(
            mechanics.Attributes.ToDictionary(a => a.Id, _ => 10f),
            new Dictionary<string, float>(),
            new Dictionary<string, float>(),
            new Dictionary<string, float>()), null);
        public ulong Entity { get; } = entity;
        public Vector3 Eye => feet + Vector3.UnitY * (height - 0.15f);
        public Vector3 Position => feet + Vector3.UnitY * (height * 0.5f);
        public SpatialEntityCollider Hitbox => new(Entity, feet - new Vector3(radius, 0f, radius),
            feet + new Vector3(radius, height, radius), CombatGroups.Player, uint.MaxValue, true, false, false);
        public bool Alive => true;
        public IEnumerable<ActiveContribution> Contributions => [];
        public IEnumerable<string> HitEffects => [];

        internal void RestoreHealth() => Stats.Track(ActorStats.HealthTrack).Restore(1000);
    }
}
