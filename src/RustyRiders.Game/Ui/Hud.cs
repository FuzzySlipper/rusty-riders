using Rusty.Engine;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Content;
using RustyRiders.Game.Held;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyRiders.Game.Run;
using RustyWorlds.Time;

namespace RustyRiders.Game.Ui;

/// <summary>Overlay screen currently open over play (outside the main/pause menu).</summary>
internal enum ActiveScreen
{
    None,
    Inventory,
    Sheet,
}

/// <summary>Menu and overlay screen facts owned by the product: menu visibility, active overlay screen, resumability, loaded scene and host Quit support.</summary>
internal readonly record struct MenuFacts(bool Open, bool Resumable, string SceneId, bool CanQuit, string Screen = "");

/// <summary>
/// The DOM companion's facts, one projection per update: the scene's status, the walker's place, the world's time,
/// the player's vitals, effects and hands, the run and the chase, the latest notice and prompt, and the inventory and
/// character sheet the screens show. The UI draws them and holds no state of its own.
/// </summary>
internal static class Hud
{
    private const int ProblemsShown = 4;

    internal static UiValue Create(IWalkScene scene, Walker walker, PlayTime time, double worldSeconds, Play play, Expedition run, UiFonts fonts, MenuFacts menu)
    {
        UiValueWriter w = new();
        string problems = scene.Problems.Count == 0 ? ""
            : string.Join("\n", scene.Problems.Take(ProblemsShown))
              + (scene.Problems.Count > ProblemsShown ? $"\n… and {scene.Problems.Count - ProblemsShown} more" : "");
        (string _, string _, string action, string notice) = play.Combat.Hud();
        (string chase, string hostiles) = play.Enemies.Hud();
        (string depth, string bank, string? rift) = run.Hud(walker.Feet);
        PlayerVitals vitals = play.Vitals;
        System.Numerics.Vector3 location = walker.DisplayLocation;
        List<uint> fields =
        [
            w.Text("titleFont", fonts.TitleUrl),
            w.Text("status", scene.Status),
            w.Text("problems", problems),
            w.Text("exhibit", rift ?? scene.Describe(walker.ViewPosition)),
            w.Text("position", FormattableString.Invariant($"{(walker.Flying ? "flying" : "walking")} · {location.X:0.0}, {location.Y:0.0}, {location.Z:0.0}")),
            w.Text("time", DescribeTime(time)),
            w.Flag("held", !time.Goes),
            w.Text("worldTime", FormattableString.Invariant($"{worldSeconds:0.0} s")),
            w.Number("health", vitals.Health.ValueInt),
            w.Number("healthMax", vitals.Health.MaximumValue),
            Tracks(w, vitals.Stats),
            w.Array("effects", vitals.Stats.Effects.Active.Select(e => w.Object("", w.Text("mark", e.Definition.Mark),
                w.Text("text", Effect(e, play.MechanicsText)))).ToArray()),
            Hand(w, play.Combat),
            w.Text("action", action),
            w.Number("actionProgress", play.Combat.Acting?.Progress ?? 0),
            w.Text("notice", notice),
            w.Text("prompt", play.Prompt(walker.Feet, walker.EyePosition, walker.Forward)),
            w.Text("chase", chase),
            w.Text("hostiles", hostiles),
            w.Text("depth", depth),
            w.Text("bank", bank),
            w.Text("haul", Template.Fill(play.Pickups.Text.Haul, ("value", play.Inventory.Haul))),
            w.Text("ready", play.Inventory.Ready is { } ready
                ? Template.Fill(play.Pickups.Text.Consumable, ("item", ready.Item.Name), ("count", ready.Count)) : ""),
            w.Text("readyIcon", play.Inventory.Ready?.Item.Icon ?? ""),
            w.Text("summary", run.Summary),
            InventoryFacts.Write(w, play.Inventory, play.Combat),
            SheetFacts.Write(w, vitals.Stats),
            w.Text("screen", menu.Screen),
            w.Object("menu",
                w.Flag("open", menu.Open),
                w.Flag("resumable", menu.Resumable),
                w.Text("scene", menu.SceneId),
                w.Text("armRig", play.Combat.View.Rig),
                w.Array("armRigs", ArmRigs.Ids.Select(id => w.Text("", id)).ToArray()),
                w.Flag("canQuit", menu.CanQuit)),
        ];
        return w.Finish([.. fields]);
    }

    // The tracks other than health (charge, ammunition), with their maximums.
    private static uint Tracks(UiValueWriter w, ActorStats stats) => w.Array("tracks", stats.Mechanics.Tracks
        .Where(t => t.Id != ActorStats.HealthTrack)
        .Select(t => w.Object("", w.Text("name", t.Name), w.Number("value", stats.Track(t.Id).ValueInt), w.Number("max", stats.Track(t.Id).MaximumValue)))
        .ToArray());

    // The weapon in hand, its load and whether its action is under way.
    private static uint Hand(UiValueWriter w, PlayerCombat combat)
    {
        (Items.ItemDefinition item, int loaded, int size) = combat.Held;
        return w.Object("hand", w.Text("name", item.Name), w.Text("icon", item.Icon), w.Number("loaded", loaded), w.Number("size", size),
            w.Flag("acting", combat.Acting is not null));
    }

    /// <summary>Whether the world is held, advancing for an action/wait, or running (with slow-motion factor if partial stick).</summary>
    private static string DescribeTime(PlayTime time)
    {
        if (!time.Goes) return "held";
        if (time.ByHand || time.BusyWith is not null) return "advancing";
        double rate = time.Rate;
        return rate >= 1d ? "running" : FormattableString.Invariant($"running · {rate:0.00}×");
    }

    /// <summary>An effect's name with its stacks, time left and any ward left, from the authored templates.</summary>
    private static string Effect(LiveEffect effect, MechanicsMessages text)
    {
        string line = effect.Definition.Name;
        if (effect.Stacks > 1) line += " " + Template.Fill(text.EffectStacks, ("stacks", effect.Stacks));
        if (effect.Definition.Ward is not null) line += " " + Template.Fill(text.EffectWard, ("ward", effect.WardLeft));
        return line + " " + Template.Fill(text.EffectSeconds, ("seconds", MathF.Ceiling(effect.Remaining)));
    }
}
