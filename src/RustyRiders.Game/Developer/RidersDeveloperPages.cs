using System.Globalization;
using RustyRiders.Game.Held;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Player;
using RustyRiders.Game.Run;
using RustyWorlds.Developing;
using RustyWorlds.Time;

namespace RustyRiders.Game.Developer;

/// <summary>
/// C#-driven <see cref="DeveloperPage"/> tabs served through <see cref="MenuDebugModule"/>: Rift Riders' own pages
/// (<c>level</c>, <c>range</c>, <c>chase</c>) alongside <see cref="EveryGamesPages"/> (<c>time</c>, <c>overlays</c>,
/// <c>people</c>, <c>blows</c>, <c>follow</c>, <c>jump</c>, <c>slow</c>).
/// </summary>
internal sealed class RidersDeveloperPages(
    Scenes scenes,
    Walker walker,
    Play play,
    PlayTime playTime,
    RidersDeveloper developer)
{
    private static readonly string[] Builds = [LevelSettings.TilesBuild, LevelSettings.ShellsBuild, LevelSettings.SweepsBuild, LevelSettings.KitBuild, LevelSettings.VoxelsBuild];

    internal IEnumerable<DeveloperPage> All()
    {
        yield return LevelPage();
        yield return RangePage();
        yield return ChasePage();
        yield return EveryGamesPages.Time(developer.Pace, () => playTime, page =>
        {
            page.Under("Waiting world");
            string mode = developer.WaitingWorldOverride switch
            {
                true => "Always waits",
                false => "Always runs",
                null => "Auto (combat on foot)",
            };
            page.Choice("Waiting-world mode", mode,
            [
                ("Auto (combat on foot)", "riders.dev.time.waits auto"),
                ("Always waits", "riders.dev.time.waits on"),
                ("Always runs", "riders.dev.time.waits off"),
            ]);
            page.Says(playTime.Waits
                ? "World time currently waits for player movement, actions or T."
                : "World time currently runs continuously.");
        });
        yield return EveryGamesPages.OverlaysOf(developer.Overlays);
        yield return EveryGamesPages.People(() => developer.Inspector, jumps: true, views: true);
        yield return EveryGamesPages.Blows(() => play.Strikes?.Log);
        yield return EveryGamesPages.Follow(developer.Following);
        yield return EveryGamesPages.JumpingAbout(() => developer.Jumps, walker.FlyingView);
        yield return EveryGamesPages.Slow(developer.Timings);
    }

    private DeveloperPage LevelPage() => new("level", "Level", page =>
    {
        page.Says(scenes.Current.Status);
        if (scenes.LastBuild.Length > 0) page.Says($"Last background build: {scenes.LastBuild}");

        page.Under("Scenes");
        if (!scenes.ShowingLevel) page.Button("Return to level", "riders.dev.level.return");
        page.Button("Combat range", "riders.dev.range", "Enter the enclosed combat and physics test arena.",
            scenes.ShowingRange ? "Already in the combat range." : null);
        page.Button("Art gallery", "riders.dev.gallery", "Enter the converted-art showcase.",
            scenes.ShowingGallery ? "Already in the art gallery." : null);

        page.Under("Level generation");
        page.Choice("Build", scenes.Settings.Build, Builds.Select(build => (build, PageLines.Command("riders.dev.build", build))));
        page.Choice("World", scenes.Settings.Tileset, scenes.Rules.Worlds.Select(world =>
            ($"{world.Name} ({world.Tileset})", PageLines.Command("riders.dev.level", world.Tileset, scenes.Settings.Layout, scenes.Seed))));
        page.Button($"Next seed ({scenes.Seed + 1})", PageLines.Command("riders.dev.seed", scenes.Seed + 1));
        page.Ask("Seed", $"riders.dev.seed {PageLines.Value}", "Rebuild the current world and layout with an exact seed.", numbers: true);

        string[] textures = scenes.FloorTextureIds();
        if (textures.Length > 0)
        {
            page.Choice("Floor texture", scenes.Settings.FloorTexture ?? "default",
                [(Label: "default", Command: "riders.dev.floor-texture default"), .. textures.Select(id => (id, PageLines.Command("riders.dev.floor-texture", id)))]);
        }

        if (scenes.Level is { } level)
        {
            page.Switch("Room plan overlay", developer.IsPlanOverlayOn, $"overlays.on {PlanDebugOverlay.OverlayName}", $"overlays.off {PlanDebugOverlay.OverlayName}",
                "Draws coloured room/corridor/doorway slabs and room labels over the level.");
            page.Under("Rifts");
            foreach (RiftPoint rift in level.Points.Rifts)
            {
                string dest = rift.Destination is { } w ? $"{w.Name} ({w.Tileset})" : "Return rift (banks haul)";
                string jumpTarget = rift.Destination is { } d ? $"rift-{rift.Index}-{d.Tileset}" : $"rift-{rift.Index}-return";
                page.Row($"Rift {rift.Index}", dest, false,
                [
                    ("Go to", PageLines.Command("jump.to", jumpTarget)),
                    ("Travel", PageLines.Command("riders.dev.travel", rift.Index)),
                ]);
            }
        }
    });

    private DeveloperPage RangePage() => new("range", "Combat range", page =>
    {
        if (!scenes.ShowingRange)
        {
            page.Says("Not currently in the combat test range.");
            page.Button("Enter combat range", "riders.dev.range");
            return;
        }
        page.Says(scenes.Current.Status);
        page.Button("Leave combat range", "riders.dev.range.exit");
        page.Under("Range controls");
        page.Button("Respawn targets", "riders.dev.range.respawn", "Clear and respawn all wandering targets.");
        page.Button("Reset physics props", "riders.dev.range.reset", "Return physics clutter stacks to their starting poses.");
        page.Button("Refill armory", "riders.dev.range.armory", "Equip every weapon and restore health, charge and ammunition.");
        page.Button("Spawn training dummy (3 m)", "riders.dev.dummy 3");
    });

    private DeveloperPage ChasePage() => new("chase", "Chase & combat", page =>
    {
        (string chase, string hostiles) = play.Enemies.Hud();
        string summary = string.Join(" · ", new[] { chase, hostiles }.Where(s => s.Length > 0));
        page.Says(summary.Length > 0 ? summary : "No active enemies in this scene.");

        if (scenes.ShowingLevel)
        {
            page.Under("Chase director");
            page.Says(string.Create(CultureInfo.InvariantCulture,
                $"Wave {play.Enemies.Wave}, timer {MathF.Max(0f, play.Enemies.ChaseLeft):0.0} s, living enemies {play.Enemies.AliveCount}."));
            page.Button("Trigger chase wave now", "riders.dev.chase 0", "Starts the chase immediately on the next step.");
            page.Button("Delay chase 60 s", "riders.dev.chase 60");
        }

        page.Under("Combat testing");
        page.Button("Spawn training dummy (3 m)", "riders.dev.dummy 3");
        page.Button("Deal 15 physical damage", "riders.dev.damage 15 physical");
        page.Choice("Arm rig", play.Combat.View.Rig, ArmRigs.Ids.Select(id => (id, PageLines.Command("riders.dev.arms.rig", id))));
    });
}
