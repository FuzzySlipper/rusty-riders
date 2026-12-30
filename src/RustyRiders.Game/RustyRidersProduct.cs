using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Input;
using RustyRiders.Game.Developer;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Player;
using RustyRiders.Game.Run;
using RustyRiders.Game.Time;
using RustyRiders.Game.Ui;

namespace RustyRiders.Game;

/// <summary>
/// The product entry: lifecycle, and each update's composition of the walker's controls, the scenes, play in the current
/// level, gameplay time and what is published.
/// </summary>
public sealed class RustyRidersProduct : IEngineProduct, IDebugCommandModuleSource
{
    private const string UiStreamId = "rusty-riders";
    private const string UiContract = "rusty.riders.hud";

    private readonly IEngineContext engine;
    private readonly Scenes scenes;
    private readonly Walker walker;
    private readonly TimeFlow time;
    private readonly Play play;
    private readonly Expedition run;
    private readonly UiStream hud;
    private readonly UiFonts fonts;
    private double sampleTime;
    private bool started;
    private bool paused;
    private bool inMenu = true;
    private bool hasPlayed;
    private bool disposed;
    private bool jumpPending;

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
        EnterScene();
        time = new TimeFlow(engine, TimeTuning.Load(engine));
        hud = engine.Ui.OpenStream(new UiStreamRequest(UiStreamId, UiContract));
        fonts = new UiFonts(engine);
    }

    internal Scenes Scenes => scenes;
    internal Walker Walker => walker;
    internal Play Play => play;
    internal Expedition Run => run;
    internal TimeFlow Time => time;
    internal bool InMenu => inMenu;

    public void Start()
    {
        if (disposed) return;
        started = true;
        paused = false;
        Publish();
    }

    public ProductUpdateResult Update(ProductUpdate update)
    {
        if (!started || paused || disposed) return ProductUpdateResult.None;
        foreach (ProductInputEvent input in update.Input)
        {
            if (input.Kind == InputEventKind.Clear) jumpPending = false;
        }
        ReloadHeld(update.ContentChanges);
        time.Observe(update.Facts);
        if (scenes.Advance()) EnterScene(); // a level built in the background is drawn: play moves into it
        bool wasInMenu = inMenu;
        HandleMenuIntents(update.Input);
        if (inMenu || wasInMenu)
        {
            walker.Input.Physical.Clear();
            jumpPending = false;
            play.HandleIntents(update.Input);
            sampleTime = time.WorldSeconds;
            time.Hold();
            Publish();
            return ProductUpdateResult.None;
        }
        float delta = (float)update.Facts.FixedDeltaSeconds;
        // Look and controls in host time, so they stay live while the world holds; the body per admitted step.
        FpsInputFrame frame = walker.ReadInput(update.Input, (float)update.Facts.HostElapsedSeconds);
        PhysicalInputState physical = walker.Input.Physical;
        if (physical.Pressed(KeyboardControl.KeyH))
        {
            Restart();
            return ProductUpdateResult.None;
        }
        if (DeveloperKeys(physical)) EnterScene();
        bool building = scenes.Building; // the world holds, and nothing leaves the level, until the next is drawn
        play.HandleIntents(update.Input);
        if (physical.Pressed(KeyboardControl.KeyF)) walker.ToggleFlight();
        jumpPending |= frame.JumpPressed;
        if (frame.Movement != System.Numerics.Vector2.Zero) run.Dismiss();
        float actionSeconds = play.Act(physical, scenes.CombatActive);
        bool fell = false;
        for (uint step = 0; step < update.Facts.AdmittedStepCount && !fell; step++)
        {
            fell = play.Step(delta, frame, jumpPending);
            jumpPending = false;
        }
        if (!building && (fell || play.Vitals.Defeated)) Defeated(); // a hit can land while the world holds, as well as in a step
        play.Settle();
        if (update.Facts.AdmittedStepCount > 0) scenes.Current.Animate(time.WorldSeconds);
        if (!building && scenes.Level is { } level && level.RiftAt(walker.Feet) is { } rift)
        {
            run.Travel(level, rift);
            jumpPending = false;
            Publish();
            return ProductUpdateResult.None;
        }
        sampleTime = time.WorldSeconds;
        if (scenes.Building) time.Hold();
        else time.Choose(new TimeDemand(!scenes.ShowingLevel || walker.Flying, frame.Movement.Length(), frame.SprintHeld && !frame.CrouchHeld,
            walker.Airborne || jumpPending, physical.Pressed(KeyboardControl.KeyT), actionSeconds));
        walker.Present(update.Facts.HostElapsedSeconds);
        play.Combat.Present(update.Facts.HostElapsedSeconds);
        Publish();
        return ProductUpdateResult.None;
    }

    public void Pause()
    {
        if (!started || disposed) return;
        paused = true;
        walker.Input.Physical.Clear();
        jumpPending = false;
    }

    public void Resume()
    {
        if (started && !disposed) paused = false;
    }

    public void Restart()
    {
        if (disposed) return;
        play.ResetPlayer();
        walker.Reset();
        jumpPending = false;
        time.Hold(); // a restart returns the Engine to realtime
        started = true;
        paused = false;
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

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        walker.Dispose();
        run.Dispose();
        play.Dispose();
        scenes.Dispose();
        hud.Dispose();
        fonts.Dispose();
    }

    /// <summary>
    /// G toggles the gallery and K toggles the combat test range at once (true: play takes up the new scene); in a level
    /// N takes the next seed, B the next build and V the next floor texture, built in the background.
    /// </summary>
    private bool DeveloperKeys(PhysicalInputState physical)
    {
        if (physical.Pressed(KeyboardControl.KeyG))
        {
            scenes.ToggleGallery();
            return true;
        }
        if (physical.Pressed(KeyboardControl.KeyK))
        {
            scenes.ToggleRange(play.Mechanics);
            return true;
        }
        if (!scenes.ShowingLevel) return false;
        if (physical.Pressed(KeyboardControl.KeyN)) scenes.NextSeed();
        else if (physical.Pressed(KeyboardControl.KeyB)) scenes.NextBuild();
        else if (physical.Pressed(KeyboardControl.KeyV)) scenes.NextFloorTexture();
        return false;
    }

    private string EnterRange()
    {
        scenes.EnterRange(play.Mechanics);
        EnterScene();
        inMenu = false;
        hasPlayed = true;
        Publish();
        return scenes.Current.Status;
    }

    private string ExitRange()
    {
        scenes.ReturnToLevel();
        EnterScene();
        inMenu = false;
        hasPlayed = true;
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
        inMenu = false;
        hasPlayed = true;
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
        foreach (ProductInputEvent input in intents)
        {
            if (input.Kind is not (InputEventKind.DirectProductPayload or InputEventKind.MappedProductPayload)
                || !input.Intent.Span.SequenceEqual("riders.menu"u8) || !input.PayloadContract.Span.SequenceEqual("riders.menu.v1"u8)) continue;
            try
            {
                using JsonDocument payload = JsonDocument.Parse(input.PayloadData);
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
                        inMenu = false;
                        hasPlayed = true;
                        walker.Input.Physical.Clear();
                        changed = true;
                        break;
                    case "resume":
                        inMenu = false;
                        hasPlayed = true;
                        walker.Input.Physical.Clear();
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
                        jumpPending = false;
                        time.Hold();
                        inMenu = false;
                        hasPlayed = true;
                        walker.Input.Physical.Clear();
                        changed = true;
                        break;
                    case "range":
                        if (!scenes.ShowingRange)
                        {
                            scenes.EnterRange(play.Mechanics);
                            EnterScene();
                        }
                        inMenu = false;
                        hasPlayed = true;
                        walker.Input.Physical.Clear();
                        changed = true;
                        break;
                    case "gallery":
                        if (!scenes.ShowingGallery)
                        {
                            scenes.EnterGallery();
                            EnterScene();
                        }
                        inMenu = false;
                        hasPlayed = true;
                        walker.Input.Physical.Clear();
                        changed = true;
                        break;
                    case "armRig" when root.TryGetProperty("rig", out JsonElement rig) && rig.GetString() is { } rigId:
                        play.Combat.View.ShowRig(rigId);
                        changed = true;
                        break;
                    case "openMenu":
                        inMenu = true;
                        walker.Input.Physical.Clear();
                        jumpPending = false;
                        time.Hold();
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
    }

    /// <summary>The player has fallen: the run ends (its haul lost) and the next begins, with the world held.</summary>
    private void Defeated()
    {
        run.Fell();
        jumpPending = false;
        time.Hold();
    }

    private void Publish()
    {
        engine.Graphics.PublishSnapshot([.. scenes.Current.Facts, .. play.Facts()]);
        play.Enemies.Animate(); // animation instances bind to bodies in the published snapshot
        play.Combat.Animate(); // held motion tweens play over looks in the published snapshot
        walker.Publish(sampleTime);
        engine.Ui.PublishProjection(new UiProjection(hud, Hud.Create(scenes.Current, walker, time, play, run, fonts,
            new MenuFacts(inMenu, hasPlayed, scenes.SceneId, engine.Host.Read().ExitAvailable))));
    }
}
