using System.Numerics;
using RustyRiders.Game.Levels.Kit;

namespace RustyRiders.Game.Levels.Voxels;

/// <summary>
/// Two-material megalith masonry: separates monumental dressed stone courses, floor flagstones, and dado plinth blocks
/// with distinct dark indigo-charcoal <see cref="VoxelGeometry.MortarSlot"/> joints so every block gets bold
/// French-comic ink outlines plus per-block <c>Border: 1</c> half-cube chiseled shoulders.
/// </summary>
internal sealed partial class VoxelKitBuilder
{
    /// <summary>
    /// Stamps flush dark <see cref="MortarSlot"/> flagstone seams across the top layer (<c>vy = -1</c>) of open floor
    /// rectangles so every flagstone reads with crisp comic ink while keeping <c>y = 0</c> completely level for walking.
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

            // Running-bond rectilinear flagstones: continuous Z seams every `slab`, staggered X cross-seams every `slab`.
            for (int vz = vz0; vz < vz1; vz++)
            {
                int row = FloorDiv(vz, slab);
                bool isRowSeam = Mod(vz, slab) == 0;
                int xShift = (row & 1) == 0 ? 0 : halfSlab;
                for (int vx = vx0; vx < vx1; vx++)
                {
                    if (isRowSeam || Mod(vx + xShift, slab) == 0)
                        grid.Set(vx, -1, vz, MortarSlot);
                }
            }
        }
    }

    /// <summary>
    /// Carves monumental dressed-stone courses into exposed room and corridor walls: 1-cube (6.25 cm) recessed
    /// horizontal and staggered vertical joints exposing dark <see cref="MortarSlot"/> backing directly behind the
    /// dressed <see cref="VoxelGeometry.WallSlot"/> skin. Runs after <see cref="BuildShell"/> and before trims,
    /// pilasters, alcoves, and doorway rings so architectural dressings sit cleanly over the courses.
    /// </summary>
    private void StampWallMasonry(List<List<(Vector2 Point, float Height)>> loops, Dictionary<(int X, int Z), float> ground)
    {
        if (voxelKit.Masonry is not { } masonry) return;
        int minCourse = Math.Max(8, ToVoxel(masonry.MinCourseMetres));
        int maxCourse = Math.Max(minCourse, ToVoxel(masonry.MaxCourseMetres));
        int minStone = Math.Max(12, ToVoxel(masonry.MinStoneMetres));
        int maxStone = Math.Max(minStone, ToVoxel(masonry.MaxStoneMetres));
        int dadoTop = ToVoxel(1.0f);
        Random rng = new(unchecked(seed * 7919 + 2_000_029));

        foreach (List<(Vector2 Point, float Height)> loop in loops)
        {
            for (int i = 0; i < loop.Count; i++)
            {
                Vector2 a = plan.Metres(loop[i].Point), b = plan.Metres(loop[(i + 1) % loop.Count].Point);
                float length = Vector2.Distance(a, b);
                if (length < voxelSize * 4) continue;
                Vector2 along = Vector2.Normalize(b - a), inward = new(-along.Y, along.X);
                if (!IsCardinal(along)) continue;

                int topY = ToVoxel(loop[i].Height);
                int y = dadoTop;
                int courseIndex = 0;

                // Paint dark mortar backing 1 cube behind the exposed wall face across the full masonry span,
                // then carve 1-cube-deep horizontal & staggered vertical joints in the front Wall skin.
                FillOriented(a, along, inward, 0, length, -2 * voxelSize, -voxelSize, dadoTop, topY, MortarSlot);

                while (y < topY - 4)
                {
                    int courseH = minCourse + rng.Next(maxCourse - minCourse + 1);
                    int nextY = Math.Min(topY, y + courseH);

                    // Recessed horizontal bed joint along the base of this course (skip y == dadoTop where ledge sits).
                    if (y > dadoTop)
                        CarveOriented(a, along, inward, 0, length, -voxelSize, 0, y, y + 1);

                    // Staggered vertical head joints across this course (running-bond megalith blocks).
                    float offset = (courseIndex & 1) == 0 ? 0f : (minStone + maxStone) * .25f * voxelSize;
                    float s = offset + (minStone + rng.Next(maxStone - minStone + 1)) * voxelSize;
                    while (s < length - voxelSize * 4)
                    {
                        Vector2 at = a + along * s;
                        if (!ground.ContainsKey(plan.Square(at - inward * (plan.Rules.GridMetres * .5f))))
                            CarveOriented(a, along, inward, s, s + voxelSize, -voxelSize, 0, y, nextY);
                        s += (minStone + rng.Next(maxStone - minStone + 1)) * voxelSize;
                    }

                    y = nextY;
                    courseIndex++;
                }
            }
        }
    }

    /// <summary>Stamps crisp vertical dark mortar joints into the heavy stone dado ledge blocks.</summary>
    private void StampLedgeJoints(Vector2 a, Vector2 along, Vector2 inward, float length, int hCubes, float depth,
        Dictionary<(int X, int Z), float> ground)
    {
        if (voxelKit.Masonry is not { } masonry || !IsCardinal(along)) return;
        float block = masonry.LedgeBlockMetres;
        float step = plan.Rules.GridMetres;
        for (float s = block; s < length - voxelSize * 4; s += block)
        {
            Vector2 mid = a + along * s;
            if (ground.ContainsKey(plan.Square(mid - inward * (step * .5f)))) continue;
            FillOriented(a, along, inward, s, s + voxelSize, depth - 2 * voxelSize, depth - voxelSize, 0, hCubes, MortarSlot);
            CarveOriented(a, along, inward, s, s + voxelSize, depth - voxelSize, depth + voxelSize, 0, hCubes);
        }
    }

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);
    private static int Mod(int a, int b) => ((a % b) + b) % b;
}
