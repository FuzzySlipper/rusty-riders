using System.Numerics;
using System.Text.Json.Serialization;
using Rusty.Engine;
using RustyRiders.Game.Content;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Levels;

namespace RustyRiders.Game.Range;

/// <summary>What pressing a range console button with E does.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RangeButtonAction>))]
internal enum RangeButtonAction { RespawnEnemies, ResetProps, Armory }

/// <summary>
/// Authored combat test range definition (content/range/range.json): enclosed courtyard bounds and colours,
/// interactive console buttons, passive wandering target spawns, and Dynamics-backed hittable clutter props.
/// </summary>
internal sealed record RangeDefinition(string ArtRoot, RangeArena Arena, float[] Spawn, float SpawnYawDegrees,
    AtmosphereDefinition Atmosphere, float ButtonReach, RangeButtonDefinition[] Buttons, RangeTargets Targets,
    RangePhysics Physics, RangeMessages Messages)
{
    internal const string Path = "range/range.json";

    internal static RangeDefinition Load(IEngineContext engine)
    {
        RangeDefinition loaded = Authored.Read(engine, Path, RangeJson.Default.RangeDefinition);
        loaded.Validate();
        return loaded;
    }

    internal WanderArea ToWanderArea() => new(
        new Vector2(Targets.WanderMin[0], Targets.WanderMin[1]),
        new Vector2(Targets.WanderMax[0], Targets.WanderMax[1]),
        Targets.PauseMinSeconds, Targets.PauseMaxSeconds, Targets.MoveScale,
        Targets.Spawns.Select(s => (s.Kind, Authored.Vector(s.Position))).ToArray());

    private void Validate()
    {
        Authored.Require(!string.IsNullOrWhiteSpace(ArtRoot), Path, "artRoot", "must not be empty.");
        Authored.Positive(Path, "arena.width", Arena.Width);
        Authored.Positive(Path, "arena.depth", Arena.Depth);
        Authored.Positive(Path, "arena.wallHeight", Arena.WallHeight);
        Authored.Colour(Path, "arena.floorColor", Arena.FloorColor);
        Authored.Colour(Path, "arena.wallColor", Arena.WallColor);
        Authored.Colour(Path, "arena.trimColor", Arena.TrimColor);
        Authored.Colour(Path, "arena.laneColor", Arena.LaneColor);
        Authored.Colour(Path, "arena.backgroundColor", Arena.BackgroundColor);
        Authored.Point(Path, "spawn", Spawn);
        Authored.Finite(Path, "spawnYawDegrees", SpawnYawDegrees);
        Atmosphere.Validate(Path, "atmosphere");
        Authored.Positive(Path, "buttonReach", ButtonReach);
        Authored.Require(Buttons.Length > 0, Path, "buttons", "must place at least one button.");
        for (int i = 0; i < Buttons.Length; i++)
        {
            RangeButtonDefinition b = Buttons[i];
            Authored.Require(!string.IsNullOrWhiteSpace(b.Id), Path, $"buttons[{i}].id", "must not be empty.");
            Authored.Point(Path, $"buttons[{i}].position", b.Position);
            Authored.Colour(Path, $"buttons[{i}].color", b.Color);
            Template.Plain(Path, ($"buttons[{i}].prompt", b.Prompt));
            Authored.Require(!string.IsNullOrWhiteSpace(b.Notice), Path, $"buttons[{i}].notice", "must not be empty.");
        }
        Authored.Require(Targets.WanderMin.Length == 2 && Targets.WanderMax.Length == 2, Path, "targets", "wanderMin and wanderMax must be [x, z].");
        Authored.Require(Targets.WanderMin[0] < Targets.WanderMax[0] && Targets.WanderMin[1] < Targets.WanderMax[1], Path, "targets", "wanderMin must lie below wanderMax.");
        Authored.AtLeast(Path, "targets.pauseMinSeconds", Targets.PauseMinSeconds, 0);
        Authored.AtLeast(Path, "targets.pauseMaxSeconds", Targets.PauseMaxSeconds, Targets.PauseMinSeconds);
        Authored.Within(Path, "targets.moveScale", Targets.MoveScale, 0.05f, 2f);
        for (int i = 0; i < Targets.Spawns.Length; i++)
        {
            Authored.Require(!string.IsNullOrWhiteSpace(Targets.Spawns[i].Kind), Path, $"targets.spawns[{i}].kind", "must not be empty.");
            Authored.Point(Path, $"targets.spawns[{i}].position", Targets.Spawns[i].Position);
        }
        Authored.Require(Physics.Gravity < 0, Path, "physics.gravity", "must pull downward.");
        Authored.Positive(Path, "physics.meleeImpulse", Physics.MeleeImpulse);
        Authored.Positive(Path, "physics.hitscanImpulse", Physics.HitscanImpulse);
        Authored.Positive(Path, "physics.projectileImpulse", Physics.ProjectileImpulse);
        Authored.Positive(Path, "physics.areaImpulse", Physics.AreaImpulse);
        Authored.AtLeast(Path, "physics.damageImpulseScale", Physics.DamageImpulseScale, 0);
        Authored.Within(Path, "physics.upwardLift", Physics.UpwardLift, 0, 1);
        HashSet<string> kindIds = [];
        for (int i = 0; i < Physics.Kinds.Length; i++)
        {
            PhysicsPropKind k = Physics.Kinds[i];
            Authored.Require(kindIds.Add(k.Id), Path, $"physics.kinds[{i}].id", $"duplicate kind '{k.Id}'.");
            Template.Plain(Path, ($"physics.kinds[{i}].name", k.Name));
            Authored.Point(Path, $"physics.kinds[{i}].size", k.Size);
            Authored.Point(Path, $"physics.kinds[{i}].rotation", k.Rotation);
            Authored.Positive(Path, $"physics.kinds[{i}].mass", k.Mass);
            Authored.AtLeast(Path, $"physics.kinds[{i}].friction", k.Friction, 0);
            Authored.Within(Path, $"physics.kinds[{i}].restitution", k.Restitution, 0, 1);
            Authored.AtLeast(Path, $"physics.kinds[{i}].linearDamping", k.LinearDamping, 0);
            Authored.AtLeast(Path, $"physics.kinds[{i}].angularDamping", k.AngularDamping, 0);
            Authored.Colour(Path, $"physics.kinds[{i}].fallbackColor", k.FallbackColor);
        }
        for (int i = 0; i < Physics.Placements.Length; i++)
        {
            PhysicsPropPlacement p = Physics.Placements[i];
            Authored.Require(kindIds.Contains(p.Kind), Path, $"physics.placements[{i}].kind", $"unknown kind '{p.Kind}'.");
            Authored.Point(Path, $"physics.placements[{i}].position", p.Position);
            Authored.Finite(Path, $"physics.placements[{i}].yawDegrees", p.YawDegrees);
        }
        Template.Check(Path, "messages.status", Messages.Status, "targets", "props");
        Template.Check(Path, "messages.struckProp", Messages.StruckProp, "prop");
        Template.Plain(Path, ("messages.targetBay", Messages.TargetBay), ("messages.clutterBay", Messages.ClutterBay), ("messages.consoleDeck", Messages.ConsoleDeck));
    }
}

internal sealed record RangeArena(float Width, float Depth, float WallHeight, float[] FloorColor, float[] WallColor,
    float[] TrimColor, float[] LaneColor, float[] BackgroundColor);

internal sealed record RangeButtonDefinition(string Id, RangeButtonAction Action, float[] Position, float[] Color,
    string Prompt, string Notice);

internal sealed record RangeTargets(float[] WanderMin, float[] WanderMax, float PauseMinSeconds, float PauseMaxSeconds,
    float MoveScale, RangeTargetSpawn[] Spawns);

internal sealed record RangeTargetSpawn(string Kind, float[] Position);

internal sealed record RangePhysics(float Gravity, float MeleeImpulse, float HitscanImpulse, float ProjectileImpulse,
    float AreaImpulse, float DamageImpulseScale, float UpwardLift, PhysicsPropKind[] Kinds, PhysicsPropPlacement[] Placements);

internal sealed record PhysicsPropKind(string Id, string Name, string Glb, float[] Size, float[] Rotation, float Mass,
    float Friction, float Restitution, float LinearDamping, float AngularDamping, float[] FallbackColor);

internal sealed record PhysicsPropPlacement(string Kind, float[] Position, float YawDegrees);

internal sealed record RangeMessages(string Status, string TargetBay, string ClutterBay, string ConsoleDeck, string StruckProp);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(RangeDefinition))]
internal sealed partial class RangeJson : JsonSerializerContext;
