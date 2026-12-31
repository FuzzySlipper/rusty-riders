using System.Numerics;
using Rusty.Engine;
using RustyRiders.Game.Art;
using RustyRiders.Game.Content;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyWorlds.Playing;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Range;

/// <summary>
/// A self-contained combat &amp; animation testing arena: enclosed stone courtyard with perimeter walls, clear range
/// lane markings, three interactive E-to-use console buttons (respawn wandering targets, reset physics clutter, equip
/// full armory), and Engine Dynamics-backed clutter props that respond to weapon impacts.
/// </summary>
internal sealed class RangeScene : IWalkScene
{
    private const int CollisionChunkSize = 16;
    private const double CollisionVoxelSize = 0.5;
    private const ulong StaticObjectId = 1;
    private const ulong StaticCollisionAsset = 1;
    private const ulong FirstDecorObjectId = 200;
    private const ulong FirstButtonObjectId = 400;
    private const float FloorThickness = 0.25f;
    private const float WallThickness = 0.6f;
    private const float PedestalHeight = 1.05f;
    private const float ButtonPressDuration = 0.28f;

    private readonly IEngineContext engine;
    private readonly ConvertedArt art;
    private readonly List<Appearance> appearances = [];
    private readonly List<AppearanceFact> staticFacts = [];
    private readonly List<RangeButton> buttons = [];
    private readonly Appearance pedestalLook;
    private int targetCount;

    internal RangeScene(IEngineContext engine, RangeDefinition definition, MechanicsDefinition mechanics)
    {
        this.engine = engine;
        Definition = definition;
        art = new ConvertedArt(engine, definition.ArtRoot);
        Session = engine.Spatial.CreateSession(new SpatialSessionConfig(CollisionVoxelSize, CollisionChunkSize, VoxelSurfaceMode.GreedyCubes));

        BuildCourtyard(definition.Arena);
        pedestalLook = Primitive(definition.Arena.TrimColor);
        foreach (RangeButtonDefinition btn in definition.Buttons)
            buttons.Add(new RangeButton(btn, Primitive(btn.Color)));

        AdmitCourtyardCollision(definition.Arena);
        Props = new PhysicsProps(engine, Session, art, definition.Physics, definition.Messages);
        engine.CameraView.SetBackgroundColor(new SetBackgroundColorRequest(Authored.Color(definition.Arena.BackgroundColor)));
    }

    internal RangeDefinition Definition { get; }
    internal AtmosphereDefinition Atmosphere => Definition.Atmosphere;
    internal PhysicsProps Props { get; }
    internal IReadOnlyList<(RangeButtonDefinition Definition, Vector3 Position)> Buttons => [.. buttons.Select(b => (b.Definition, b.Position))];
    public SpatialSession Session { get; }
    public Vector3 SpawnFeet => Authored.Vector(Definition.Spawn);
    public float SpawnYawDegrees => Definition.SpawnYawDegrees;
    public IReadOnlyList<string> Problems => art.Problems;

    public string Status => Template.Fill(Definition.Messages.Status, ("targets", targetCount), ("props", Props.Count));

    public string Describe(Vector3 position)
    {
        if (position.Z >= 6.5f) return Definition.Messages.ConsoleDeck;
        if (position.Z >= 0.5f) return Definition.Messages.ClutterBay;
        return Definition.Messages.TargetBay;
    }

    /// <summary>Updates the live target count shown in the scene status header.</summary>
    internal void SetTargetCount(int count) => targetCount = count;

    /// <summary>Advances the range's rigid-body physics props and tactile button animations on world time.</summary>
    internal void Step(float seconds)
    {
        Props.Step(seconds);
        foreach (RangeButton button in buttons)
            button.PressLeft = MathF.Max(0, button.PressLeft - seconds);
    }

    public void Animate(double worldSeconds) { }

    /// <summary>HUD prompt for the range console button the player is standing near and facing, or empty.</summary>
    internal string Prompt(Vector3 feet, Vector3 eye, Vector3 forward) =>
        FocusedButton(feet, eye, forward)?.Definition.Prompt ?? "";

    /// <summary>Presses the focused console button within reach; returns its definition if pressed.</summary>
    internal RangeButtonDefinition? UseButton(Vector3 feet, Vector3 eye, Vector3 forward)
    {
        if (FocusedButton(feet, eye, forward) is not { } button) return null;
        button.PressLeft = ButtonPressDuration;
        return button.Definition;
    }

    /// <summary>Triggers the physical button depression animation for a console button activated via <see cref="RustyWorlds.Handling.Things"/>.</summary>
    internal void PressButtonVisual(string buttonId)
    {
        foreach (RangeButton button in buttons)
            if (button.Definition.Id == buttonId)
            {
                button.PressLeft = ButtonPressDuration;
                break;
            }
    }

    public IEnumerable<AppearanceFact> Facts
    {
        get
        {
            foreach (AppearanceFact f in staticFacts) yield return f;
            ulong id = FirstButtonObjectId;
            foreach (RangeButton button in buttons)
            {
                Vector3 at = button.Position;
                // Console pedestal base
                yield return new AppearanceFact(id++, false, 0,
                    new Transform(at + Vector3.UnitY * (PedestalHeight / 2), Quaternion.Identity, new Vector3(0.56f, PedestalHeight, 0.56f)),
                    pedestalLook, true, RenderLayer.Scene);
                // Tactile glowing push-button cap on top (depresses slightly when pressed)
                float dip = button.PressLeft > 0 ? 0.055f : 0f;
                yield return new AppearanceFact(id++, false, 0,
                    new Transform(at + Vector3.UnitY * (PedestalHeight + 0.08f - dip), Quaternion.Identity, new Vector3(0.32f, 0.16f, 0.32f)),
                    button.CapLook, true, RenderLayer.Scene);
            }
            foreach (AppearanceFact prop in Props.Facts()) yield return prop;
        }
    }

    /// <summary>Adds every range console button to <paramref name="things"/> for <see cref="RustyWorlds.Developing.Jumps"/>.</summary>
    internal void ListThings(List<Thing> things)
    {
        BodySize pedestal = new(0.35f, PedestalHeight + 0.2f);
        foreach (RangeButton button in buttons)
            things.Add(new Thing(button.Definition.Id, ThingKind.Something, button.Position, pedestal) { Name = button.Definition.Id });
    }

    public void Dispose()
    {
        engine.Graphics.PublishSnapshot([]);
        Props.Dispose();
        art.Dispose();
        foreach (Appearance appearance in appearances) appearance.Dispose();
        Session.Dispose();
    }

    // Selects the button within reach best aligned with where the player is looking.
    private RangeButton? FocusedButton(Vector3 feet, Vector3 eye, Vector3 forward)
    {
        RangeButton? best = null;
        float bestScore = float.MinValue;
        Vector3 flatFwd = new(forward.X, 0, forward.Z);
        if (flatFwd.LengthSquared() > 1e-4f) flatFwd = Vector3.Normalize(flatFwd);
        foreach (RangeButton button in buttons)
        {
            float dist = Vector2.Distance(new Vector2(button.Position.X, button.Position.Z), new Vector2(feet.X, feet.Z));
            if (dist > Definition.ButtonReach) continue;
            Vector3 cap = button.Position + Vector3.UnitY * (PedestalHeight + 0.08f);
            Vector3 toCap = cap - eye;
            float aimDot = toCap.LengthSquared() > 1e-4f ? Vector3.Dot(Vector3.Normalize(toCap), forward) : 1f;
            Vector3 flatTo = new(button.Position.X - feet.X, 0, button.Position.Z - feet.Z);
            float flatDot = flatTo.LengthSquared() > 1e-4f ? Vector3.Dot(Vector3.Normalize(flatTo), flatFwd) : 1f;
            if (MathF.Max(aimDot, flatDot) < 0.25f) continue;
            float score = aimDot * 2f - dist * 0.25f;
            if (score > bestScore) { bestScore = score; best = button; }
        }
        return best;
    }

    private void BuildCourtyard(RangeArena arena)
    {
        Appearance floor = Primitive(arena.FloorColor);
        Appearance wall = Primitive(arena.WallColor);
        Appearance trim = Primitive(arena.TrimColor);
        Appearance lane = Primitive(arena.LaneColor);
        float hw = arena.Width / 2, hd = arena.Depth / 2, wh = arena.WallHeight;
        ulong id = FirstDecorObjectId;

        // Floor slab
        staticFacts.Add(new AppearanceFact(id++, false, 0,
            new Transform(new Vector3(0, -FloorThickness / 2, 0), Quaternion.Identity, new Vector3(arena.Width, FloorThickness, arena.Depth)),
            floor, true, RenderLayer.Scene));

        // 4 perimeter walls (north -Z, south +Z, west -X, east +X)
        staticFacts.Add(new AppearanceFact(id++, false, 0,
            new Transform(new Vector3(0, wh / 2, -hd - WallThickness / 2), Quaternion.Identity, new Vector3(arena.Width + WallThickness * 2, wh, WallThickness)),
            wall, true, RenderLayer.Scene));
        staticFacts.Add(new AppearanceFact(id++, false, 0,
            new Transform(new Vector3(0, wh / 2, hd + WallThickness / 2), Quaternion.Identity, new Vector3(arena.Width + WallThickness * 2, wh, WallThickness)),
            wall, true, RenderLayer.Scene));
        staticFacts.Add(new AppearanceFact(id++, false, 0,
            new Transform(new Vector3(-hw - WallThickness / 2, wh / 2, 0), Quaternion.Identity, new Vector3(WallThickness, wh, arena.Depth)),
            wall, true, RenderLayer.Scene));
        staticFacts.Add(new AppearanceFact(id++, false, 0,
            new Transform(new Vector3(hw + WallThickness / 2, wh / 2, 0), Quaternion.Identity, new Vector3(WallThickness, wh, arena.Depth)),
            wall, true, RenderLayer.Scene));

        // Range distance marker stripes flush on the floor (5m, 10m, 15m, 20m forward of console line)
        foreach (float z in new[] { 6.5f, 0.5f, -5.5f, -11.5f })
            staticFacts.Add(new AppearanceFact(id++, false, 0,
                new Transform(new Vector3(0, 0.008f, z), Quaternion.Identity, new Vector3(arena.Width - 1.5f, 0.016f, 0.14f)),
                lane, true, RenderLayer.Scene));

        // Subtle longitudinal lane guide rails
        foreach (float x in new[] { -6f, 6f })
            staticFacts.Add(new AppearanceFact(id++, false, 0,
                new Transform(new Vector3(x, 0.006f, -4.5f), Quaternion.Identity, new Vector3(0.12f, 0.012f, 22f)),
                trim, true, RenderLayer.Scene));
    }

    private void AdmitCourtyardCollision(RangeArena arena)
    {
        float hw = arena.Width / 2, hd = arena.Depth / 2, wh = arena.WallHeight;
        List<Vector3> verts = [];
        List<Triangle> tris = [];

        // Quad wound clockwise when viewed from outside -> normal faces inward toward the courtyard.
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            uint i = (uint)verts.Count;
            verts.Add(a); verts.Add(b); verts.Add(c); verts.Add(d);
            tris.Add(new Triangle(i, i + 2, i + 1));
            tris.Add(new Triangle(i, i + 3, i + 2));
        }

        // Floor (normal +Y)
        Quad(new(-hw, 0, -hd), new(hw, 0, -hd), new(hw, 0, hd), new(-hw, 0, hd));
        // North wall z = -hd (normal +Z)
        Quad(new(-hw, 0, -hd), new(-hw, wh, -hd), new(hw, wh, -hd), new(hw, 0, -hd));
        // South wall z = +hd (normal -Z)
        Quad(new(hw, 0, hd), new(hw, wh, hd), new(-hw, wh, hd), new(-hw, 0, hd));
        // West wall x = -hw (normal +X)
        Quad(new(-hw, 0, hd), new(-hw, wh, hd), new(-hw, wh, -hd), new(-hw, 0, -hd));
        // East wall x = +hw (normal -X)
        Quad(new(hw, 0, -hd), new(hw, wh, -hd), new(hw, wh, hd), new(hw, 0, hd));

        engine.Spatial.ReplaceCollision(new CollisionReplaceRequest(Session,
            new[] { new StaticMeshAsset(StaticCollisionAsset, 0, (uint)verts.Count, 0, (uint)tris.Count) },
            verts.ToArray(), tris.ToArray(),
            new[] { new StaticMeshInstance(StaticObjectId, StaticCollisionAsset, new Transform(Vector3.Zero, Quaternion.Identity, Vector3.One)) }));
    }

    private Appearance Primitive(float[] rgb)
    {
        Appearance made = engine.Graphics.CreatePrimitive(new PrimitiveAppearanceRequest(PrimitiveGeometry.Cube, false, Authored.Color(rgb)));
        appearances.Add(made);
        return made;
    }

    private sealed class RangeButton(RangeButtonDefinition definition, Appearance capLook)
    {
        internal RangeButtonDefinition Definition { get; } = definition;
        internal Appearance CapLook { get; } = capLook;
        internal Vector3 Position { get; } = Authored.Vector(definition.Position);
        internal float PressLeft { get; set; }
    }
}
