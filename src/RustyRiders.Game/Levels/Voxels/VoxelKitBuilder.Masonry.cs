using System.Numerics;
using RustyRiders.Game.Levels.Kit;

namespace RustyRiders.Game.Levels.Voxels;

/// <summary>
/// Tight half-cube French-comic masonry seams: marks exposed dressed-stone wall courses, doorway arch spandrels,
/// floor flagstones, and dado plinth blocks with flush half-cube seam slots (<c>~2.75–3.125 cm</c> physically recessed
/// relief + dark indigo-charcoal mortar band in <c>comic-voxel.wgsl</c>) using one level-consistent course schedule
/// so every mortar line runs continuously across walls and terminates cleanly against doorway arch rings.
/// </summary>
internal sealed partial class VoxelKitBuilder
{
    private readonly record struct MasonryCourse(int Y0, int Y1, int StoneCubes, int Phase);

    /// <summary>
    /// Stamps flush half-cube flagstone seams across the top layer (<c>vy = -1</c>) of open floor rectangles so every
    /// flagstone reads with crisp ~2.75 cm comic ink while keeping <c>y = 0</c> completely level for walking.
    /// </summary>
    private void StampFloorFlagstoneJoints(Dictionary<(int X, int Z), float> ground)
    {
        if (voxelKit.Masonry is not { } masonry) return;
        int slab = Math.Max(8, ToVoxel(masonry.FloorSlabMetres));
        int halfSlab = slab / 2;

        foreach (WalkRectangle rect in WalkCells.Merge(ground.ToDictionary(pair => pair.Key, _ => 0f)))
        {
            Vector2 min = SquareCorner(rect.X0, rect.Z0), max = SquareCorner(rect.X1 + 1, rect.Z1 + 1);
            int vx0 = ToVoxel(-max.X), vx1 = ToVoxel(-min.X);
            int vz0 = ToVoxel(min.Y), vz1 = ToVoxel(max.Y);

            // Running-bond rectilinear flagstones on PosY (u = -Z, v = +X):
            // constant-vz seams run along X (cut across u -> FloorSeamXSlot);
            // constant-vx seams run along Z (cut across v -> FloorSeamZSlot).
            for (int vz = vz0; vz < vz1; vz++)
            {
                int row = FloorDiv(vz, slab);
                bool seamX = Mod(vz, slab) == 0;
                int xShift = (row & 1) == 0 ? 0 : halfSlab;
                for (int vx = vx0; vx < vx1; vx++)
                {
                    bool seamZ = Mod(vx + xShift, slab) == 0;
                    if (!seamX && !seamZ) continue;
                    ushort slot = seamX && seamZ ? FloorSeamCrossSlot : seamX ? FloorSeamXSlot : FloorSeamZSlot;
                    grid.Set(vx, -1, vz, slot);
                }
            }
        }
    }

    /// <summary>
    /// Stamps continuous dressed-stone courses across all exposed cardinal room/corridor walls AND doorway spandrel
    /// walls (both room-facing and corridor-facing sides) using one shared horizontal course schedule and world-grid
    /// running-bond vertical joints. Runs before trims, pilasters, alcoves, and <see cref="BuildDoorArches"/> so
    /// doorway arches cut cleanly through the courses and every mortar line terminates intentionally at the arch ring.
    /// </summary>
    private void StampWallMasonry(List<List<(Vector2 Point, float Height)>> loops, Dictionary<(int X, int Z), float> ground)
    {
        if (voxelKit.Masonry is not { } masonry) return;
        int dadoTop = ToVoxel(1.0f);
        int maxTopY = Math.Max(dadoTop + 16, ground.Values.Select(ToVoxel).DefaultIfEmpty(dadoTop + 64).Max() + ceilingCubes);
        MasonryCourse[] courses = BuildCourses(masonry, dadoTop, maxTopY);

        // 1. Continuous courses across all cardinal room and corridor walls.
        foreach (List<(Vector2 Point, float Height)> loop in loops)
        {
            for (int i = 0; i < loop.Count; i++)
            {
                Vector2 a = plan.Metres(loop[i].Point), b = plan.Metres(loop[(i + 1) % loop.Count].Point);
                float length = Vector2.Distance(a, b);
                if (length < voxelSize * 2) continue;
                Vector2 along = Vector2.Normalize(b - a), inward = new(-along.Y, along.X);
                if (!IsCardinal(along)) continue;

                int topY = ToVoxel(loop[i].Height);
                StampWallFaceCourses(a, along, inward, 0f, length, -voxelSize, 0f, dadoTop, topY, courses);
            }
        }

        // 2. Same continuous courses across every doorway spandrel (room face + corridor face) before BuildDoorArches
        // carves the Gothic opening and stamps the proud terracotta surround ring over it.
        float half = plan.Rules.DoorWidth * .5f;
        float depth = plan.Rules.WallMetres;
        float ringW = kit.DoorArch?.Ring?.Width ?? 0.34f;
        float span = half + ringW + 1.5f;

        foreach (PlanDoorway doorway in plan.Doorways)
        {
            Vector2 into = doorway.IntoRoom;
            Vector2 across = new(-into.Y, into.X);
            if (!IsCardinal(across) || !IsCardinal(into)) continue;

            // Room-side doorway wall & spandrel face (t in [depth - voxelSize, depth]).
            int roomTop = ground.TryGetValue(plan.Square(doorway.Centre + into * (depth + plan.Rules.GridMetres * .5f)), out float rh)
                ? ToVoxel(rh)
                : maxTopY;
            StampWallFaceCourses(doorway.Centre, across, into, -span, span, depth - voxelSize, depth, dadoTop, roomTop, courses);

            // Corridor-side doorway wall & spandrel face (t in [0, voxelSize]).
            int corrTop = ground.TryGetValue(plan.Square(doorway.Centre - into * (plan.Rules.GridMetres * .5f)), out float ch)
                ? ToVoxel(ch)
                : maxTopY;
            StampWallFaceCourses(doorway.Centre, across, into, -span, span, 0f, voxelSize, dadoTop, corrTop, courses);
        }
    }

    /// <summary>Stamps flush vertical half-cube mortar joints into the heavy stone dado ledge blocks (below the bevelled coping).</summary>
    private void StampLedgeJoints(Vector2 a, Vector2 along, Vector2 inward, float length, int hCubes, float depth,
        Dictionary<(int X, int Z), float> ground)
    {
        if (voxelKit.Masonry is not { } masonry || !IsCardinal(along)) return;
        int jointTop = Math.Max(1, hCubes - 2);
        float block = masonry.LedgeBlockMetres;
        float step = plan.Rules.GridMetres;
        for (float s = block; s < length - voxelSize * 4; s += block)
        {
            Vector2 mid = a + along * s;
            if (ground.ContainsKey(plan.Square(mid - inward * (step * .5f)))) continue;
            ReplaceOrientedSlot(a, along, inward, s, s + voxelSize, depth - voxelSize, depth, 0, jointTop, PlinthSlot, PlinthSeamVSlot);
        }
    }

    private MasonryCourse[] BuildCourses(VoxelMasonryDefinition masonry, int dadoTop, int maxTopY)
    {
        int minCourse = Math.Max(8, ToVoxel(masonry.MinCourseMetres));
        int maxCourse = Math.Max(minCourse, ToVoxel(masonry.MaxCourseMetres));
        int minStone = Math.Max(12, ToVoxel(masonry.MinStoneMetres));
        int maxStone = Math.Max(minStone, ToVoxel(masonry.MaxStoneMetres));
        Random rng = new(unchecked(seed * 7919 + 2_000_029));

        List<MasonryCourse> list = [];
        int y = dadoTop;
        int index = 0;
        while (y < maxTopY)
        {
            int h = minCourse + rng.Next(maxCourse - minCourse + 1);
            int nextY = Math.Min(maxTopY, y + h);
            int stone = minStone + rng.Next(maxStone - minStone + 1);
            int halfShift = (index & 1) == 0 ? 0 : stone / 2;
            int phase = Mod(halfShift + rng.Next(Math.Max(1, stone / 4)), stone);
            list.Add(new MasonryCourse(y, nextY, stone, phase));
            y = nextY;
            index++;
        }
        return [.. list];
    }

    private void StampWallFaceCourses(Vector2 origin, Vector2 along, Vector2 into, float s0, float s1, float t0, float t1,
        int dadoTop, int topY, MasonryCourse[] courses)
    {
        Vector2 p0 = origin + along * s0 + into * t0;
        Vector2 p1 = origin + along * s1 + into * t1;
        int vx0 = ToVoxel(-MathF.Max(p0.X, p1.X)), vx1 = ToVoxel(-MathF.Min(p0.X, p1.X));
        int vz0 = ToVoxel(MathF.Min(p0.Y, p1.Y)), vz1 = ToVoxel(MathF.Max(p0.Y, p1.Y));
        if (vx1 <= vx0 || vz1 <= vz0) return;

        bool runsAlongX = MathF.Abs(along.X) > .5f;
        foreach (MasonryCourse course in courses)
        {
            if (course.Y0 >= topY - 2) break;
            int yEnd = Math.Min(topY, course.Y1);
            bool hasBedSeam = course.Y0 > dadoTop;

            for (int vz = vz0; vz < vz1; vz++)
            {
                for (int vx = vx0; vx < vx1; vx++)
                {
                    int uCoord = runsAlongX ? vx : vz;
                    bool isHeadJoint = Mod(uCoord - course.Phase, course.StoneCubes) == 0;

                    if (hasBedSeam)
                    {
                        ushort cur = grid.Get(vx, course.Y0, vz);
                        if (IsWallOrSeam(cur))
                        {
                            ushort target = isHeadJoint ? WallSeamCrossSlot : WallSeamHSlot;
                            if (cur == WallSeamVSlot || cur == WallSeamCrossSlot) target = WallSeamCrossSlot;
                            grid.Set(vx, course.Y0, vz, target);
                        }
                    }

                    if (!isHeadJoint) continue;
                    int yStart = hasBedSeam ? course.Y0 + 1 : course.Y0;
                    for (int vy = yStart; vy < yEnd; vy++)
                    {
                        ushort cur = grid.Get(vx, vy, vz);
                        if (cur == WallSlot) grid.Set(vx, vy, vz, WallSeamVSlot);
                        else if (cur == WallSeamHSlot) grid.Set(vx, vy, vz, WallSeamCrossSlot);
                    }
                }
            }
        }
    }

    private void ReplaceOrientedSlot(Vector2 origin, Vector2 across, Vector2 into, float s0, float s1, float t0, float t1,
        int vy0, int vy1, ushort expected, ushort replacement)
    {
        if (vy1 <= vy0 || s1 <= s0 || t1 <= t0) return;
        Vector2 p0 = origin + across * s0 + into * t0;
        Vector2 p1 = origin + across * s1 + into * t1;
        int vx0 = ToVoxel(-MathF.Max(p0.X, p1.X)), vx1 = ToVoxel(-MathF.Min(p0.X, p1.X));
        int vz0 = ToVoxel(MathF.Min(p0.Y, p1.Y)), vz1 = ToVoxel(MathF.Max(p0.Y, p1.Y));
        for (int vz = vz0; vz < vz1; vz++)
        for (int vy = vy0; vy < vy1; vy++)
        for (int vx = vx0; vx < vx1; vx++)
            if (grid.Get(vx, vy, vz) == expected) grid.Set(vx, vy, vz, replacement);
    }

    private static bool IsWallOrSeam(ushort slot) =>
        slot is WallSlot or WallSeamHSlot or WallSeamVSlot or WallSeamCrossSlot;

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);
    private static int Mod(int a, int b) => ((a % b) + b) % b;
}
