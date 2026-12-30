using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.FirstPerson;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Art;
using RustyRiders.Game.Content;
using RustyWorlds.Actors;

namespace RustyRiders.Game.Range;

/// <summary>
/// Dynamic rigid-body props in the combat test range: backed by an Engine <see cref="DynamicsWorld"/> bound to the
/// range's static collision, rendered with converted old-game clutter meshes (or fallback cubes), and registered as
/// <see cref="Breakable"/> targets with <see cref="CombatStrikes"/> so melee cleaves, shots, bolts and area blasts
/// apply world-point impulses through <see cref="IDynamicsService.ApplyPointImpulse"/>.
/// </summary>
internal sealed class PhysicsProps : IDisposable
{
    private const ulong FirstEntity = 30_000;
    private const ulong FirstObjectId = 6_200_000;

    private readonly IEngineContext engine;
    private readonly RangePhysics definition;
    private readonly RangeMessages messages;
    private readonly DynamicsWorld world;
    private readonly List<Appearance> fallbacks = [];
    private readonly List<PhysicsProp> props = [];
    private readonly Dictionary<ulong, PhysicsProp> byKey = [];
    private readonly DynamicsBody[] bodyHandles;

    internal PhysicsProps(IEngineContext engine, SpatialSession session, ConvertedArt art, RangePhysics definition,
        RangeMessages messages)
    {
        this.engine = engine;
        this.definition = definition;
        this.messages = messages;
        world = engine.Dynamics.CreateWorld(new DynamicsWorldConfig(new Vector3(0, definition.Gravity, 0)));
        engine.Dynamics.BindWorldCollision(new DynamicsWorldCollisionBindingRequest(world, session));

        Dictionary<string, PropVisual> visuals = [];
        foreach (PhysicsPropKind kind in definition.Kinds)
            visuals[kind.Id] = BuildVisual(art, kind);

        DynamicsMassPolicy derivedMass = new(DynamicsMassPolicyKind.DeriveFromShapeAndMass, default);

        ulong entity = FirstEntity;
        ulong objectId = FirstObjectId;
        foreach (PhysicsPropPlacement placed in definition.Placements)
        {
            PropVisual visual = visuals[placed.Kind];
            PhysicsPropKind kind = visual.Kind;
            Vector3 half = new(kind.Size[0] / 2, kind.Size[1] / 2, kind.Size[2] / 2);
            Vector3 feet = Authored.Vector(placed.Position);
            Quaternion yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, placed.YawDegrees * MathF.PI / 180);
            Transform rest = new(feet + Vector3.UnitY * half.Y, yaw, Vector3.One);
            DynamicsBodyProperties properties = new(kind.Mass, derivedMass, Vector3.Zero, Vector3.Zero, default,
                kind.LinearDamping, kind.AngularDamping, 1f, kind.Friction, kind.Restitution,
                uint.MaxValue, uint.MaxValue, true, false, true);
            DynamicsBody body = engine.Dynamics.CreateCuboidBody(new DynamicsCreateCuboidBodyRequest(world,
                new DynamicsCuboidBodyConfig(rest, half, properties)));
            PhysicsProp prop = new(engine, this, entity++, objectId++, visual, body, half, rest);
            props.Add(prop);
            byKey[prop.Entity] = prop;
        }
        bodyHandles = props.Select(p => p.Body).ToArray();
    }

    internal int Count => props.Count;
    internal IReadOnlyList<PhysicsProp> All => props;
    internal RangePhysics Tuning => definition;
    internal RangeMessages Messages => messages;

    /// <summary>Appends every prop whose live oriented-cuboid AABB lies within <paramref name="reach"/> of <paramref name="at"/>.</summary>
    internal void AppendBreakables(Vector3 at, float reach, List<Breakable> into)
    {
        for (int i = 0; i < props.Count; i++)
        {
            Breakable box = props[i].AsBreakable();
            if (Vector3.Distance(at, Vector3.Clamp(at, box.Min, box.Max)) <= reach)
                into.Add(box);
        }
    }

    internal PhysicsProp? Find(ulong key) => byKey.GetValueOrDefault(key);

    /// <summary>Advances the Engine rigid-body world by admitted world seconds and refreshes every prop's live pose.</summary>
    internal void Step(float seconds)
    {
        if (props.Count == 0 || seconds <= 0) return;
        DynamicsStepAndReadResult result = engine.Dynamics.StepAndRead(
            new DynamicsStepAndReadRequest(world, seconds, 1, ReadOnlyMemory<DynamicsAction>.Empty, bodyHandles));
        ReadOnlySpan<DynamicsBodyFact> facts = result.Bodies.Span;
        for (int i = 0; i < props.Count && i < facts.Length; i++)
            props[i].Sync(facts[i].Readout);
    }

    /// <summary>Snaps every physics prop cleanly back to its authored rest pose with zero velocity.</summary>
    internal int Reset()
    {
        foreach (PhysicsProp prop in props) prop.Reset();
        return props.Count;
    }

    internal IEnumerable<AppearanceFact> Facts() => props.Select(p => p.Fact());

    internal IEnumerable<string> Describe() => props.Select(p => FormattableString.Invariant(
        $"{p.Entity} {p.Kind.Id} at {p.Position.X:0.00},{p.Position.Y:0.00},{p.Position.Z:0.00} speed {p.Speed:0.00} m/s"));

    public void Dispose()
    {
        foreach (PhysicsProp prop in props) prop.Body.Dispose();
        world.Dispose();
        foreach (Appearance appearance in fallbacks) appearance.Dispose();
    }

    private PropVisual BuildVisual(ConvertedArt art, PhysicsPropKind kind)
    {
        Vector3 size = Authored.Vector(kind.Size);
        if (art.Model(kind.Glb) is { } mesh)
        {
            Quaternion fitRot = HeldFrames.Turn(Authored.Vector(kind.Rotation));
            Quaternion invRot = Quaternion.Inverse(fitRot);
            Vector3 localSize = Vector3.Abs(Vector3.Transform(new Vector3(size.X, 0, 0), invRot))
                + Vector3.Abs(Vector3.Transform(new Vector3(0, size.Y, 0), invRot))
                + Vector3.Abs(Vector3.Transform(new Vector3(0, 0, size.Z), invRot));
            Vector3 rawExtent = Vector3.Max(mesh.BoundsMax - mesh.BoundsMin, new Vector3(1e-4f));
            Vector3 rawCentre = (mesh.BoundsMin + mesh.BoundsMax) / 2;
            Vector3 scale = localSize / rawExtent;
            Vector3 localOffset = -Vector3.Transform(rawCentre * scale, fitRot);
            return new PropVisual(kind, mesh.Appearance, fitRot, localOffset, scale);
        }
        Appearance box = engine.Graphics.CreatePrimitive(new PrimitiveAppearanceRequest(PrimitiveGeometry.Cube, false, Authored.Color(kind.FallbackColor)));
        fallbacks.Add(box);
        return new PropVisual(kind, box, Quaternion.Identity, Vector3.Zero, size);
    }
}

internal sealed record PropVisual(PhysicsPropKind Kind, Appearance Appearance, Quaternion MeshRotation, Vector3 LocalOffset, Vector3 MeshScale);

/// <summary>
/// One dynamic rigid-body prop that weapons can strike: exposes a live <see cref="Breakable"/> AABB around its rotated
/// cuboid, absorbs hits without dying, and applies realistic world-point impulses into Engine Dynamics.
/// </summary>
internal sealed class PhysicsProp
{
    private readonly IEngineContext engine;
    private readonly PhysicsProps owner;
    private readonly ulong objectId;
    private readonly PropVisual visual;
    private readonly Vector3 half;
    private Transform pose;
    private Vector3 linearVelocity;
    private Vector3 angularVelocity;

    internal PhysicsProp(IEngineContext engine, PhysicsProps owner, ulong entity, ulong objectId, PropVisual visual,
        DynamicsBody body, Vector3 half, Transform rest)
    {
        this.engine = engine;
        this.owner = owner;
        Entity = entity;
        this.objectId = objectId;
        this.visual = visual;
        Body = body;
        this.half = half;
        Rest = rest;
        pose = rest;
    }

    internal PhysicsPropKind Kind => visual.Kind;
    internal string Name => Kind.Name;
    internal DynamicsBody Body { get; }
    internal Transform Rest { get; }
    internal ulong Entity { get; }
    internal Vector3 Position => pose.Translation;
    internal float Speed => linearVelocity.Length();
    internal Vector3 AngularVelocity => angularVelocity;

    /// <summary>Live oriented-cuboid AABB envelope for <see cref="Strikes"/> and <see cref="Blasts"/>.</summary>
    internal Breakable AsBreakable()
    {
        Matrix4x4 rot = Matrix4x4.CreateFromQuaternion(pose.Rotation);
        Vector3 ex = new(
            MathF.Abs(rot.M11) * half.X + MathF.Abs(rot.M21) * half.Y + MathF.Abs(rot.M31) * half.Z,
            MathF.Abs(rot.M12) * half.X + MathF.Abs(rot.M22) * half.Y + MathF.Abs(rot.M32) * half.Z,
            MathF.Abs(rot.M13) * half.X + MathF.Abs(rot.M23) * half.Y + MathF.Abs(rot.M33) * half.Z);
        return new Breakable(Entity, pose.Translation - ex, pose.Translation + ex);
    }

    internal void Sync(DynamicsReadout readout)
    {
        pose = readout.Transform;
        linearVelocity = readout.LinearVelocity;
        angularVelocity = readout.AngularVelocity;
    }

    internal void Reset()
    {
        engine.Dynamics.Reset(new DynamicsResetRequest(Body, Rest, Vector3.Zero, Vector3.Zero, false));
        pose = Rest;
        linearVelocity = Vector3.Zero;
        angularVelocity = Vector3.Zero;
    }

    /// <summary>Applies a world-point impulse from a melee cleave, firearm shot or bolt at the contact location.</summary>
    internal string ApplyStrike(ActionDefinition action, Vector3 attackerOrigin, Vector3 hitPoint, Vector3 strikeDirection)
    {
        RangePhysics tuning = owner.Tuning;
        float baseImpulse = action.Delivery.Kind switch
        {
            DeliveryKind.Melee => tuning.MeleeImpulse,
            DeliveryKind.Hitscan => tuning.HitscanImpulse,
            DeliveryKind.Projectile => tuning.ProjectileImpulse,
            _ => tuning.MeleeImpulse,
        };
        float rawDamage = action.Damage.Sum(d => d.Amount);
        float massFactor = MathF.Sqrt(MathF.Max(1f, Kind.Mass) / 8f);
        float magnitude = (baseImpulse + rawDamage * tuning.DamageImpulseScale) * massFactor;

        Vector3 away = pose.Translation - attackerOrigin;
        away = away.LengthSquared() > 1e-4f ? Vector3.Normalize(away) : -Vector3.UnitZ;
        Vector3 strike = strikeDirection.LengthSquared() > 1e-4f ? Vector3.Normalize(strikeDirection) : away;
        Vector3 pushDir = Vector3.Dot(strike, away) < 0.35f ? Vector3.Normalize(away + strike * 0.45f) : strike;
        float lift = action.Delivery.Kind == DeliveryKind.Hitscan ? tuning.UpwardLift * 0.55f : tuning.UpwardLift;
        Vector3 dir = Vector3.Normalize(new Vector3(pushDir.X, MathF.Max(pushDir.Y, 0) + lift, pushDir.Z));

        ApplyPointImpulse(hitPoint, dir * magnitude);
        return Template.Fill(owner.Messages.StruckProp, ("prop", Name));
    }

    /// <summary>Applies a radial impulse from a <see cref="Blasts"/> area detonation scaled by <paramref name="share"/>.</summary>
    internal string ApplyBlast(ActionDefinition action, Vector3 blastCenter, float share)
    {
        RangePhysics tuning = owner.Tuning;
        float rawDamage = action.Damage.Sum(d => d.Amount);
        float massFactor = MathF.Sqrt(MathF.Max(1f, Kind.Mass) / 8f);
        float magnitude = (tuning.AreaImpulse + rawDamage * tuning.DamageImpulseScale) * massFactor * Math.Clamp(share, 0.1f, 1f);

        Vector3 radial = pose.Translation - blastCenter;
        Vector3 pushDir = radial.LengthSquared() > 1e-4f ? Vector3.Normalize(radial) : Vector3.UnitY;
        Vector3 dir = Vector3.Normalize(new Vector3(pushDir.X, MathF.Max(pushDir.Y, 0) + tuning.UpwardLift, pushDir.Z));

        ApplyPointImpulse(Vector3.Clamp(blastCenter, AsBreakable().Min, AsBreakable().Max), dir * magnitude);
        return Template.Fill(owner.Messages.StruckProp, ("prop", Name));
    }

    private void ApplyPointImpulse(Vector3 hitPoint, Vector3 impulse)
    {
        Vector3 localHit = Vector3.Transform(hitPoint - pose.Translation, Quaternion.Inverse(pose.Rotation));
        localHit = Vector3.Clamp(localHit, -half, half);
        Vector3 worldPoint = pose.Translation + Vector3.Transform(localHit, pose.Rotation);
        engine.Dynamics.ApplyPointImpulse(new DynamicsPointImpulseRequest(Body, Point: worldPoint, Impulse: impulse));
    }

    internal AppearanceFact Fact()
    {
        Vector3 worldPos = pose.Translation + Vector3.Transform(visual.LocalOffset, pose.Rotation);
        Quaternion worldRot = Quaternion.Normalize(pose.Rotation * visual.MeshRotation);
        return new AppearanceFact(objectId, false, 0, new Transform(worldPos, worldRot, visual.MeshScale),
            visual.Appearance, true, RenderLayer.Scene);
    }
}
