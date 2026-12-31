using Rusty.Engine;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Content;
using RustyRiders.Game.Held;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyRiders.Game.Run;
using RustyWorlds.Loading;
using RustyWorlds.Presentation;
using RustyWorlds.Time;

namespace RustyRiders.Game.Ui;

/// <summary>Overlay screen currently open over play (outside the main/pause menu).</summary>
internal enum ActiveScreen
{
    None,
    Inventory,
    Hotbar,
    Sheet,
}

/// <summary>Menu and overlay screen facts owned by the product: menu visibility, active overlay screen, resumability, loaded scene and host Quit support.</summary>
internal readonly record struct MenuFacts(bool Open, bool Resumable, string SceneId, bool CanQuit, string Screen = "");

/// <summary>
/// The DOM companion's facts, one projection per update via Engine <see cref="UiValueBuilder"/>: the scene's status,
/// the walker's place, the world's time, the player's vitals, effects, hands and hotbar strip, the run and the chase,
/// the latest notice and prompt, the character sheet, and shared <see cref="PackPage"/>, <see cref="HotbarPage"/> and
/// <see cref="LoadingPage"/> facts. The UI draws them and holds no state of its own.
/// </summary>
internal static class Hud
{
    private const int ProblemsShown = 4;

    internal static uint Write(
        UiValueBuilder values,
        IWalkScene scene,
        LoadingScreen? loading,
        Walker walker,
        PlayTime time,
        double worldSeconds,
        Play play,
        Expedition run,
        UiFonts fonts,
        MenuFacts menu)
    {
        string problems = scene.Problems.Count == 0 ? ""
            : string.Join("\n", scene.Problems.Take(ProblemsShown))
              + (scene.Problems.Count > ProblemsShown ? $"\n… and {scene.Problems.Count - ProblemsShown} more" : "");
        (string _, string _, string action, string notice) = play.Combat.Hud();
        (string chase, string hostiles) = play.Enemies.Hud();
        (string depth, string bank, string? rift) = run.Hud(walker.Feet);
        PlayerVitals vitals = play.Vitals;
        System.Numerics.Vector3 location = walker.DisplayLocation;
        bool packOrLoading = loading?.IsOpen == true || play.Handling?.AnyScreenOpen == true;

        return values.Object(
            ("titleFont", values.String(fonts.TitleUrl)),
            ("status", values.String(scene.Status)),
            ("problems", values.String(problems)),
            ("exhibit", values.String(rift ?? scene.Describe(walker.ViewPosition))),
            ("position", values.String(FormattableString.Invariant($"{(walker.Flying ? "flying" : "walking")} · {location.X:0.0}, {location.Y:0.0}, {location.Z:0.0}"))),
            ("time", values.String(DescribeTime(time))),
            ("held", values.Boolean(!time.Goes)),
            ("worldTime", values.String(FormattableString.Invariant($"{worldSeconds:0.0} s"))),
            ("health", values.Number(vitals.Health.ValueInt)),
            ("healthMax", values.Number(vitals.Health.MaximumValue)),
            ("tracks", Tracks(values, vitals.Stats)),
            ("effects", values.Array(vitals.Stats.Effects.Active.Select(e => values.Object(
                ("mark", values.String(e.Definition.Mark)),
                ("text", values.String(Effect(e, play.MechanicsText))))).ToArray())),
            ("hand", Hand(values, play.Combat)),
            ("action", values.String(action.Length > 0 ? action : play.Handling?.UnderwayLabel ?? "")),
            ("actionProgress", values.Number(action.Length > 0 ? (play.Combat.Acting?.Progress ?? 0) : (play.Handling?.UnderwayProgress ?? 0))),
            ("notice", values.String(notice)),
            ("prompt", values.String(packOrLoading ? "" : play.Prompt(walker.Feet, walker.EyePosition, walker.Forward))),
            ("chase", values.String(chase)),
            ("hostiles", values.String(hostiles)),
            ("depth", values.String(depth)),
            ("bank", values.String(bank)),
            ("haul", values.String(Template.Fill(play.Pickups.Text.Haul, ("value", play.Inventory.Haul)))),
            ("ready", values.String(play.Inventory.Ready is { } ready
                ? Template.Fill(play.Pickups.Text.Consumable, ("item", ready.Item.Name), ("count", ready.Count)) : "")),
            ("readyIcon", values.String(play.Inventory.Ready?.Item.Icon ?? "")),
            ("summary", values.String(run.Summary)),
            ("hotbarStrip", play.Handling is { } h ? h.WriteHudHotbar(values) : values.Array([])),
            ("pack", play.Handling is { } hp ? hp.WritePackPage(values) : values.Null()),
            ("filling", play.Handling is { } hf ? hf.WriteHotbarPage(values) : values.Null()),
            ("loading", loading is not null ? LoadingPage.Write(values, loading) : values.Null()),
            ("sheet", SheetFacts.Write(values, vitals.Stats)),
            ("screen", values.String(menu.Screen)),
            ("menu", values.Object(
                ("open", values.Boolean(menu.Open)),
                ("resumable", values.Boolean(menu.Resumable)),
                ("scene", values.String(menu.SceneId)),
                ("armRig", values.String(play.Combat.View.Rig)),
                ("armRigs", values.Array(ArmRigs.Ids.Select(values.String).ToArray())),
                ("canQuit", values.Boolean(menu.CanQuit)))));
    }

    // The tracks other than health (charge, ammunition), with their maximums.
    private static uint Tracks(UiValueBuilder values, ActorStats stats) => values.Array(stats.Mechanics.Tracks
        .Where(t => t.Id != ActorStats.HealthTrack)
        .Select(t => values.Object(
            ("name", values.String(t.Name)),
            ("value", values.Number(stats.Track(t.Id).ValueInt)),
            ("max", values.Number(stats.Track(t.Id).MaximumValue))))
        .ToArray());

    // The weapon in hand, its load and whether its action is under way.
    private static uint Hand(UiValueBuilder values, PlayerCombat combat)
    {
        (Items.ItemDefinition item, int loaded, int size) = combat.Held;
        return values.Object(
            ("name", values.String(item.Name)),
            ("icon", values.String(item.Icon)),
            ("loaded", values.Number(loaded)),
            ("size", values.Number(size)),
            ("acting", values.Boolean(combat.Acting is not null)));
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
