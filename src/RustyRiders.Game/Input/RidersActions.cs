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
/// for Rift Riders gameplay: every keyboard key, mouse button, scroll wheel notch and gamepad button goes through the
/// same named action list, readiness checks, refusal reporting and early-press buffer.
/// </summary>
internal sealed class RidersActions : IDisposable
{
    /// <summary>PlayTime line name for weapon actions (swings, shots, casts, reloads).</summary>
    internal const string CombatTakes = "combat";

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

    internal RidersActions(
        IEngineContext engine,
        Scenes scenes,
        Walker walker,
        Play play,
        PlayTime playTime,
        TimeTuning timeTuning,
        Action onToggleFlight,
        Action onRestart,
        Action onSceneSwitched)
    {
        this.scenes = scenes;
        this.walker = walker;
        this.play = play;
        this.playTime = playTime;
        this.timeTuning = timeTuning;

        controls = new PlayerControls(engine, RidersControls.All);
        Sight sight = new(new EmptySightRules(), new RustyWorlds.Walking.WalkGround(new Barriers(engine.Spatial, scenes.Current.Session)));
        actions = new WorldsActions(sight, _ => { })
        {
            Held = () => playTime.HeldBy is string by ? $"The world is held by {by}." : null,
            Time = playTime,
        };
        RegisterActions(onToggleFlight, onRestart, onSceneSwitched);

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

    /// <summary>Asks for one named gameplay action through the shared action list.</summary>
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
    /// Consumes this update's input through <see cref="PlayerControls"/> and dispatches action edges in order through
    /// <see cref="Presses"/>. Input clears drop held and buffered presses cleanly before any subsequent events.
    /// </summary>
    internal void Consume(ReadOnlySpan<ProductInputEvent> events, Func<bool> shouldStop)
    {
        if (events.IsEmpty)
        {
            controls.Consume(events);
            DispatchHappened(shouldStop);
            return;
        }
        int start = 0;
        for (int i = 0; i <= events.Length; i++)
        {
            bool isClear = i < events.Length && events[i].Kind == InputEventKind.Clear;
            if (i < events.Length && !isClear) continue;

            int end = isClear ? i + 1 : i;
            if (end > start)
            {
                controls.Consume(events[start..end]);
                if (DispatchHappened(shouldStop)) return;
            }
            if (isClear)
            {
                string reason = events[i].ClearReason == InputClearReason.FocusLoss ? "another window" : "the window";
                presses.Lose(reason);
                if (!shouldStop()) presses.Regain();
            }
            start = end;
        }
    }

    /// <summary>Advances buffered presses by one world step (or 0 when no step ran).</summary>
    internal void Stepped(double seconds) => presses.Stepped(seconds);

    /// <summary>Takes gameplay keys away (menu, pause) so held and buffered presses never stick.</summary>
    internal void Lose(string to)
    {
        controls.DropAll();
        controls.Live(null);
        presses.Lose(to);
    }

    /// <summary>Returns gameplay keys to active play.</summary>
    internal void Regain()
    {
        presses.Regain();
        controls.Live(RidersControls.PlaySet);
    }

    /// <summary>Drops held controls and buffered presses on scene change, restart or defeat.</summary>
    internal void Forget()
    {
        controls.DropAll();
        presses.Forget();
        LastRefusal = null;
        play.RecordRefusal(null);
    }

    public void Dispose() => controls.Dispose();

    private void RegisterActions(Action onToggleFlight, Action onRestart, Action onSceneSwitched)
    {
        actions.Add(new PlayerAction("attack", "Use the weapon in hand.", _ => play.Combat.Use())
        {
            Plain = true,
            Takes = CombatTakes,
            Refuses = _ => RefuseCombatReady() ?? RefuseAttack(),
        });
        actions.Add(new PlayerAction("reload", "Reload the weapon in hand.", _ => play.Combat.Reload())
        {
            Plain = true,
            Takes = CombatTakes,
            Refuses = _ => RefuseCombatReady() ?? RefuseReload(),
        });
        actions.Add(new PlayerAction("use", "Use a focused console button, cache or item within reach.", _ => play.UseInWorld())
        {
            Plain = true,
            Takes = UsingTakes,
            Refuses = _ => RefuseCombatReady()
                ?? (play.Combat.Busy ? new Refusal(RefusalKind.NotReady, "Hands are busy.")
                    : !play.CanUseInWorld() ? new Refusal(RefusalKind.TooFar, "Nothing in reach to use.") : null),
        });
        actions.Add(new PlayerAction("use-consumable", "Use the ready consumable.", _ => play.UseReadyConsumable())
        {
            Plain = true,
            Takes = UsingTakes,
            Refuses = _ => RefuseCombatReady()
                ?? (play.Combat.Busy ? new Refusal(RefusalKind.NotReady, "Hands are busy.")
                    : play.Inventory.Ready is null ? new Refusal(RefusalKind.AgainstTheRules, "No consumable carried.") : null),
        });
        actions.Add(new PlayerAction("weapon", "Select a carried weapon slot.", asked => play.Combat.Select((int)asked.Much!.Value - 1))
        {
            Plain = true,
            Much = new Amount("slot", 1, RidersControls.WeaponSlotCount),
            NeedsMuch = true,
            Refuses = asked => play.Busy ? new Refusal(RefusalKind.NotReady, "Hands are busy.")
                : (int)asked.Much!.Value - 1 is var index && (index < 0 || index >= play.Inventory.Weapons.Count)
                    ? new Refusal(RefusalKind.AgainstTheRules, "No weapon in that slot.")
                    : null,
        });
        actions.Add(new PlayerAction("previous-weapon", "Select the previous carried weapon.", _ => play.CycleWeapon(-1))
        {
            Plain = true,
            Refuses = _ => RefuseWeaponCycle(),
        });
        actions.Add(new PlayerAction("next-weapon", "Select the next carried weapon.", _ => play.CycleWeapon(1))
        {
            Plain = true,
            Refuses = _ => RefuseWeaponCycle(),
        });
        actions.Add(new PlayerAction("wait", "Let a brief moment of world time pass while standing still.", _ => playTime.LetPass(timeTuning.WaitSeconds))
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => playTime.HeldFast is string by ? new Refusal(RefusalKind.QuestionWaiting, $"The world is held by {by}.") : null,
        });
        actions.Add(new PlayerAction("toggle-flight", "Toggle free flight.", _ => onToggleFlight()) { Plain = true });
        actions.Add(new PlayerAction("restart", "Restart the current scene.", _ => onRestart()) { Plain = true, WhileHeld = true });
        actions.Add(new PlayerAction("toggle-gallery", "Toggle the converted-art gallery.", _ => { scenes.ToggleGallery(); onSceneSwitched(); }) { Plain = true, WhileHeld = true });
        actions.Add(new PlayerAction("toggle-range", "Toggle the combat test range.", _ => { scenes.ToggleRange(play.Mechanics); onSceneSwitched(); }) { Plain = true, WhileHeld = true });
        actions.Add(new PlayerAction("next-seed", "Build the next level seed.", _ => scenes.NextSeed())
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => scenes.ShowingLevel ? null : new Refusal(RefusalKind.AgainstTheRules, "Not in a level."),
        });
        actions.Add(new PlayerAction("next-build", "Build the level with the next geometry build.", _ => scenes.NextBuild())
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => scenes.ShowingLevel ? null : new Refusal(RefusalKind.AgainstTheRules, "Not in a level."),
        });
        actions.Add(new PlayerAction("next-floor-texture", "Build the level with the next floor texture.", _ => scenes.NextFloorTexture())
        {
            Plain = true,
            WhileHeld = true,
            Refuses = _ => scenes.ShowingLevel ? null : new Refusal(RefusalKind.AgainstTheRules, "Not in a level."),
        });
    }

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
        play.Busy ? new Refusal(RefusalKind.NotReady, "Hands are busy.")
        : play.Inventory.Weapons.Count <= 1 ? new Refusal(RefusalKind.AgainstTheRules, "No other weapon carried.")
        : null;

    private bool DispatchHappened(Func<bool> shouldStop)
    {
        foreach (ActionEvent happened in controls.Happened)
        {
            if (RidersControls.Keys.TryGetValue(happened.Action, out PlayerKey? key))
                presses.Take(key, happened.Edge);
            if (shouldStop()) return true;
        }
        return false;
    }

    private void RecordRefusal(Asked asked, Refusal why)
    {
        LastRefusal = why;
        play.RecordRefusal(why);
        if (ShouldAnnounce(asked, why)) play.Combat.Announce(why.Why);
    }

    private bool ShouldAnnounce(Asked asked, Refusal why) =>
        why.Kind == RefusalKind.AgainstTheRules && asked.Do switch
        {
            "attack" => play.Combat.CheckUse().AuthoredNotice == why.Why,
            "reload" => play.Combat.CheckReload().AuthoredNotice == why.Why,
            _ => false,
        };

    private static double BufferWindow(Asked asked, Refusal why) =>
        why.Kind == RefusalKind.NotReady && asked.Do is "attack" or "reload" or "use" or "use-consumable" or "weapon" or "previous-weapon" or "next-weapon"
            ? InputBufferSeconds
            : 0d;

    private sealed class EmptySightRules : ISightRules
    {
        public string Self => "player";
        public void About(List<Thing> things) { }
    }
}
