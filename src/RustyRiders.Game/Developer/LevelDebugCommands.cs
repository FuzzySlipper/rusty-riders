using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rusty.Engine.Debugging;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Levels.Kit;
using RustyRiders.Game.Player;
using RustyRiders.Game.Range;

namespace RustyRiders.Game.Developer;

/// <summary>
/// Live-debug commands for Rift Riders' level generation, room plan, rift travel, scene switching and combat range
/// (general teleporting, overlays, inspection and time controls live on <see cref="RustyWorlds.Developing"/> modules).
/// </summary>
internal sealed class LevelDebugCommands(
    Func<IWalkScene> scene,
    Walker walker,
    Func<string, string, int, string?> buildLevel,
    Func<string, string?> setBuild,
    Func<int, string?> setSeed,
    Func<string?, string?> setFloorTexture,
    Func<(bool Building, string Last)> background,
    Action<string, string, int> travel,
    Func<string> returnToLevel,
    Func<string> enterGallery,
    Func<string> enterRange,
    Func<string> exitRange,
    Func<string> respawnRange,
    Func<string> resetRangeProps,
    Func<string> refillRangeArmory,
    Func<string, string?> setWaitingWorld) : IDebugCommandModule
{
    [DebugCommand("riders.level.inspect", Description = "Read the current level's status, entry, arrival, rifts (with destinations), caches, resident spots and navigation.")]
    public DebugCommandResult Inspect()
    {
        if (scene() is not LevelScene level) return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "Not in a level.");
        LevelPoints points = level.Points;
        return DebugCommandResult.Success(JsonSerializer.Serialize(new LevelInspection(level.Status, Xyz(points.Entry), Xyz(points.Arrival),
            points.Rifts.Select(r => new RiftInspection(r.Index, Xyz(r.Feet), r.Destination?.Tileset ?? "", r.Destination?.Name ?? "return")).ToArray(),
            points.Caches.Select(Xyz).ToArray(), points.Residents.Select(Xyz).ToArray(), level.Problems.ToArray()),
            DebugJson.Default.LevelInspection));
    }

    [DebugCommand("riders.dev.level", Description = "Developer override: build and enter a level of a tileset, layout and seed (layout ids contain spaces: quote them).")]
    public DebugCommandResult Level(string tileset, string layout, int seed) =>
        buildLevel(tileset, layout, seed) is { } refusal
            ? DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, refusal)
            : Inspect();

    [DebugCommand("riders.dev.level.return", Description = "Developer override: return from the combat range or art gallery to the current level.")]
    public DebugCommandResult ReturnToLevel() => DebugCommandResult.Success(returnToLevel());

    [DebugCommand("riders.dev.gallery", Description = "Developer override: enter the converted-art gallery (G also toggles it).")]
    public DebugCommandResult EnterGallery() => DebugCommandResult.Success(enterGallery());

    [DebugCommand("riders.dev.seed", Description = "Developer override: rebuild the current level with an exact seed.")]
    public DebugCommandResult Seed(int seed) =>
        setSeed(seed) is { } refusal
            ? DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, refusal)
            : Inspect();

    [DebugCommand("riders.dev.floor-texture", Description = "Developer override: rebuild the current level with a shell floor texture id, or 'default' for the tileset's own.")]
    public DebugCommandResult FloorTexture(string textureId) =>
        setFloorTexture(string.Equals(textureId, "default", StringComparison.OrdinalIgnoreCase) ? null : textureId) is { } refusal
            ? DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, refusal)
            : Inspect();

    [DebugCommand("riders.dev.travelto", Description = "Developer override: build a level of a tileset, layout and seed in the background, as a rift's destination is, and enter it once drawn; riders.level.building reports when and what it cost.")]
    public DebugCommandResult TravelTo(string tileset, string layout, int seed)
    {
        travel(tileset, layout, seed);
        return Building();
    }

    [DebugCommand("riders.level.building", Description = "Read whether a level is being built in the background (travel, the developer keys) and what the last such build cost: its seconds, attempts, updates and the longest update's share.")]
    public DebugCommandResult Building()
    {
        (bool building, string last) = background();
        return DebugCommandResult.Success(building ? $"building; last: {last}" : $"idle; last: {last}");
    }

    [DebugCommand("riders.level.route", Description = "Route from the arrival point to rift <index>: outcome, cells visited, and the nearest point reached when there is no path.")]
    public DebugCommandResult Route(int index)
    {
        if (scene() is not LevelScene level) return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "Not in a level.");
        if (index < 0 || index >= level.Points.Rifts.Count)
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Rifts are 0 to {level.Points.Rifts.Count - 1}.");
        Rusty.Engine.NavigationStepResult route = level.Navigation.Route(level.Points.Arrival, level.Points.Rifts[index].Feet);
        return DebugCommandResult.Success(FormattableString.Invariant(
            $"{route.Outcome}: visited {route.Visited}, path {route.Path.Length} cells, nearest {(route.NearestPresent ? $"{route.Nearest.X:0.0}, {route.Nearest.Y:0.0}, {route.Nearest.Z:0.0}" : "none")}"));
    }

    [DebugCommand("riders.dev.travel", Description = "Developer override: stand in rift <index>, so the next update goes through it.")]
    public DebugCommandResult Travel(int index)
    {
        if (scene() is not LevelScene level) return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "Not in a level.");
        if (index < 0 || index >= level.Points.Rifts.Count)
            return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, $"Rifts are 0 to {level.Points.Rifts.Count - 1}.");
        RiftPoint rift = level.Points.Rifts[index];
        walker.Place(rift.Feet, walker.LookState.YawRadians * 180 / MathF.PI);
        return DebugCommandResult.Success($"Standing in rift {index} to {rift.Destination?.Name ?? "return"}.");
    }

    [DebugCommand("riders.level.plan", Description = "Read the current level's room plan in glTF metres: its rooms (node, tags, cells, footprint bounds, kit family, ceiling), corridor cells, doorways (centre on the wall line, way into the room) and open area.")]
    public DebugCommandResult Plan()
    {
        if (scene() is not LevelScene level) return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "Not in a level.");
        RoomPlan plan = level.Plan;
        return DebugCommandResult.Success(JsonSerializer.Serialize(new PlanInspection(plan.Summary,
            plan.Rooms.Select(room => new RoomInspection(room.Node, room.Tags, room.Cells,
                [-room.Max.X, room.Min.Y], [-room.Min.X, room.Max.Y], room.Family?.Id ?? "", room.Height)).ToArray(), plan.CorridorCells,
                plan.Doorways.Select(d => new DoorwayInspection([-d.Centre.X, d.Centre.Y], [-d.IntoRoom.X, d.IntoRoom.Y])).ToArray(), level.ShowPlan),
            DebugJson.Default.PlanInspection));
    }

    [DebugCommand("riders.dev.build", Description = "Developer override: rebuild the current level as tiles, shells, sweeps or kit (as B cycles them).")]
    public DebugCommandResult Build(string build) =>
        setBuild(build) is { } refusal
            ? DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, refusal)
            : Inspect();

    [DebugCommand("riders.dev.range", Description = "Developer override: enter the combat test range (passive wandering targets, E console buttons, Dynamics physics clutter; K also toggles it).")]
    public DebugCommandResult EnterCombatRange() => DebugCommandResult.Success(enterRange());

    [DebugCommand("riders.dev.range.exit", Description = "Developer override: leave the combat test range and return to the current level.")]
    public DebugCommandResult ExitCombatRange() => DebugCommandResult.Success(exitRange());

    [DebugCommand("riders.dev.range.respawn", Description = "Combat test range: respawn all passive wandering targets (same as pressing E on the red console).")]
    public DebugCommandResult RespawnRangeTargets() => DebugCommandResult.Success(respawnRange());

    [DebugCommand("riders.dev.range.reset", Description = "Combat test range: reset all physics clutter props to their starting stacks (same as pressing E on the amber console).")]
    public DebugCommandResult ResetRangeProps() => DebugCommandResult.Success(resetRangeProps());

    [DebugCommand("riders.dev.range.armory", Description = "Combat test range: equip every weapon and refill health, charge and ammunition (same as pressing E on the blue console).")]
    public DebugCommandResult RefillArmory() => DebugCommandResult.Success(refillRangeArmory());

    [DebugCommand("riders.dev.range.props", Description = "Combat test range: list every physics prop's position and linear speed.")]
    public DebugCommandResult RangeProps() =>
        scene() is RangeScene range
            ? DebugCommandResult.Success(string.Join("\n", range.Props.Describe()))
            : DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "Not in the combat range.");

    [DebugCommand("riders.dev.time.waits", Description = "Developer override: set waiting-world mode to 'on', 'off', or 'auto' (default: waits in combat scenes on foot).")]
    public DebugCommandResult WaitingWorld(string mode) =>
        setWaitingWorld(mode) is { } refusal
            ? DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, refusal)
            : DebugCommandResult.Success($"Waiting-world mode: {mode}.");

    private static float[] Xyz(Vector3 v) => [v.X, v.Y, v.Z];
}

internal sealed record RoomInspection(int Node, string[] Tags, int Cells, float[] Min, float[] Max, string Family, float Height);

internal sealed record DoorwayInspection(float[] Centre, float[] IntoRoom);

internal sealed record PlanInspection(string Summary, RoomInspection[] Rooms, int CorridorCells, DoorwayInspection[] Doorways, bool Shown);

internal sealed record RiftInspection(int Index, float[] Feet, string Tileset, string Name);

internal sealed record LevelInspection(string Status, float[] Entry, float[] Arrival, RiftInspection[] Rifts, float[][] Caches,
    float[][] Residents, string[] Problems);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LevelInspection))]
[JsonSerializable(typeof(PlanInspection))]
internal sealed partial class DebugJson : JsonSerializerContext;
