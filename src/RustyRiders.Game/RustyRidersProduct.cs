using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Input;
using RustyRiders.Game.Developer;
using RustyRiders.Game.Input;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Player;
using RustyRiders.Game.Run;
using RustyRiders.Game.Time;
using RustyRiders.Game.Ui;
using RustyWorlds.Moving;
using RustyWorlds.Time;

namespace RustyRiders.Game;

/// <summary>
/// The product entry: lifecycle, and each update's composition of the walker's controls, gameplay actions, the scenes,
/// play in the current level, waiting-world <see cref="PlayTime"/> and what is published.
/// </summary>
public sealed class RustyRidersProduct : IEngineProduct, IDebugCommandModuleSource
{
    private const string UiStreamId = "rusty-riders";
    private const string UiContract = "rusty.riders.hud";

    private readonly IEngineContext engine;
    private readonly Scenes scenes;
    private readonly Walker walker;
    private readonly TimeTuning timeTuning;
    private readonly PlayTime playTime;
    private readonly Play play;
    private readonly Expedition run;
    private readonly RidersActions input;
    private readonly UiStream hud;
    private readonly UiFonts fonts;
    private double worldSeconds;
    private float moveMagnitude;
    private bool sprinting;
    private bool started;
    private bool paused;
    private bool inMenu = true;
    private bool hasPlayed;
    private bool disposed;
    private bool jumpPending;
    private bool restarted;

    public RustyRidersProduct(ProductCreateContext context) : this(
        (context ?? throw new ArgumentNullException(nameof(context))).Engine, context.Jobs)
    { }

    internal RustyRidersProduct(IEngineContext engine, PreparationJobs jobs)
    {
        this.engine = engine;
        scenes = new Scenes(engine, jobs, LevelRules.Load(engine));
        WalkerTuning walking = WalkerTuning.Load(engine);
        walker = new Walker(engine, walking, HeadBobFile.Load(engine), scenes.Current);
        play = new Play(engine, walker, walking.Radius);
        run = new Expedition(engine, scenes, play, walker);
        timeTuning = TimeTuning.Load(engine);
        playTime = new PlayTime { Waits = scenes.CombatActive && !walker.Flying };
        RegisterPlayTime();
        input = new RidersActions(engine, scenes, walker, play, playTime, timeTuning, ToggleFlight, RequestRestart, EnterScene);
        SyncControlFocus();
        EnterScene();
        engine.GameplayTime.SetRate(playTime.Rate); // opt in: every observation now updates
        hud = engine.Ui.OpenStream(new UiStreamRequest(UiStreamId, UiContract));
        fonts = new UiFonts(engine);
    }

    internal Scenes Scenes => scenes;
    internal Walker Walker => walker;
    internal Play Play => play;
    internal Expedition Run => run;
    internal PlayTime PlayTime => playTime;
    internal TimeTuning TimeTuning => timeTuning;
    internal RidersActions Input => input;
    internal double WorldSeconds => worldSeconds;
    internal bool InMenu => inMenu;

    public void Start()
    {
        if (disposed) return;
        started = true;
        paused = false;
        SyncControlFocus();
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
        Publish();
    }

    public ProductUpdateResult Update(ProductUpdate update)
    {
        if (!started || paused || disposed) return ProductUpdateResult.None;
        ReloadHeld(update.ContentChanges);
        if (scenes.Advance()) EnterScene(); // a level built in the background is drawn: play moves into it

        float hostSeconds = (float)update.Facts.HostElapsedSeconds;
        bool wasInMenu = inMenu;
        if (wasInMenu)
        {
            // Keep tracking controller sticks in Screen focus before processing menu close so a held stick latches on return.
            walker.ReadInput(update.Input, hostSeconds, worldHeld: true);
        }
        HandleMenuIntents(update.Input);
        if (inMenu || wasInMenu)
        {
            if (inMenu && !wasInMenu)
                walker.ReadInput(update.Input, hostSeconds, worldHeld: true);
            jumpPending = false;
            moveMagnitude = 0f;
            sprinting = false;
            play.HandleIntents(update.Input);
            SyncControlFocus();
            SyncPlayTimeMode();
            engine.GameplayTime.SetRate(playTime.Rate);
            Publish();
            return ProductUpdateResult.None;
        }

        // Restore focus if the previous update suspended on InputEventKind.Clear.
        if (walker.Focus != DesiredControlFocus())
            SyncControlFocus();

        float delta = (float)update.Facts.FixedDeltaSeconds;
        bool worldHeldBefore = !playTime.Goes;

        // Consume update events split on InputEventKind.Clear so stick time is consumed at most once, edges dispatch
        // in chronological order through the single shared PlayerControls, and Clear cleanly suspends focus & presses.
        restarted = false;
        walker.BeginInput(hostSeconds);
        StickFrame stickFrame = default;
        bool jumpThisFrame = false;
        bool suspendedByClear = false;
        ReadOnlySpan<ProductInputEvent> events = update.Input;
        int sliceStart = 0;
        for (int i = 0; i <= events.Length; i++)
        {
            bool isClear = i < events.Length && events[i].Kind == InputEventKind.Clear;
            if (i < events.Length && !isClear) continue;

            int sliceEnd = isClear ? i + 1 : i;
            bool isLastSlice = sliceEnd == events.Length;
            ReadOnlySpan<ProductInputEvent> slice = events[sliceStart..sliceEnd];
            if (slice.Length > 0 || sliceStart == 0)
            {
                if (suspendedByClear)
                {
                    SyncControlFocus();
                    suspendedByClear = false;
                }
                stickFrame = walker.ReadInputSlice(slice, consumeInterval: isLastSlice && !isClear, worldHeld: worldHeldBefore);
                if (stickFrame.Focus == ControlFocus.World)
                    jumpThisFrame |= stickFrame.Raw.JumpPressed;
                if (input.Dispatch(() => restarted || inMenu || paused))
                    return ProductUpdateResult.None;
            }
            if (isClear)
            {
                string reason = events[i].ClearReason == InputClearReason.FocusLoss ? "another window" : "the window";
                walker.SetFocus(ControlFocus.Suspended, input.Presses, reason);
                input.Lose(reason);
                jumpPending = false;
                jumpThisFrame = false;
                moveMagnitude = 0f;
                sprinting = false;
                suspendedByClear = true;
            }
            sliceStart = sliceEnd;
        }
        if (restarted) return ProductUpdateResult.None;

        FpsInputFrame frame = !suspendedByClear && stickFrame.Focus == ControlFocus.World && !walker.Flying
            ? stickFrame.WorldFrame
            : default;
        moveMagnitude = Math.Clamp(frame.Movement.Length(), 0f, 1f);
        sprinting = !suspendedByClear && !walker.Flying && walker.OnFoot.SprintOn && !walker.OnFoot.Crouched && !walker.OnFoot.WantsCrouch;
        if (!suspendedByClear && stickFrame.Focus == ControlFocus.World && !walker.Flying)
            jumpPending |= jumpThisFrame;
        else
            jumpPending = false;
        if (frame.Movement != System.Numerics.Vector2.Zero) run.Dismiss();

        play.HandleIntents(update.Input);

        SyncPlayTimeMode();
        bool building = scenes.Building; // the world holds, and nothing leaves the level, until the next is drawn
        uint steps = playTime.Steps(update.Facts.AdmittedStepCount);
        uint stepped = 0;
        bool fell = false;
        for (uint i = 0; i < steps && playTime.Goes && !fell; i++)
        {
            fell = play.Step(delta, frame, jumpPending);
            jumpPending = false;
            worldSeconds += delta;
            stepped++;
            if (!fell) input.Stepped(delta);
            playTime.Passed(delta);
        }
        if (stepped == 0) input.Stepped(0);

        if (!building && (fell || play.Vitals.Defeated)) Defeated(); // a hit can land while the world holds, as well as in a step
        play.Settle();
        if (stepped > 0) scenes.Current.Animate(worldSeconds);
        if (!building && scenes.Level is { } level && level.RiftAt(walker.Feet) is { } rift)
        {
            run.Travel(level, rift);
            jumpPending = false;
            moveMagnitude = 0f;
            sprinting = false;
            SyncPlayTimeMode();
            engine.GameplayTime.SetRate(playTime.Rate);
            Publish();
            return ProductUpdateResult.None;
        }
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
        bool worldHeld = !playTime.Goes && stepped == 0;
        walker.Present(update.Facts.HostElapsedSeconds, worldHeld);
        play.Combat.Present(update.Facts.HostElapsedSeconds);
        Publish(worldHeld);
        return ProductUpdateResult.None;
    }

    public void Pause()
    {
        if (!started || disposed) return;
        paused = true;
        jumpPending = false;
        moveMagnitude = 0f;
        sprinting = false;
        SyncControlFocus();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    public void Resume()
    {
        if (!started || disposed) return;
        paused = false;
        jumpPending = false;
        moveMagnitude = 0f;
        sprinting = false;
        SyncControlFocus();
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    public void Restart()
    {
        if (disposed) return;
        play.ResetPlayer();
        walker.Reset();
        jumpPending = false;
        moveMagnitude = 0f;
        sprinting = false;
        playTime.Stop();
        input.Forget();
        started = true;
        paused = false;
        SyncControlFocus();
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate); // a restart returns the Engine to realtime
        Publish();
    }

    public void Shutdown() => Dispose();

    /// <summary>Inventory and menu claims made while a screen holds the game paused apply at once, and the facts follow.</summary>
    public void HandlePausedIntents(ReadOnlySpan<ProductInputEvent> intents)
    {
        if (!disposed && (HandleMenuIntents(intents) | play.HandleIntents(intents))) Publish();
    }

    public void RegisterDebugCommands(IDebugCommandModuleRegistrar registrar)
    {
        registrar.Register(new LevelDebugCommands(() => scenes.Current, walker, EnterLevel, RebuildAs, () => (scenes.Building, scenes.LastBuild), scenes.Travel,
            EnterRange, ExitRange, () => play.RespawnRangeTargets(), () => play.ResetRangeProps()));
        registrar.Register(new PlayerDebugCommands(play.Vitals, walker, Publish));
        registrar.Register(new CombatDebugCommands(play.Combat, walker));
        registrar.Register(new EnemyDebugCommands(play.Enemies, walker));
        registrar.Register(new MemoryDebugCommands());
        registrar.Register(new ItemDebugCommands(play.Inventory, play.Pickups, play.Loot, play.Items, walker));
        HeldMotionDebugCommands motionViewer = new(play.Combat, Publish, play.Combat.LookUses());
        registrar.Register(motionViewer);
        registrar.Register(new InspectionTargetsDebugModule(engine.Graphics, play.Combat.View.Targets));
        registrar.Register(new Developer.Workbench.HeldWorkbench(engine.ContentSource, play.Combat, motionViewer, Publish).Module());
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        input.Dispose();
        walker.Dispose();
        run.Dispose();
        play.Dispose();
        scenes.Dispose();
        hud.Dispose();
        fonts.Dispose();
    }

    private void RegisterPlayTime()
    {
        playTime.Holds("building", () => scenes.Building);
        playTime.Holds("menu", () => inMenu, alsoByHand: true);
        playTime.Holds("paused", () => paused, alsoByHand: false);
        playTime.Takes("movement", () => moveMagnitude > 0f, canAct: true);
        playTime.Takes("stance", () => walker.OnFoot.AboutTo, canAct: true);
        playTime.Takes("airborne", () => walker.Airborne || jumpPending, canAct: true);
        playTime.Takes(RidersActions.CombatTakes, () => play.Combat.Busy);
        playTime.Takes(RidersActions.UsingTakes, () => play.Using);
        playTime.Changes("movement-pace", MovementPace);
    }

    /// <summary>
    /// Proportional analog movement slowdown when walking/sprinting with partial stick input and no action, wait or
    /// airborne state overrides it ("bullet time for everyone"). Always returns a strictly positive speed factor.
    /// </summary>
    private double MovementPace()
    {
        if (!playTime.Waits || playTime.ByHand || play.Busy) return 1d;
        bool airborne = walker.Airborne || jumpPending;
        if (moveMagnitude <= 0f) return airborne && timeTuning.AirborneRate > 0d ? timeTuning.AirborneRate : 1d;
        double moving = sprinting ? timeTuning.SprintRate : timeTuning.WalkRate;
        double rate = timeTuning.HeldRate + (moving - timeTuning.HeldRate) * Math.Clamp(moveMagnitude, 0d, 1d);
        if (airborne) rate = Math.Max(rate, timeTuning.AirborneRate);
        return rate > 0d ? rate : 1d;
    }

    private void SyncPlayTimeMode() => playTime.Waits = scenes.CombatActive && !walker.Flying;

    private ControlFocus DesiredControlFocus() =>
        paused ? ControlFocus.Suspended
        : inMenu ? ControlFocus.Screen
        : walker.Flying ? ControlFocus.ExternalView
        : ControlFocus.World;

    private void SyncControlFocus(bool flightChanged = false)
    {
        ControlFocus next = DesiredControlFocus();
        switch (next)
        {
            case ControlFocus.Suspended:
                walker.SetFocus(ControlFocus.Suspended, input.Presses, "paused");
                input.Lose("paused");
                break;
            case ControlFocus.Screen:
                walker.SetFocus(ControlFocus.Screen, input.Presses, "menu");
                input.Lose("menu");
                break;
            case ControlFocus.ExternalView:
                walker.SetFocus(ControlFocus.ExternalView, ownerName: "the flying view");
                if (flightChanged) input.DropForExternalView("the flying view");
                else input.Regain();
                break;
            default:
                walker.SetFocus(ControlFocus.World, flightChanged ? null : input.Presses);
                if (flightChanged) input.DropForExternalView("the flying view");
                else input.Regain();
                break;
        }
    }

    private void ToggleFlight()
    {
        walker.ToggleFlight();
        jumpPending = false;
        moveMagnitude = 0f;
        sprinting = false;
        SyncControlFocus(flightChanged: true);
        SyncPlayTimeMode();
    }

    private void RequestRestart()
    {
        restarted = true;
        Restart();
    }

    // An edited held-presentation file under rusty dev reloads into the running game; what cannot is reported.
    private void ReloadHeld(ReadOnlySpan<ContentChange> changes)
    {
        HashSet<string> changed = [];
        foreach (ContentChange change in changes)
            if (Held.HeldCatalog.Files.Contains(change.Path) || change.Path.StartsWith(Held.HeldCatalog.GripsDirectory, StringComparison.Ordinal)) changed.Add(change.Path);
        if (changed.Count == 0) return;
        foreach (string problem in play.Combat.ReloadHeld(changed)) Console.Error.WriteLine($"Held presentation {problem}");
        Publish();
    }

    private string EnterRange()
    {
        scenes.EnterRange(play.Mechanics);
        EnterScene();
        LeaveMenu();
        Publish();
        return scenes.Current.Status;
    }

    private string ExitRange()
    {
        scenes.ReturnToLevel();
        EnterScene();
        LeaveMenu();
        Publish();
        return scenes.Current.Status;
    }

    /// <summary>Builds and enters a level (developer override); returns why it could not, or null.</summary>
    private string? EnterLevel(string tileset, string layout, int seed)
    {
        try
        {
            scenes.GoTo(tileset, layout, seed);
        }
        catch (Exception error) when (error is InvalidOperationException or EngineCallException)
        {
            return error.Message;
        }
        EnterScene();
        LeaveMenu();
        Publish();
        return null;
    }

    /// <summary>
    /// Main and pause menu claims (intent <c>riders.menu</c>, contract <c>riders.menu.v1</c>): start or resume play,
    /// restart the run, enter debug scenes (Combat Range, Art Gallery), switch the active arm rig, open the menu, or quit.
    /// </summary>
    private bool HandleMenuIntents(ReadOnlySpan<ProductInputEvent> intents)
    {
        bool changed = false;
        foreach (ProductInputEvent ev in intents)
        {
            if (ev.Kind is not (InputEventKind.DirectProductPayload or InputEventKind.MappedProductPayload)
                || !ev.Intent.Span.SequenceEqual("riders.menu"u8) || !ev.PayloadContract.Span.SequenceEqual("riders.menu.v1"u8)) continue;
            try
            {
                using JsonDocument payload = JsonDocument.Parse(ev.PayloadData);
                JsonElement root = payload.RootElement;
                if (!root.TryGetProperty("action", out JsonElement action)) continue;
                switch (action.GetString())
                {
                    case "play":
                        if (!scenes.ShowingLevel)
                        {
                            scenes.ReturnToLevel();
                            EnterScene();
                        }
                        LeaveMenu();
                        changed = true;
                        break;
                    case "resume":
                        LeaveMenu();
                        changed = true;
                        break;
                    case "restart":
                        if (!scenes.ShowingLevel)
                        {
                            scenes.ReturnToLevel();
                            EnterScene();
                        }
                        play.ResetPlayer();
                        walker.Reset();
                        playTime.Stop();
                        input.Forget();
                        LeaveMenu();
                        changed = true;
                        break;
                    case "range":
                        if (!scenes.ShowingRange)
                        {
                            scenes.EnterRange(play.Mechanics);
                            EnterScene();
                        }
                        LeaveMenu();
                        changed = true;
                        break;
                    case "gallery":
                        if (!scenes.ShowingGallery)
                        {
                            scenes.EnterGallery();
                            EnterScene();
                        }
                        LeaveMenu();
                        changed = true;
                        break;
                    case "armRig" when root.TryGetProperty("rig", out JsonElement rig) && rig.GetString() is { } rigId:
                        play.Combat.View.ShowRig(rigId);
                        changed = true;
                        break;
                    case "openMenu":
                        EnterMenu();
                        changed = true;
                        break;
                    case "quit":
                        if (engine.Host.Read().ExitAvailable)
                            engine.Host.RequestExit(new HostExitRequest(0));
                        changed = true;
                        break;
                }
            }
            catch (JsonException)
            {
                // A malformed claim changes nothing.
            }
        }
        return changed;
    }

    private void LeaveMenu()
    {
        inMenu = false;
        hasPlayed = true;
        jumpPending = false;
        moveMagnitude = 0f;
        sprinting = false;
        SyncControlFocus();
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    private void EnterMenu()
    {
        inMenu = true;
        jumpPending = false;
        moveMagnitude = 0f;
        sprinting = false;
        playTime.Stop();
        SyncControlFocus();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    /// <summary>Rebuilds the current level as another build (developer override); returns why it could not, or null.</summary>
    private string? RebuildAs(string build)
    {
        string[] builds = [LevelSettings.TilesBuild, LevelSettings.ShellsBuild, LevelSettings.SweepsBuild, LevelSettings.KitBuild];
        if (!builds.Contains(build)) return $"Builds are {string.Join(", ", builds)}.";
        if (!scenes.ShowingLevel) return "Not in a level.";
        try
        {
            scenes.SetBuild(build);
        }
        catch (Exception error) when (error is InvalidOperationException or EngineCallException)
        {
            return error.Message;
        }
        EnterScene();
        Publish();
        return null;
    }

    /// <summary>Play takes up the current scene at the run's depth and the walker stands at its spawn.</summary>
    private void EnterScene()
    {
        run.EnterScene();
        jumpPending = false;
        moveMagnitude = 0f;
        sprinting = false;
        playTime.Stop();
        SyncControlFocus();
        SyncPlayTimeMode();
        input.Forget();
    }

    /// <summary>The player has fallen: the run ends (its haul lost) and the next begins, with the world held.</summary>
    private void Defeated()
    {
        run.Fell();
        jumpPending = false;
        moveMagnitude = 0f;
        sprinting = false;
        playTime.Stop();
        input.Forget();
        SyncControlFocus();
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    private void Publish() => Publish(!playTime.Goes);

    private void Publish(bool worldHeld)
    {
        engine.Graphics.PublishSnapshot([.. scenes.Current.Facts, .. play.Facts()]);
        play.Enemies.Animate(); // animation instances bind to bodies in the published snapshot
        play.Combat.Animate(); // held motion tweens play over looks in the published snapshot
        walker.Publish(worldSeconds, worldHeld);
        engine.Ui.PublishProjection(new UiProjection(hud, Hud.Create(scenes.Current, walker, playTime, worldSeconds, play, run, fonts,
            new MenuFacts(inMenu, hasPlayed, scenes.SceneId, engine.Host.Read().ExitAvailable))));
    }
}
