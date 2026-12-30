using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Input;
using Rusty.Engine.Testing;
using RustyRiders.Game;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Mechanics;
using RustyWorlds;

namespace RustyRiders.Tests;

/// <summary>
/// Baseline headless smoke tests establishing the pre-switch contract on the pinned Rusty Worlds release (#13276):
/// Worlds package resolution, level + navigation + scene switching, waiting-world freeze/advance, combat hit/reload,
/// and run reset/bank persistence.
/// </summary>
public sealed class BaselineSmokeTests
{
    [Fact]
    public void RustyWorlds_package_loads_on_pinned_engine_pair()
    {
        Assert.False(string.IsNullOrWhiteSpace(WorldsBuild.Version));
    }

    [Fact]
    public void Initial_level_builds_playable_navigation_and_switches_scenes_cleanly()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            product.Start();

            LevelScene? level = product.Scenes.Level;
            Assert.NotNull(level);
            Assert.True(level.Playable);
            Assert.True(level.Points.Rifts.Count >= 2);
            Assert.True(level.Navigation.Receipt.WalkableCellCount > 0);

            // Switch to kit build on StoneRoadMap, then range, then gallery, then back to level.
            product.Scenes.GoTo("StoneRoadMap", "LevelLayout 3", 1);
            product.Scenes.SetBuild(LevelSettings.KitBuild);
            Assert.NotNull(product.Scenes.Level);
            Assert.True(product.Scenes.Level.Playable);

            product.Scenes.EnterRange(product.Play.Mechanics);
            Assert.True(product.Scenes.ShowingRange);

            product.Scenes.EnterGallery();
            Assert.True(product.Scenes.ShowingGallery);

            product.Scenes.ReturnToLevel();
            Assert.True(product.Scenes.ShowingLevel);
        });
    }

    [Fact]
    public void Waiting_world_holds_when_still_and_advances_for_wait_and_actions()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlay();

            Assert.False(product.InMenu);
            // Settle initial spawn onto ground (Walker starts ungrounded until its first step).
            for (int i = 0; i < 10 && product.Walker.Airborne; i++) driver.Tick();
            Assert.False(product.Walker.Airborne);
            driver.Tick();
            double startWorld = product.WorldSeconds;

            // Standing still while grounded holds the world frozen.
            for (int i = 0; i < 10; i++) driver.Tick();
            Assert.Equal(0d, driver.GameplayRate);
            Assert.Equal(startWorld, product.WorldSeconds);

            // Pressing T requests a wait advance and runs world time until finished, then holds again.
            driver.Tick(input: RidersHost.KeyDown(KeyboardControl.KeyT));
            driver.Tick(input: RidersHost.KeyUp(KeyboardControl.KeyT));
            Assert.True(product.PlayTime.ByHand);
            Assert.Equal(1d, driver.GameplayRate);
            for (int i = 0; i < 40; i++) driver.Tick();
            Assert.True(product.WorldSeconds > startWorld + 0.4);
            Assert.False(product.PlayTime.ByHand);
            Assert.Equal(0d, driver.GameplayRate);
        });
    }

    [Fact]
    public void Combat_hit_reload_and_run_bank_persistence_work_headlessly()
    {
        string saveDir = Path.Combine(Path.GetTempPath(), $"rusty-riders-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(saveDir);
        try
        {
            using (RidersHost.Session host = RidersHost.Create(saveDir))
            {
                host.Call(engine =>
                {
                    PreparationJobs jobs = new();
                    using RustyRidersProduct product = new(engine, jobs);
                    RidersHost.Driver driver = new(engine, product);
                    driver.EnterPlay();

                    // Select flintlock from equipped armory.
                    product.Play.Combat.EquipAllAndRefill();
                    int flintlockIndex = product.Play.Inventory.Weapons
                        .Select((item, index) => (item, index))
                        .First(entry => entry.item.Id == "laser-flintlock").index;
                    product.Play.Combat.Select(flintlockIndex);

                    Vector3 forward = product.Walker.Forward with { Y = 0 };
                    forward = forward.LengthSquared() > 1e-6f ? Vector3.Normalize(forward) : -Vector3.UnitZ;
                    TrainingDummy dummy = product.Play.Combat.AddDummy(product.Walker.Feet + forward * 4f);
                    int healthBefore = dummy.Stats.Track(ActorStats.HealthTrack).ValueInt;
                    int loadedBefore = product.Play.Combat.Held.Loaded;

                    float? shotCost = product.Play.Combat.Use();
                    Assert.NotNull(shotCost);
                    Assert.Equal(loadedBefore - 1, product.Play.Combat.Held.Loaded);

                    // Step enough world seconds for windup + commit + recovery.
                    for (int i = 0; i < 30; i++)
                        product.Play.Strikes!.Step((float)RidersHost.FixedDelta);

                    int healthAfter = dummy.Stats.Track(ActorStats.HealthTrack).ValueInt;
                    Assert.True(healthAfter < healthBefore, $"Expected flintlock shot to hurt dummy ({healthBefore} -> {healthAfter}).");

                    // Reload refills the spent round via HeldHands.BeginWork / WorkAvailable.
                    float? reloadCost = product.Play.Combat.Reload();
                    Assert.NotNull(reloadCost);
                    for (int i = 0; i < 90; i++)
                    {
                        product.Play.Combat.StepHands((float)RidersHost.FixedDelta);
                        product.Play.Strikes!.Step((float)RidersHost.FixedDelta);
                    }
                    Assert.Equal(loadedBefore, product.Play.Combat.Held.Loaded);

                    // Defeat ends the run, increments saved run counter, and resets haul.
                    product.Play.Inventory.Take(product.Play.Items.Item("scrap")!, 5);
                    Assert.Equal(5, product.Play.Inventory.Haul);
                    product.Run.Fell();
                    Assert.Equal(0, product.Play.Inventory.Haul);
                    Assert.Equal(1, product.Run.Bank.Runs);
                });
            }

            // Fresh host reloads the saved bank record.
            using (RidersHost.Session host = RidersHost.Create(saveDir))
            {
                host.Call(engine =>
                {
                    PreparationJobs jobs = new();
                    using RustyRidersProduct product = new(engine, jobs);
                    Assert.Equal(1, product.Run.Bank.Runs);
                    Assert.Equal(2, product.Run.Run);
                });
            }
        }
        finally
        {
            if (Directory.Exists(saveDir)) Directory.Delete(saveDir, recursive: true);
        }
    }
}
