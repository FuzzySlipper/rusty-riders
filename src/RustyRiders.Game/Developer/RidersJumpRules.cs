using System.Numerics;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Range;
using RustyRiders.Game.Run;
using RustyWorlds.Between;
using RustyWorlds.Developing;
using RustyWorlds.Flying;
using RustyWorlds.Playing;
using RustyWorlds.Walking;
using PlayerWalker = RustyRiders.Game.Player.Walker;

namespace RustyRiders.Game.Developer;

/// <summary>
/// Rift Riders' <see cref="IJumpRules"/> for <see cref="Jumps"/> and <see cref="JumpDebugModule"/>: names the entry
/// portal, arrival point, rifts, supply caches, ground pickups, range console buttons, and (via <see cref="Inspector"/>)
/// every live enemy and training dummy in the active scene.
/// </summary>
internal sealed class RidersJumpRules(
    Scenes scenes,
    PlayerWalker walker,
    Play play,
    Func<Inspector?> inspector,
    Action publish) : IJumpRules
{
    private const float ProbeDepth = 100f;
    private static readonly BodySize PortalBody = new(1.0f, 2.5f);
    private static readonly BodySize PointBody = new(0.5f, 2.0f);

    public (Vector3 Feet, float Yaw, BodySize Body) Player =>
        (walker.Feet, walker.LookState.YawRadians, walker.BodySize);

    public Inspector? People => inspector();

    public string PlaceAt(Vector3 feet) => play.Actors?.Place ?? "";

    public void About(List<Thing> things)
    {
        if (scenes.Level is { } level)
        {
            things.Add(new Thing("arrival", ThingKind.Place, level.Points.Arrival, PointBody) { Name = "arrival" });
            things.Add(new Thing("entry", ThingKind.Place, level.Points.Entry, PortalBody) { Name = "entry" });
            foreach (RiftPoint rift in level.Points.Rifts)
            {
                string name = rift.Destination is { } dest ? $"rift-{rift.Index}-{dest.Tileset}" : $"rift-{rift.Index}-return";
                things.Add(new Thing($"rift-{rift.Index}", ThingKind.Place, rift.Feet, PortalBody) { Name = name });
            }
            play.Pickups.ListThings(things);
        }
        else if (scenes.Range is { } range)
        {
            range.ListThings(things);
        }
    }

    public Landing Under(Vector3 eyes, BodySize body) =>
        Landing.Under(walker.Ground, body, eyes, ProbeDepth, walker.MaxSlopeRadians);

    public bool Clear(Vector3 from, Vector3 to) =>
        !walker.Barriers.Stops(Reaching.Hand, from, to);

    public string? Stand(Vector3 feet, float yaw)
    {
        if (scenes.Building) return "A level is still building.";
        walker.Place(feet, float.RadiansToDegrees(yaw), 0f, onFloor: true);
        publish();
        return null;
    }
}
