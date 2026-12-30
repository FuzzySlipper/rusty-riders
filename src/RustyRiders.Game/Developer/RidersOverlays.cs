using System.Numerics;
using RustyRiders.Game.Held;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Levels.Kit;
using RustyWorlds.Developing;

namespace RustyRiders.Game.Developer;

/// <summary>
/// Custom <see cref="IOverlay"/> hosting Rift Riders' room-plan overlay (<see cref="PlanOverlay"/>) on the shared
/// <see cref="Overlays"/> registry: toggling <c>plan</c> shows or hides the coloured floor slabs and draws room
/// outlines, room labels (tags, kit family, height) and doorway directions.
/// </summary>
internal sealed class PlanDebugOverlay(LevelScene level) : IOverlay
{
    internal const string OverlayName = "plan";
    private const float LabelHeight = 1.6f;
    private const float DoorArrowMetres = 1.5f;
    private const float ReachMetres = 80f;

    public string Name => OverlayName;
    public string Shows => "The level's room plan: coloured floor areas, room outlines, doorways and room families.";

    public void Draw(Drawing on)
    {
        level.ShowPlan = true;
        RoomPlan plan = level.Plan;
        float lift = plan.Rules.Overlay.Lift + 0.04f;
        on.Note(plan.Summary, Ink.Asked);

        for (int i = 0; i < plan.Rooms.Count; i++)
        {
            PlanRoom room = plan.Rooms[i];
            Vector3 c00 = OpenGround.Gltf(new Vector2(room.Min.X, room.Min.Y), lift);
            Vector3 c10 = OpenGround.Gltf(new Vector2(room.Max.X, room.Min.Y), lift);
            Vector3 c11 = OpenGround.Gltf(new Vector2(room.Max.X, room.Max.Y), lift);
            Vector3 c01 = OpenGround.Gltf(new Vector2(room.Min.X, room.Max.Y), lift);
            Vector3 centre = (c00 + c11) * 0.5f;
            if (!on.IsNear(centre, ReachMetres)) continue;

            on.Line(c00, c10, Ink.Room);
            on.Line(c10, c11, Ink.Room);
            on.Line(c11, c01, Ink.Room);
            on.Line(c01, c00, Ink.Room);

            string tags = room.Tags.Length > 0 ? $" [{string.Join(", ", room.Tags)}]" : "";
            string family = room.Family is { } f ? $" · {f.Id}" : "";
            on.Words(centre + Vector3.UnitY * LabelHeight,
                FormattableString.Invariant($"room {room.Node}{tags}{family} ({room.Cells}c, h {room.Height:0.#}m)"),
                Ink.Room);
        }

        for (int i = 0; i < plan.Doorways.Count; i++)
        {
            PlanDoorway door = plan.Doorways[i];
            Vector3 centre = OpenGround.Gltf(door.Centre, lift + 0.05f);
            if (!on.IsNear(centre, ReachMetres)) continue;
            Vector3 into = OpenGround.Gltf(door.Centre + door.IntoRoom * DoorArrowMetres, lift + 0.05f);
            on.Mark(centre, 0.25f, Ink.Coming);
            on.Line(centre, into, Ink.Coming);
        }
    }

    public void Off() => level.ShowPlan = false;
}

/// <summary>
/// Custom <see cref="IOverlay"/> exposing <see cref="HeldView"/>'s <c>held.landmarks</c> grip-measurement set through
/// the shared <see cref="Overlays"/> registry. <see cref="HeldView.Reach"/> owns publishing the set's landmark pairs;
/// <see cref="Overlays"/> toggles Engine visibility via <c>ShowOverlaySet</c> without overwriting those pairs.
/// </summary>
internal sealed class HeldLandmarksOverlay : IOverlay
{
    public string Name => HeldView.LandmarkSet;
    public string Shows => "Held-weapon grip landmarks measured on the drawn hands.";

    public void Draw(Drawing on) { }
}
