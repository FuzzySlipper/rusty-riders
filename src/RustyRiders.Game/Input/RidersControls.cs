using Rusty.Engine;
using Rusty.Engine.Input;
using RustyWorlds.Playing;
using RustyWorlds.Pressing;

namespace RustyRiders.Game.Input;

/// <summary>
/// Single table of Rift Riders gameplay and screen controls registered alongside walking/stance controls through
/// <see cref="FpsInput"/>'s shared <see cref="PlayerControls"/> and mapped to <see cref="PlayerKey"/> requests for
/// <see cref="Presses"/> and <see cref="RustyWorlds.Playing.Actions"/>.
/// No key or gamepad button clashes within <see cref="PlaySet"/>, <see cref="ScreenSet"/>, or
/// <see cref="FpsInputBindings.Standard"/> (whose built-in Use key/button is disabled so <see cref="Use"/> owns it).
/// </summary>
internal static class RidersControls
{
    /// <summary>Active control set during live play (inactive behind menus, screens, pause or background builds).</summary>
    internal const string PlaySet = "play";

    /// <summary>Active control set while the menu, inventory or character sheet screen has focus.</summary>
    internal const string ScreenSet = "screen";

    /// <summary>Number of direct weapon slots bound to Digit1–Digit9.</summary>
    internal const int WeaponSlotCount = 9;

    internal static readonly InputAction
        Attack = new("attack", "Attack", PointerButton.Primary, ControllerButton.Button7) { Group = "Combat", Sets = [PlaySet] },
        Guard = new("guard", "Guard", PointerButton.Secondary, ControllerButton.Button5) { Group = "Combat", Sets = [PlaySet] },
        FineAim = new("fine-aim", "Fine aim", default, ControllerButton.Button6) { Group = "Combat", Sets = [PlaySet] },
        Reload = new("reload", "Reload", KeyboardControl.KeyR, ControllerButton.Button3) { Group = "Combat", Sets = [PlaySet] },
        Use = new("use", "Use", KeyboardControl.KeyE, ControllerButton.Button2) { Group = "World", Sets = [PlaySet] },
        UseConsumable = new("use-consumable", "Use consumable", KeyboardControl.KeyQ, ControllerButton.Button4) { Group = "Combat", Sets = [PlaySet] },
        PreviousWeapon = new("previous-weapon", "Previous weapon", WheelDirection.Up, ControllerButton.Button14) { Group = "Weapons", Sets = [PlaySet] },
        NextWeapon = new("next-weapon", "Next weapon", WheelDirection.Down, ControllerButton.Button15) { Group = "Weapons", Sets = [PlaySet] },
        Wait = new("wait", "Wait", KeyboardControl.KeyT, ControllerButton.Button13) { Group = "Time", Sets = [PlaySet] },
        Inventory = new("inventory", "Inventory", KeyboardControl.KeyI, ControllerButton.Button8) { Group = "Interface", Sets = [PlaySet, ScreenSet] },
        Sheet = new("sheet", "Character sheet", KeyboardControl.KeyC, ControllerButton.Button12) { Group = "Interface", Sets = [PlaySet, ScreenSet] },
        Menu = new("menu", "Game menu", KeyboardControl.Escape, ControllerButton.Button9)
        {
            Group = "Interface",
            Sets = [PlaySet, ScreenSet],
            FixedBecause = "These always open or close the game menu, so it is never lost.",
        },
        ToggleFlight = new("toggle-flight", "Toggle flight", KeyboardControl.KeyF) { Group = "Developer", Sets = [PlaySet] },
        Restart = new("restart", "Restart", KeyboardControl.KeyH) { Group = "Run", Sets = [PlaySet] },
        ToggleGallery = new("toggle-gallery", "Toggle gallery", KeyboardControl.KeyG) { Group = "Developer", Sets = [PlaySet] },
        ToggleRange = new("toggle-range", "Toggle combat range", KeyboardControl.KeyK) { Group = "Developer", Sets = [PlaySet] },
        NextSeed = new("next-seed", "Next seed", KeyboardControl.KeyN) { Group = "Developer", Sets = [PlaySet] },
        NextBuild = new("next-build", "Next build", KeyboardControl.KeyB) { Group = "Developer", Sets = [PlaySet] },
        NextFloorTexture = new("next-floor-texture", "Next floor texture", KeyboardControl.KeyV) { Group = "Developer", Sets = [PlaySet] };

    internal static readonly InputAction[] WeaponSlots =
    [
        .. Enumerable.Range(1, WeaponSlotCount).Select(slot =>
            new InputAction($"weapon-{slot}", $"Weapon {slot}", KeyboardControl.Digit1 + (uint)(slot - 1)) { Group = "Weapons", Sets = [PlaySet] }),
    ];

    /// <summary>Every product-declared action, registered once beside <see cref="FpsInput"/>'s movement/stance actions.</summary>
    internal static readonly InputAction[] All =
    [
        Attack, Guard, FineAim, Reload, Use, UseConsumable,
        .. WeaponSlots, PreviousWeapon, NextWeapon,
        Wait, Inventory, Sheet, Menu,
        ToggleFlight, Restart,
        ToggleGallery, ToggleRange, NextSeed, NextBuild, NextFloorTexture,
    ];

    /// <summary>Shared <see cref="PlayerKey"/> mappings for hold/release attacks and <see cref="FpsInput"/>'s jump, crouch and sprint actions.</summary>
    internal static readonly PlayerKey
        AttackOnceKey = PlayerKey.Once(new Asked("attack")),
        AttackDrawnKey = PlayerKey.Drawn(new Asked("attack"), new Asked("attack", "release"), new Asked("attack", "cancel")),
        JumpKey = PlayerKey.Once(new Asked("jump")),
        CrouchHoldKey = PlayerKey.While(new Asked("crouch", "down"), new Asked("crouch", "up")),
        CrouchSwitchKey = PlayerKey.Once(new Asked("crouch")),
        SprintHoldKey = PlayerKey.While(new Asked("sprint", "on"), new Asked("sprint", "off")),
        SprintSwitchKey = PlayerKey.Once(new Asked("sprint"));

    /// <summary>Maps each product <see cref="InputAction"/> to the <see cref="PlayerKey"/> request sent through <see cref="Presses"/>.</summary>
    internal static readonly IReadOnlyDictionary<InputAction, PlayerKey> Keys = BuildKeys();

    /// <summary>Whether <paramref name="action"/> opens, toggles or closes a menu/overlay screen.</summary>
    internal static bool IsScreenAction(InputAction action) => action == Menu || action == Inventory || action == Sheet;

    /// <summary>
    /// Resolves any <see cref="PlayerControls"/> action (including <see cref="FpsInput"/>'s rebindable jump, crouch and
    /// sprint actions, respecting hold-vs-switch preferences) to its shared <see cref="PlayerKey"/>.
    /// </summary>
    internal static PlayerKey? ResolveKey(InputAction action, FpsInput fpsInput)
    {
        if (action == fpsInput.Jump) return JumpKey;
        if (action == fpsInput.Crouch) return fpsInput.Controls?.IsSwitched(action) == true ? CrouchSwitchKey : CrouchHoldKey;
        if (action == fpsInput.Sprint) return fpsInput.Controls?.IsSwitched(action) == true ? SprintSwitchKey : SprintHoldKey;
        return Keys.TryGetValue(action, out PlayerKey? key) ? key : null;
    }

    private static Dictionary<InputAction, PlayerKey> BuildKeys()
    {
        Dictionary<InputAction, PlayerKey> keys = new()
        {
            [Attack] = AttackOnceKey,
            [Guard] = PlayerKey.While(new Asked("guard", "up"), new Asked("guard", "down")),
            [Reload] = PlayerKey.Once(new Asked("reload")),
            [Use] = PlayerKey.Once(new Asked("use")),
            [UseConsumable] = PlayerKey.Once(new Asked("use-consumable")),
            [PreviousWeapon] = PlayerKey.Once(new Asked("previous-weapon")),
            [NextWeapon] = PlayerKey.Once(new Asked("next-weapon")),
            [Wait] = PlayerKey.Once(new Asked("wait")),
            [Inventory] = PlayerKey.Once(new Asked("inventory")),
            [Sheet] = PlayerKey.Once(new Asked("sheet")),
            [Menu] = PlayerKey.Once(new Asked("menu")),
            [ToggleFlight] = PlayerKey.Once(new Asked("toggle-flight")),
            [Restart] = PlayerKey.Once(new Asked("restart")),
            [ToggleGallery] = PlayerKey.Once(new Asked("toggle-gallery")),
            [ToggleRange] = PlayerKey.Once(new Asked("toggle-range")),
            [NextSeed] = PlayerKey.Once(new Asked("next-seed")),
            [NextBuild] = PlayerKey.Once(new Asked("next-build")),
            [NextFloorTexture] = PlayerKey.Once(new Asked("next-floor-texture")),
        };
        for (int i = 0; i < WeaponSlots.Length; i++)
            keys[WeaponSlots[i]] = PlayerKey.Once(new Asked("weapon", Much: i + 1));
        return keys;
    }
}
