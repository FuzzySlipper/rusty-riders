using Rusty.Engine;
using Rusty.Engine.Input;
using RustyWorlds.Playing;
using RustyWorlds.Pressing;

namespace RustyRiders.Game.Input;

/// <summary>
/// Single table of Rift Riders gameplay controls registered alongside walking controls through <see cref="FpsInput"/>'s
/// shared <see cref="PlayerControls"/> and mapped to <see cref="PlayerKey"/> requests for <see cref="Presses"/>.
/// No gameplay key or gamepad button clashes within <see cref="PlaySet"/> or with <see cref="FpsInputBindings.Standard"/>
/// (whose built-in Use key/button is disabled so <see cref="Use"/> owns it).
/// </summary>
internal static class RidersControls
{
    /// <summary>Active control set during live play (inactive behind menus or pause).</summary>
    internal const string PlaySet = "play";

    /// <summary>Number of direct weapon slots bound to Digit1–Digit9.</summary>
    internal const int WeaponSlotCount = 9;

    internal static readonly InputAction
        Attack = new("attack", "Attack", PointerButton.Primary, ControllerButton.Button7) { Group = "Combat", Sets = [PlaySet] },
        Reload = new("reload", "Reload", KeyboardControl.KeyR, ControllerButton.Button3) { Group = "Combat", Sets = [PlaySet] },
        Use = new("use", "Use", KeyboardControl.KeyE, ControllerButton.Button2) { Group = "World", Sets = [PlaySet] },
        UseConsumable = new("use-consumable", "Use consumable", KeyboardControl.KeyQ, ControllerButton.Button4) { Group = "Combat", Sets = [PlaySet] },
        PreviousWeapon = new("previous-weapon", "Previous weapon", WheelDirection.Up, ControllerButton.Button14) { Group = "Weapons", Sets = [PlaySet] },
        NextWeapon = new("next-weapon", "Next weapon", WheelDirection.Down, ControllerButton.Button15) { Group = "Weapons", Sets = [PlaySet] },
        Wait = new("wait", "Wait", KeyboardControl.KeyT, ControllerButton.Button13) { Group = "Time", Sets = [PlaySet] },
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

    /// <summary>Every declared gameplay action, registered once with <see cref="PlayerControls"/>.</summary>
    internal static readonly InputAction[] All =
    [
        Attack, Reload, Use, UseConsumable,
        .. WeaponSlots, PreviousWeapon, NextWeapon,
        Wait, ToggleFlight, Restart,
        ToggleGallery, ToggleRange, NextSeed, NextBuild, NextFloorTexture,
    ];

    /// <summary>Maps each <see cref="InputAction"/> to the <see cref="PlayerKey"/> request sent through <see cref="Presses"/>.</summary>
    internal static readonly IReadOnlyDictionary<InputAction, PlayerKey> Keys = BuildKeys();

    private static Dictionary<InputAction, PlayerKey> BuildKeys()
    {
        Dictionary<InputAction, PlayerKey> keys = new()
        {
            [Attack] = PlayerKey.Once(new Asked("attack")),
            [Reload] = PlayerKey.Once(new Asked("reload")),
            [Use] = PlayerKey.Once(new Asked("use")),
            [UseConsumable] = PlayerKey.Once(new Asked("use-consumable")),
            [PreviousWeapon] = PlayerKey.Once(new Asked("previous-weapon")),
            [NextWeapon] = PlayerKey.Once(new Asked("next-weapon")),
            [Wait] = PlayerKey.Once(new Asked("wait")),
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
