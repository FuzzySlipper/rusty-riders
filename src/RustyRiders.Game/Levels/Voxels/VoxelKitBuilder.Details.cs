using System.Numerics;
using Rusty.Engine;
using RustyRiders.Game.Levels.Kit;

namespace RustyRiders.Game.Levels.Voxels;

/// <summary>
/// Architectural voxel details: dado ledges and stepped cornices, inlaid floor runners, battered pilasters, hall columns
/// and corner piers with Gothic corbel brackets, vaulted ceiling ribs and coffer beams, and deep recessed pointed-arch
/// alcoves with selective high-res clamped art panels (<see cref="MuralPanel"/>).
/// </summary>
internal sealed partial class VoxelKitBuilder
{
    private void BuildTrims(Dictionary<(int X, int Z), float> ground)
    {
        foreach (TrimDefinition trim in kit.Trims)
        {
            ushort slot = trim.Surface == KitSurface.Wall && trim.Anchor == TrimAnchor.Floor ? PlinthSlot : MapSurface(trim.Surface);
            // Use cardinal OpenGround.Outlines (instead of straightened 45-degree diagonals) so stepped chamfered
            // room corners get clean cardinal ledges and cornices with zero 6.25 cm vertical fluting.
            foreach (List<(Vector2 Point, float Height)> loop in OpenGround.Outlines(plan.Heights(trim.Areas)))
            {
                for (int i = 0; i < loop.Count; i++)
                {
                    Vector2 a = plan.Metres(loop[i].Point), b = plan.Metres(loop[(i + 1) % loop.Count].Point);
                    float length = Vector2.Distance(a, b);
                    if (length < voxelSize) continue;
                    Vector2 along = Vector2.Normalize(b - a), inward = Inward(a, b);
                    float anchorY = trim.Anchor == TrimAnchor.Floor ? 0 : loop[i].Height;
                    // Rasterize each horizontal shelf band of the trim profile into clean stepped voxels.
                    if (trim.Anchor == TrimAnchor.Floor)
                    {
                        float maxOut = trim.Profile.Max(p => p[0]);
                        float maxH = trim.Profile.Max(p => p[1]);
                        int hCubes = Math.Max(2, ToVoxel(maxH));
                        // Leave doorways clear of floor ledges, and stamp recessed dark mortar block joints.
                        StampWallTrimCleared(a, along, inward, length, 0, hCubes - 1, maxOut, slot, ground);
                        StampWallTrimCleared(a, along, inward, length, hCubes - 1, hCubes, MathF.Max(voxelSize, maxOut - voxelSize), slot, ground);
                        StampLedgeJoints(a, along, inward, length, hCubes, maxOut, ground);
                    }
                    else
                    {
                        // Stepped hanging cornice: pair consecutive profile points into solid overhanging tiers.
                        float minY = trim.Profile.Min(p => p[1]);
                        int tiers = Math.Max(2, trim.Profile.Length - 1);
                        for (int p = 0; p < trim.Profile.Length - 1; p++)
                        {
                            float outA = trim.Profile[p][0], yA = trim.Profile[p][1];
                            float outB = trim.Profile[p + 1][0], yB = trim.Profile[p + 1][1];
                            float tierOut = MathF.Max(outA, outB);
                            if (tierOut < voxelSize * .5f) continue;
                            int vy0 = ToVoxel(anchorY + MathF.Min(yA, yB));
                            int vy1 = ToVoxel(anchorY + MathF.Max(yA, yB));
                            if (vy1 <= vy0) vy1 = vy0 + 1;
                            FillOriented(a, along, inward, 0, length, 0, tierOut, vy0, vy1, slot);
                        }
                        // Ensure solid top band against the ceiling.
                        int topBand0 = ToVoxel(anchorY + minY * .35f), topBand1 = ToVoxel(anchorY);
                        if (topBand1 > topBand0 && tiers > 0)
                            FillOriented(a, along, inward, 0, length, 0, trim.Profile.Max(p => p[0]), topBand0, topBand1, slot);
                    }
                }
            }
        }
    }

    private void StampWallTrimCleared(Vector2 a, Vector2 along, Vector2 inward, float length, int vy0, int vy1,
        float depth, ushort slot, Dictionary<(int X, int Z), float> ground)
    {
        float step = plan.Rules.GridMetres;
        int segments = Math.Max(1, (int)MathF.Ceiling(length / step));
        float segLen = length / segments;
        for (int s = 0; s < segments; s++)
        {
            float s0 = s * segLen, s1 = (s + 1) * segLen;
            Vector2 mid = a + along * ((s0 + s1) * .5f);
            if (ground.ContainsKey(plan.Square(mid - inward * (step * .5f)))) continue;
            FillOriented(a, along, inward, s0, s1, 0, depth, vy0, vy1, slot);
        }
    }

    private void BuildRunners()
    {
        if (kit.Runners is not { } runner) return;
        float half = runner.Width / 2f;
        float step = plan.Rules.GridMetres;
        float curb = voxelSize;
        Dictionary<int, Vector2> middles = plan.RoomOf.GroupBy(pair => pair.Value)
            .ToDictionary(room => room.Key, room => new Vector2((float)room.Average(p => p.Key.X), (float)room.Average(p => p.Key.Z)) * plan.CellSize);
        bool Open(Vector2 at) => plan.Open.TryGetValue(plan.Square(at), out PlanArea area) && area != PlanArea.Corridor;
        HashSet<int> hubs = [];
        float startOffset = kit.DoorArch?.Steps is { } steps ? plan.Rules.WallMetres + steps.Tread : 0;

        foreach (PlanDoorway doorway in plan.Doorways)
        {
            if (!plan.RoomOf.TryGetValue(plan.CellAt(doorway.Centre + doorway.IntoRoom * plan.CellSize / 2), out int node)) continue;
            Vector2 into = doorway.IntoRoom, across = new(-into.Y, into.X), middle = middles[node];
            float depth = Vector2.Dot(middle - doorway.Centre, into), side = Vector2.Dot(middle - doorway.Centre, across);
            bool meets = MathF.Abs(side) < half && Open(middle);
            float end = meets ? depth - half : depth, reached = startOffset;
            while (reached < end && Open(doorway.Centre + into * (reached + step / 2))) reached += step;
            end = MathF.Min(end, reached);
            float length = end - startOffset;
            if (length <= 0) continue;
            // Inlaid flush into the top 2 floor voxel layers so the floor stays completely level (y = 0) with crisp stone curbs.
            FillOriented(doorway.Centre, across, into, -half - curb, half + curb, startOffset, end, -2, 0, PlinthSlot);
            FillOriented(doorway.Centre, across, into, -half, half, startOffset, end, -2, 0, RunnerSlot);
            if (meets) hubs.Add(node);
        }

        foreach (int node in hubs)
        {
            Vector2 m = middles[node];
            FillUnityBox(m.X - half - curb, m.X + half + curb, m.Y - half - curb, m.Y + half + curb, -2, 0, PlinthSlot);
            FillUnityBox(m.X - half, m.X + half, m.Y - half, m.Y + half, -2, 0, RunnerSlot);
        }
    }

    private List<PilasterPlace> PlanPilasters(PilasterDefinition pilaster, Dictionary<(int X, int Z), float> ground)
    {
        List<PilasterPlace> places = [];
        int run = 0;
        foreach (List<(Vector2 Point, float Height)> loop in OpenGround.Walls(plan.Heights(pilaster.Areas)))
        {
            for (int i = 0; i < loop.Count; i++, run++)
            {
                Vector2 a = plan.Metres(loop[i].Point), b = plan.Metres(loop[(i + 1) % loop.Count].Point);
                float span = Vector2.Distance(a, b) - 2 * pilaster.Clearance;
                if (span < 0) continue;
                int count = (int)MathF.Floor(span / pilaster.Spacing) + 1;
                float start = pilaster.Clearance + (span - (count - 1) * pilaster.Spacing) / 2;
                Vector2 along = Vector2.Normalize(b - a), inward = Inward(a, b);
                for (int k = 0; k < count; k++)
                {
                    Vector2 centre = a + along * (start + k * pilaster.Spacing);
                    if (!Behind(centre - along * pilaster.Width / 2, centre + along * pilaster.Width / 2, inward, ground))
                        places.Add(new PilasterPlace(centre, along, inward, loop[i].Height, run, k));
                }
            }
        }
        return places;
    }

    private void StampPilasters(List<PilasterPlace> places, PilasterDefinition pilaster)
    {
        foreach (PilasterPlace place in places)
        {
            StampPilaster(place, pilaster);
            pilasters++;
        }
    }

    private void StampPilaster(PilasterPlace place, PilasterDefinition pilaster)
    {
        Vector2 along = place.Along, inward = place.Inward;
        float height = place.Height;
        int topY = ToVoxel(height);
        float shaftY0 = MathF.Min(pilaster.PlinthHeight, height * .45f);
        int shaftStart = ToVoxel(shaftY0);

        if (shaftStart > 0)
        {
            // Battered stone pedestal in 4 crisp architectural tiers plus a projecting collar slab.
            int collarH = pilaster.PlinthBatter > 0 ? Math.Max(2, ToVoxel(MathF.Min(.22f, shaftY0 * .22f))) : 0;
            int bodyTop = shaftStart - collarH;
            const int Tiers = 4;
            for (int t = 0; t < Tiers; t++)
            {
                int y0 = bodyTop * t / Tiers;
                int y1 = bodyTop * (t + 1) / Tiers;
                float frac = 1f - t / (float)Tiers;
                float w = pilaster.BaseWidth + 2 * pilaster.PlinthBatter * frac;
                float d = pilaster.BaseDepth + pilaster.PlinthBatter * frac;
                FillOriented(place.Centre, along, inward, -w / 2, w / 2, 0, d, y0, y1, PlinthSlot);
            }
            if (collarH > 0)
            {
                float cw = pilaster.BaseWidth + .12f, cd = pilaster.BaseDepth + .08f;
                FillOriented(place.Centre, along, inward, -cw / 2, cw / 2, 0, cd, bodyTop, shaftStart, PlinthSlot);
            }
        }

        // Sleek terracotta upper shaft.
        FillOriented(place.Centre, along, inward, -pilaster.Width / 2, pilaster.Width / 2, 0, pilaster.Depth, shaftStart, topY, TrimSlot);

        // Stepped Gothic corbel brackets flaring sideways along the wall and forward into the room.
        if (pilaster.BracketReach > 0 && pilaster.BracketDrop > 0 && height - shaftY0 > 1.2f)
        {
            float drop = MathF.Min(pilaster.BracketDrop, (height - shaftY0) * .6f);
            float sideHalf = MathF.Min(pilaster.Depth * .42f, .32f);
            float fwdHalf = MathF.Min(pilaster.Width * .32f, .32f);
            StampCorbelBracket(place.Centre - along * (pilaster.Width / 2) + inward * (pilaster.Depth / 2), -along, inward, sideHalf, height, drop, pilaster.BracketReach, TrimSlot);
            StampCorbelBracket(place.Centre + along * (pilaster.Width / 2) + inward * (pilaster.Depth / 2), along, inward, sideHalf, height, drop, pilaster.BracketReach, TrimSlot);
            StampCorbelBracket(place.Centre + inward * pilaster.Depth, inward, along, fwdHalf, height, drop, pilaster.BracketReach * .9f, TrimSlot);
        }
    }

    private void BuildColumns(ColumnsDefinition columns)
    {
        Dictionary<(int X, int Z), float> rooms = plan.Heights([PlanArea.Room]);
        if (columns.Hall is { } h)
        {
            foreach (Vector2 at in KitDressing.HallColumnPlaces(plan))
            {
                if (!rooms.TryGetValue(plan.Square(at), out float top)) continue;
                StampColumn(h, at, Vector2.UnitY, top, isCorner: false);
                hallColumns++;
            }
        }
        if (columns.Corners is { } c)
        {
            foreach ((Vector2 at, Vector2 front) in KitDressing.RoomCornerPlaces(plan, c.Footprint))
            {
                if (!rooms.TryGetValue(plan.Square(at), out float top)) continue;
                StampColumn(c, at, front, top, isCorner: true);
                cornerPiers++;
            }
        }
    }

    private void StampColumn(ColumnDefinition column, Vector2 at, Vector2 front, float top, bool isCorner)
    {
        Vector2 side = new(-front.Y, front.X);
        int topY = ToVoxel(top);
        int plinthTop = ToVoxel(column.PlinthHeight);
        int shaftTop = ToVoxel(top - column.CapitalHeight);
        ushort shaftSlot = MapSurface(column.Surface);

        // Battered plinth pedestal + projecting collar.
        if (plinthTop > 0)
        {
            int collarH = column.PlinthBatter > 0 ? Math.Max(2, ToVoxel(MathF.Min(.24f, column.PlinthHeight * .22f))) : 0;
            int bodyTop = plinthTop - collarH;
            const int Tiers = 4;
            for (int t = 0; t < Tiers; t++)
            {
                int y0 = bodyTop * t / Tiers;
                int y1 = bodyTop * (t + 1) / Tiers;
                float frac = 1f - t / (float)Tiers;
                float half = column.PlinthWidth / 2 + column.PlinthBatter * frac;
                FillOriented(at, side, front, -half, half, -half, half, y0, y1, PlinthSlot);
            }
            if (collarH > 0)
            {
                float half = column.PlinthWidth / 2 + .06f;
                FillOriented(at, side, front, -half, half, -half, half, bodyTop, plinthTop, PlinthSlot);
            }
        }

        // Dressed shaft with tight flush half-cube rustication courses every 10 cubes (62.5 cm) and staggered vertical
        // brick joints on alternate courses so terracotta corner piers and hall columns match the wall mortar width.
        float shaftHalf = column.Width / 2;
        FillOriented(at, side, front, -shaftHalf, shaftHalf, -shaftHalf, shaftHalf, plinthTop, shaftTop, shaftSlot);
        if (column.Stones && shaftSlot is TrimSlot or WallSlot)
        {
            ushort seamH = shaftSlot == TrimSlot ? TrimSeamHSlot : WallSeamHSlot;
            ushort seamV = shaftSlot == TrimSlot ? TrimSeamVSlot : WallSeamVSlot;
            ushort seamCross = shaftSlot == TrimSlot ? TrimSeamCrossSlot : WallSeamCrossSlot;
            float inner = MathF.Max(voxelSize, shaftHalf - voxelSize);
            int course = 0;
            for (int y = plinthTop + 10; y < shaftTop - 4; y += 10, course++)
            {
                // Flush horizontal course ring on the outer 1-cube skin of the column.
                ReplaceOrientedSlot(at, side, front, -shaftHalf, shaftHalf, -shaftHalf, -inner, y, y + 1, shaftSlot, seamH);
                ReplaceOrientedSlot(at, side, front, -shaftHalf, shaftHalf, inner, shaftHalf, y, y + 1, shaftSlot, seamH);
                ReplaceOrientedSlot(at, side, front, -shaftHalf, -inner, -shaftHalf, shaftHalf, y, y + 1, shaftSlot, seamH);
                ReplaceOrientedSlot(at, side, front, inner, shaftHalf, -shaftHalf, shaftHalf, y, y + 1, shaftSlot, seamH);

                // Staggered vertical mortar seam on each face of the course above (safely away from column corners).
                int yNext = Math.Min(shaftTop, y + 10);
                float off = (course & 1) == 0 ? 0f : MathF.Min(shaftHalf * .38f, inner - voxelSize * 1.5f);
                if (MathF.Abs(off) < inner - voxelSize)
                {
                    ReplaceOrientedSlot(at, side, front, off - voxelSize * .5f, off + voxelSize * .5f, -shaftHalf, -inner, y, y + 1, seamH, seamCross);
                    ReplaceOrientedSlot(at, side, front, off - voxelSize * .5f, off + voxelSize * .5f, inner, shaftHalf, y, y + 1, seamH, seamCross);
                    ReplaceOrientedSlot(at, side, front, off - voxelSize * .5f, off + voxelSize * .5f, -shaftHalf, -inner, y + 1, yNext, shaftSlot, seamV);
                    ReplaceOrientedSlot(at, side, front, off - voxelSize * .5f, off + voxelSize * .5f, inner, shaftHalf, y + 1, yNext, shaftSlot, seamV);

                    ReplaceOrientedSlot(at, side, front, -shaftHalf, -inner, -off - voxelSize * .5f, -off + voxelSize * .5f, y, y + 1, seamH, seamCross);
                    ReplaceOrientedSlot(at, side, front, inner, shaftHalf, -off - voxelSize * .5f, -off + voxelSize * .5f, y, y + 1, seamH, seamCross);
                    ReplaceOrientedSlot(at, side, front, -shaftHalf, -inner, -off - voxelSize * .5f, -off + voxelSize * .5f, y + 1, yNext, shaftSlot, seamV);
                    ReplaceOrientedSlot(at, side, front, inner, shaftHalf, -off - voxelSize * .5f, -off + voxelSize * .5f, y + 1, yNext, shaftSlot, seamV);
                }
            }
        }

        // Sweeping Gothic corbel brackets.
        if (column.BracketReach > 0 && column.BracketDrop > 0 && top - column.PlinthHeight > 1.0f)
        {
            float drop = MathF.Min(column.BracketDrop, (top - column.PlinthHeight) * .68f);
            float halfThick = MathF.Min(column.Width * .34f, .32f);
            Vector2[] dirs = isCorner ? [front, side] : [front, -front, side, -side];
            foreach (Vector2 dir in dirs)
            {
                Vector2 perp = new(-dir.Y, dir.X);
                StampCorbelBracket(at + dir * shaftHalf, dir, perp, halfThick, top, drop, column.BracketReach, shaftSlot);
            }
        }

        // Stepped capital abacus meeting the ceiling.
        float capHalf = column.CapitalWidth / 2;
        int midCap = (shaftTop + topY) / 2;
        float midHalf = (shaftHalf + capHalf) * .5f;
        FillOriented(at, side, front, -midHalf, midHalf, -midHalf, midHalf, shaftTop, midCap, shaftSlot);
        FillOriented(at, side, front, -capHalf, capHalf, -capHalf, capHalf, midCap, topY, shaftSlot);
    }

    private void StampCorbelBracket(Vector2 origin, Vector2 outDir, Vector2 sideDir, float halfThick, float topY,
        float drop, float reach, ushort slot)
    {
        int topV = ToVoxel(topY);
        int dropCubes = Math.Max(2, ToVoxel(drop));
        int bottomV = topV - dropCubes;
        // Concave quarter-ellipse corbel stepped at 2-cube vertical resolution so silhouettes curve gracefully.
        for (int y = bottomV; y < topV; y += 2)
        {
            float frac = Math.Clamp((y + 1 - bottomV) / (float)dropCubes, 0f, 1f);
            float outLen = reach * (1f - MathF.Sqrt(MathF.Max(0f, 1f - frac * frac)));
            if (outLen < voxelSize) continue;
            FillOriented(origin, sideDir, outDir, -halfThick, halfThick, 0, outLen, y, Math.Min(topV, y + 2), slot);
        }
    }

    private void BuildCeilingRibs(RibDefinition rib, List<PilasterPlace> places)
    {
        Dictionary<(int X, int Z), float> rooms = plan.Heights([PlanArea.Room]);
        float step = plan.Rules.GridMetres;
        const float Shortest = 4f;
        const float CrossOffset = .06f;

        foreach (PilasterPlace place in places)
        {
            bool alongX = place.Inward.X > .99f, alongZ = place.Inward.Y > .99f;
            if (!alongX && !alongZ) continue;
            float span = 0;
            while (rooms.TryGetValue(plan.Square(place.Centre + place.Inward * (span + step / 2)), out float h) && h == place.Height) span += step;
            if (span < Shortest) continue;

            float top = place.Height;
            int topY = ToVoxel(top);
            float depth = rib.Depth - (alongZ ? CrossOffset : 0);
            Vector2 farPoint = place.Centre + place.Inward * span;
            bool farSupported = places.Any(p => Vector2.DistanceSquared(p.Centre, farPoint) < 1.5f * 1.5f);
            float farHaunch = farSupported ? rib.Haunch : MathF.Min(rib.Haunch, .55f);

            // Coffer beam along the ceiling above the rib.
            if (rib.CofferDepth > 0)
            {
                int cofferY0 = ToVoxel(top - rib.CofferDepth);
                FillOriented(place.Centre, place.Along, place.Inward, -rib.Width * .58f, rib.Width * .58f, 0, span, cofferY0, topY, MapSurface(rib.CofferSurface));
            }

            // Stepped arched Gothic terracotta rib across the span.
            float halfW = rib.Width / 2f;
            float keelHalf = halfW * .62f;
            int keelStep = Math.Max(2, ToVoxel(.16f));
            int slices = Math.Max(8, (int)MathF.Ceiling(span / (voxelSize * 2)));
            float sliceLen = span / slices;
            ushort ribSlot = MapSurface(rib.Surface);
            for (int k = 0; k < slices; k++)
            {
                float s0 = k * sliceLen, s1 = (k + 1) * sliceLen;
                float sm = (s0 + s1) * .5f;
                float u = sm / span;
                float archY = DoorArches.HeightAt(sm - span * .5f, span * .5f, 1f, rib.Pointed);
                float hEnd = rib.Haunch * (1f - u) + farHaunch * u;
                int underY = ToVoxel(top - depth - hEnd * (1f - archY));
                int upperY = Math.Min(topY, underY + keelStep);
                FillOriented(place.Centre, place.Along, place.Inward, -keelHalf, keelHalf, s0, s1, underY, upperY, ribSlot);
                FillOriented(place.Centre, place.Along, place.Inward, -halfW, halfW, s0, s1, upperY, topY, ribSlot);
            }
            ribs++;
        }
    }

    private void BuildBlindArches(BlindArchDefinition arch, IReadOnlyList<BlindArchBay> bays)
    {
        AlcoveMuralDefinition? muralDef = voxelKit.Surfaces.Mural is not null ? voxelKit.AlcoveMurals : null;
        Random rng = new(unchecked(seed * 7919 + 4_000_037));

        foreach (BlindArchBay bay in bays)
        {
            float r = bay.Radius, sill = bay.Sill, spring = bay.Spring;
            float ringW = arch.Ring.Width;
            float ringDepth = MathF.Max(2 * voxelSize, arch.Ring.Depth);
            bool recessed = bay.Recess > 0 && IsCardinal(bay.Inward);
            float recess = recessed ? bay.Recess : 0;
            int sillY = ToVoxel(sill);
            int springY = ToVoxel(spring);

            if (recessed)
            {
                // Carve deep pointed-arch alcove into solid wall, leaving a 2-cube Recess back panel behind it.
                int cols = Math.Max(4, (int)MathF.Ceiling(2 * r * invVoxel));
                float backDepth = recess;
                for (int k = 0; k < cols; k++)
                {
                    float s0 = -r + k * voxelSize, s1 = s0 + voxelSize;
                    float sc = (s0 + s1) * .5f;
                    int archTop = springY + (int)MathF.Round(DoorArches.HeightAt(sc, r, r, bay.Pointed) * invVoxel);
                    if (archTop <= sillY) continue;
                    CarveOriented(bay.Middle, bay.Along, bay.Inward, s0, s1, -backDepth, voxelSize, sillY, archTop);
                    FillOriented(bay.Middle, bay.Along, bay.Inward, s0, s1, -backDepth - 2 * voxelSize, -backDepth, sillY, archTop, RecessSlot);
                }

                // Selective high-res clamped art panel on focal recessed alcoves (VoxelSceneFaceMaterialBinding).
                if (muralDef is not null && rng.NextDouble() < muralDef.Chance)
                    StampAlcoveMural(bay, backDepth, sillY, springY, muralDef);
            }

            // Proud terracotta Gothic arch ring framing the alcove opening.
            int ringCols = Math.Max(4, (int)MathF.Ceiling(2 * (r + ringW) * invVoxel));
            ushort ringSlot = MapSurface(arch.Ring.Surface);
            for (int k = 0; k < ringCols; k++)
            {
                float s0 = -(r + ringW) + k * voxelSize, s1 = s0 + voxelSize;
                float sc = (s0 + s1) * .5f;
                float absS = MathF.Abs(sc);
                int outerTop = springY + (int)MathF.Round(DoorArches.HeightAt(sc, r + ringW, r + ringW, bay.Pointed) * invVoxel);
                if (absS >= r)
                {
                    FillOriented(bay.Middle, bay.Along, bay.Inward, s0, s1, 0, ringDepth, sillY, Math.Max(springY, outerTop), ringSlot);
                }
                else
                {
                    int innerTop = springY + (int)MathF.Round(DoorArches.HeightAt(sc, r, r, bay.Pointed) * invVoxel);
                    if (outerTop > innerTop)
                        FillOriented(bay.Middle, bay.Along, bay.Inward, s0, s1, 0, ringDepth, innerTop, outerTop, ringSlot);
                }
            }

            // Projecting carved stone sill shelf spanning from alcove back out past the arch ring.
            int shelfH = Math.Max(2, ToVoxel(arch.ShelfThickness));
            float wide = r + ringW + .08f;
            float shelfFront = MathF.Max(ringDepth + voxelSize, arch.ShelfOut);
            FillOriented(bay.Middle, bay.Along, bay.Inward, -wide, wide, -recess, shelfFront, sillY - shelfH, sillY, PlinthSlot);
            alcoves++;
        }
    }

    private void StampAlcoveMural(BlindArchBay bay, float backDepth, int sillY, int springY, AlcoveMuralDefinition muralDef)
    {
        SpatialFace face = GltfFace(bay.Inward);
        // Back wall front-most solid voxel layer sits immediately behind the carved opening at t in [-backDepth - voxelSize, -backDepth).
        Vector2 pMin = bay.Middle - bay.Along * bay.Radius - bay.Inward * (backDepth + voxelSize * .5f);
        Vector2 pMax = bay.Middle + bay.Along * bay.Radius - bay.Inward * (backDepth + voxelSize * .5f);
        int x0 = ToVoxel(MathF.Min(-pMin.X, -pMax.X));
        int x1 = ToVoxel(MathF.Max(-pMin.X, -pMax.X));
        int z0 = ToVoxel(MathF.Min(pMin.Y, pMax.Y));
        int z1 = ToVoxel(MathF.Max(pMin.Y, pMax.Y));

        int inset = muralDef.InsetCubes;
        int yLow = sillY + Math.Max(2, inset);
        int yCrown = springY + (int)MathF.Round(bay.Radius * invVoxel) - Math.Max(2, inset);
        int height = yCrown - yLow;
        if (height < muralDef.MinHeightCubes) return;

        bool runsAlongX = face is SpatialFace.PosZ or SpatialFace.NegZ;
        int h0 = (runsAlongX ? x0 : z0) + inset;
        int h1 = (runsAlongX ? x1 : z1) - inset;
        int width = h1 - h0;
        if (width < muralDef.MinWidthCubes) return;

        uint variant = (uint)(murals.Count + 1);
        if (variant > VoxelCellState.MaximumVariant) return;
        uint state = VoxelCellState.Encode(0, variant);
        float midH = (h0 + h1) * .5f;
        float halfInner = MathF.Max(1f, (bay.Radius - inset * voxelSize) * invVoxel);

        if (runsAlongX)
        {
            int vz = (int)MathF.Floor(pMin.Y * invVoxel);
            for (int vx = h0; vx < h1; vx++)
            {
                float sMetres = (vx + .5f - midH) * voxelSize;
                int archLimit = Math.Min(yCrown, springY + (int)MathF.Round(DoorArches.HeightAt(sMetres, halfInner * voxelSize, halfInner * voxelSize, bay.Pointed) * invVoxel));
                for (int vy = yLow; vy < archLimit; vy++)
                    grid.SetWithState(vx, vy, vz, RecessSlot, state);
            }
        }
        else
        {
            int vx = (int)MathF.Floor(-pMin.X * invVoxel);
            for (int vz = h0; vz < h1; vz++)
            {
                float sMetres = (vz + .5f - midH) * voxelSize;
                int archLimit = Math.Min(yCrown, springY + (int)MathF.Round(DoorArches.HeightAt(sMetres, halfInner * voxelSize, halfInner * voxelSize, bay.Pointed) * invVoxel));
                for (int vy = yLow; vy < archLimit; vy++)
                    grid.SetWithState(vx, vy, vz, RecessSlot, state);
            }
        }

        // Per cube-objects.md: Left is min coord for PosZ/NegX, max exclusive coord (h1) for NegZ/PosX.
        int left = face is SpatialFace.PosZ or SpatialFace.NegX ? h0 : h1;
        murals.Add(new MuralPanel(variant, face, left, yLow, width, height));
    }

    /// <summary>
    /// Plans breakable Voxel Lab <c>.cubeobject</c> prop placements: alcove sill votive candles and clay urns,
    /// room-corner iron braziers, and scattered stone rubble clusters along wall plinths.
    /// </summary>
    private void PlanVoxelProps(VoxelPropsDefinition propsDef, IReadOnlyList<BlindArchBay> bays,
        Dictionary<(int X, int Z), float> ground)
    {
        Random rng = new(unchecked(seed * 7919 + 8_000_021));
        int sillCount = 0;

        // 1. Alcove sill vignettes: votive candle cluster + ceramic urn standing on each recessed alcove shelf.
        foreach (BlindArchBay bay in bays)
        {
            if (bay.Recess <= 0 || rng.NextDouble() >= propsDef.AlcoveChance) continue;
            float shelfY = ToVoxel(bay.Sill) * voxelSize;
            float depthIn = -MathF.Min(bay.Recess * .45f, .32f);
            float yaw = YawFromUnity(bay.Inward);

            Vector2 candleUnity = bay.Middle + bay.Along * ((float)(rng.NextDouble() - .5) * .35f - .22f) + bay.Inward * depthIn;
            bool addLight = sillCount < 18 && propsDef.CandleLightIntensity > 0;
            props.Add(new VoxelPropPlacement("votive_candles", OpenGround.Gltf(candleUnity, shelfY), yaw + (float)(rng.NextDouble() * 30 - 15),
                addLight ? propsDef.CandleLightIntensity : 0, propsDef.CandleLightRange, .42f));
            sillCount++;

            if (rng.NextDouble() < .80)
            {
                Vector2 urnUnity = bay.Middle + bay.Along * (.28f + (float)(rng.NextDouble() * .25f)) + bay.Inward * (depthIn + .04f);
                props.Add(new VoxelPropPlacement("clay_urn", OpenGround.Gltf(urnUnity, shelfY), yaw + (float)(rng.NextDouble() * 360)));
            }
        }

        // 2. Iron floor braziers beside room doorways (flanking the runner cleanly off the walk path).
        int braziers = 0;
        foreach (PlanDoorway doorway in plan.Doorways)
        {
            if (rng.NextDouble() >= propsDef.CornerBrazierChance) continue;
            Vector2 into = doorway.IntoRoom, across = new(-into.Y, into.X);
            float side = (braziers & 1) == 0 ? 1f : -1f;
            Vector2 at = doorway.Centre + into * (plan.Rules.WallMetres + 1.35f) + across * (side * (plan.Rules.DoorWidth * .5f + 1.15f));
            if (!plan.Open.TryGetValue(plan.Square(at), out PlanArea area) || area != PlanArea.Room) continue;
            bool addLight = braziers < 8 && propsDef.BrazierLightIntensity > 0;
            props.Add(new VoxelPropPlacement("iron_brazier", OpenGround.Gltf(at, 0), (float)(rng.NextDouble() * 90),
                addLight ? propsDef.BrazierLightIntensity : 0, propsDef.BrazierLightRange, .95f));
            braziers++;
        }

        // 3. Scattered breakable stone rubble chunks along straight room wall plinths.
        float ledgeOut = kit.Trims.Where(t => t.Anchor == TrimAnchor.Floor && t.Collides)
            .Select(t => t.Profile.Max(p => p[0])).DefaultIfEmpty(.5f).Max();
        foreach (List<(Vector2 Point, float Height)> loop in OpenGround.Walls(ground))
        {
            for (int i = 0; i < loop.Count; i++)
            {
                if (plan.Rules.Area(loop[i].Height) != PlanArea.Room) continue;
                Vector2 a = plan.Metres(loop[i].Point), b = plan.Metres(loop[(i + 1) % loop.Count].Point);
                float length = Vector2.Distance(a, b);
                if (length < 5f || rng.NextDouble() >= propsDef.RubbleChance) continue;
                Vector2 along = Vector2.Normalize(b - a), inward = new(-along.Y, along.X);
                Vector2 at = a + along * (1.8f + (float)rng.NextDouble() * (length - 3.6f)) + inward * (ledgeOut + .45f);
                if (!plan.Open.TryGetValue(plan.Square(at), out PlanArea area) || area != PlanArea.Room) continue;
                if (plan.Doorways.Any(d => Vector2.Distance(at, d.Centre + d.IntoRoom * plan.Rules.WallMetres) < 3.2f)) continue;
                props.Add(new VoxelPropPlacement("stone_rubble", OpenGround.Gltf(at, 0), (float)(rng.NextDouble() * 360)));
            }
        }
    }

    private static float YawFromUnity(Vector2 unityInward) =>
        MathF.Atan2(-unityInward.X, unityInward.Y) * (180f / MathF.PI);

    private bool Behind(Vector2 left, Vector2 right, Vector2 inward, Dictionary<(int X, int Z), float> ground)
    {
        float step = plan.Rules.GridMetres;
        float margin = (kit.DoorArch?.Ring?.Width ?? 0) + (kit.Sconces is { } sconce ? sconce.Gap + SconceClearance : 0);
        Vector2 along = Vector2.Normalize(right - left);
        (left, right) = (left - along * margin, right + along * margin);
        int samples = Math.Max(2, (int)MathF.Ceiling(Vector2.Distance(left, right) / step) + 1);
        for (int s = 0; s < samples; s++)
        {
            Vector2 behind = Vector2.Lerp(left, right, s / (float)(samples - 1)) - inward * step / 2;
            if (ground.ContainsKey(plan.Square(behind))) return true;
        }
        return false;
    }

    private static ushort MapSurface(KitSurface surface) => surface switch
    {
        KitSurface.Wall => WallSlot,
        KitSurface.Floor => FloorSlot,
        KitSurface.Ceiling => CeilingSlot,
        KitSurface.Trim => TrimSlot,
        KitSurface.Runner => RunnerSlot,
        _ => WallSlot,
    };
}
