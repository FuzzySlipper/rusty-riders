using Rusty.Engine;
using Rusty.Engine.Input;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Player;
using RustyRiders.Game.Run;
using RustyRiders.Game.Time;
using RustyWorlds.Between;
using RustyWorlds.Playing;
using RustyWorlds.Pressing;
using RustyWorlds.Time;
using ActionRefusal = RustyRiders.Game.Actions.ActionRefusal;
using WorldsActions = RustyWorlds.Playing.Actions;

namespace RustyRiders.Game.Input;

/// <summary>
/// Composes Engine <see cref="PlayerControls"/>, Rusty Worlds <see cref="WorldsActions"/> and <see cref="Presses"/>
/// for Rift Riders gameplay and screens: every keyboard key, mouse button, scroll wheel notch and gamepad button
/// (including jump, crouch, sprint, menu, inventory and character sheet) goes through the same named action list,
/// readiness checks, refusal reporting and early-press buffer.
/// </summary>
internal sealed class RidersActions : IDisposable
{
    /// <summary>PlayTime line name for weapon, spell and reload actions (backed by <c>playerDoing.IsActing || hands.IsWorking</c>).</summary>
    internal const string CombatTakes = "action";

    /// <summary>PlayTime line name for <see cref="RustyWorlds.Holding.HeldHands.IsChanging"/> weapon swaps.</summary>
    internal const string ChangingHandsTakes = "changing hands";

    /// <summary>PlayTime line name for timed non-weapon uses (opening caches, consuming items).</summary>
    internal const string UsingTakes = "using";

    /// <summary>How long an early combat/item press waits in play seconds before expiring.</summary>
    internal const double InputBufferSeconds = 0.3;

    private readonly PlayerControls controls;
    private readonly WorldsActions actions;
    private readonly Presses presses;
    private readonly Scenes scenes;
    private readonly Walker walker;
    private readonly Play play;
    private readonly PlayTime playTime;
    private readonly TimeTuning timeTuning;
    private PlayerKey? activeAttackKey;

    internal RidersActions(
        IEngineContext engine,
        Scenes scenes,
        Walker walker,
        Play play,
        PlayTime playTime,
        TimeTuning timeTuning,
        Action onToggleFlight,
        Action onRestart,
        Action onSceneSwitched,
        Action onBuildStarted,
        Action onToggleMenu,
        Action onToggleInventory,
        Action onToggleHotbar,
        Action onToggleSheet,
        Func<bool> canToggleMenu,
        Func<bool> canToggleOverlay)
    {
        this.scenes = scenes;
        this.walker = walker;
        this.play = play;
        this.playTime = playTime;
        this.timeTuning = timeTuning;

        controls = walker.Input.Controls;
        Sight sight = new(new EmptySightRules(), new RustyWorlds.Walking.WalkGround(new Barriers(engine.Spatial, scenes.Current.Session)));
        actions = new WorldsActions(sight, _ => { })
        {
            Held = () => playTime.HeldBy is string by ? $"The world is held by {by}." : null,
            Time = playTime,
        };
        RegisterActions(onToggleFlight, onRestart, onSceneSwitched, onBuildStarted, onToggleMenu, onToggleInventory, onToggleHotbar, onToggleSheet, canToggleMenu, canToggleOverlay);

        presses = new Presses(Ask, actions.WouldRefuse)
        {
            KeepsFor = BufferWindow,
            Told = RecordRefusal,
        };
    }

    internal PlayerControls Controls => controls;
    internal WorldsActions Actions => actions;
    internal Presses Presses => presses;
    internal Refusal? LastRefusal { get; private set; }

    /// <summary>Asks for one named gameplay or screen action through the shared action list.</summary>
    internal Refusal? Ask(Asked asked)
    {
        Refusal? refusal = actions.Ask(asked);
        if (refusal is null)
        {
            LastRefusal = null;
            play.RecordRefusal(null);
            return null;
        }
        // Presses keeps early NotReady requests without finalizing them; record/announce only final refusals.
        if (BufferWindow(asked, refusal) <= 0d) RecordRefusal(asked, refusal);
        return refusal;
    }

    /// <summary>
    /// Dispatches action edges already consumed into the shared <see cref="PlayerControls"/> in order through
    /// <see cref="Presses"/>.
    /// </summary>
    internal bool Dispatch(Func<bool> shouldStop)
    {
        foreach (ActionEvent happened in controls.Happened)
        {
            // While flying or following, jump/crouch drive vertical flight and wheel notches adjust fly speed or follow distance.
            if (walker.Flying)
            {
                if (happened.Action == walker.Input.Jump || happened.Action == walker.Input.Crouch || happened.Action == walker.Input.Sprint)
                    continue;
                if (happened.Edge == ActionEdge.Pressed && happened.Action == RidersControls.PreviousWeapon)
                {
                    walker.FlyingView.Faster(1);
                    continue;
                }
                if (happened.Edge == ActionEdge.Pressed && happened.Action == RidersControls.NextWeapon)
                {
                    walker.FlyingView.Faster(-1);
                    continue;
                }
            }
            PlayerKey? key = ResolveKey(happened.Action, happened.Edge);
            if (key is not null) presses.Take(key, happened.Edge);
            if (shouldStop()) return true;
        }
        return false;
    }

    /// <summary>
    /// Dispatches screen-toggle edges (<see cref="RidersControls.Menu"/>, <see cref="RidersControls.ScreenClose"/>,
    /// <see cref="RidersControls.Inventory"/>, <see cref="RidersControls.HotbarArrange"/>, <see cref="RidersControls.Sheet"/>)
    /// and pack/hotbar screen navigation while a menu or overlay screen holds focus.
    /// </summary>
    internal bool DispatchScreen(Func<bool> shouldStop)
    {
        foreach (ActionEvent happened in controls.Happened)
        {
            if (RidersControls.IsScreenAction(happened.Action))
            {
                if (happened.Edge == ActionEdge.Pressed && RidersControls.Keys.TryGetValue(happened.Action, out PlayerKey? key))
                    Ask(key.Asks.First());
            }
            else if (play.Handling?.AnyScreenOpen == true)
            {
                play.Handling.HandleScreenAction(happened);
            }
            else if (happened.Action == RidersControls.ScreenBack && happened.Edge == ActionEdge.Pressed)
            {
                Ask(new Asked("menu"));
            }
            if (shouldStop()) return true;
        }
        return false;
    }

    /// <summary>Advances buffered presses by one world step (or 0 when no step ran).</summary>
    internal void Stepped(double seconds) => presses.Stepped(seconds);

    /// <summary>
    /// Takes gameplay keys away (menu, overlay screen, pause, background build or focus loss) so held and buffered
    /// gameplay presses never stick. When <paramref name="liveScreenSet"/> is non-null, that screen control set
    /// (<see cref="RidersControls.ScreenSet"/> or <see cref="RidersControls.SheetSet"/>) remains live.
    /// </summary>
    internal void Lose(string to, string? liveScreenSet = null)
    {
        if (liveScreenSet is not null)
        {
            controls.Live(liveScreenSet);
        }
        else
        {
            controls.DropAll();
            controls.Live(null);
        }
        activeAttackKey = null;
        presses.Lose(to);
    }

    /// <summary>Returns gameplay keys to active play.</summary>
    internal void Regain()
    {
        presses.Regain();
        controls.Live(RidersControls.PlaySet);
    }

    /// <summary>Drops held controls and buffered presses across an external-view switch while keeping play-set controls live.</summary>
    internal void DropForExternalView(string to)
    {
        controls.DropAll();
        presses.Lose(to);
        presses.Regain();
        controls.Live(RidersControls.PlaySet);
    }

    /// <summary>Drops held controls and buffered presses on scene change, restart or defeat.</summary>
    internal void Forget()
    {
        controls.DropAll();
        activeAttackKey = null;
        presses.Forget();
        LastRefusal = null;
        play.RecordRefusal(null);
    }

    private PlayerKey? ResolveKey(InputAction action, ActionEdge edge)
    {
        if (action == RidersControls.Attack)
        {
            if (edge == ActionEdge.Pressed)
                return activeAttackKey = play.Combat.NeedsAttackRelease ? RidersControls.AttackDrawnKey : RidersControls.AttackOnceKey;
            PlayerKey key = activeAttackKey ?? (play.Combat.NeedsAttackRelease ? RidersControls.AttackDrawnKey : RidersControls.AttackOnceKey);
            activeAttackKey = null;
            return key;
        }
        return RidersControls.ResolveKey(action, walker.Input);
    }

    public void Dispose() { } // shared PlayerControls is owned and disposed by Walker.Input

    private void RegisterActions(
        Action onToggleFlight,
        Action onRestart,
        Action onSceneSwitched,
        Action onBuildStarted,
        Action onToggleMenu,
        Action onToggleInventory,
        Action onToggleHotbar,
        Action onToggleSheet,
        Func<bool> canToggleMenu,
        Func<bool> canToggleOverlay)
    {
        actions.Add(new PlayerAction("jump", "Jump.", _ => walker.Jump())
        {
            Plain = true,
            Takes = "airborne",
            Refuses = _ => RefuseBodyControl()
                ?? (walker.Airborne || walker.JumpPending ? new Refusal(RefusalKind.NotReady, "Already airborne.") : null),
        });
        actions.Add(new PlayerAction("crouch", "Crouch or stand up.", asked =>
        {
            bool fromHold = walker.Input.Crouch is not InputAction crouch || !controls.IsSwitched(crouch);
            if (asked.To is "down") walker.Crouch(true, fromHold);
            else if (asked.To is "up") walker.Crouch(false, fromHold);
            else walker.ToggleCrouch();
        })
        {
            Plain = true,
            On = ActsOn.AChoice,
            Choices = () => ["down", "up"],
            Takes = "stance",
            WhileHeld = true,
            Refuses = asked => asked.To is "up"
                ? null
                : playTime.HeldBy is string by
                    ? new Refusal(RefusalKind.QuestionWaiting, $"The world is held by {by}.")
                    : RefuseBodyControl(),
        });
        actions.Add(new PlayerAction("sprint", "Sprint or walk.", asked =>
        {
            if (asked.To is "on") walker.Sprint(true);
            else if (asked.To is "off") walker.Sprint(false);
            else walker.ToggleSprint();
        })
        {
            Plain = true,
            On = ActsOn.AChoice,
            Choices = () => ["on", "off"],
            WhileHeld = true,
            Refuses = asked => asked.To is "off"
                ? null
                : playTime.HeldBy is string by
                    ? new Refusal(RefusalKind.QuestionWaiting, $"The world is held by {by}.")
                    : RefuseBodyControl(),
        });
        actions.Add(new PlayerAction("attack", "Use the weapon in hand, releasing held casts or channels on let-go.", asked =>
        {
            if (asked.To is "release") play.Combat.ReleaseAttack();
            else if (asked.To is "cancel") play.Combat.CancelHeld();
            else play.Combat.Use();
        })
        {
            Plain = true,
            On = ActsOn.AChoice,
            Choices = () => ["start", "release", "cancel"],
            Takes = CombatTakes,
            WhileHeld = true,
            Refuses = asked => asked.To is "cancel"
                ? null
                : asked.To is "release"
                    ? playTime.HeldBy is string heldBy
                        ? new Refusal(RefusalKind.QuestionWaiting, $"The world is held by {heldBy}.")
                        : null
                    : playTime.HeldBy is string by
                        ? new Refusal(RefusalKind.QuestionWaiting, $"The world is held by {by}.")
                        : RefuseCombatReady() ?? RefuseAttack(),
        });
        actions.Add(new PlayerAction("guard", "Raise or lower guard when the equipped weapon or ward supports guarding.", asked =>
        {
            if (asked.To is "down") play.Combat.ReleaseGuard();
            else play.Combat.PressGuard();
        })
        {
            Plain = true,
            On = ActsOn.AChoice,
            Choices = () => ["up", "down"],
            Takes = "guard",
            WhileHeld = true,
            Refuses = asked => asked.To is "down"
                ? null
                : playTime.HeldBy is string by
                    ? new Refusal(RefusalKind.QuestionWaiting, $"The world is held by {by}.")
                    : RefuseCombatReady() ?? RefuseGuard(),
        });
        actions.Add(new PlayerAction("reload", "Reload the weapon in hand.", _ => play.Combat.Reload())
        {
            Plain = true,
            Takes = CombatTakes,
            Refuses = _ => RefuseCombatReady() ?? RefuseReload(),
        });
        actions.Add(new PlayerAction("use", "Use a focused console button, cache, rift or item within reach.", _ => play.UseInWorld())
        {
            Plain = true,
            Takes = UsingTakes,
            Refuses = _ => RefuseCombatReady()
                ?? (play.Combat.Busy || play.Combat.ChangingHands ? new Refusal(RefusalKind.NotReady, "Hands are busy.")
                    : !play.CanUseInWorld() ? new Refusal(RefusalKind.TooFar, "Nothing in reach to use.") : null),
        });
        actions.Add(new PlayerAction("use-consumable", "Use the ready consumable.", _ => play.UseReadyConsumable())
        {
            Plain = true,
            Takes = UsingTakes,
            Refuses = _ => RefuseCombatReady()
                ?? (play.Combat.Busy || play.Combat.ChangingHands ? new Refusal(RefusalKind.NotReady, "Hands are busy.")
                    : play.Inventory.Ready is null ? new Refusal(RefusalKind.AgainstTheRules, "No consumable carried.") : null),
        });
        actions.Add(new PlayerAction("weapon", "Activate a hotbar slot (select weapon or use item).", asked => play.PressHotbar((int)asked.Much!.Value))
        {
            Plain = true,
            Much = new Amount("slot", 1, RidersControls.WeaponSlotCount),
            NeedsMuch = true,
            Takes = ChangingHandsTakes,
            Refuses = asked => play.Using ? new Refusal(RefusalKind.NotReady, "Hands are busy.")
                : (int)asked.Much!.Value is var slot && (slot < 1 || slot > RidersControls.WeaponSlotCount)
                    ? new Refusal(RefusalKind.AgainstTheRules, "No hotbar slot.")
                    : play.Handling is { } h && h.Hotbar.IsEmpty(slot)
                        ? new Refusal(RefusalKind.AgainstTheRules, "Nothing in that slot.")
                        : null,
        });
        actions.Add(new PlayerAction("previous-weapon", "Select the previous carried weapon.", _ => play.CycleWeapon(-1))
        {
            Plain = true,
            Takes = ChangingHandsTakes,
            Refuses = _ => RefuseWeaponCycle(),
        });
        actions.Add(new PlayerAction("next-weapon", "Select the next carried weapon.", _ => play.CycleWeapon(1))
        {
            Plain = true,
            Takes = ChangingHandsTakes,
            Refuses = _ => RefuseWeaponCycle(),
        });
        actions.Add(new PlayerAction("wait", "Let a brief moment of world time pass while standing still.", _ => playTime.LetPass(timeTuning.WaitSeconds))
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => playTime.HeldFast is string by ? new Refusal(RefusalKind.QuestionWaiting, $"The world is held by {by}.") : null,
        });
        actions.Add(new PlayerAction("menu", "Open or close the game menu, or close an open screen.", _ => onToggleMenu())
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => scenes.Building ? new Refusal(RefusalKind.QuestionWaiting, "The world is held by building.")
                : !canToggleMenu() ? new Refusal(RefusalKind.AgainstTheRules, "Start a run from the menu first.") : null,
        });
        actions.Add(new PlayerAction("inventory", "Open or close the inventory screen.", _ => onToggleInventory())
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => scenes.Building ? new Refusal(RefusalKind.QuestionWaiting, "The world is held by building.")
                : !canToggleOverlay() ? new Refusal(RefusalKind.AgainstTheRules, "Close the menu first.") : null,
        });
        actions.Add(new PlayerAction("arrange-hotbar", "Open or close hotbar arrangement.", _ => onToggleHotbar())
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => scenes.Building ? new Refusal(RefusalKind.QuestionWaiting, "The world is held by building.")
                : !canToggleOverlay() ? new Refusal(RefusalKind.AgainstTheRules, "Close the menu first.") : null,
        });
        actions.Add(new PlayerAction("sheet", "Open or close the character sheet screen.", _ => onToggleSheet())
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => scenes.Building ? new Refusal(RefusalKind.QuestionWaiting, "The world is held by building.")
                : !canToggleOverlay() ? new Refusal(RefusalKind.AgainstTheRules, "Close the menu first.") : null,
        });
        actions.Add(new PlayerAction("toggle-flight", "Toggle free flight.", _ => onToggleFlight()) { Plain = true });
        actions.Add(new PlayerAction("restart", "Restart the current scene.", _ => onRestart()) { Plain = true, WhileHeld = true });
        actions.Add(new PlayerAction("toggle-gallery", "Toggle the converted-art gallery.", _ => { scenes.ToggleGallery(); onSceneSwitched(); }) { Plain = true, WhileHeld = true });
        actions.Add(new PlayerAction("toggle-range", "Toggle the combat test range.", _ => { scenes.ToggleRange(play.Mechanics); onSceneSwitched(); }) { Plain = true, WhileHeld = true });
        actions.Add(new PlayerAction("next-seed", "Build the next level seed.", _ => { scenes.NextSeed(); onBuildStarted(); })
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => scenes.ShowingLevel ? null : new Refusal(RefusalKind.AgainstTheRules, "Not in a level."),
        });
        actions.Add(new PlayerAction("next-build", "Build the level with the next geometry build.", _ => { scenes.NextBuild(); onBuildStarted(); })
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => scenes.ShowingLevel ? null : new Refusal(RefusalKind.AgainstTheRules, "Not in a level."),
        });
        actions.Add(new PlayerAction("next-floor-texture", "Build the level with the next floor texture.", _ => { scenes.NextFloorTexture(); onBuildStarted(); })
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => scenes.ShowingLevel ? null : new Refusal(RefusalKind.AgainstTheRules, "Not in a level."),
        });
    }

    private Refusal? RefuseBodyControl() =>
        walker.Flying ? new Refusal(RefusalKind.AgainstTheRules, "Cannot do that while flying.")
        : play.Vitals.Stats.Effects.Stunned ? new Refusal(RefusalKind.NotReady, "Stunned.")
        : null;

    private Refusal? RefuseCombatReady() =>
        !scenes.CombatActive ? new Refusal(RefusalKind.AgainstTheRules, "Combat actions are not available here.")
        : walker.Flying ? new Refusal(RefusalKind.AgainstTheRules, "Cannot act while flying.")
        : play.Vitals.Stats.Effects.Stunned ? new Refusal(RefusalKind.NotReady, "Stunned.")
        : play.Using ? new Refusal(RefusalKind.NotReady, "Hands are busy.")
        : null;

    private Refusal? RefuseAttack()
    {
        (ActionRefusal kind, string? notice) = play.Combat.CheckUse();
        return kind switch
        {
            ActionRefusal.None => null,
            ActionRefusal.Busy => new Refusal(RefusalKind.NotReady, "Weapon is still recovering."),
            ActionRefusal.Cooldown => new Refusal(RefusalKind.NotReady, "Action is on cooldown."),
            _ => new Refusal(RefusalKind.AgainstTheRules, notice ?? "Cannot use weapon now."),
        };
    }

    private Refusal? RefuseGuard() =>
        !play.Combat.CanGuard ? new Refusal(RefusalKind.AgainstTheRules, "Cannot guard with this weapon.")
        : play.Combat.Busy || play.Combat.ChangingHands ? new Refusal(RefusalKind.NotReady, "Hands are busy.")
        : null;

    private Refusal? RefuseReload()
    {
        (ActionRefusal kind, string? notice) = play.Combat.CheckReload();
        return kind switch
        {
            ActionRefusal.None => null,
            ActionRefusal.Busy => new Refusal(RefusalKind.NotReady, "Weapon is still busy."),
            _ => new Refusal(RefusalKind.AgainstTheRules, notice ?? "Nothing to reload."),
        };
    }

    private Refusal? RefuseWeaponCycle() =>
        play.Using ? new Refusal(RefusalKind.NotReady, "Hands are busy.")
        : play.Inventory.Weapons.Count <= 1 ? new Refusal(RefusalKind.AgainstTheRules, "No other weapon carried.")
        : null;

    private void RecordRefusal(Asked asked, Refusal why)
    {
        LastRefusal = why;
        play.RecordRefusal(why);
        if (ShouldAnnounce(asked, why)) play.Combat.Announce(why.Why);
    }

    private bool ShouldAnnounce(Asked asked, Refusal why) =>
        why.Kind == RefusalKind.AgainstTheRules && asked.Do switch
        {
            "attack" when asked.To is null or "start" => play.Combat.CheckUse().AuthoredNotice == why.Why,
            "reload" => play.Combat.CheckReload().AuthoredNotice == why.Why,
            _ => false,
        };

    private static double BufferWindow(Asked asked, Refusal why) =>
        why.Kind == RefusalKind.NotReady && (asked.Do switch
        {
            "attack" => asked.To is null or "start",
            "guard" => asked.To is null or "up",
            "reload" or "use" or "use-consumable" or "weapon" or "previous-weapon" or "next-weapon" => true,
            _ => false,
        })
            ? InputBufferSeconds
            : 0d;

    private sealed class EmptySightRules : ISightRules
    {
        public string Self => "player";
        public void About(List<Thing> things) { }
    }
}
