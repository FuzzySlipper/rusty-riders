using System.Diagnostics;
using Rusty.Engine;
using RustyRiders.Game;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Levels.Voxels;
using Xunit.Abstractions;

namespace RustyRiders.Tests;

/// <summary>
/// Headless verification and kit-vs-voxels load-cost benchmarks for the StoneRoadMap small-voxel build (#13307).
/// </summary>
public sealed class VoxelLevelTests(ITestOutputHelper output)
{
    [Fact]
    public void VoxelKitRecipe_loads_strictly_for_StoneRoadMap()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            VoxelKitRecipe? recipe = VoxelKitRecipe.Load(engine, "StoneRoadMap");
            Assert.NotNull(recipe);
            Assert.Equal(0.0625, recipe.VoxelMetres, 6);
            Assert.Equal(32u, recipe.ChunkSize);
            Assert.NotNull(recipe.Surfaces.Wall.Relief);
            Assert.NotNull(recipe.Surfaces.Floor.Relief);
            Assert.NotNull(recipe.Surfaces.Ceiling.Relief);
            Assert.NotNull(recipe.Surfaces.Trim.Relief);
            Assert.NotNull(recipe.Surfaces.Mortar);
            Assert.NotNull(recipe.Surfaces.Scorched);
            Assert.NotNull(recipe.Masonry);
            Assert.NotNull(recipe.Damage);
            Assert.NotNull(recipe.Props);
            Assert.NotNull(recipe.Surfaces.Mural);
            Assert.NotNull(recipe.AlcoveMurals);
        });
    }

    [Fact]
    public void StoneRoadMap_voxels_places_cubeobjects_has_two_material_walls_chips_scorches_and_protects_floor()
    {
        const string levelJson = """
            {
              "artRoot": "art",
              "tileset": "StoneRoadMap",
              "layout": "LevelLayout 3",
              "seed": 1,
              "wallHeight": 8,
              "backgroundColor": [0.03, 0.028, 0.048],
              "build": "voxels"
            }
            """;
        using RidersHost.Session host = RidersHost.Create(contentOverrides: new Dictionary<string, string> { ["level.json"] = levelJson });
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlay();

            LevelScene? level = product.Scenes.Level;
            Assert.NotNull(level);
            LevelVoxels? voxels = level.Voxels;
            Assert.NotNull(voxels);
            Assert.True(voxels.PlacedPropCount > 0, "Expected Voxel Lab .cubeobject props to be placed on alcoves/halls.");
            Assert.DoesNotContain(level.Problems, p => !p.Contains("art/", StringComparison.OrdinalIgnoreCase));

            // Regression check: doorway left wall must expose dressed WallSlot (1) in front with MortarSlot (8) 1 cube behind it.
            SpatialHit doorLeft = engine.Spatial.PickVoxel(new(level.Session, new(-12.5f, 2.4f, 14.5f), System.Numerics.Vector3.UnitZ, 20f));
            Assert.True(doorLeft.Present, "Expected doorway left wall ray to hit masonry.");
            VoxelReadout frontCell = engine.Voxel.Read(new(level.Session, new VoxelAddress(doorLeft.VoxelX, doorLeft.VoxelY, doorLeft.VoxelZ)));
            VoxelReadout backingCell = engine.Voxel.Read(new(level.Session, new VoxelAddress(doorLeft.VoxelX, doorLeft.VoxelY, doorLeft.VoxelZ + 1)));
            Assert.Equal((uint)VoxelGeometry.WallSlot, frontCell.MaterialSlot);
            Assert.Equal((uint)VoxelGeometry.MortarSlot, backingCell.MaterialSlot);

            // Shoot straight down into the walkable floor at SpawnFeet: must NEVER carve pits below y = 0, only scorch.
            System.Numerics.Vector3 floorHit = new(level.SpawnFeet.X, 0f, level.SpawnFeet.Z);
            VoxelImpactResult floorImpact = level.ImpactWorld(floorHit + System.Numerics.Vector3.UnitY * 1.5f, floorHit, -System.Numerics.Vector3.UnitY, VoxelImpactKind.Shot);
            Assert.Equal(0, floorImpact.ChippedCubes);
            Assert.True(floorImpact.ScorchedCubes > 0, "Expected floor shot to scorch stone without digging a pit.");

            // Impact the doorway left wall: must chip cubes AND leave a scorched rim.
            VoxelImpactResult wallImpact = level.ImpactWorld(new(-12.5f, 2.4f, 14.5f), doorLeft.Point, System.Numerics.Vector3.UnitZ, VoxelImpactKind.Shot);
            Assert.True(wallImpact.ChippedCubes > 0, "Expected wall shot to chip cubes out of the masonry.");
            Assert.True(wallImpact.ScorchedCubes > 0, "Expected wall shot to leave a scorched rim.");

            // Step gameplay physics/upkeep cleanly after the strike.
            for (int i = 0; i < 6; i++) level.Step(1f / 60f);
            output.WriteLine($"Placed props={voxels.PlacedPropCount}, wallFront={frontCell.MaterialSlot}, wallBack={backingCell.MaterialSlot}, wallImpact=({wallImpact.ChippedCubes} chipped, {wallImpact.ScorchedCubes} scorched), floorImpact=({floorImpact.ChippedCubes} chipped, {floorImpact.ScorchedCubes} scorched)");
        });
    }

    [Fact]
    public void StoneRoadMap_voxels_build_is_playable_walks_on_voxel_floor_and_switches_with_kit()
    {
        const string levelJson = """
            {
              "artRoot": "art",
              "tileset": "StoneRoadMap",
              "layout": "LevelLayout 3",
              "seed": 1,
              "wallHeight": 8,
              "backgroundColor": [0.03, 0.028, 0.048],
              "build": "voxels"
            }
            """;
        using RidersHost.Session host = RidersHost.Create(contentOverrides: new Dictionary<string, string> { ["level.json"] = levelJson });
        host.Call(engine =>
        {
            PreparationJobs jobs = new();
            using RustyRidersProduct product = new(engine, jobs);
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlay();

            LevelScene? voxelLevel = product.Scenes.Level;
            Assert.NotNull(voxelLevel);
            Assert.Equal(LevelSettings.VoxelsBuild, product.Scenes.Settings.Build);
            Assert.True(voxelLevel.Playable);
            Assert.True(voxelLevel.Points.Rifts.Count >= 2);
            Assert.True(voxelLevel.Navigation.Receipt.WalkableCellCount > 100);
            Assert.DoesNotContain(voxelLevel.Problems, p => !p.Contains("art/", StringComparison.OrdinalIgnoreCase));

            VoxelSceneReadout readout = engine.Voxel.ReadScene(new(voxelLevel.Session));
            Assert.True(readout.Present);
            Assert.Equal(0.0625, readout.VoxelSize, 6);
            Assert.True(readout.ResidentChunkCount > 50);
            Assert.True(readout.ColliderChunkCount > 50);
            Assert.True(readout.SolidVoxelCount > 100_000);
            output.WriteLine($"Voxels status: {voxelLevel.Status}");
            output.WriteLine($"VoxelSceneReadout: chunks={readout.ResidentChunkCount}, colliders={readout.ColliderChunkCount}, solid={readout.SolidVoxelCount}, meshUs={readout.MeshMicroseconds}");

            // Walker stands cleanly on the y = 0 voxel floor.
            for (int i = 0; i < 15 && product.Walker.Airborne; i++) driver.Tick();
            Assert.False(product.Walker.Airborne);
            Assert.InRange(product.Walker.Feet.Y, -0.05f, 0.25f);

            // Switch cleanly voxels -> kit -> voxels without leaking or throwing.
            product.Scenes.SetBuild(LevelSettings.KitBuild);
            Assert.NotNull(product.Scenes.Level);
            Assert.True(product.Scenes.Level.Playable);

            product.Scenes.SetBuild(LevelSettings.VoxelsBuild);
            Assert.NotNull(product.Scenes.Level);
            Assert.True(product.Scenes.Level.Playable);
            Assert.DoesNotContain(product.Scenes.Level.Problems, p => !p.Contains("art/", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void StoneRoadMap_voxels_background_build_settles_cleanly()
    {
        using RidersHost.Session host = RidersHost.Create();
        PreparationJobs jobs = new();
        LevelBuild build = host.Call(engine =>
        {
            LevelRules rules = LevelRules.Load(engine);
            LevelSettings settings = LevelSettings.Load(engine) with
            {
                Tileset = "StoneRoadMap",
                Layout = "LevelLayout 3",
                Build = LevelSettings.VoxelsBuild,
            };
            return new LevelBuild(engine, jobs, rules, settings, 1);
        });
        try
        {
            LevelScene? ready = null;
            for (int step = 0; step < 2000 && ready is null; step++)
            {
                ready = host.Call(_ => build.Advance(0.012));
                if (ready is null) Thread.Sleep(2);
            }

            Assert.NotNull(ready);
            host.Call(_ =>
            {
                using (ready)
                {
                    Assert.True(ready.Playable);
                    Assert.DoesNotContain(ready.Problems, p => !p.Contains("art/", StringComparison.OrdinalIgnoreCase));
                    output.WriteLine($"Background build report: {build.Report}");
                    output.WriteLine($"Status: {ready.Status}");
                }
            });
        }
        finally
        {
            host.Call(_ => build.Dispose());
        }
    }

    [Theory]
    [InlineData("LevelLayout 3")]
    [InlineData("LevelLayout 9")]
    public void Benchmark_StoneRoadMap_kit_vs_voxels(string layoutId)
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            LevelRules rules = LevelRules.Load(engine);
            LevelSettings baseSettings = LevelSettings.Load(engine) with { Tileset = "StoneRoadMap", Layout = layoutId };

            int kitSeed = 1;
            long tKit = Stopwatch.GetTimestamp();
            using LevelScene kitScene = LevelBuild.Now(engine, rules, baseSettings with { Build = LevelSettings.KitBuild }, ref kitSeed);
            double kitMs = Stopwatch.GetElapsedTime(tKit).TotalMilliseconds;

            int voxSeed = 1;
            long tVox = Stopwatch.GetTimestamp();
            using LevelScene voxScene = LevelBuild.Now(engine, rules, baseSettings with { Build = LevelSettings.VoxelsBuild }, ref voxSeed);
            double voxMs = Stopwatch.GetElapsedTime(tVox).TotalMilliseconds;

            VoxelSceneReadout readout = engine.Voxel.ReadScene(new(voxScene.Session));

            Assert.True(kitScene.Playable);
            Assert.True(voxScene.Playable);
            Assert.DoesNotContain(voxScene.Problems, p => !p.Contains("art/", StringComparison.OrdinalIgnoreCase));

            output.WriteLine($"=== {layoutId} (seed kit={kitSeed}, voxels={voxSeed}) ===");
            output.WriteLine($"KIT    total={kitMs:0.0} ms | {kitScene.Status.Replace("\n", " | ")}");
            output.WriteLine($"VOXELS total={voxMs:0.0} ms | {voxScene.Status.Replace("\n", " | ")}");
            output.WriteLine($"VOXELS engine: chunks={readout.ResidentChunkCount}, colliders={readout.ColliderChunkCount}, solid={readout.SolidVoxelCount:N0}, meshMs={readout.MeshMicroseconds / 1000.0:0.0}");
        });
    }
}
