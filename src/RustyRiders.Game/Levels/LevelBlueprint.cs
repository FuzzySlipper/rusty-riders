using RustyRiders.Game.Levels.Kit;
using RustyRiders.Game.Levels.Voxels;
using RustyWorlds.Developing;

namespace RustyRiders.Game.Levels;

/// <summary>
/// What a level is before the Engine holds any of it: its stamped plan, room plan, and for a kit or voxel build its
/// dressing and geometry. Made from authored data alone, so it can be made off the update (<see cref="LevelBuild"/>); a
/// <see cref="LevelScene"/> is then made from it on the update.
/// </summary>
internal sealed record LevelBlueprint(LevelPlan Plan, RoomPlan Rooms, KitRecipe? Kit, IReadOnlyList<DressingPlacement> Dressing,
    KitGeometry? Geometry, VoxelKitRecipe? VoxelKit = null, VoxelGeometry? Voxels = null)
{
    private static readonly Part blueprintPart = new("level-blueprint");

    /// <param name="kit">The world's kit recipe for a kit or voxel build (loaded on the update), or null.</param>
    /// <param name="voxelKit">The world's voxel kit recipe for a voxel build (loaded on the update), or null.</param>
    internal static LevelBlueprint Make(LevelData data, LayoutDefinition layout, int seed, LevelRules rules,
        KitRecipe? kit, VoxelKitRecipe? voxelKit = null)
    {
        using Timing timed = blueprintPart.Time();
        float cellSize = data.Generator.CellSize;
        LevelPlan plan = LevelGenerator.Generate(data, layout, seed);
        RoomPlan rooms = new(plan, rules.Plan, cellSize, kit?.Rooms, seed);
        if (voxelKit is not null && kit is not null)
            return new LevelBlueprint(plan, rooms, kit, [], null, voxelKit, VoxelKitBuilder.Build(rooms, kit, voxelKit, seed));
        if (kit is null) return new LevelBlueprint(plan, rooms, null, [], null);
        List<DressingPlacement> dressing = KitDressing.Place(rooms, kit, seed);
        return new LevelBlueprint(plan, rooms, kit, dressing, new KitGeometry(rooms, kit, cellSize, dressing, seed));
    }
}
