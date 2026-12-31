using System.Diagnostics;
using System.Numerics;
using Rusty.Engine;
using RustyRiders.Game.Levels.Kit;
using RustyWorlds.Developing;

namespace RustyRiders.Game.Levels.Voxels;

/// <summary>
/// A small-voxel level's Engine resources, made from its <see cref="VoxelGeometry"/>: the Engine voxel session's
/// resident 32x32x32 chunks (which provide both drawn geometry and exact spatial collision), half-cube relief patterns
/// (<see cref="CubeReliefRequest"/>), selective high-res clamped alcove murals (<see cref="VoxelSceneFaceMaterialBinding"/>),
/// breakable Voxel Lab <c>.cubeobject</c> props (<see cref="CubeObjects"/>), kinetic combat damage (<see cref="VoxelUpkeep"/>),
/// and the matching sculpted iron sconces, flickering lights, and rising ember emitters.
/// </summary>
internal sealed partial class LevelVoxels : IGeneratedLevel
{
    private const int ChunksPerBatch = 16;
    private const int ImmediateBatch = 64;
    private static ulong nextLightId = 1, nextEmitterId = 1;
    private static readonly Part admitPart = new("voxel-admit");

    private readonly IEngineContext engine;
    private readonly SpatialSession session;
    private readonly VoxelKitRecipe recipe;
    private readonly List<RenderResource> ownedResources = [];
    private readonly List<Material> ownedMaterials = [];
    private readonly List<string> problems = [];
    private readonly VoxelSceneMaterialBinding[] baseBindings;
    private readonly VoxelSceneFaceMaterialBinding[] faceBindings;
    private readonly IReadOnlyList<VoxelPropPlacement> propPlacements;
    private readonly List<KitLight> sconces;
    private readonly List<PresentationParticleDescriptor> embers;
    private readonly List<(ulong Id, Light Light, KitLight Spec)> lights = [];
    private readonly List<PresentationEmitter> emitters = [];
    private readonly MeshResource? sconceMesh;
    private readonly Appearance? sconceAppearance;
    private readonly string built;
    private readonly double rasterizeSeconds;
    private readonly Queue<VoxelChunkData> plainQueue = [];
    private readonly Queue<VoxelChunkData> statedQueue = [];
    private readonly int totalChunks;

    private VoxelScenePresentation? presentation;
    private bool settled;
    private double admitSeconds, longestUpdate;
    private int admitUpdates;
    private double lastAnimatedSeconds = double.NaN;

    /// <param name="sconceMaterials">Slot-order materials matching <see cref="LevelKit"/> for the shared sconce mesh (flame, iron, flame-core).</param>
    internal LevelVoxels(IEngineContext engine, SpatialSession session, VoxelKitRecipe recipe, VoxelGeometry geometry,
        Material[] sconceMaterials, bool deferred)
    {
        this.engine = engine;
        this.session = session;
        this.recipe = recipe;
        built = geometry.Summary;
        rasterizeSeconds = geometry.RasterizeSeconds;
        propPlacements = geometry.Props;
        sconces = geometry.Sconces;
        embers = geometry.Embers;
        totalChunks = geometry.Chunks.Length;

        engine.Voxel.ConfigureVertexOcclusion(new(session, recipe.CornerOcclusion));

        RenderResourceReference shader = OpenShader(recipe.Shader);
        (baseBindings, faceBindings) = CreatePalette(shader, geometry.Murals);

        if (geometry.SconceMesh.TriangleCount > 0)
        {
            sconceMesh = geometry.SconceMesh.Create(engine, sconceMaterials);
            sconceAppearance = engine.Graphics.CreateMeshAppearance(sconceMesh);
        }

        foreach (VoxelChunkData chunk in geometry.Chunks)
        {
            if (chunk.States is not null) statedQueue.Enqueue(chunk);
            else plainQueue.Enqueue(chunk);
        }

        if (!deferred)
        {
            long started = Stopwatch.GetTimestamp();
            while (plainQueue.Count > 0) AdmitPlainBatch(ImmediateBatch, deferred: false);
            while (statedQueue.Count > 0) AdmitStatedBatch(ImmediateBatch, deferred: false);
            settled = true;
            admitSeconds = longestUpdate = Stopwatch.GetElapsedTime(started).TotalSeconds;
            admitUpdates = 1;
        }
    }

    public Transform Placement { get; } = new(Vector3.Zero, Quaternion.Identity, Vector3.One);
    public string Summary => FormattableString.Invariant(
        $"{built}, rasterize {rasterizeSeconds:0.000} s, admit {admitSeconds:0.000} s over {admitUpdates} updates (longest {longestUpdate * 1000:0.0} ms)");
    public IEnumerable<Appearance> Sections => sconceAppearance is null ? [] : [sconceAppearance];
    public IReadOnlyList<MeshResource> Collision => [];
    internal IEnumerable<LightDescriptor> LightDescriptors => sconces.Select(s => s.Descriptor);
    internal IReadOnlyList<string> Problems => problems;
    internal double RasterizeSeconds => rasterizeSeconds;
    internal double AdmitSeconds => admitSeconds;
    internal double LongestUpdateSeconds => longestUpdate;
    internal int ChunkCount => totalChunks;

    /// <summary>
    /// Advances time-sliced chunk admission within <paramref name="budgetSeconds"/>; returns true once every resident
    /// chunk's collider and mesh are installed and ready for <see cref="LevelNavigation"/> derivation.
    /// </summary>
    internal bool Settle(double budgetSeconds)
    {
        if (settled) return true;
        using Timing timed = admitPart.Time();
        long started = Stopwatch.GetTimestamp();

        do
        {
            if (plainQueue.Count > 0) AdmitPlainBatch(ChunksPerBatch, deferred: false);
            else if (statedQueue.Count > 0) AdmitStatedBatch(ChunksPerBatch, deferred: false);
            else
            {
                settled = true;
                break;
            }
        }
        while (Stopwatch.GetElapsedTime(started).TotalSeconds < budgetSeconds);

        if (plainQueue.Count == 0 && statedQueue.Count == 0) settled = true;

        double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        admitSeconds += elapsed;
        longestUpdate = Math.Max(longestUpdate, elapsed);
        admitUpdates++;
        return settled;
    }

    /// <summary>
    /// Projects the voxel scene (with directional mural face overrides), initializes breakable <see cref="CubeObjects"/>
    /// props and <see cref="VoxelUpkeep"/> combat damage, and creates sconce/prop lights and ember emitters once shown.
    /// </summary>
    internal void Show()
    {
        presentation ??= faceBindings.Length > 0
            ? engine.VoxelScenePresentation.ProjectSceneDirectional(new ProjectVoxelSceneDirectionalRequest(session, baseBindings, faceBindings))
            : engine.VoxelScenePresentation.ProjectScene(new ProjectVoxelSceneRequest(session, baseBindings));

        InitializeCombatAndProps();

        if (lights.Count == 0 && sconces.Count > 0)
        {
            foreach (KitLight spec in sconces)
            {
                ulong id = nextLightId++;
                lights.Add((id, engine.Graphics.CreateLight(new LightRequest(id, false, 0, spec.Descriptor)), spec));
            }
        }
        if (emitters.Count == 0 && embers.Count > 0)
        {
            foreach (PresentationParticleDescriptor ember in embers)
            {
                try
                {
                    emitters.Add(engine.Presentation.CreateEmitter(ember with { LogicalId = nextEmitterId++ }));
                }
                catch (EngineCallException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>Subtle torchlight flicker matching <see cref="LevelKit.Animate"/>.</summary>
    internal void Animate(double seconds)
    {
        if (lights.Count == 0 || seconds == lastAnimatedSeconds) return;
        lastAnimatedSeconds = seconds;
        float t = (float)seconds;
        foreach ((ulong id, Light light, KitLight spec) in lights)
        {
            if (spec.Flicker <= 0) continue;
            float wave = .62f * MathF.Sin(t * 7.3f + spec.Phase) + .38f * MathF.Sin(t * 13.7f + spec.Phase * 2.1f);
            float intensity = MathF.Max(.1f, spec.Descriptor.Intensity * (1 + wave * spec.Flicker));
            engine.Graphics.UpdateLight(new LightUpdateRequest(light, new LightRequest(id, false, 0, spec.Descriptor with { Intensity = intensity })));
        }
    }

    public void Dispose()
    {
        DisposeCombatAndProps();
        presentation?.Dispose();
        presentation = null;
        foreach (PresentationEmitter emitter in emitters) emitter.Dispose();
        emitters.Clear();
        foreach ((ulong _, Light light, KitLight _) in lights) light.Dispose();
        lights.Clear();
        sconceAppearance?.Dispose();
        sconceMesh?.Dispose();
        foreach (Material material in ownedMaterials) material.Dispose();
        ownedMaterials.Clear();
        foreach (RenderResource resource in ownedResources) resource.Dispose();
        ownedResources.Clear();
    }

    private (VoxelSceneMaterialBinding[] Base, VoxelSceneFaceMaterialBinding[] Faces) CreatePalette(RenderResourceReference shader, IReadOnlyList<MuralPanel> murals)
    {
        VoxelSurfaces s = recipe.Surfaces;
        (uint Slot, VoxelSurfaceDefinition Def, float Seed)[] entries =
        [
            (VoxelGeometry.WallSlot, s.Wall, 11f),
            (VoxelGeometry.PlinthSlot, s.Plinth, 29f),
            (VoxelGeometry.FloorSlot, s.Floor, 47f),
            (VoxelGeometry.CeilingSlot, s.Ceiling, 67f),
            (VoxelGeometry.TrimSlot, s.Trim, 89f),
            (VoxelGeometry.RunnerSlot, s.Runner, 107f),
            (VoxelGeometry.RecessSlot, s.Recess, 131f),
            (VoxelGeometry.MortarSlot, s.Mortar, 151f),
            (VoxelGeometry.ScorchedSlot, s.Scorched, 167f),
        ];

        List<VoxelSceneMaterialBinding> bindings = new(entries.Length + 14);
        Dictionary<uint, (RenderResourceReference Albedo, RenderResourceReference Normal, VoxelSurfaceDefinition Def, float Seed)> baseTextures = [];
        for (int i = 0; i < entries.Length; i++)
        {
            (uint slot, VoxelSurfaceDefinition def, float seed) = entries[i];
            RenderResourceReference albedo = OpenTexture(def.Albedo, TextureColorSpace.Srgb, TextureWrap.Repeat);
            RenderResourceReference normal = def.Normal is { } n ? OpenTexture(n, TextureColorSpace.Linear, TextureWrap.Repeat) : default;
            baseTextures[slot] = (albedo, normal, def, seed);
            Material mat = CreateVoxelMaterial(shader, def, seed, albedo, normal, ScaleForMetres(def.Metres), Vector2.Zero, Vector4.Zero);
            if (def.Relief is { } relief)
                engine.Graphics.SetCubeRelief(new CubeReliefRequest(mat, relief.Ascii, relief.Border, relief.Wear));
            bindings.Add(new VoxelSceneMaterialBinding(slot, mat));
        }

        // Prop-specific materials for Voxel Lab .cubeobject models sharing the same French-comic voxel shader.
        bindings.Add(new VoxelSceneMaterialBinding(VoxelGeometry.IronSlot, CreateSolidPropMaterial(shader, new Color(.065f, .060f, .085f, 1), .55f, .65f, Vector3.Zero, 0f, 181f)));
        bindings.Add(new VoxelSceneMaterialBinding(VoxelGeometry.WaxSlot, CreateSolidPropMaterial(shader, new Color(.84f, .78f, .62f, 1), .82f, 0f, Vector3.Zero, 0f, 197f)));
        bindings.Add(new VoxelSceneMaterialBinding(VoxelGeometry.FlameSlot, CreateSolidPropMaterial(shader, new Color(1f, .78f, .28f, 1), .40f, 0f, new Vector3(1f, .66f, .18f), 2.8f, 211f)));
        bindings.Add(new VoxelSceneMaterialBinding(VoxelGeometry.CeramicSlot, CreateSolidPropMaterial(shader, new Color(.64f, .42f, .31f, 1), .78f, 0f, Vector3.Zero, 0f, 227f)));

        // Flush half-cube mortar seam variants (2.75-3.125 cm recessed relief + comic mortar band) reusing parent textures.
        float seamWidth = recipe.Masonry?.SeamWidthFraction ?? 0.44f;
        float seamDark = recipe.Masonry?.SeamDarkness ?? 0.94f;
        (uint Slot, uint Parent, float Axis)[] seamSlots =
        [
            (VoxelGeometry.WallSeamHSlot, VoxelGeometry.WallSlot, 1f),
            (VoxelGeometry.WallSeamVSlot, VoxelGeometry.WallSlot, 2f),
            (VoxelGeometry.WallSeamCrossSlot, VoxelGeometry.WallSlot, 3f),
            (VoxelGeometry.FloorSeamXSlot, VoxelGeometry.FloorSlot, 2f),
            (VoxelGeometry.FloorSeamZSlot, VoxelGeometry.FloorSlot, 1f),
            (VoxelGeometry.FloorSeamCrossSlot, VoxelGeometry.FloorSlot, 3f),
            (VoxelGeometry.PlinthSeamVSlot, VoxelGeometry.PlinthSlot, 2f),
            (VoxelGeometry.TrimSeamHSlot, VoxelGeometry.TrimSlot, 1f),
            (VoxelGeometry.TrimSeamVSlot, VoxelGeometry.TrimSlot, 2f),
            (VoxelGeometry.TrimSeamCrossSlot, VoxelGeometry.TrimSlot, 3f),
        ];
        foreach ((uint slot, uint parent, float axis) in seamSlots)
        {
            (RenderResourceReference albedo, RenderResourceReference normal, VoxelSurfaceDefinition def, float seed) = baseTextures[parent];
            Vector4 seamParam = new(axis, seamWidth, 0.75f, seamDark);
            Material mat = CreateVoxelMaterial(shader, def, seed, albedo, normal, ScaleForMetres(def.Metres), Vector2.Zero, seamParam);
            string reliefAscii = axis < 1.5f ? "##\n.." : axis < 2.5f ? "#.\n#." : "#.\n..";
            engine.Graphics.SetCubeRelief(new CubeReliefRequest(mat, reliefAscii, 0, 0.08f));
            bindings.Add(new VoxelSceneMaterialBinding(slot, mat));
        }

        List<VoxelSceneFaceMaterialBinding> faces = [];
        if (s.Mural is { } muralDef && murals.Count > 0)
        {
            RenderResourceReference muralAlbedo = OpenTexture(muralDef.Albedo, TextureColorSpace.Srgb, TextureWrap.Clamp);
            RenderResourceReference muralNormal = muralDef.Normal is { } n ? OpenTexture(n, TextureColorSpace.Linear, TextureWrap.Clamp) : default;
            MaterialShader muralShader = BuildShader(shader, muralDef, 173f);
            foreach (MuralPanel panel in murals)
            {
                Vector2 scale = new(1f / panel.Width, 1f / panel.Height);
                float offsetX = panel.Face is SpatialFace.PosZ or SpatialFace.NegX
                    ? -panel.Left / (float)panel.Width
                    : panel.Left / (float)panel.Width;
                Vector2 offset = new(offsetX, (panel.Low + panel.Height) / (float)panel.Height);
                MaterialRequest req = new(muralDef.TintColor, muralAlbedo, recipe.Roughness, new Color(1, 1, 1, 1),
                    Vector3.Zero, 0, false, MaterialAlphaMode.Opaque, .5f, 0, muralNormal, recipe.NormalScale, 0, muralShader);
                Material muralMat = engine.Graphics.CreateMaterial(req with { TextureScale = scale, TextureOffset = offset });
                ownedMaterials.Add(muralMat);
                faces.Add(new VoxelSceneFaceMaterialBinding(panel.Variant, VoxelGeometry.RecessSlot, panel.Face, muralMat));
            }
        }

        return ([.. bindings], [.. faces]);
    }

    private Material CreateSolidPropMaterial(RenderResourceReference shader, Color color, float roughness, float metalness,
        Vector3 emission, float emissionIntensity, float seed)
    {
        Vector4 p0 = new(.025f, .04f, .35f, seed);
        Vector4 p1 = recipe.Shading is { } cel ? new(cel.Strength, cel.ShadowCutoff, cel.HighlightCutoff, cel.Softness) : Vector4.Zero;
        Vector4 p2 = recipe.Shading is { } lv ? new(lv.ShadowFloor, lv.MidLevel, lv.HighlightBoost, lv.CoolShadowTint) : Vector4.Zero;
        MaterialShader matShader = new(shader, p0, p1, p2, new Vector4(8, 8, 0, 0));
        MaterialRequest req = new(color, default, roughness, new Color(1, 1, 1, 1), emission, emissionIntensity, false,
            MaterialAlphaMode.Opaque, .5f, metalness, default, 0, 0, matShader);
        Material mat = engine.Graphics.CreateMaterial(req);
        ownedMaterials.Add(mat);
        return mat;
    }

    private Vector2 ScaleForMetres(float metres)
    {
        float cubesPerRepeat = metres / (float)recipe.VoxelMetres;
        return new Vector2(1f / cubesPerRepeat, 1f / cubesPerRepeat);
    }

    private Material CreateVoxelMaterial(RenderResourceReference shader, VoxelSurfaceDefinition def, float seed,
        RenderResourceReference albedo, RenderResourceReference normal, Vector2 scale, Vector2 offset, Vector4 seam)
    {
        MaterialShader matShader = BuildShader(shader, def, seed, seam);
        MaterialRequest req = new(def.TintColor, albedo, recipe.Roughness, new Color(1, 1, 1, 1),
            Vector3.Zero, 0, false, MaterialAlphaMode.Opaque, .5f, 0, normal, recipe.NormalScale, 0, matShader);
        Material mat = engine.Graphics.CreateMaterial(req with { TextureScale = scale, TextureOffset = offset });
        ownedMaterials.Add(mat);
        return mat;
    }

    private MaterialShader BuildShader(RenderResourceReference shader, VoxelSurfaceDefinition def, float seed, Vector4 seam = default)
    {
        Vector4 p0 = new(def.CubeTone, def.PatchTone, def.CavityGrime, seed);
        Vector4 p1 = recipe.Shading is { } cel ? new(cel.Strength, cel.ShadowCutoff, cel.HighlightCutoff, cel.Softness) : Vector4.Zero;
        Vector4 p2 = recipe.Shading is { } lv ? new(lv.ShadowFloor, lv.MidLevel, lv.HighlightBoost, lv.CoolShadowTint) : Vector4.Zero;
        Vector4 p3 = seam.X > 0.5f
            ? new(def.PatchWidthCubes, def.PatchHeightCubes, -(MathF.Floor(seam.X) + Math.Clamp(seam.Y, 0.1f, 0.9f)), seam.W)
            : new(def.PatchWidthCubes, def.PatchHeightCubes, def.OddChance, def.OddShade);
        return new MaterialShader(shader, p0, p1, p2, p3);
    }

    private RenderResourceReference OpenShader(string path)
    {
        RenderResource res = engine.Graphics.OpenResource(new RenderResourceRequest(path)).Handle;
        ownedResources.Add(res);
        return new RenderResourceReference(res);
    }

    private RenderResourceReference OpenTexture(string path, TextureColorSpace space, TextureWrap wrap)
    {
        try
        {
            RenderResource res = engine.Graphics.OpenResource(new RenderResourceRequest(path, TextureFilter.Linear, wrap, space)).Handle;
            ownedResources.Add(res);
            return new RenderResourceReference(res);
        }
        catch (EngineCallException error)
        {
            problems.Add($"{path}: {error.Message}");
            return default;
        }
    }

    private void AdmitPlainBatch(int maxChunks, bool deferred)
    {
        int count = Math.Min(maxChunks, plainQueue.Count);
        uint[] slots = new uint[count * VoxelGrid.Volume];
        VoxelResidencyOperation[] ops = new VoxelResidencyOperation[count];
        for (int i = 0; i < count; i++)
        {
            VoxelChunkData chunk = plainQueue.Dequeue();
            int offset = i * VoxelGrid.Volume;
            ushort[] src = chunk.Slots;
            for (int v = 0; v < VoxelGrid.Volume; v++) slots[offset + v] = src[v];
            ops[i] = new VoxelResidencyOperation(VoxelResidencyOperationKind.Admit, chunk.Chunk, (uint)offset, VoxelGrid.Volume);
        }
        engine.Voxel.ApplyResidency(new VoxelResidencyTransaction(default, session, ops, slots, default, deferred));
    }

    private void AdmitStatedBatch(int maxChunks, bool deferred)
    {
        int count = Math.Min(maxChunks, statedQueue.Count);
        uint[] slots = new uint[count * VoxelGrid.Volume];
        uint[] states = new uint[count * VoxelGrid.Volume];
        VoxelResidencyOperation[] ops = new VoxelResidencyOperation[count];
        for (int i = 0; i < count; i++)
        {
            VoxelChunkData chunk = statedQueue.Dequeue();
            int offset = i * VoxelGrid.Volume;
            ushort[] src = chunk.Slots;
            uint[] srcStates = chunk.States!;
            for (int v = 0; v < VoxelGrid.Volume; v++)
            {
                slots[offset + v] = src[v];
                states[offset + v] = srcStates[v];
            }
            ops[i] = new VoxelResidencyOperation(VoxelResidencyOperationKind.Admit, chunk.Chunk, (uint)offset, VoxelGrid.Volume);
        }
        engine.Voxel.ApplyResidency(new VoxelResidencyTransaction(states, session, ops, slots, default, deferred));
    }
}
