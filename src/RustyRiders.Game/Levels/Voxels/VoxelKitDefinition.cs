using System.Text.Json.Serialization;
using Rusty.Engine;
using RustyRiders.Game.Content;
using RustyRiders.Game.Levels.Kit;

namespace RustyRiders.Game.Levels.Voxels;

/// <summary>
/// A world's small-voxel level build recipe (<c>content/levels/voxels/&lt;tileset&gt;.json</c>): cube size, chunk edge,
/// Engine corner occlusion, structural thicknesses, two-material megalith masonry sizing, French-comic voxel shader,
/// typed material surfaces with optional half-cube relief patterns (<see cref="CubeReliefRequest"/>), selective
/// high-res alcove mural settings, combat damage &amp; debris tuning, Voxel Lab <c>.cubeobject</c> prop placement, and
/// the world's atmosphere and three-band comic cel shading.
/// </summary>
internal sealed record VoxelKitRecipe(
    double VoxelMetres,
    uint ChunkSize,
    float CornerOcclusion,
    float WallThicknessMetres,
    float FloorThicknessMetres,
    float CeilingThicknessMetres,
    float NormalScale,
    float Roughness,
    string Shader,
    VoxelSurfaces Surfaces,
    float AlcoveWallThicknessMetres = 1.0f,
    VoxelMasonryDefinition? Masonry = null,
    AlcoveMuralDefinition? AlcoveMurals = null,
    VoxelDamageDefinition? Damage = null,
    VoxelPropsDefinition? Props = null,
    AtmosphereDefinition? Atmosphere = null,
    ComicShadingDefinition? Shading = null)
{
    internal static VoxelKitRecipe? Load(IEngineContext engine, string tileset)
    {
        string path = $"levels/voxels/{tileset}.json";
        VoxelKitRecipe? recipe = Authored.ReadOptional(engine, path, VoxelKitJson.Default.VoxelKitRecipe);
        if (recipe is null) return null;
        Authored.Positive(path, "voxelMetres", (float)recipe.VoxelMetres);
        Authored.Require(recipe.ChunkSize == VoxelGrid.Edge, path, "chunkSize", $"must be {VoxelGrid.Edge}.");
        Authored.Require(recipe.CornerOcclusion is >= 0 and <= 1, path, "cornerOcclusion", "must be in [0, 1].");
        Authored.Positive(path, "wallThicknessMetres", recipe.WallThicknessMetres);
        Authored.Positive(path, "alcoveWallThicknessMetres", recipe.AlcoveWallThicknessMetres);
        Authored.Positive(path, "floorThicknessMetres", recipe.FloorThicknessMetres);
        Authored.Positive(path, "ceilingThicknessMetres", recipe.CeilingThicknessMetres);
        Authored.AtLeast(path, "normalScale", recipe.NormalScale, 0);
        Authored.Require(recipe.Roughness is >= 0 and <= 1, path, "roughness", "must be in [0, 1].");
        Authored.Require(!string.IsNullOrWhiteSpace(recipe.Shader), path, "shader", "must not be empty.");
        recipe.Surfaces.Validate(path);
        recipe.Masonry?.Validate(path);
        recipe.AlcoveMurals?.Validate(path);
        recipe.Damage?.Validate(path);
        recipe.Props?.Validate(path);
        recipe.Atmosphere?.Validate(path, "atmosphere");
        recipe.Shading?.Validate(path);
        return recipe;
    }
}

/// <summary>The nine voxel palette surfaces (including distinct mortar and scorched stone) plus optional mural surface.</summary>
internal sealed record VoxelSurfaces(
    VoxelSurfaceDefinition Wall,
    VoxelSurfaceDefinition Plinth,
    VoxelSurfaceDefinition Floor,
    VoxelSurfaceDefinition Ceiling,
    VoxelSurfaceDefinition Trim,
    VoxelSurfaceDefinition Runner,
    VoxelSurfaceDefinition Recess,
    VoxelSurfaceDefinition Mortar,
    VoxelSurfaceDefinition Scorched,
    VoxelSurfaceDefinition? Mural = null)
{
    internal void Validate(string path)
    {
        Wall.Validate(path, "surfaces.wall");
        Plinth.Validate(path, "surfaces.plinth");
        Floor.Validate(path, "surfaces.floor");
        Ceiling.Validate(path, "surfaces.ceiling");
        Trim.Validate(path, "surfaces.trim");
        Runner.Validate(path, "surfaces.runner");
        Recess.Validate(path, "surfaces.recess");
        Mortar.Validate(path, "surfaces.mortar");
        Scorched.Validate(path, "surfaces.scorched");
        Mural?.Validate(path, "surfaces.mural");
    }
}

/// <summary>Course heights, stone widths, and tight half-cube mortar seam parameters for two-material masonry.</summary>
internal sealed record VoxelMasonryDefinition(
    float MinCourseMetres,
    float MaxCourseMetres,
    float MinStoneMetres,
    float MaxStoneMetres,
    float FloorSlabMetres,
    float LedgeBlockMetres,
    float SeamWidthFraction = 0.44f,
    float SeamDarkness = 0.94f)
{
    internal void Validate(string path)
    {
        Authored.Positive(path, "masonry.minCourseMetres", MinCourseMetres);
        Authored.Require(MaxCourseMetres >= MinCourseMetres, path, "masonry.maxCourseMetres", "must be >= minCourseMetres.");
        Authored.Positive(path, "masonry.minStoneMetres", MinStoneMetres);
        Authored.Require(MaxStoneMetres >= MinStoneMetres, path, "masonry.maxStoneMetres", "must be >= minStoneMetres.");
        Authored.Positive(path, "masonry.floorSlabMetres", FloorSlabMetres);
        Authored.Positive(path, "masonry.ledgeBlockMetres", LedgeBlockMetres);
        Authored.Require(SeamWidthFraction is > 0.05f and <= 1.0f, path, "masonry.seamWidthFraction", "must be in (0.05, 1.0].");
        Authored.Require(SeamDarkness is >= 0f and <= 1f, path, "masonry.seamDarkness", "must be in [0, 1].");
    }
}

/// <summary>Combat impact chipping, scorch radius, dynamic prop impulses, and flying debris tuning.</summary>
internal sealed record VoxelDamageDefinition(
    float ShotRadiusCubes,
    float MeleeRadiusCubes,
    float BlastRadiusCubes,
    float ScorchMarginCubes,
    float ShotImpulse,
    float ShotEnergy,
    float MeleeImpulse,
    float MeleeEnergy,
    float BlastImpulse,
    float BlastEnergy,
    float DebrisSpeed,
    uint MaxDebris)
{
    internal void Validate(string path)
    {
        Authored.Positive(path, "damage.shotRadiusCubes", ShotRadiusCubes);
        Authored.Positive(path, "damage.meleeRadiusCubes", MeleeRadiusCubes);
        Authored.Positive(path, "damage.blastRadiusCubes", BlastRadiusCubes);
        Authored.AtLeast(path, "damage.scorchMarginCubes", ScorchMarginCubes, 0);
        Authored.Positive(path, "damage.shotImpulse", ShotImpulse);
        Authored.Positive(path, "damage.shotEnergy", ShotEnergy);
        Authored.Positive(path, "damage.meleeImpulse", MeleeImpulse);
        Authored.Positive(path, "damage.meleeEnergy", MeleeEnergy);
        Authored.Positive(path, "damage.blastImpulse", BlastImpulse);
        Authored.Positive(path, "damage.blastEnergy", BlastEnergy);
        Authored.Positive(path, "damage.debrisSpeed", DebrisSpeed);
        Authored.Require(MaxDebris > 0, path, "damage.maxDebris", "must be positive.");
    }
}

/// <summary>Placement chances and light intensities for breakable Voxel Lab <c>.cubeobject</c> room props.</summary>
internal sealed record VoxelPropsDefinition(
    float AlcoveChance,
    float CornerBrazierChance,
    float RubbleChance,
    float CandleLightIntensity,
    float CandleLightRange,
    float BrazierLightIntensity,
    float BrazierLightRange)
{
    internal void Validate(string path)
    {
        Authored.Require(AlcoveChance is >= 0 and <= 1, path, "props.alcoveChance", "must be in [0, 1].");
        Authored.Require(CornerBrazierChance is >= 0 and <= 1, path, "props.cornerBrazierChance", "must be in [0, 1].");
        Authored.Require(RubbleChance is >= 0 and <= 1, path, "props.rubbleChance", "must be in [0, 1].");
        Authored.AtLeast(path, "props.candleLightIntensity", CandleLightIntensity, 0);
        Authored.Positive(path, "props.candleLightRange", CandleLightRange);
        Authored.AtLeast(path, "props.brazierLightIntensity", BrazierLightIntensity, 0);
        Authored.Positive(path, "props.brazierLightRange", BrazierLightRange);
    }
}

/// <summary>
/// One voxel surface's painted texture, normal map, world-metre tiling, comic-voxel tonal variation parameters, and
/// optional half-cube relief pattern (<see cref="VoxelReliefDefinition"/>).
/// </summary>
internal sealed record VoxelSurfaceDefinition(
    string Albedo,
    string? Normal,
    float Metres,
    float[]? Tint = null,
    float CubeTone = 0,
    float PatchTone = 0,
    float CavityGrime = 0.4f,
    float PatchWidthCubes = 16,
    float PatchHeightCubes = 12,
    float OddChance = 0,
    float OddShade = 0,
    VoxelReliefDefinition? Relief = null)
{
    internal Color TintColor => Tint is null ? new Color(1, 1, 1, 1) : Authored.Color(Tint);

    internal void Validate(string path, string field)
    {
        Authored.Require(!string.IsNullOrWhiteSpace(Albedo), path, $"{field}.albedo", "must not be empty.");
        Authored.Positive(path, $"{field}.metres", Metres);
        if (Tint is not null) Authored.Colour(path, $"{field}.tint", Tint);
        Authored.AtLeast(path, $"{field}.cubeTone", CubeTone, 0);
        Authored.AtLeast(path, $"{field}.patchTone", PatchTone, 0);
        Authored.Require(CavityGrime is >= 0 and <= 1, path, $"{field}.cavityGrime", "must be in [0, 1].");
        Authored.Positive(path, $"{field}.patchWidthCubes", PatchWidthCubes);
        Authored.Positive(path, $"{field}.patchHeightCubes", PatchHeightCubes);
        Authored.Require(OddChance is >= 0 and <= 1, path, $"{field}.oddChance", "must be in [0, 1].");
        Relief?.Validate(path, $"{field}.relief");
    }
}

/// <summary>Half-cube surface relief (<see cref="CubeReliefRequest"/>): '.' cuts one half-cube deep, '#' stays solid.</summary>
internal sealed record VoxelReliefDefinition(string[] Picture, uint Border = 0, float Wear = 0)
{
    internal string Ascii => string.Join('\n', Picture);

    internal void Validate(string path, string field)
    {
        Authored.Require(Picture.Length > 0, path, $"{field}.picture", "must have at least one row.");
        int width = Picture[0].Length;
        Authored.Require(width > 0, path, $"{field}.picture", "rows must not be empty.");
        Authored.Require(Picture.All(row => row.Length == width), path, $"{field}.picture", "all rows must have equal length.");
        Authored.Require(Border <= 8, path, $"{field}.border", "must be at most 8 half-cubes.");
        Authored.Require(Wear is >= 0 and <= 1, path, $"{field}.wear", "must be in [0, 1].");
    }
}

/// <summary>Placement tuning for selective high-resolution clamped art panels inside recessed room alcoves.</summary>
internal sealed record AlcoveMuralDefinition(float Chance, int InsetCubes, int MinWidthCubes, int MinHeightCubes)
{
    internal void Validate(string path)
    {
        Authored.Require(Chance is >= 0 and <= 1, path, "alcoveMurals.chance", "must be in [0, 1].");
        Authored.AtLeast(path, "alcoveMurals.insetCubes", InsetCubes, 0);
        Authored.Require(MinWidthCubes >= 4, path, "alcoveMurals.minWidthCubes", "must be at least 4.");
        Authored.Require(MinHeightCubes >= 4, path, "alcoveMurals.minHeightCubes", "must be at least 4.");
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowTrailingCommas = false,
    PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(VoxelKitRecipe))]
internal sealed partial class VoxelKitJson : JsonSerializerContext;
