using System.Numerics;
using Rusty.Engine;
using RustyRiders.Game.Levels.Kit;

namespace RustyRiders.Game.Levels.Voxels;

/// <summary>Kind of combat strike landing on voxel geometry or a breakable <c>.cubeobject</c> prop.</summary>
internal enum VoxelImpactKind { Shot, Melee, Blast }

/// <summary>Summary of what one combat impact did to the voxel scene or its breakable props.</summary>
internal readonly record struct VoxelImpactResult(int ChippedCubes, int ScorchedCubes, bool StruckProp);

/// <summary>
/// Kinetic combat damage and breakable Voxel Lab <c>.cubeobject</c> props for <see cref="LevelVoxels"/>:
/// owns the Engine <see cref="DynamicsWorld"/>, <see cref="VoxelBodyPresentation"/>, <see cref="VoxelUpkeep"/>, and
/// <see cref="CubeObjects"/> instances, advancing them strictly on Engine-admitted gameplay time (<see cref="Step"/>).
/// </summary>
internal sealed partial class LevelVoxels
{
    private const float Gravity = -9.81f;
    private const uint HeldStructureThreshold = 120_000;

    private static readonly VoxelBodyWeight[] MatterWeights =
    [
        new(VoxelGeometry.WallSlot, 2400f),
        new(VoxelGeometry.PlinthSlot, 2500f),
        new(VoxelGeometry.FloorSlot, 2500f),
        new(VoxelGeometry.CeilingSlot, 2400f),
        new(VoxelGeometry.TrimSlot, 2100f),
        new(VoxelGeometry.RunnerSlot, 2400f),
        new(VoxelGeometry.RecessSlot, 2400f),
        new(VoxelGeometry.MortarSlot, 1900f),
        new(VoxelGeometry.ScorchedSlot, 2200f),
        new(VoxelGeometry.IronSlot, 7200f),
        new(VoxelGeometry.WaxSlot, 900f),
        new(VoxelGeometry.FlameSlot, 50f),
        new(VoxelGeometry.CeramicSlot, 1800f),
        new(VoxelGeometry.WallSeamHSlot, 2350f),
        new(VoxelGeometry.WallSeamVSlot, 2350f),
        new(VoxelGeometry.WallSeamCrossSlot, 2300f),
        new(VoxelGeometry.FloorSeamXSlot, 2450f),
        new(VoxelGeometry.FloorSeamZSlot, 2450f),
        new(VoxelGeometry.FloorSeamCrossSlot, 2400f),
        new(VoxelGeometry.PlinthSeamVSlot, 2450f),
        new(VoxelGeometry.TrimSeamHSlot, 2050f),
        new(VoxelGeometry.TrimSeamVSlot, 2050f),
        new(VoxelGeometry.TrimSeamCrossSlot, 2000f),
    ];

    private static readonly KnockMatter[] MatterKnocks =
    [
        KnockMatters.Pottery(VoxelGeometry.CeramicSlot),
        KnockMatters.Pottery(VoxelGeometry.WaxSlot),
        KnockMatters.Glass(VoxelGeometry.FlameSlot),
        new(VoxelGeometry.WallSlot, 6f, 220f, 0.10f),
        new(VoxelGeometry.PlinthSlot, 7f, 260f, 0.12f),
        new(VoxelGeometry.MortarSlot, 4f, 120f, 0.08f),
        new(VoxelGeometry.TrimSlot, 5f, 180f, 0.10f),
        new(VoxelGeometry.IronSlot, 10f, 650f, 0f),
    ];

    private static readonly VoxelDebrisMatter[] DebrisMatters =
    [
        new(VoxelGeometry.WallSlot, 0.85f, 1.0f, 3.2f, 0.35f, 0.75f, 0.45f),
        new(VoxelGeometry.PlinthSlot, 0.85f, 0.95f, 3.4f, 0.32f, 0.78f, 0.45f),
        new(VoxelGeometry.TrimSlot, 0.90f, 1.05f, 3.2f, 0.38f, 0.70f, 0.50f),
        new(VoxelGeometry.MortarSlot, 0.65f, 0.90f, 2.5f, 0.25f, 0.85f, 0.65f),
        new(VoxelGeometry.ScorchedSlot, 0.75f, 0.95f, 2.8f, 0.28f, 0.80f, 0.55f),
        new(VoxelGeometry.CeramicSlot, 1.0f, 1.25f, 3.5f, 0.42f, 0.65f, 0.70f),
        new(VoxelGeometry.IronSlot, 0.75f, 0.85f, 3.8f, 0.30f, 0.75f, 0.30f),
        new(VoxelGeometry.WaxSlot, 0.85f, 1.10f, 2.6f, 0.25f, 0.80f, 0.60f),
        new(VoxelGeometry.WallSeamHSlot, 0.85f, 1.0f, 3.1f, 0.35f, 0.76f, 0.48f),
        new(VoxelGeometry.WallSeamVSlot, 0.85f, 1.0f, 3.1f, 0.35f, 0.76f, 0.48f),
        new(VoxelGeometry.WallSeamCrossSlot, 0.80f, 0.98f, 3.0f, 0.32f, 0.78f, 0.50f),
        new(VoxelGeometry.PlinthSeamVSlot, 0.85f, 0.95f, 3.3f, 0.32f, 0.78f, 0.48f),
        new(VoxelGeometry.TrimSeamHSlot, 0.90f, 1.05f, 3.1f, 0.38f, 0.70f, 0.52f),
        new(VoxelGeometry.TrimSeamVSlot, 0.90f, 1.05f, 3.1f, 0.38f, 0.70f, 0.52f),
        new(VoxelGeometry.TrimSeamCrossSlot, 0.88f, 1.02f, 3.0f, 0.36f, 0.72f, 0.54f),
    ];

    private DynamicsWorld? dynamics;
    private VoxelBodyPresentation? bodyPresentation;
    private VoxelUpkeep? upkeep;
    private CubeObjects? cubeObjects;
    private readonly Dictionary<string, CubeObjectKind> propKinds = [];
    private readonly List<LitProp> litProps = [];
    private int placedProps;
    private int totalChippedCubes;
    private int totalScorchedCubes;
    private int totalPropStrikes;

    private sealed class LitProp(CubeObject obj, Vector3 origin, ulong lightId, Light light, KitLight spec)
    {
        internal CubeObject Obj { get; } = obj;
        internal Vector3 Origin { get; } = origin;
        internal ulong LightId { get; } = lightId;
        internal Light Light { get; } = light;
        internal KitLight Spec { get; } = spec;
        internal int InitialPieces { get; } = obj.Bodies.Count();
        internal bool Lit { get; set; } = true;
    }

    internal int PlacedPropCount => placedProps;
    internal int TotalChippedCubes => totalChippedCubes;
    internal int TotalScorchedCubes => totalScorchedCubes;
    internal int TotalPropStrikes => totalPropStrikes;

    private void InitializeCombatAndProps()
    {
        if (upkeep is not null) return;

        dynamics = engine.Dynamics.CreateWorld(new DynamicsWorldConfig(new Vector3(0, Gravity, 0)));
        engine.Dynamics.BindWorldCollision(new(dynamics, session));

        VoxelBodyPresentationCreateRequest bodyLook = new VoxelBodyPresentationCreateRequest(baseBindings) with
        {
            Drawing = VoxelBodyDrawing.Automatic,
            CornerOcclusion = recipe.CornerOcclusion,
        };
        bodyPresentation = engine.VoxelBodies.CreatePresentation(bodyLook);

        uint maxDebris = recipe.Damage?.MaxDebris ?? 700;
        upkeep = new VoxelUpkeep(engine, session, dynamics)
        {
            Scene = presentation,
            Drawn = bodyPresentation,
            Rules = new()
            {
                Ground = new[] { VoxelBodySceneRegion.Below(0) },
                MostVoxels = HeldStructureThreshold,
                Weights = MatterWeights,
                Knocks = MatterKnocks,
                Debris = new VoxelDebris(maxDebris),
                DebrisMatters = DebrisMatters,
            },
        };

        cubeObjects = new CubeObjects(engine, session, dynamics, upkeep);
        PlaceVoxelProps();
    }

    private void PlaceVoxelProps()
    {
        if (cubeObjects is null || propPlacements.Count == 0) return;

        foreach (VoxelPropPlacement placement in propPlacements)
        {
            if (!propKinds.TryGetValue(placement.ModelId, out CubeObjectKind? kind))
            {
                string path = $"levels/voxels/objects/{placement.ModelId}.cubeobject";
                try
                {
                    kind = cubeObjects.Open(path, MapPropSurface);
                    propKinds[placement.ModelId] = kind;
                }
                catch (EngineCallException error)
                {
                    problems.Add($"{path}: {error.Message}");
                    continue;
                }
            }

            try
            {
                Quaternion rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, placement.YawDegrees * (MathF.PI / 180f));
                CubeObject placed = cubeObjects.Place(kind, placement.Foot, rot);
                placedProps++;
                if (placement.LightIntensity > 0 && placement.LightRange > 0)
                {
                    ulong id = nextLightId++;
                    KitLight spec = new(new LightDescriptor(LightKind.Point, new Vector3(1f, .70f, .30f), placement.LightIntensity, true,
                        placement.Foot + Vector3.UnitY * placement.LightHeight, -Vector3.UnitY, true, placement.LightRange, 1.85f, 0, 0,
                        LightShadowIntent.Disabled), Flicker: 0.06f, Phase: (placement.Foot.X * 1.3f + placement.Foot.Z * 0.7f) % MathF.Tau);
                    Light light = engine.Graphics.CreateLight(new LightRequest(id, false, 0, spec.Descriptor));
                    litProps.Add(new LitProp(placed, placement.Foot, id, light, spec));
                }
            }
            catch (EngineCallException error)
            {
                problems.Add($"place {placement.ModelId}: {error.Message}");
            }
        }
    }

    /// <summary>Advances breakable voxel bodies, physics debris, and upkeep strictly on Engine-admitted gameplay time.</summary>
    internal void Step(float seconds)
    {
        if (seconds <= 0f || upkeep is null || dynamics is null) return;
        upkeep.Follow();
        cubeObjects?.Follow();
        engine.Dynamics.Step(new(dynamics, seconds, 1, default));
        UpdateLitProps();
    }

    private void UpdateLitProps()
    {
        if (dynamics is null || litProps.Count == 0) return;
        for (int i = litProps.Count - 1; i >= 0; i--)
        {
            LitProp entry = litProps[i];
            if (!entry.Lit) continue;
            LooseVoxelBody[] bodies = entry.Obj.Bodies.ToArray();
            bool broken = bodies.Length == 0 || bodies.Length != entry.InitialPieces;
            if (!broken)
            {
                DynamicsReadout state = engine.Dynamics.Read(new DynamicsReadRequest(bodies[0].Moving));
                if (!state.Sleeping && Vector3.DistanceSquared(state.Transform.Translation, entry.Origin) > 0.08f)
                    broken = true;
            }
            if (broken)
            {
                entry.Lit = false;
                entry.Light.Dispose();
                litProps.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// Applies a combat strike against the voxel world: first tests breakable <c>.cubeobject</c> props along the impact
    /// ray (shattering/knocking them via <see cref="VoxelUpkeep.Strike"/>), then chips a small crater into static walls,
    /// pillars, or arches (never digging below walkable <c>y = 0</c> floor), scorches a surrounding stone halo, and
    /// ejects physical <see cref="VoxelDebris"/> chips back into the room.
    /// </summary>
    internal VoxelImpactResult Impact(Vector3 origin, Vector3 point, Vector3 direction, VoxelImpactKind kind)
    {
        if (recipe.Damage is not { } dmg) return default;
        if (upkeep is null) InitializeCombatAndProps();
        if (upkeep is null || dynamics is null) return default;

        Vector3 dir = direction.LengthSquared() > 1e-6f ? Vector3.Normalize(direction) : -Vector3.UnitZ;
        (float radius, float impulse, float energy) = kind switch
        {
            VoxelImpactKind.Melee => (dmg.MeleeRadiusCubes, dmg.MeleeImpulse, dmg.MeleeEnergy),
            VoxelImpactKind.Blast => (dmg.BlastRadiusCubes, dmg.BlastImpulse, dmg.BlastEnergy),
            _ => (dmg.ShotRadiusCubes, dmg.ShotImpulse, dmg.ShotEnergy),
        };

        bool struckProp = false;
        if (kind != VoxelImpactKind.Blast)
        {
            float reach = MathF.Max(0.5f, Vector3.Distance(origin, point) + 0.35f);
            DynamicsRayHit hit = engine.Dynamics.CastRay(new(dynamics, origin, dir, reach));
            if (hit.Hit && hit.VoxelBody != default)
            {
                upkeep.Strike(hit, dir * impulse, energy);
                UpdateLitProps();
                struckProp = true;
                totalPropStrikes++;
                // If a prop intercepted a shot well before the wall, let the shattered prop absorb the shot.
                if (hit.Distance + 0.25f < Vector3.Distance(origin, point))
                    return new VoxelImpactResult(0, 0, true);
            }
        }
        else
        {
            // Blasts wake and shatter any dynamic voxel bodies near the detonation.
            float blastMetres = (radius + 2.5f) * (float)recipe.VoxelMetres;
            foreach (LooseVoxelBody body in upkeep.Bodies.ToArray())
            {
                Vector3 pos = engine.Dynamics.Read(new DynamicsReadRequest(body.Moving)).Transform.Translation;
                Vector3 delta = pos - point;
                float dist = delta.Length();
                if (dist > blastMetres) continue;
                Vector3 pushDir = dist > 1e-3f ? delta / dist : Vector3.UnitY;
                float falloff = 1f - dist / blastMetres;
                engine.Dynamics.ApplyPointImpulse(new(body.Moving, pos, (pushDir + Vector3.UnitY * 0.4f) * (impulse * falloff)));
                struckProp = true;
                totalPropStrikes++;
            }
        }

        float voxel = (float)recipe.VoxelMetres;
        Vector3 probe = kind == VoxelImpactKind.Blast ? point : point + dir * (voxel * 0.45f);
        VoxelAddress center = new((long)MathF.Floor(probe.X / voxel), (long)MathF.Floor(probe.Y / voxel), (long)MathF.Floor(probe.Z / voxel));

        float scorchRadius = radius + dmg.ScorchMarginCubes;
        int reachCubes = (int)MathF.Ceiling(scorchRadius);
        float r2 = radius * radius;
        float s2 = scorchRadius * scorchRadius;

        List<VoxelEdit> edits = [];
        int chipped = 0, scorched = 0;

        for (int dz = -reachCubes; dz <= reachCubes; dz++)
        for (int dy = -reachCubes; dy <= reachCubes; dy++)
        for (int dx = -reachCubes; dx <= reachCubes; dx++)
        {
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 > s2) continue;

            VoxelAddress addr = new(center.X + dx, center.Y + dy, center.Z + dz);
            VoxelReadout read = engine.Voxel.Read(new(session, addr));
            if (!read.Present || read.MaterialSlot == 0) continue;

            // Never dig pits into the walkable floor (y < 0); floor impacts leave scorch marks only.
            if (d2 <= r2 && addr.Y >= 0)
            {
                edits.Add(new VoxelEdit(VoxelEditKind.Clear, addr, 0));
                chipped++;
            }
            else if (read.MaterialSlot != VoxelGeometry.ScorchedSlot && read.MaterialSlot != VoxelGeometry.RunnerSlot)
            {
                edits.Add(new VoxelEdit(VoxelEditKind.Set, addr, VoxelGeometry.ScorchedSlot));
                scorched++;
            }
        }

        if (edits.Count > 0)
        {
            Vector3 debrisVel = kind == VoxelImpactKind.Blast ? Vector3.UnitY * dmg.DebrisSpeed : -dir * dmg.DebrisSpeed;
            upkeep.Edit(edits, new VoxelDebrisHit(debrisVel));
            totalChippedCubes += chipped;
            totalScorchedCubes += scorched;
        }

        return new VoxelImpactResult(chipped, scorched, struckProp);
    }

    private void DisposeCombatAndProps()
    {
        foreach (LitProp entry in litProps) entry.Light.Dispose();
        litProps.Clear();
        foreach (CubeObjectKind kind in propKinds.Values) kind.Dispose();
        propKinds.Clear();
        cubeObjects?.Dispose();
        cubeObjects = null;
        upkeep?.Dispose();
        upkeep = null;
        bodyPresentation?.Dispose();
        bodyPresentation = null;
        dynamics?.Dispose();
        dynamics = null;
    }

    private static uint MapPropSurface(string name) => name switch
    {
        "wall" => VoxelGeometry.WallSlot,
        "plinth" => VoxelGeometry.PlinthSlot,
        "floor" => VoxelGeometry.FloorSlot,
        "ceiling" => VoxelGeometry.CeilingSlot,
        "trim" => VoxelGeometry.TrimSlot,
        "runner" => VoxelGeometry.RunnerSlot,
        "recess" => VoxelGeometry.RecessSlot,
        "mortar" => VoxelGeometry.MortarSlot,
        "scorched" => VoxelGeometry.ScorchedSlot,
        "iron" => VoxelGeometry.IronSlot,
        "wax" => VoxelGeometry.WaxSlot,
        "flame" => VoxelGeometry.FlameSlot,
        "ceramic" => VoxelGeometry.CeramicSlot,
        _ => VoxelGeometry.WallSlot,
    };
}
