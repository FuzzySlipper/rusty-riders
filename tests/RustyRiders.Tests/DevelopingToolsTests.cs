using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Input;
using RustyRiders.Game;
using RustyRiders.Game.Developer;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Held;
using RustyWorlds.Developing;
using RustyWorlds.Flying;
using Xunit;

namespace RustyRiders.Tests;

/// <summary>
/// Verifies Rift Riders' adoption of <see cref="RustyWorlds.Developing"/>: shared <see cref="Overlays"/> (including
/// custom <c>plan</c> and <c>held.landmarks</c>), <see cref="Timings"/> profiler with Rift Riders <see cref="Part"/>
/// scopes, <see cref="Inspector"/>, <see cref="Following"/>, <see cref="BlowsDebugModule"/>, <see cref="Pace"/>,
/// <see cref="Jumps"/>, <see cref="MenuDebugModule"/> pages, retirement of duplicated boilerplate, and zero steady-state
/// allocations while overlays and timings are off.
/// </summary>
[Collection(ByThemselves.Name)]
public sealed class DevelopingToolsTests
{
    [Fact]
    public void Registered_modules_expose_developing_commands_retire_duplicates_and_keep_product_tools()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            RegisteredCommands commands = Collect(product);

            // Shared Worlds Developing & Flying modules registered.
            Assert.NotNull(commands.Module<OverlaysDebugModule>());
            Assert.NotNull(commands.Module<SlowDebugModule>());
            Assert.NotNull(commands.Module<PaceDebugModule>());
            Assert.NotNull(commands.Module<InspectDebugModule>());
            Assert.NotNull(commands.Module<FollowDebugModule>());
            Assert.NotNull(commands.Module<BlowsDebugModule>());
            Assert.NotNull(commands.Module<JumpDebugModule>());
            Assert.NotNull(commands.Module<FlyingDebugModule>());
            Assert.NotNull(commands.Module<MenuDebugModule>());

            // Product-specific tools preserved.
            Assert.NotNull(commands.Module<HeldMotionDebugCommands>());
            Assert.NotNull(commands.Module<TunablesDebugModule>());
            Assert.NotNull(commands.Module<InspectionTargetsDebugModule>());
            Assert.NotNull(commands.Module<LevelDebugCommands>());
            Assert.NotNull(commands.Module<PlayerDebugCommands>());
            Assert.NotNull(commands.Module<CombatDebugCommands>());
            Assert.NotNull(commands.Module<EnemyDebugCommands>());
            Assert.NotNull(commands.Module<ItemDebugCommands>());
            Assert.NotNull(commands.Module<MemoryDebugCommands>());

            // Duplicated teleport / inspect / plan-toggle boilerplate retired.
            Assert.False(commands.Has("riders.dev.goto"));
            Assert.False(commands.Has("riders.dev.view"));
            Assert.False(commands.Has("riders.dev.entry"));
            Assert.False(commands.Has("riders.dev.rift"));
            Assert.False(commands.Has("riders.dev.plan"));
            Assert.False(commands.Has("riders.enemies.inspect"));

            // Every command emitted by every DeveloperPage in MenuDebugModule resolves to a registered command.
            MenuDebugModule menu = commands.Module<MenuDebugModule>()!;
            JsonObject firstPage = JsonNode.Parse(menu.Data("").Message)!.AsObject();
            JsonArray pageList = firstPage["pages"]!.AsArray();
            string[] pageNames = [.. pageList.Select(p => p!["name"]!.GetValue<string>())];
            Assert.Contains("level", pageNames);
            Assert.Contains("range", pageNames);
            Assert.Contains("chase", pageNames);
            Assert.Contains("time", pageNames);
            Assert.Contains("overlays", pageNames);
            Assert.Contains("people", pageNames);
            Assert.Contains("blows", pageNames);
            Assert.Contains("follow", pageNames);
            Assert.Contains("jump", pageNames);
            Assert.Contains("slow", pageNames);

            foreach (string pageName in pageNames)
            {
                JsonObject data = JsonNode.Parse(menu.Data(pageName).Message)!.AsObject();
                Assert.Equal(pageName, data["page"]!.GetValue<string>());
                foreach (string commandLine in CommandsIn(data["lines"]!))
                {
                    string head = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                    if (head.StartsWith("engine.", StringComparison.Ordinal)) continue;
                    Assert.True(commands.Has(head), $"Developer page '{pageName}' emitted unknown command '{commandLine}'.");
                }
            }
        });
    }

    [Fact]
    public void Overlays_data_hosts_worlds_overlays_plan_and_held_landmarks()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            RegisteredCommands commands = Collect(product);
            OverlaysDebugModule overlays = commands.Module<OverlaysDebugModule>()!;
            LevelDebugCommands levelCommands = commands.Module<LevelDebugCommands>()!;

            JsonArray initial = JsonNode.Parse(overlays.Data().Message)!.AsArray();
            string[] names = [.. initial.Select(o => o!["name"]!.GetValue<string>())];
            foreach (string expected in new[] { "people", "bodies", "blows", "blasts", "grid", "ways", "noticing", "plan", HeldView.LandmarkSet })
                Assert.Contains(expected, names);
            Assert.All(initial, node => Assert.False(node!["on"]!.GetValue<bool>()));

            // Toggling "plan" through Overlays toggles LevelScene.ShowPlan immediately and stays consistent with riders.level.plan.
            Assert.False(product.Scenes.Level!.ShowPlan);
            Assert.True(overlays.On("plan").Succeeded);
            Assert.True(product.Scenes.Level.ShowPlan);
            JsonObject planJson = JsonNode.Parse(levelCommands.Plan().Message)!.AsObject();
            Assert.True(planJson["shown"]!.GetValue<bool>());
            driver.Tick(0);
            Assert.True(overlays.Off("plan").Succeeded);
            Assert.False(product.Scenes.Level.ShowPlan);

            // Toggling "held.landmarks" through Overlays succeeds and survives updates cleanly.
            Assert.True(overlays.On(HeldView.LandmarkSet).Succeeded);
            JsonArray withLandmarks = JsonNode.Parse(overlays.Data().Message)!.AsArray();
            Assert.True(withLandmarks.First(o => o!["name"]!.GetValue<string>() == HeldView.LandmarkSet)!["on"]!.GetValue<bool>());
            driver.Tick(0);
            Assert.True(overlays.Off(HeldView.LandmarkSet).Succeeded);

            // Switching to Combat Range swaps out level-only "plan" while keeping shared overlays and held.landmarks.
            Assert.True(levelCommands.EnterCombatRange().Succeeded);
            JsonArray rangeOverlays = JsonNode.Parse(overlays.Data().Message)!.AsArray();
            string[] rangeNames = [.. rangeOverlays.Select(o => o!["name"]!.GetValue<string>())];
            Assert.DoesNotContain("plan", rangeNames);
            Assert.Contains("people", rangeNames);
            Assert.Contains(HeldView.LandmarkSet, rangeNames);
        });
    }

    [Fact]
    public void Blows_people_time_and_jump_commands_return_valid_data()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            RegisteredCommands commands = Collect(product);
            OverlaysDebugModule overlays = commands.Module<OverlaysDebugModule>()!;
            BlowsDebugModule blows = commands.Module<BlowsDebugModule>()!;
            InspectDebugModule people = commands.Module<InspectDebugModule>()!;
            PaceDebugModule time = commands.Module<PaceDebugModule>()!;
            JumpDebugModule jump = commands.Module<JumpDebugModule>()!;

            // Spawn a known resident 8 m ahead so people/jump/blows have concrete actors regardless of seed layout.
            Vector3 feet = product.Walker.Feet;
            Vector3 ahead = feet + Vector3.Normalize(product.Walker.Forward with { Y = 0f }) * 8f;
            Vector3 spawnSpot = product.Scenes.Level!.Navigation.Nearest(ahead) ?? feet;
            Enemy resident = product.Play.Enemies.SpawnAt("ripper", spawnSpot, EnemyRole.Resident);
            string enemyName = product.Play.Actors!.NameOf(resident.ActorId);

            // people.data returns player + enemy with Rift Riders role, stats and sensing lines.
            JsonArray allPeople = JsonNode.Parse(people.Data("all").Message)!.AsArray();
            Assert.Contains(allPeople, n => n!["name"]!.GetValue<string>() == "player");
            Assert.Contains(allPeople, n => n!["name"]!.GetValue<string>() == enemyName);

            JsonObject enemyData = JsonNode.Parse(people.Data(enemyName).Message)!.AsObject();
            Assert.Equal(enemyName, enemyData["name"]!.GetValue<string>());
            Assert.True(enemyData["here"]!.GetValue<bool>());
            string[] lines = [.. enemyData["lines"]!.AsArray().Select(l => l!["line"]!.GetValue<string>())];
            Assert.Contains(lines, l => l.Contains("resident (ripper)", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.Contains("health", StringComparison.Ordinal) && l.Contains("pace", StringComparison.Ordinal));

            // blows.data reflects BlowsOverlay activation and captures missed player attacks.
            JsonObject blowsOff = JsonNode.Parse(blows.Data().Message)!.AsObject();
            Assert.False(blowsOff["isOn"]!.GetValue<bool>());
            Assert.True(overlays.On("blows").Succeeded);
            driver.Tick(0); // BlowsOverlay.Draw activates StrikeLog
            product.Play.Combat.Use();
            for (int i = 0; i < 30; i++) driver.Tick(1);
            JsonObject blowsOn = JsonNode.Parse(blows.Data().Message)!.AsObject();
            Assert.True(blowsOn["isOn"]!.GetValue<bool>());
            Assert.NotEmpty(blowsOn["blows"]!.AsArray());
            Assert.True(overlays.Off("blows").Succeeded);

            // time.data / time.speed / time.step govern PlayTime cleanly.
            JsonObject timeInitial = JsonNode.Parse(time.Data().Message)!.AsObject();
            Assert.Equal(1d, timeInitial["speed"]!.GetValue<double>());
            Assert.True(time.Speed(0).Succeeded);
            JsonObject timeStopped = JsonNode.Parse(time.Data().Message)!.AsObject();
            Assert.Equal(0d, timeStopped["speed"]!.GetValue<double>());
            Assert.False(timeStopped["goes"]!.GetValue<bool>());
            double beforeStep = product.WorldSeconds;
            Assert.True(time.Step(6).Succeeded);
            for (int i = 0; i < 10; i++) driver.Tick();
            Assert.InRange(product.WorldSeconds - beforeStep, 5.5 * RidersHost.FixedDelta, 6.5 * RidersHost.FixedDelta);
            Assert.True(time.Speed(1).Succeeded);

            // jump.data / jump.fits / jump.bring work on the live level.
            JsonObject jumpData = JsonNode.Parse(jump.Data().Message)!.AsObject();
            string[] jumpTargets = [.. jumpData["things"]!.AsArray().Select(t => t!["name"]!.GetValue<string>())];
            Assert.Contains("arrival", jumpTargets);
            Assert.Contains(enemyName, jumpTargets);

            JsonObject fitsHere = JsonNode.Parse(jump.Fits(feet.X, feet.Y, feet.Z, asData: true).Message)!.AsObject();
            Assert.True(fitsHere["fits"]!.GetValue<bool>());
            JsonObject fitsVoid = JsonNode.Parse(jump.Fits(9999, 0, 9999, asData: true).Message)!.AsObject();
            Assert.False(fitsVoid["fits"]!.GetValue<bool>());

            // jump.bring moves the enemy's physical body in front of the player on settle.
            DebugCommandResult brought = jump.Bring(enemyName);
            Assert.True(brought.Succeeded, brought.Message);
            product.Play.Actors.Settle();
            Assert.InRange(Vector3.Distance(resident.Feet, product.Walker.Feet), 0.5f, 3.5f);
        });
    }

    [Fact]
    public void Following_tracks_enemy_decisions_and_orbits_over_FlyingView()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            RegisteredCommands commands = Collect(product);
            FollowDebugModule follow = commands.Module<FollowDebugModule>()!;

            Vector3 spawnSpot = product.Scenes.Level!.Navigation.Nearest(
                product.Walker.Feet + Vector3.Normalize(product.Walker.Forward with { Y = 0f }) * 6f)
                ?? product.Walker.Feet;
            Enemy chaser = product.Play.Enemies.SpawnAt("ripper", spawnSpot, EnemyRole.Chaser);
            string chaserName = product.Play.Actors!.NameOf(chaser.ActorId);

            Assert.True(follow.Behind(chaserName).Succeeded);
            Assert.True(product.Walker.Flying);
            Assert.True(product.Walker.FlyingView.Stays);
            Assert.Contains("ways", product.Developer.Overlays.On);

            for (int i = 0; i < 15; i++) driver.Tick(1);

            JsonObject followData = JsonNode.Parse(follow.Data().Message)!.AsObject();
            Assert.True(followData["follows"]!.GetValue<bool>());
            Assert.Equal(chaserName, followData["name"]!.GetValue<string>());
            Assert.True(followData["tellsDecisions"]!.GetValue<bool>());
            Assert.True(follow.Far(6).Succeeded);
            Assert.True(follow.Turn(90).Succeeded);

            Assert.True(follow.LetGo().Succeeded);
            Assert.False(product.Walker.Flying);
            Assert.DoesNotContain("ways", product.Developer.Overlays.On);
        });
    }

    [Fact]
    public void Timings_slow_commands_profile_updates_and_riders_parts()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            RegisteredCommands commands = Collect(product);
            SlowDebugModule slow = commands.Module<SlowDebugModule>()!;

            JsonObject before = JsonNode.Parse(slow.Data().Message)!.AsObject();
            Assert.False(before["on"]!.GetValue<bool>());
            Assert.Equal(0, before["updates"]!.GetValue<int>());

            try
            {
                Assert.True(slow.On().Succeeded);
                driver.Tick(0, RidersHost.KeyDown(KeyboardControl.KeyT));
                for (int i = 0; i < 5; i++) driver.Tick(1);
                driver.Tick(0, RidersHost.KeyUp(KeyboardControl.KeyT));

                JsonObject active = JsonNode.Parse(slow.Data().Message)!.AsObject();
                Assert.True(active["on"]!.GetValue<bool>());
                Assert.True(active["updates"]!.GetValue<int>() >= 5);
                string[] partPaths = [.. active["parts"]!.AsArray().Select(p =>
                    string.Join(" > ", p!["path"]!.AsArray().Select(seg => seg!.GetValue<string>())))];
                Assert.Contains(partPaths, p => p.Contains("input", StringComparison.Ordinal));
                Assert.Contains(partPaths, p => p.Contains("play-step", StringComparison.Ordinal));
                Assert.Contains(partPaths, p => p.Contains("publish-snapshot", StringComparison.Ordinal));
                Assert.Contains(partPaths, p => p.Contains("publish-hud", StringComparison.Ordinal));
            }
            finally
            {
                Assert.True(slow.Off().Succeeded);
            }

            JsonObject after = JsonNode.Parse(slow.Data().Message)!.AsObject();
            Assert.False(after["on"]!.GetValue<bool>());
            Assert.True(after["updates"]!.GetValue<int>() >= 5);
            Assert.True(slow.Forget().Succeeded);
            Assert.Equal(0, JsonNode.Parse(slow.Data().Message)!.AsObject()["updates"]!.GetValue<int>());
        });
    }

    [Fact]
    public void Zero_allocations_while_overlays_and_timings_are_off()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            RidersDeveloper developer = product.Developer;
            Assert.Empty(developer.Overlays.On);
            Assert.False(developer.Timings.IsOn);
            Assert.False(developer.Following.IsOn);

            Part testPart = new("zero-alloc-check");
            ProductUpdateFacts facts = new(
                ProductLifecycleState.Running,
                1, 1, 0, 10, 60, 1, 0, RidersHost.FixedDelta, true, 1d, 0, RidersHost.FixedDelta);

            // Warm up JIT and cached empty arrays before measuring.
            for (int i = 0; i < 5; i++)
            {
                using (developer.BeginUpdate(facts))
                {
                    using (testPart.Time()) { }
                    developer.Steps(product.PlayTime, 1, RidersHost.FixedDelta);
                    developer.StepFollowedMind((float)RidersHost.FixedDelta);
                    developer.Look(RidersHost.FixedDelta, (float)RidersHost.FixedDelta);
                    _ = developer.IsPlanOverlayOn;
                    developer.DrawOverlays(1);
                }
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 50; i++)
            {
                using (developer.BeginUpdate(facts))
                {
                    using (testPart.Time()) { }
                    developer.Steps(product.PlayTime, 1, RidersHost.FixedDelta);
                    developer.StepFollowedMind((float)RidersHost.FixedDelta);
                    developer.Look(RidersHost.FixedDelta, (float)RidersHost.FixedDelta);
                    _ = developer.IsPlanOverlayOn;
                    developer.DrawOverlays(1);
                }
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0L, allocated);
        });
    }

    [Fact]
    public void People_follow_records_live_enemy_decisions_for_inspect_and_stops_when_off()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            RegisteredCommands commands = Collect(product);
            InspectDebugModule people = commands.Module<InspectDebugModule>()!;

            Vector3 spawnSpot = product.Scenes.Level!.Navigation.Nearest(
                product.Walker.Feet + Vector3.Normalize(product.Walker.Forward with { Y = 0f }) * 8f)
                ?? product.Walker.Feet;
            Enemy chaser = product.Play.Enemies.SpawnAt("ripper", spawnSpot, EnemyRole.Chaser);
            string chaserName = product.Play.Actors!.NameOf(chaser.ActorId);

            // Start following the chaser and advance world time while holding T so it chooses and acts.
            DebugCommandResult followed = people.Follow(chaserName);
            Assert.True(followed.Succeeded, followed.Message);
            Assert.Equal(chaser.ActorId, product.Developer.Minds!.Followed);

            driver.Tick(0, RidersHost.KeyDown(KeyboardControl.KeyT));
            for (int i = 0; i < 10; i++) driver.Tick(1);
            driver.Tick(0, RidersHost.KeyUp(KeyboardControl.KeyT));

            Assert.NotEmpty(product.Developer.Minds.Decided);
            DebugCommandResult inspected = people.Inspect(chaserName);
            Assert.True(inspected.Succeeded, inspected.Message);
            Assert.Contains("go after player", inspected.Message, StringComparison.Ordinal);
            Assert.Contains("because", inspected.Message, StringComparison.Ordinal);

            // Turning people.follow off clears and stops recording subsequent decisions.
            DebugCommandResult stopped = people.Follow("off");
            Assert.True(stopped.Succeeded, stopped.Message);
            Assert.Null(product.Developer.Minds.Followed);
            Assert.Empty(product.Developer.Minds.Decided);

            driver.Tick(0, RidersHost.KeyDown(KeyboardControl.KeyT));
            for (int i = 0; i < 10; i++) driver.Tick(1);
            driver.Tick(0, RidersHost.KeyUp(KeyboardControl.KeyT));

            Assert.Empty(product.Developer.Minds.Decided);
            DebugCommandResult afterOff = people.Inspect(chaserName);
            Assert.True(afterOff.Succeeded, afterOff.Message);
            Assert.DoesNotContain("go after player", afterOff.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Chase_page_damage_button_executes_valid_damage_kind_and_reduces_player_health()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            RegisteredCommands commands = Collect(product);
            MenuDebugModule menu = commands.Module<MenuDebugModule>()!;
            PlayerDebugCommands playerCommands = commands.Module<PlayerDebugCommands>()!;

            JsonObject chasePage = JsonNode.Parse(menu.Data("chase").Message)!.AsObject();
            string damageCommand = CommandsIn(chasePage["lines"]!)
                .Single(cmd => cmd.StartsWith("riders.dev.damage ", StringComparison.Ordinal));
            string[] parts = damageCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(3, parts.Length);
            int amount = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            string kind = parts[2];
            Assert.Equal("physical", kind);

            double healthBefore = product.Play.Vitals.Health.Current;
            DebugCommandResult result = playerCommands.Damage(amount, kind);
            Assert.True(result.Succeeded, result.Message);
            Assert.True(product.Play.Vitals.Health.Current < healthBefore,
                $"Expected Chase page damage button '{damageCommand}' to reduce player health from {healthBefore}.");
        });
    }

    private static RegisteredCommands Collect(RustyRidersProduct product)
    {
        RegisteredCommands commands = new();
        product.RegisterDebugCommands(commands);
        return commands;
    }

    private static IEnumerable<string> CommandsIn(JsonNode lines) => lines.AsArray().SelectMany(line => (string?[])
    [
        (string?)line!["command"],
        (string?)line["on"],
        (string?)line["off"],
        .. line["choices"]?.AsArray().Select(one => (string?)one!["command"]) ?? [],
    ]).OfType<string>();

    private sealed class RegisteredCommands : IDebugCommandModuleRegistrar
    {
        private readonly List<IDebugCommandModule> modules = [];
        private readonly HashSet<string> commandNames = new(StringComparer.Ordinal);

        public DebugCommandRegistrationResult Register<TModule>(TModule module) where TModule : class, IDebugCommandModule
        {
            modules.Add(module);
            foreach (MethodInfo method in module.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (method.GetCustomAttribute<DebugCommandAttribute>() is { } attr)
                    commandNames.Add(attr.Name);
            }
            return default;
        }

        internal T? Module<T>() where T : class, IDebugCommandModule => modules.OfType<T>().FirstOrDefault();
        internal bool Has(string name) => commandNames.Contains(name);
    }
}
