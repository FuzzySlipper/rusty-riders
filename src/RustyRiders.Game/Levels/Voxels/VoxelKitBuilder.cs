using System.Diagnostics;
using System.Numerics;
using Rusty.Engine;
using RustyRiders.Game.Levels.Kit;

namespace RustyRiders.Game.Levels.Voxels;

/// <summary>One selective high-res clamped art panel bound to the front face of recessed alcove voxels.</summary>
internal readonly record struct MuralPanel(uint Variant, SpatialFace Face, int Left, int Low, int Width, int Height);

/// <summary>One breakable Voxel Lab <c>.cubeobject</c> prop placed in the voxel level (glTF space).</summary>
internal readonly record struct VoxelPropPlacement(string ModelId, Vector3 Foot, float YawDegrees, float LightIntensity = 0, float LightRange = 0, float LightHeight = 0);

/// <summary>
/// Off-thread voxel level geometry built from a <see cref="RoomPlan"/>, its shared <see cref="KitRecipe"/> dimensions,
/// and the world's <see cref="VoxelKitRecipe"/>. Produces sparse 32x32x32 voxel chunks, selective alcove mural face
/// bindings, breakable <c>.cubeobject</c> prop placements, and the same sculpted iron sconces/flames/lights/embers as
/// the kit build.
/// </summary>
internal sealed class VoxelGeometry
{
    internal const ushort WallSlot = 1;
    internal const ushort PlinthSlot = 2;
    internal const ushort FloorSlot = 3;
    internal const ushort CeilingSlot = 4;
    internal const ushort TrimSlot = 5;
    internal const ushort RunnerSlot = 6;
    internal const ushort RecessSlot = 7;
    internal const ushort MortarSlot = 8;
    internal const ushort ScorchedSlot = 9;
    internal const ushort IronSlot = 10;
    internal const ushort WaxSlot = 11;
    internal const ushort FlameSlot = 12;
    internal const ushort CeramicSlot = 13;
    internal const ushort WallSeamHSlot = 14;
    internal const ushort WallSeamVSlot = 15;
    internal const ushort WallSeamCrossSlot = 16;
    internal const ushort FloorSeamXSlot = 17;
    internal const ushort FloorSeamZSlot = 18;
    internal const ushort FloorSeamCrossSlot = 19;
    internal const ushort PlinthSeamVSlot = 20;
    internal const ushort TrimSeamHSlot = 21;
    internal const ushort TrimSeamVSlot = 22;
    internal const ushort TrimSeamCrossSlot = 23;

    internal VoxelGeometry(
        VoxelChunkData[] chunks,
        long solidVoxels,
        IReadOnlyList<MuralPanel> murals,
        IReadOnlyList<VoxelPropPlacement> props,
        MeshBuilder sconceMesh,
        List<KitLight> sconces,
        List<PresentationParticleDescriptor> embers,
        double rasterizeSeconds,
        string summary)
    {
        Chunks = chunks;
        SolidVoxels = solidVoxels;
        Murals = murals;
        Props = props;
        SconceMesh = sconceMesh;
        Sconces = sconces;
        Embers = embers;
        RasterizeSeconds = rasterizeSeconds;
        Summary = summary;
    }

    internal VoxelChunkData[] Chunks { get; }
    internal long SolidVoxels { get; }
    internal IReadOnlyList<MuralPanel> Murals { get; }
    internal IReadOnlyList<VoxelPropPlacement> Props { get; }
    internal MeshBuilder SconceMesh { get; }
    internal List<KitLight> Sconces { get; }
    internal List<PresentationParticleDescriptor> Embers { get; }
    internal double RasterizeSeconds { get; }
    internal string Summary { get; }
}

/// <summary>
/// Rasterizes a <see cref="RoomPlan"/> into 6.25 cm architectural voxels: solid floors/ceilings/walls, pointed Gothic
/// doorway arches with carved threshold steps, stepped dado ledges and cornices, inlaid flush floor runners, battered
/// pilasters, hall columns and corner piers with Gothic corbel brackets, vaulted ceiling ribs and coffer beams, deep
/// recessed pointed-arch alcoves with selective high-res clamped murals, and matching torch sconces.
/// </summary>
internal sealed partial class VoxelKitBuilder
{
    private const float SconceClearance = .5f;
    private const ushort WallSlot = VoxelGeometry.WallSlot;
    private const ushort PlinthSlot = VoxelGeometry.PlinthSlot;
    private const ushort FloorSlot = VoxelGeometry.FloorSlot;
    private const ushort CeilingSlot = VoxelGeometry.CeilingSlot;
    private const ushort TrimSlot = VoxelGeometry.TrimSlot;
    private const ushort RunnerSlot = VoxelGeometry.RunnerSlot;
    private const ushort RecessSlot = VoxelGeometry.RecessSlot;
    private const ushort MortarSlot = VoxelGeometry.MortarSlot;
    private const ushort WallSeamHSlot = VoxelGeometry.WallSeamHSlot;
    private const ushort WallSeamVSlot = VoxelGeometry.WallSeamVSlot;
    private const ushort WallSeamCrossSlot = VoxelGeometry.WallSeamCrossSlot;
    private const ushort FloorSeamXSlot = VoxelGeometry.FloorSeamXSlot;
    private const ushort FloorSeamZSlot = VoxelGeometry.FloorSeamZSlot;
    private const ushort FloorSeamCrossSlot = VoxelGeometry.FloorSeamCrossSlot;
    private const ushort PlinthSeamVSlot = VoxelGeometry.PlinthSeamVSlot;
    private const ushort TrimSeamHSlot = VoxelGeometry.TrimSeamHSlot;
    private const ushort TrimSeamVSlot = VoxelGeometry.TrimSeamVSlot;
    private const ushort TrimSeamCrossSlot = VoxelGeometry.TrimSeamCrossSlot;

    private readonly RoomPlan plan;
    private readonly KitRecipe kit;
    private readonly VoxelKitRecipe voxelKit;
    private readonly int seed;
    private readonly float voxelSize;
    private readonly float invVoxel;
    private readonly int floorCubes;
    private readonly int ceilingCubes;
    private readonly VoxelGrid grid = new();
    private readonly List<MuralPanel> murals = [];
    private readonly List<VoxelPropPlacement> props = [];

    private int doorways, pilasters, hallColumns, cornerPiers, ribs, alcoves;

    private VoxelKitBuilder(RoomPlan plan, KitRecipe kit, VoxelKitRecipe voxelKit, int seed)
    {
        this.plan = plan;
        this.kit = kit;
        this.voxelKit = voxelKit;
        this.seed = seed;
        voxelSize = (float)voxelKit.VoxelMetres;
        invVoxel = 1f / voxelSize;
        floorCubes = Math.Max(2, (int)MathF.Round(voxelKit.FloorThicknessMetres * invVoxel));
        ceilingCubes = Math.Max(2, (int)MathF.Round(voxelKit.CeilingThicknessMetres * invVoxel));
    }

    internal static VoxelGeometry Build(RoomPlan plan, KitRecipe kit, VoxelKitRecipe voxelKit, int seed) =>
        new VoxelKitBuilder(plan, kit, voxelKit, seed).Run();

    private VoxelGeometry Run()
    {
        long started = Stopwatch.GetTimestamp();
        Dictionary<(int X, int Z), float> ground = plan.Heights([PlanArea.Room, PlanArea.Corridor, PlanArea.Doorway]);
        List<List<(Vector2 Point, float Height)>> loops = OpenGround.Walls(ground);

        // Plan pilasters and recessed alcoves upfront so BuildShell thickens walls behind recessed alcoves while keeping
        // plain outer walls lean (0.5 m) for fast load times on large layouts.
        List<PilasterPlace> pilasterPlaces = kit.Pilasters is { } pil ? PlanPilasters(pil, ground) : [];
        List<BlindArchBay> blindBays = kit.BlindArches is { } blind && kit.Pilasters is { } blindPil && pilasterPlaces.Count > 0
            ? BlindArches.Plan(plan, blind, blindPil, pilasterPlaces, (l, r, inw) => Behind(l, r, inw, ground), ground)
            : [];

        BuildShell(ground, blindBays);
        StampFloorFlagstoneJoints(ground);
        StampWallMasonry(loops, ground);
        BuildTrims(ground);
        BuildRunners();
        if (kit.Pilasters is { } pilDef) StampPilasters(pilasterPlaces, pilDef);
        if (kit.Columns is { } cols) BuildColumns(cols);
        if (kit.Ribs is { } rib && pilasterPlaces.Count > 0) BuildCeilingRibs(rib, pilasterPlaces);
        if (kit.BlindArches is { } blindDef && blindBays.Count > 0) BuildBlindArches(blindDef, blindBays);
        if (kit.DoorArch is { } doorArch) BuildDoorArches(doorArch);
        if (voxelKit.Props is { } propsDef) PlanVoxelProps(propsDef, blindBays, ground);

        MeshBuilder sconceMesh = new(LevelKit.SlotCount);
        (List<KitLight> lights, List<PresentationParticleDescriptor> embers) = kit.Sconces is { } sconce
            ? Sconces.Build(sconceMesh, plan, kit, sconce, seed)
            : ([], []);

        (VoxelChunkData[] chunks, long solidVoxels) = grid.Export();
        double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        string summary = FormattableString.Invariant(
            $"voxels ({voxelSize * 100:0.##} cm): {chunks.Length} chunks, {solidVoxels / 1_000_000.0:0.00}M cubes, {doorways} doors, {pilasters} pilasters, {hallColumns + cornerPiers} cols, {ribs} ribs, {alcoves} alcoves ({murals.Count} murals), {props.Count} props");
        return new VoxelGeometry(chunks, solidVoxels, murals, props, sconceMesh, lights, embers, seconds, summary);
    }

    private void BuildShell(Dictionary<(int X, int Z), float> ground, IReadOnlyList<BlindArchBay> blindBays)
    {
        float step = plan.Rules.GridMetres;
        int wallBandSquares = Math.Max(1, (int)MathF.Ceiling(voxelKit.WallThicknessMetres / step));
        Dictionary<(int X, int Z), int> wallTops = [];
        int doorTop = ToVoxel(plan.Rules.DoorHeight);

        // 1. Collect lean solid wall envelope squares surrounding every open square (watertight corners included).
        foreach (((int sx, int sz), float height) in ground)
        {
            int top = ToVoxel(height) + ceilingCubes;
            for (int dz = -wallBandSquares; dz <= wallBandSquares; dz++)
            {
                for (int dx = -wallBandSquares; dx <= wallBandSquares; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    (int nx, int nz) = (sx + dx, sz + dz);
                    if (ground.ContainsKey((nx, nz))) continue;
                    if (!wallTops.TryGetValue((nx, nz), out int existing) || top > existing)
                        wallTops[(nx, nz)] = top;
                }
            }
        }

        // 1b. Reinforce solid wall backing behind recessed alcoves so 0.78 m deep alcoves stay completely watertight
        // even when plain outer walls use lean 0.5 m thickness.
        float alcoveBack = MathF.Max(voxelKit.AlcoveWallThicknessMetres, voxelKit.WallThicknessMetres);
        foreach (BlindArchBay bay in blindBays)
        {
            if (bay.Recess <= 0) continue;
            int top = ToVoxel(bay.Spring + bay.Radius + 1.0f) + ceilingCubes;
            float span = bay.Radius + 0.75f;
            for (float d = step * .5f; d <= alcoveBack + step * .5f; d += step)
            {
                for (float s = -span; s <= span + 1e-3f; s += step)
                {
                    (int nx, int nz) = plan.Square(bay.Middle + bay.Along * s - bay.Inward * d);
                    if (ground.ContainsKey((nx, nz))) continue;
                    if (!wallTops.TryGetValue((nx, nz), out int existing) || top > existing)
                        wallTops[(nx, nz)] = top;
                }
            }
        }

        // 2. Fill solid walls around open space (merged into rectangles; SquareCorner aligns exactly with OpenGround.Outlines).
        Dictionary<(int X, int Z), float> wallHeights = wallTops.ToDictionary(pair => pair.Key, pair => (float)pair.Value);
        foreach (WalkRectangle rect in WalkCells.Merge(wallHeights))
        {
            Vector2 min = SquareCorner(rect.X0, rect.Z0), max = SquareCorner(rect.X1 + 1, rect.Z1 + 1);
            FillUnityBox(min.X, max.X, min.Y, max.Y, -floorCubes, (int)rect.Height, WallSlot);
        }

        // 3. Fill floor and ceiling slabs across merged open rectangles, plus wall spandrels above doorways.
        foreach (WalkRectangle rect in WalkCells.Merge(ground.ToDictionary(pair => pair.Key, _ => 0f)))
        {
            Vector2 min = SquareCorner(rect.X0, rect.Z0), max = SquareCorner(rect.X1 + 1, rect.Z1 + 1);
            FillUnityBox(min.X, max.X, min.Y, max.Y, -floorCubes, 0, FloorSlot);
        }

        (int X, int Z)[] cardinal = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        Dictionary<(int X, int Z), float> ceilings = [];
        foreach (((int sx, int sz), float height) in ground)
        {
            if (plan.Open[(sx, sz)] == PlanArea.Doorway)
            {
                int ceilY = ToVoxel(height);
                int maxNeighborTop = ceilY + ceilingCubes;
                foreach ((int dx, int dz) in cardinal)
                    if (ground.TryGetValue((sx + dx, sz + dz), out float nh))
                        maxNeighborTop = Math.Max(maxNeighborTop, ToVoxel(nh) + ceilingCubes);
                Vector2 min = SquareCorner(sx, sz), max = SquareCorner(sx + 1, sz + 1);
                FillUnityBox(min.X, max.X, min.Y, max.Y, doorTop, maxNeighborTop, WallSlot);
            }
            else
            {
                ceilings[(sx, sz)] = height;
            }
        }
        foreach (WalkRectangle rect in WalkCells.Merge(ceilings))
        {
            Vector2 min = SquareCorner(rect.X0, rect.Z0), max = SquareCorner(rect.X1 + 1, rect.Z1 + 1);
            int ceilY = ToVoxel(rect.Height);
            FillUnityBox(min.X, max.X, min.Y, max.Y, ceilY, ceilY + ceilingCubes, CeilingSlot);
        }

        // 4. Close any non-doorway vertical height steps between adjacent open areas (e.g. tall room meeting lower room).
        foreach (((int sx, int sz), float high) in ground)
        {
            foreach ((int dx, int dz) in cardinal)
            {
                if (!ground.TryGetValue((sx + dx, sz + dz), out float low) || low >= high) continue;
                if (plan.Open[(sx + dx, sz + dz)] == PlanArea.Doorway) continue;
                int lowY = ToVoxel(low), highTop = ToVoxel(high) + ceilingCubes;
                Vector2 min = SquareCorner(sx + dx, sz + dz), max = SquareCorner(sx + dx + 1, sz + dz + 1);
                float ux0 = min.X, ux1 = max.X, uz0 = min.Y, uz1 = max.Y;
                // Thin 4-cube bulkhead along the shared edge on the lower square's side.
                float thick = 4 * voxelSize;
                if (dx > 0) ux1 = ux0 + thick;
                else if (dx < 0) ux0 = ux1 - thick;
                else if (dz > 0) uz1 = uz0 + thick;
                else uz0 = uz1 - thick;
                FillUnityBox(ux0, ux1, uz0, uz1, lowY, highTop, WallSlot);
            }
        }
    }

    private void BuildDoorArches(ArchDefinition arch)
    {
        PlanRules rules = plan.Rules;
        float half = rules.DoorWidth / 2f;
        float depth = rules.WallMetres;
        float spring = rules.DoorHeight;
        int springY = ToVoxel(spring);
        int topY = ToVoxel(spring + arch.Rise);

        foreach (PlanDoorway doorway in plan.Doorways)
        {
            Vector2 into = doorway.IntoRoom;
            Vector2 across = new(-into.Y, into.X);

            // Carve the pointed Gothic arch cleanly through the 1.5 m doorway wall band.
            int stepsS = (int)MathF.Ceiling(rules.DoorWidth * invVoxel);
            for (int k = 0; k < stepsS; k++)
            {
                float s0 = -half + k * voxelSize;
                float s1 = s0 + voxelSize;
                float h = DoorArches.HeightAt((s0 + s1) * .5f, half, arch.Rise, arch.Pointed);
                int archTop = Math.Min(topY, springY + (int)MathF.Round(h * invVoxel));
                if (archTop <= springY) continue;
                CarveOriented(doorway.Centre, across, into, s0, s1, -0.35f, depth + 0.35f, springY, archTop);
            }

            // Frame the room-side doorway with a proud stepped terracotta Gothic arch surround ring.
            float ringW = arch.Ring?.Width ?? 0.34f;
            float ringD = 2 * voxelSize; // 12.5 cm proud
            int ringSteps = (int)MathF.Ceiling((rules.DoorWidth + 2 * ringW) * invVoxel);
            for (int k = 0; k < ringSteps; k++)
            {
                float s0 = -(half + ringW) + k * voxelSize;
                float s1 = s0 + voxelSize;
                float sc = (s0 + s1) * .5f;
                float absS = MathF.Abs(sc);
                int outerTop = springY + (int)MathF.Round(DoorArches.HeightAt(sc, half + ringW, arch.Rise + ringW, arch.Pointed) * invVoxel);
                if (absS >= half)
                {
                    // Vertical terracotta door jambs from floor up to outer arch curve.
                    FillOriented(doorway.Centre, across, into, s0, s1, depth, depth + ringD, 0, Math.Max(springY, outerTop), TrimSlot);
                }
                else
                {
                    int innerTop = springY + (int)MathF.Round(DoorArches.HeightAt(sc, half, arch.Rise, arch.Pointed) * invVoxel);
                    if (outerTop > innerTop)
                        FillOriented(doorway.Centre, across, into, s0, s1, depth, depth + ringD, innerTop, outerTop, TrimSlot);
                }
            }

            // Walkable carved threshold steps on the room side (6.25 cm and 12.5 cm high, well under agent step limit).
            if (arch.Steps is { } steps)
            {
                float tread = steps.Tread;
                FillOriented(doorway.Centre, across, into, -half, half, depth, depth + tread, 0, 1, PlinthSlot);
                if (steps.Count >= 2)
                    FillOriented(doorway.Centre, across, into, -half, half, depth - tread * .6f, depth, 0, 2, PlinthSlot);
            }

            doorways++;
        }
    }

    private int ToVoxel(float metres) => (int)MathF.Round(metres * invVoxel);

    /// <summary>
    /// Exact Unity-metre corner of grid square <c>(sx, sz)</c>, matching <see cref="OpenGround.Outlines"/> (which shifts
    /// square corners by <c>-0.5</c> before <see cref="RoomPlan.Metres"/> adds <c>+0.5</c> back).
    /// </summary>
    private Vector2 SquareCorner(int sx, int sz) => plan.Metres(new Vector2(sx - .5f, sz - .5f));

    /// <summary>Fills a Unity-space horizontal rectangle <c>[ux0, ux1] x [uz0, uz1]</c> over voxel rows <c>[vy0, vy1)</c>.</summary>
    private void FillUnityBox(float ux0, float ux1, float uz0, float uz1, int vy0, int vy1, ushort slot, bool onlyIfEmpty = false)
    {
        if (ux0 > ux1) (ux0, ux1) = (ux1, ux0);
        if (uz0 > uz1) (uz0, uz1) = (uz1, uz0);
        int vx0 = ToVoxel(-ux1), vx1 = ToVoxel(-ux0);
        int vz0 = ToVoxel(uz0), vz1 = ToVoxel(uz1);
        grid.FillBox(vx0, vy0, vz0, vx1, vy1, vz1, slot, onlyIfEmpty);
    }

    /// <summary>
    /// Fills an axis-aligned oriented box defined in local Unity frame <c>(origin + across*s + into*t)</c> for
    /// <c>s in [s0, s1]</c>, <c>t in [t0, t1]</c>, and voxel Y <c>[vy0, vy1)</c>. Works cleanly for both cardinal and
    /// diagonal (chamfered room) runs by stepping along local axes when non-cardinal.
    /// </summary>
    private void FillOriented(Vector2 origin, Vector2 across, Vector2 into, float s0, float s1, float t0, float t1,
        int vy0, int vy1, ushort slot, bool onlyIfEmpty = false)
    {
        if (vy1 <= vy0 || s1 <= s0 || t1 <= t0) return;
        if (IsCardinal(across) && IsCardinal(into))
        {
            Vector2 p0 = origin + across * s0 + into * t0;
            Vector2 p1 = origin + across * s1 + into * t1;
            FillUnityBox(MathF.Min(p0.X, p1.X), MathF.Max(p0.X, p1.X), MathF.Min(p0.Y, p1.Y), MathF.Max(p0.Y, p1.Y), vy0, vy1, slot, onlyIfEmpty);
            return;
        }
        int ns = Math.Max(1, (int)MathF.Ceiling((s1 - s0) * invVoxel));
        int nt = Math.Max(1, (int)MathF.Ceiling((t1 - t0) * invVoxel));
        for (int i = 0; i < ns; i++)
        {
            float s = s0 + (i + .5f) * (s1 - s0) / ns;
            for (int j = 0; j < nt; j++)
            {
                float t = t0 + (j + .5f) * (t1 - t0) / nt;
                Vector2 p = origin + across * s + into * t;
                int vx = (int)MathF.Floor(-p.X * invVoxel);
                int vz = (int)MathF.Floor(p.Y * invVoxel);
                grid.FillBox(vx, vy0, vz, vx + 1, vy1, vz + 1, slot, onlyIfEmpty);
            }
        }
    }

    private void CarveOriented(Vector2 origin, Vector2 across, Vector2 into, float s0, float s1, float t0, float t1, int vy0, int vy1) =>
        FillOriented(origin, across, into, s0, s1, t0, t1, vy0, vy1, 0);

    private static bool IsCardinal(Vector2 v) => MathF.Abs(v.X) > .999f || MathF.Abs(v.Y) > .999f;

    private static Vector2 Inward(Vector2 from, Vector2 to)
    {
        Vector2 along = Vector2.Normalize(to - from);
        return new Vector2(-along.Y, along.X);
    }

    private static SpatialFace GltfFace(Vector2 unityInward)
    {
        // Unity (ux, uz) -> glTF (-ux, uz).
        float gx = -unityInward.X, gz = unityInward.Y;
        return MathF.Abs(gx) >= MathF.Abs(gz)
            ? (gx >= 0 ? SpatialFace.PosX : SpatialFace.NegX)
            : (gz >= 0 ? SpatialFace.PosZ : SpatialFace.NegZ);
    }
}
