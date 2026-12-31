using System.Numerics;
using Rusty.Engine;
using RustyRiders.Game.Art;
using RustyRiders.Game.Levels.Kit;
using RustyRiders.Game.Levels.Voxels;

namespace RustyRiders.Game.Levels;

/// <summary>The generated builds a level may stand on in place of its tiles: shells, sweeps, the parametric kit, or voxels.</summary>
internal sealed partial class LevelScene
{
    /// <summary>
    /// The generated shells in place of the tiles' shell meshes: drawn by sections, colliding as one mesh. Returns
    /// what was built for the status, or null (a recorded problem) when generation fails, leaving only the props.
    /// </summary>
    private string? BuildShells(string build, string? floorTextureId, ShellDefinition shell, TilesetDefinition tileset, List<(PlannedTile Tile, string[] Walkable)> walkGrids,
        int seed, CollisionBuilder collision)
    {
        bool swept = build == LevelSettings.SweepsBuild;
        HarvestedLook look = new(swept ? 0 : shell.TriplanarSharpness, shell.NormalScale, shell.Roughness);
        string[] prefabs = tileset.Tiles.Values.SelectMany(variants => variants).Distinct().ToArray();
        SurfaceTexture? floorTexture = null;
        if (floorTextureId is not null && (floorTexture = shell.FloorTextures.FirstOrDefault(t => t.Id == floorTextureId)) is null)
            problems.Add($"{tileset.Id} shells have no floor texture '{floorTextureId}'");
        Material walls = materials.Get(shell.WallMaterial, prefabs, look, shell.WallTexture?.Replacement),
            floor = materials.Get(shell.FloorMaterial, prefabs, look, floorTexture?.Replacement);
        try
        {
            generated = swept ? new LevelSweeps(engine, shell, cellSize, walkGrids, walls, floor,
                    shell.WallTexture?.Metres ?? shell.Sweep.WallMetres, floorTexture?.Metres ?? shell.Sweep.FloorMetres, seed)
                : new LevelShells(engine, shell, cellSize, walkGrids, walls, floor, seed);
        }
        catch (EngineCallException error)
        {
            problems.Add($"shells: {error.Message}");
            return null;
        }
        Place(generated, collision);
        return floorTexture is null ? generated.Summary : $"{generated.Summary} · floor {floorTexture.Id}";
    }

    /// <summary>
    /// The world's parametric kit over the room plan, in place of the tiles: its geometry (made with the blueprint) made
    /// into meshes with its wall, floor, ceiling and trim materials harvested from the converted art, and its dressing of
    /// old props placed over the plan. Returns the build's summary, read when shown (a kit made in the background counts its
    /// sections as it makes them), or null (a recorded problem) when making it fails.
    /// </summary>
    private Func<string>? BuildKit(KitRecipe kit, KitGeometry geometry, IReadOnlyList<DressingPlacement> dressing, TilesetDefinition tileset,
        CollisionBuilder collision, ref ulong nextPlacement, bool deferred)
    {
        HarvestedLook look = new(0, kit.NormalScale, kit.Roughness);
        string[] prefabs = tileset.Tiles.Values.SelectMany(variants => variants).Distinct().ToArray();
        // Slots that hold stones whose faces the shader draws take it; when the kit authors comic shading, every lit kit
        // surface shares the shader so stone and non-stone surfaces step their lighting identically.
        HashSet<int> faced = kit.StoneFaces is null ? [] : kit.StoneSurfaces().Select(LevelKit.Slot).ToHashSet();
        Vector4 p1 = kit.Shading is { } cel ? new(cel.Strength, cel.ShadowCutoff, cel.HighlightCutoff, cel.Softness) : Vector4.Zero;
        Vector4 p2 = kit.Shading is { } lv ? new(lv.ShadowFloor, lv.MidLevel, lv.HighlightBoost, lv.CoolShadowTint) : Vector4.Zero;
        string celKey = kit.Shading is null ? "" : FormattableString.Invariant($"|cel:{p1.X},{p1.Y},{p1.Z},{p1.W}|{p2.X},{p2.Y},{p2.Z},{p2.W}");
        (MaterialShader, string)? Faces(KitSurface surface) => kit.StoneFaces is { } faces && (kit.Shading is not null || faced.Contains(LevelKit.Slot(surface)))
            ? (new MaterialShader(materials.Shader(faces.Shader), new Vector4(faces.Depth, faces.Steps, faces.Cavity, 0), p1, p2, Vector4.Zero),
                FormattableString.Invariant($"{faces.Shader}|{faces.Depth}|{faces.Steps}|{faces.Cavity}{celKey}"))
            : null;
        Material Slot(string material, KitSurface surface) => materials.Get(material, prefabs, look, kit.Textures?.For(surface)?.Replacement, Faces(surface));
        // The runner is the floor's material under its own texture; flames take two glowing tones and iron takes dark forged metal.
        Material flame = kit.Sconces is { } sconce ? materials.Glow(Content.Authored.Color(sconce.FlameColor), sconce.FlameEmission)
            : Slot(kit.TrimMaterial, KitSurface.Trim);
        Material iron = materials.Solid(new Color(.055f, .052f, .078f, 1), .58f, Faces(KitSurface.Ceiling));
        Material flameCore = kit.Sconces is { } sc
            ? materials.Glow(Content.Authored.Color(sc.FlameCoreColor ?? [1f, .90f, .45f]), sc.FlameCoreEmission)
            : flame;
        Material[] slots = [Slot(kit.WallMaterial, KitSurface.Wall), Slot(kit.FloorMaterial, KitSurface.Floor),
            Slot(kit.CeilingMaterial, KitSurface.Ceiling), Slot(kit.TrimMaterial, KitSurface.Trim),
            kit.Runners is null ? Slot(kit.FloorMaterial, KitSurface.Floor) : Slot(kit.FloorMaterial, KitSurface.Runner), flame, iron, flameCore];
        try
        {
            generated = new LevelKit(engine, geometry, slots, deferred);
        }
        catch (EngineCallException error)
        {
            problems.Add($"kit: {error.Message}");
            return null;
        }
        Place(generated, collision);
        int dressed = 0;
        foreach (DressingPlacement prop in dressing)
        {
            if (art.Model(prop.Model) is not { } model) continue; // listed among the art's problems
            facts.Add(new AppearanceFact(nextPlacement++, false, 0, prop.Pose, model.Appearance, true, RenderLayer.Scene));
            dressed++;
        }
        IGeneratedLevel made = generated;
        return () => $"{made.Summary}, {dressed} props";
    }

    /// <summary>
    /// The world's small-voxel build over the room plan: sparse 32x32x32 chunks admitted directly to the Engine voxel
    /// session (which supplies both drawn meshes with half-cube relief / selective alcove murals and exact spatial
    /// collision), plus the shared sculpted torch sconces.
    /// </summary>
    private Func<string>? BuildVoxels(VoxelKitRecipe voxelKit, VoxelGeometry geometry, KitRecipe? kit, bool deferred)
    {
        Vector4 p1 = voxelKit.Shading is { } cel ? new(cel.Strength, cel.ShadowCutoff, cel.HighlightCutoff, cel.Softness) : Vector4.Zero;
        Vector4 p2 = voxelKit.Shading is { } lv ? new(lv.ShadowFloor, lv.MidLevel, lv.HighlightBoost, lv.CoolShadowTint) : Vector4.Zero;
        (MaterialShader, string) comicIron = (
            new MaterialShader(materials.Shader(voxelKit.Shader), new Vector4(0, 0, .35f, 1), p1, p2, new Vector4(16, 16, 0, 0)),
            FormattableString.Invariant($"{voxelKit.Shader}|iron|{p1.X},{p1.Y},{p1.Z},{p1.W}|{p2.X},{p2.Y},{p2.Z},{p2.W}"));
        Material iron = materials.Solid(new Color(.055f, .052f, .078f, 1), .58f, comicIron);
        Material flame = kit?.Sconces is { } sc
            ? materials.Glow(Content.Authored.Color(sc.FlameColor), sc.FlameEmission)
            : iron;
        Material flameCore = kit?.Sconces is { } sc2
            ? materials.Glow(Content.Authored.Color(sc2.FlameCoreColor ?? [1f, .90f, .45f]), sc2.FlameCoreEmission)
            : flame;
        // Sconces.Build writes into LevelKit slot indices (FlameSlot=5, IronSlot=6, FlameCoreSlot=7).
        Material[] sconceMaterials = [iron, iron, iron, iron, iron, flame, iron, flameCore];
        try
        {
            generated = new LevelVoxels(engine, Session, voxelKit, geometry, sconceMaterials, deferred);
        }
        catch (EngineCallException error)
        {
            problems.Add($"voxels: {error.Message}");
            return null;
        }
        IGeneratedLevel made = generated;
        return () => made.Summary;
    }

    /// <summary>A generated build's collision meshes as their own assets (its sections are drawn by <see cref="SectionFacts"/>).</summary>
    private void Place(IGeneratedLevel built, CollisionBuilder collision)
    {
        ulong collisionId = FirstShellCollisionId;
        foreach (MeshResource mesh in built.Collision) collision.AddMesh(collisionId++, mesh, built.Placement);
    }
}
