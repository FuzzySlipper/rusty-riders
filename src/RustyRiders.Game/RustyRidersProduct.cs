using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Input;
using RustyRiders.Game.Developer;
using RustyRiders.Game.Held;
using RustyRiders.Game.Input;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Player;
using RustyRiders.Game.Run;
using RustyRiders.Game.Time;
using RustyRiders.Game.Ui;
using RustyWorlds.Developing;
using RustyWorlds.Moving;
using RustyWorlds.Presentation;
using RustyWorlds.Time;

namespace RustyRiders.Game;

/// <summary>
/// The product entry: lifecycle, and each update's composition of the walker's controls, gameplay actions, the scenes,
/// play in the current level, waiting-world <see cref="PlayTime"/>, shared <see cref="RustyWorlds.Presentation"/> pages,
/// and what is published.
/// </summary>
public sealed class RustyRidersProduct : IEngineProduct, IDebugCommandModuleSource
{
    private const string UiStreamId = "rusty-riders";
    private const string UiContract = "rusty.riders.hud";
    private static readonly Part inputPart = new("input");
    private static readonly Part snapshotPart = new("publish-snapshot");
    private static readonly Part hudPart = new("publish-hud");

    private readonly IEngineContext engine;
    private readonly Scenes scenes;
    private readonly Walker walker;
    private readonly TimeTuning timeTuning;
    private readonly PlayTime playTime;
    private readonly Play play;
    private readonly Expedition run;
    private readonly RidersActions input;
    private readonly RidersDeveloper developer;
    private readonly UiStream hud;
    private readonly UiProjectionPublisher projection;
    private readonly UiValueBuilder uiValues = new();
    private readonly UiFonts fonts;
    private double worldSeconds;
    private float moveMagnitude;
    private bool sprinting;
    private bool started;
    private bool paused;
    private bool inMenu = true;
    private bool sheetOpen;
    private bool hasPlayed;
    private bool disposed;
    private bool restarted;

    public RustyRidersProduct(ProductCreateContext context) : this(
        (context ?? throw new ArgumentNullException(nameof(context))).Engine, context.Jobs)
    { }

    internal RustyRidersProduct(IEngineContext engine, PreparationJobs jobs)
    {
        this.engine = engine;
        scenes = new Scenes(engine, jobs, LevelRules.Load(engine));
        WalkerTuning walking = WalkerTuning.Load(engine);
        walker = new Walker(engine, walking, BodyMotionDefinition.Load(engine), scenes.Current);
        play = new Play(engine, walker);
        run = new Expedition(engine, scenes, play, walker);
        timeTuning = TimeTuning.Load(engine);
        playTime = new PlayTime { Waits = scenes.CombatActive && !walker.Flying };
        play.BindRun(playTime, OnRiftTravel, run.DescribeRift);
        scenes.OnEntered(EnterScene);
        RegisterPlayTime();
        developer = new RidersDeveloper(engine, scenes, walker, play, playTime, () => worldSeconds, Publish);
        input = new RidersActions(
            engine,
            scenes,
            walker,
            play,
            playTime,
            timeTuning,
            ToggleFlight,
            RequestRestart,
            EnterScene,
            BeginBuildHold,
            ToggleMenuOrCloseScreen,
            ToggleInventoryScreen,
            ToggleHotbarScreen,
            ToggleSheetScreen,
            () => OpenScreen != ActiveScreen.None || !inMenu || hasPlayed,
            () => !inMenu);
        SyncControlFocus();
        EnterScene();
        engine.GameplayTime.SetRate(playTime.Rate); // opt in: every observation now updates
        hud = engine.Ui.OpenStream(new UiStreamRequest(UiStreamId, UiContract));
        projection = new UiProjectionPublisher(engine.Ui, hud);
        fonts = new UiFonts(engine);
    }

    internal Scenes Scenes => scenes;
    internal Walker Walker => walker;
    internal Play Play => play;
    internal Expedition Run => run;
    internal PlayTime PlayTime => playTime;
    internal TimeTuning TimeTuning => timeTuning;
    internal RidersActions Input => input;
    internal RidersDeveloper Developer => developer;
    internal double WorldSeconds => worldSeconds;
    internal bool InMenu => inMenu;

    internal ActiveScreen OpenScreen =>
        play.Handling?.HotbarOpen == true ? ActiveScreen.Hotbar
        : play.Handling?.PackOpen == true ? ActiveScreen.Inventory
        : sheetOpen ? ActiveScreen.Sheet
        : ActiveScreen.None;

    internal string OpenScreenId => OpenScreen switch
    {
        ActiveScreen.Inventory => "inventory",
        ActiveScreen.Hotbar => "hotbar",
        ActiveScreen.Sheet => "sheet",
        _ => "",
    };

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
        using Timings.Update timed = developer.BeginUpdate(update.Facts);
        ReloadHeld(update.ContentChanges);

        float hostSeconds = (float)update.Facts.HostElapsedSeconds;
        HandleLoadingIntents(update.Input);
        if (scenes.AdvanceLoading(out bool loadingJustFinished) || loadingJustFinished)
        {
            // While LoadingScreen builds or reveals the new level (and on the final tick it closes), keep gameplay
            // inputs clear so no keys held during the build hold leak into play.
            walker.ClearJump();
            moveMagnitude = 0f;
            sprinting = false;
            SyncControlFocus();
            SyncPlayTimeMode();
            engine.GameplayTime.SetRate(playTime.Rate);
            play.Combat.Present(update.Facts.HostElapsedSeconds);
            Publish(worldHeld: !playTime.Goes, steps: 0, hostSeconds: hostSeconds);
            return ProductUpdateResult.None;
        }

        bool wasInOverlay = inMenu || OpenScreen != ActiveScreen.None;
        StickFrame overlayStick = default;
        if (wasInOverlay)
        {
            // Keep tracking controller sticks and ScreenSet controls while a menu or overlay screen holds focus.
            overlayStick = walker.ReadInput(update.Input, hostSeconds, worldHeld: true);
        }
        HandleMenuIntents(update.Input);
        play.HandleUiIntents(update.Input);
        if (wasInOverlay && (inMenu || OpenScreen != ActiveScreen.None))
            input.DispatchScreen(() => !inMenu && OpenScreen == ActiveScreen.None);
        if (inMenu || OpenScreen != ActiveScreen.None || wasInOverlay)
        {
            if ((inMenu || OpenScreen != ActiveScreen.None) && !wasInOverlay)
                overlayStick = walker.ReadInput(update.Input, hostSeconds, worldHeld: true);
            play.Handling?.UpdateScreens(hostSeconds, overlayStick.ScreenStick);
            walker.ClearJump();
            moveMagnitude = 0f;
            sprinting = false;
            SyncControlFocus();
            SyncPlayTimeMode();
            engine.GameplayTime.SetRate(playTime.Rate);
            Publish(worldHeld: !playTime.Goes, steps: 0, hostSeconds: hostSeconds);
            return ProductUpdateResult.None;
        }

        // Hold world time and keep gameplay input suspended & cleared while a background level build is pending.
        if (scenes.Building)
        {
            walker.ClearJump();
            moveMagnitude = 0f;
            sprinting = false;
            SyncControlFocus();
            SyncPlayTimeMode();
            engine.GameplayTime.SetRate(playTime.Rate);
            play.Combat.Present(update.Facts.HostElapsedSeconds);
            Publish(worldHeld: true, steps: 0, hostSeconds: hostSeconds);
            return ProductUpdateResult.None;
        }

        // Restore focus if the previous update suspended on InputEventKind.Clear or a finished build.
        if (walker.Focus != DesiredControlFocus())
            SyncControlFocus();

        float delta = (float)update.Facts.FixedDeltaSeconds;
        bool worldHeldBefore = !playTime.Goes;

        // Consume update events split on InputEventKind.Clear so stick time is consumed at most once, edges dispatch
        // in chronological order through the single shared PlayerControls, and Clear cleanly suspends focus & presses.
        restarted = false;
        StickFrame stickFrame = default;
        bool suspendedByClear = false;
        using (inputPart.Time())
        {
            walker.BeginInput(hostSeconds);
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
                    play.Look();
                    if (input.Dispatch(() => restarted || inMenu || OpenScreen != ActiveScreen.None || paused || scenes.Building))
                    {
                        if (!restarted)
                        {
                            SyncControlFocus();
                            SyncPlayTimeMode();
                            engine.GameplayTime.SetRate(playTime.Rate);
                            Publish(worldHeld: !playTime.Goes, steps: 0, hostSeconds: hostSeconds);
                        }
                        return ProductUpdateResult.None;
                    }
                }
                if (isClear)
                {
                    string reason = events[i].ClearReason == InputClearReason.FocusLoss ? "another window" : "the window";
                    walker.SetFocus(ControlFocus.Suspended, input.Presses, reason);
                    input.Lose(reason);
                    moveMagnitude = 0f;
                    sprinting = false;
                    suspendedByClear = true;
                }
                sliceStart = sliceEnd;
            }
        }
        if (restarted) return ProductUpdateResult.None;

        FpsInputFrame frame = !suspendedByClear && stickFrame.Focus == ControlFocus.World && !walker.Flying
            ? stickFrame.WorldFrame
            : default;
        moveMagnitude = Math.Clamp(frame.Movement.Length(), 0f, 1f);
        sprinting = !suspendedByClear && !walker.Flying && walker.OnFoot.SprintOn && !walker.OnFoot.Crouched && !walker.OnFoot.WantsCrouch;
        if (suspendedByClear || stickFrame.Focus != ControlFocus.World || walker.Flying)
            walker.ClearJump();
        if (frame.Movement != System.Numerics.Vector2.Zero) run.Dismiss();

        SyncPlayTimeMode();
        bool building = scenes.Building; // the world holds, and nothing leaves the level, until the next is drawn
        uint steps = developer.Steps(playTime, update.Facts.AdmittedStepCount, update.Facts.HostElapsedSeconds);
        uint stepped = 0;
        bool fell = false;
        for (uint i = 0; i < steps && playTime.Goes && !fell; i++)
        {
            fell = play.Step(delta, frame, walker.JumpPending);
            worldSeconds += delta;
            stepped++;
            if (!fell)
            {
                developer.StepFollowedMind(delta);
                input.Stepped(delta);
            }
            playTime.Passed(delta);
        }
        if (stepped == 0)
        {
            input.Stepped(0);
            play.Combat.LooksAbout();
        }

        if (!building && (fell || play.Defeated)) Defeated(); // a hit can land while the world holds, as well as in a step
        play.Settle();
        if (!suspendedByClear && walker.Focus != DesiredControlFocus()) SyncControlFocus();
        if (stepped > 0) scenes.Current.Animate(worldSeconds);
        if (!building && scenes.Level is { } level && level.RiftAt(walker.Feet) is { } rift)
        {
            OnRiftTravel(level, rift);
            Publish(worldHeld: true, steps: (int)stepped, hostSeconds: hostSeconds, passedWorldSeconds: stepped * delta);
            return ProductUpdateResult.None;
        }
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
        bool worldHeld = !playTime.Goes && stepped == 0;
        play.Combat.Present(update.Facts.HostElapsedSeconds);
        Publish(worldHeld, (int)stepped, hostSeconds, stepped * delta);
        return ProductUpdateResult.None;
    }

    public void Pause()
    {
        if (!started || disposed) return;
        paused = true;
        walker.ClearJump();
        moveMagnitude = 0f;
        sprinting = false;
        SyncControlFocus();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    public void Resume()
    {
        if (!started || disposed) return;
        paused = false;
        walker.ClearJump();
        moveMagnitude = 0f;
        sprinting = false;
        SyncControlFocus();
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    public void Restart()
    {
        if (disposed) return;
        CloseAllScreens();
        developer.OnRestart();
        play.ResetPlayer();
        EnterScene();
        started = true;
        paused = false;
        SyncControlFocus();
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate); // a restart returns the Engine to realtime
        Publish();
    }

    public void Shutdown() => Dispose();

    /// <summary>Pack, hotbar, loading and menu claims made while a screen holds the game paused apply at once, and the facts follow.</summary>
    public void HandlePausedIntents(ReadOnlySpan<ProductInputEvent> intents)
    {
        if (!disposed && (HandleLoadingIntents(intents) | HandleMenuIntents(intents) | play.HandleUiIntents(intents)))
            Publish();
    }

    public void RegisterDebugCommands(IDebugCommandModuleRegistrar registrar)
    {
        developer.Register(registrar);
        registrar.Register(new LevelDebugCommands(
            () => scenes.Current,
            walker,
            EnterLevel,
            RebuildAs,
            RebuildSeed,
            RebuildFloorTexture,
            () => (scenes.Building, scenes.LastBuild),
            (tileset, layout, seed) => scenes.Travel(tileset, layout, seed),
            ReturnToLevel,
            EnterGallery,
            EnterRange,
            ExitRange,
            () => play.RespawnRangeTargets(),
            () => play.ResetRangeProps(),
            () => play.RefillRangeArmory(),
            SetWaitingWorldMode));
        registrar.Register(new PlayerDebugCommands(play.Vitals, walker, Publish));
        registrar.Register(new CombatDebugCommands(play.Combat, walker));
        registrar.Register(new EnemyDebugCommands(play.Enemies));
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
        developer.Following.LetGo();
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
        playTime.Holds("paused", () => paused, alsoByHand: false);
        playTime.Screen("menu", () => inMenu, Behind.Held);
        playTime.Screen("inventory", () => play.Handling?.PackOpen == true, Behind.Held);
        playTime.Screen("hotbar", () => play.Handling?.HotbarOpen == true, Behind.Held);
        playTime.Screen("sheet", () => sheetOpen, Behind.Held);
        playTime.Takes("movement", () => moveMagnitude > 0f, canAct: true);
        playTime.Takes("stance", () => walker.OnFoot.AboutTo, canAct: true);
        playTime.Takes("airborne", () => walker.Airborne || walker.JumpPending, canAct: true);
        playTime.Takes(RidersActions.ChangingHandsTakes, () => play.Combat.ChangingHands, canAct: true);
        playTime.Takes(RidersActions.CombatTakes, () => play.Combat.WantsActionTime);
        playTime.Takes("guard", () => play.Combat.GuardWantsTime);
        playTime.Takes(RidersActions.UsingTakes, () => play.Using);
        playTime.Changes("movement-pace", MovementPace);
        playTime.Changes("impact catch", () => walker.BodyMotion.HitstopRate);
    }

    /// <summary>
    /// Proportional analog movement slowdown when walking/sprinting with partial stick input and no action, wait or
    /// airborne state overrides it ("bullet time for everyone"). Always returns a strictly positive speed factor.
    /// </summary>
    private double MovementPace()
    {
        if (!playTime.Waits || playTime.ByHand || play.Busy) return 1d;
        bool airborne = walker.Airborne || walker.JumpPending;
        if (moveMagnitude <= 0f) return airborne && timeTuning.AirborneRate > 0d ? timeTuning.AirborneRate : 1d;
        double moving = sprinting ? timeTuning.SprintRate : timeTuning.WalkRate;
        double rate = timeTuning.HeldRate + (moving - timeTuning.HeldRate) * Math.Clamp(moveMagnitude, 0d, 1d);
        if (airborne) rate = Math.Max(rate, timeTuning.AirborneRate);
        return rate > 0d ? rate : 1d;
    }

    private void SyncPlayTimeMode() =>
        playTime.Waits = developer.WaitingWorldOverride ?? (scenes.CombatActive && !walker.Flying);

    private ControlFocus DesiredControlFocus() =>
        paused || scenes.Building ? ControlFocus.Suspended
        : inMenu || OpenScreen != ActiveScreen.None ? ControlFocus.Screen
        : walker.Flying ? ControlFocus.ExternalView
        : ControlFocus.World;

    private string ActiveScreenOwner() =>
        inMenu ? "menu"
        : OpenScreen switch
        {
            ActiveScreen.Inventory => "inventory",
            ActiveScreen.Hotbar => "hotbar",
            _ => "sheet",
        };

    private void SyncControlFocus(bool flightChanged = false)
    {
        ControlFocus next = DesiredControlFocus();
        switch (next)
        {
            case ControlFocus.Suspended:
                string suspendedOwner = paused ? "paused" : "building";
                walker.SetFocus(ControlFocus.Suspended, input.Presses, suspendedOwner);
                input.Lose(suspendedOwner);
                break;
            case ControlFocus.Screen:
                string screenOwner = ActiveScreenOwner();
                string screenSet = !inMenu && OpenScreen == ActiveScreen.Sheet ? RidersControls.SheetSet : RidersControls.ScreenSet;
                walker.SetFocus(ControlFocus.Screen, input.Presses, screenOwner);
                input.Lose(screenOwner, screenSet);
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

    private void OnRiftTravel(LevelScene level, RiftPoint rift)
    {
        run.Travel(level, rift);
        BeginBuildHold();
    }

    private void BeginBuildHold()
    {
        CloseAllScreens();
        walker.ClearJump();
        moveMagnitude = 0f;
        sprinting = false;
        playTime.Stop();
        walker.ReleaseInput();
        SyncControlFocus();
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    private void CloseAllScreens()
    {
        sheetOpen = false;
        play.Handling?.CloseScreens();
    }

    private void ToggleMenuOrCloseScreen()
    {
        if (play.Handling?.HotbarOpen == true)
            play.Handling.Arranging.Back();
        else if (play.Handling?.PackOpen == true)
            play.Handling.Search.Back();
        else if (sheetOpen)
            sheetOpen = false;
        else if (inMenu)
        {
            LeaveMenu();
            return;
        }
        else
        {
            EnterMenu();
            return;
        }
        FinishScreenChange();
    }

    private void ToggleInventoryScreen()
    {
        sheetOpen = false;
        play.Handling?.TogglePack();
        FinishScreenChange();
    }

    private void ToggleHotbarScreen()
    {
        sheetOpen = false;
        play.Handling?.ToggleHotbarArrange();
        FinishScreenChange();
    }

    private void ToggleSheetScreen()
    {
        play.Handling?.CloseScreens();
        sheetOpen = !sheetOpen;
        FinishScreenChange();
    }

    private void FinishScreenChange()
    {
        walker.ClearJump();
        moveMagnitude = 0f;
        sprinting = false;
        if (OpenScreen != ActiveScreen.None) playTime.Stop();
        SyncControlFocus();
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    private void ToggleFlight()
    {
        walker.ToggleFlight();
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

    private string ReturnToLevel()
    {
        scenes.ReturnToLevel();
        EnterScene();
        LeaveMenu();
        Publish();
        return scenes.Current.Status;
    }

    private string EnterGallery()
    {
        scenes.EnterGallery();
        EnterScene();
        LeaveMenu();
        Publish();
        return scenes.Current.Status;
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

    private string? RebuildSeed(int seed)
    {
        if (!scenes.ShowingLevel) return "Not in a level.";
        try
        {
            scenes.SetSeed(seed);
        }
        catch (Exception error) when (error is InvalidOperationException or EngineCallException)
        {
            return error.Message;
        }
        EnterScene();
        Publish();
        return null;
    }

    private string? RebuildFloorTexture(string? textureId)
    {
        if (!scenes.ShowingLevel) return "Not in a level.";
        try
        {
            scenes.SetFloorTexture(textureId);
        }
        catch (Exception error) when (error is InvalidOperationException or EngineCallException)
        {
            return error.Message;
        }
        EnterScene();
        Publish();
        return null;
    }

    private string? SetWaitingWorldMode(string mode)
    {
        if (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase))
            developer.WaitingWorldOverride = null;
        else if (string.Equals(mode, "on", StringComparison.OrdinalIgnoreCase))
            developer.WaitingWorldOverride = true;
        else if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
            developer.WaitingWorldOverride = false;
        else
            return "Waiting-world mode must be 'on', 'off', or 'auto'.";
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
        Publish();
        return null;
    }

    private bool HandleLoadingIntents(ReadOnlySpan<ProductInputEvent> intents)
    {
        bool changed = false;
        foreach (ProductInputEvent ev in intents)
            if (LoadingPage.Asks(ev)) changed |= scenes.Loading.GoOn();
        return changed;
    }

    /// <summary>
    /// Main and pause menu claims (intent <c>riders.menu</c>, contract <c>riders.menu.v1</c>): start or resume play,
    /// restart the run, enter debug scenes (Combat Range, Art Gallery), switch the active arm rig, open screens, or quit.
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
                            scenes.ReturnToLevel();
                        play.ResetPlayer();
                        EnterScene();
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
                    case "openInventory":
                        if (!inMenu && !scenes.Building)
                        {
                            sheetOpen = false;
                            if (play.Handling?.PackOpen != true) play.Handling?.TogglePack();
                            FinishScreenChange();
                        }
                        changed = true;
                        break;
                    case "openSheet":
                        if (!inMenu && !scenes.Building)
                        {
                            play.Handling?.CloseScreens();
                            sheetOpen = true;
                            FinishScreenChange();
                        }
                        changed = true;
                        break;
                    case "toggleInventory":
                        if (!inMenu && !scenes.Building) ToggleInventoryScreen();
                        changed = true;
                        break;
                    case "toggleSheet":
                        if (!inMenu && !scenes.Building) ToggleSheetScreen();
                        changed = true;
                        break;
                    case "closeScreen":
                        if (OpenScreen != ActiveScreen.None)
                        {
                            CloseAllScreens();
                            FinishScreenChange();
                        }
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
        CloseAllScreens();
        hasPlayed = true;
        walker.ClearJump();
        moveMagnitude = 0f;
        sprinting = false;
        SyncControlFocus();
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    private void EnterMenu()
    {
        inMenu = true;
        CloseAllScreens();
        walker.ClearJump();
        moveMagnitude = 0f;
        sprinting = false;
        playTime.Stop();
        SyncControlFocus();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    /// <summary>Rebuilds the current level as another build (developer override); returns why it could not, or null.</summary>
    private string? RebuildAs(string build)
    {
        string[] builds = [LevelSettings.TilesBuild, LevelSettings.ShellsBuild, LevelSettings.SweepsBuild, LevelSettings.KitBuild, LevelSettings.VoxelsBuild];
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
        CloseAllScreens();
        run.EnterScene();
        developer.OnSceneChanged();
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
        CloseAllScreens();
        run.Fell();
        walker.ClearJump();
        moveMagnitude = 0f;
        sprinting = false;
        playTime.Stop();
        input.Forget();
        SyncControlFocus();
        SyncPlayTimeMode();
        engine.GameplayTime.SetRate(playTime.Rate);
    }

    private void Publish() => Publish(!playTime.Goes, steps: 0, hostSeconds: 0f, passedWorldSeconds: 0d);

    private void Publish(bool worldHeld, int steps = 0, float hostSeconds = 0f, double passedWorldSeconds = 0d)
    {
        developer.Look(passedWorldSeconds, hostSeconds);
        play.Look();
        using (snapshotPart.Time())
        {
            if (scenes.Level is { } level)
                level.ShowPlan = developer.IsPlanOverlayOn;
            engine.Graphics.PublishSnapshot([.. scenes.Current.Facts, .. play.Facts()]);
            play.Enemies.Animate(); // animation instances bind to bodies in the published snapshot
            play.Combat.Animate(); // held motion tweens play over looks in the published snapshot
            walker.Publish(worldSeconds, worldHeld);
        }
        developer.DrawOverlays(steps);
        using (hudPart.Time())
        {
            uiValues.Clear();
            uint root = Hud.Write(uiValues, scenes.Current, scenes.Loading, walker, playTime, worldSeconds, play, run, fonts,
                new MenuFacts(inMenu, hasPlayed, scenes.SceneId, engine.Host.Read().ExitAvailable, OpenScreenId));
            projection.Publish(uiValues, root);
        }
    }
}
