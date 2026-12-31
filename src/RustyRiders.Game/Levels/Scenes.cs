using Rusty.Engine;
using RustyRiders.Game.Gallery;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Player;
using RustyRiders.Game.Range;
using RustyWorlds.Loading;

namespace RustyRiders.Game.Levels;

/// <summary>
/// Which scene is current and how the next is built: a generated level from the level settings and seed (rejecting
/// unplayable seeds), the combat range, or the gallery. Travel and the developer keys build the next level in the
/// background (<see cref="LevelBuild"/>) wrapped in <see cref="RustyWorlds.Loading.LoadingScreen"/> so the player sees
/// progress and the current scene stays whole until the next is drawn. Either way the old scene is then disposed.
/// </summary>
internal sealed class Scenes : IDisposable
{
    // How long an update may spend making a background level's meshes; one band is made each update at least.
    private const double BuildSecondsPerUpdate = .002;

    private readonly IEngineContext engine;
    private readonly PreparationJobs jobs;
    private readonly LevelRules rules;
    private readonly SceneAtmosphere atmosphere;
    private readonly LoadingScreen loading = new();
    private LevelBuild? pending;
    private LevelScene? readyBuilt;
    private LevelSettings readySettings = null!;
    private int readySeed;
    private string readyReport = "";
    private Action? onSceneEntered;

    internal Scenes(IEngineContext engine, PreparationJobs jobs, LevelRules rules)
    {
        this.engine = engine;
        this.jobs = jobs;
        this.rules = rules;
        atmosphere = new SceneAtmosphere(engine);
        Settings = LevelSettings.Load(engine);
        int seed = Settings.Seed;
        Current = LevelBuild.Now(engine, rules, Settings, ref seed);
        Seed = seed;
        Level!.Show();
        atmosphere.Apply(Level.Atmosphere ?? rules.Atmosphere);
    }

    internal IWalkScene Current { get; private set; }
    internal LevelRules Rules => rules;
    internal LevelSettings Settings { get; private set; }
    internal int Seed { get; private set; }
    internal LoadingScreen Loading => loading;
    internal bool ShowingLevel => Current is LevelScene;
    internal bool ShowingRange => Current is RangeScene;
    internal bool ShowingGallery => Current is GalleryScene;
    internal bool CombatActive => Current is LevelScene or RangeScene;
    internal string SceneId => Current switch { RangeScene => "range", GalleryScene => "gallery", _ => "level" };
    internal LevelScene? Level => Current as LevelScene;
    internal RangeScene? Range => Current as RangeScene;
    /// <summary>Whether a level is being built or revealed through <see cref="Loading"/>; the world holds until complete.</summary>
    internal bool Building => pending is not null || readyBuilt is not null || loading.IsOpen;
    /// <summary>What the last background build cost, or why it failed (developer readout).</summary>
    internal string LastBuild { get; private set; } = "";

    /// <summary>Registers the callback run when a background-built scene becomes active (for <see cref="LoadingScreen"/>).</summary>
    internal void OnEntered(Action? entered) => onSceneEntered = entered;

    /// <summary>Starts building a level of a tileset, layout and seed in the background (a rift's destination).</summary>
    internal void Travel(string tileset, string layout, int seed, string? title = null) =>
        Begin(Settings with { Tileset = tileset, Layout = layout }, seed, title ?? $"Entering {WorldTitle(tileset)}");

    /// <summary>The same level settings on the next seed, built in the background (developer key).</summary>
    internal void NextSeed() => Begin(Settings, Seed + 1, "Rebuilding level");

    /// <summary>The next level build (tiles, shells, sweeps, kit), built in the background (developer key).</summary>
    internal void NextBuild() => Begin(Settings with { Build = Settings.NextBuild }, Seed, "Rebuilding level");

    /// <summary>The tileset's next shell floor texture after the current one, then its own again, built in the background (developer key).</summary>
    internal void NextFloorTexture()
    {
        string[] ids = FloorTextureIds();
        int next = Array.IndexOf(ids, Settings.FloorTexture) + 1;
        Begin(Settings with { FloorTexture = next < ids.Length ? ids[next] : null }, Seed, "Rebuilding level");
    }

    /// <summary>Lists authored shell floor texture ids for the current tileset.</summary>
    internal string[] FloorTextureIds() =>
        ShellDefinition.Load(engine, Settings.Tileset)?.FloorTextures.Select(t => t.Id).ToArray() ?? [];

    /// <summary>Rebuilds the current level with an explicit seed at once (developer override).</summary>
    internal void SetSeed(int seed) => SwitchNow(Settings, seed);

    /// <summary>Rebuilds the current level with a named shell floor texture (or null for default) at once (developer override).</summary>
    internal void SetFloorTexture(string? textureId) => SwitchNow(Settings with { FloorTexture = textureId }, Seed);

    /// <summary>
    /// Advances the active <see cref="LoadingScreen"/> and background <see cref="LevelBuild"/> by one update.
    /// Returns true while loading still owns the update, or on the exact final tick when loading closes after
    /// the new scene's first frame was drawn.
    /// </summary>
    internal bool AdvanceLoading(out bool justFinished)
    {
        justFinished = false;
        if (!loading.IsOpen) return false;
        bool stillLoading = loading.Update();
        if (!stillLoading)
        {
            justFinished = true;
            return false;
        }
        return true;
    }

    /// <summary>Builds and switches to a level of a tileset, layout and seed at once (developer override).</summary>
    internal void GoTo(string tileset, string layout, int seed) => SwitchNow(Settings with { Tileset = tileset, Layout = layout }, seed);

    /// <summary>Rebuilds the level as the named build at once (developer override), keeping the settings if that fails.</summary>
    internal void SetBuild(string build) => SwitchNow(Settings with { Build = build }, Seed);

    /// <summary>Switches between the current level and the gallery, at once.</summary>
    internal void ToggleGallery()
    {
        if (ShowingGallery) SwitchNow(Settings, Seed);
        else EnterGallery();
    }

    /// <summary>Enters the converted-art gallery at once.</summary>
    internal void EnterGallery()
    {
        Cancel();
        Show(new GalleryScene(engine, GalleryDefinition.Load(engine)));
    }

    /// <summary>Switches between the combat test range and the current level, at once.</summary>
    internal void ToggleRange(MechanicsDefinition mechanics)
    {
        if (ShowingRange) SwitchNow(Settings, Seed);
        else EnterRange(mechanics);
    }

    /// <summary>Enters the combat test range at once.</summary>
    internal void EnterRange(MechanicsDefinition mechanics)
    {
        Cancel();
        Show(new RangeScene(engine, RangeDefinition.Load(engine), mechanics));
    }

    /// <summary>Leaves the combat test range (or gallery) back to the current level, at once.</summary>
    internal void ReturnToLevel()
    {
        if (!ShowingLevel) SwitchNow(Settings, Seed);
    }

    public void Dispose()
    {
        Cancel();
        Current.Dispose();
        atmosphere.Dispose();
    }

    private void Begin(LevelSettings settings, int seed, string title)
    {
        Cancel();
        pending = new LevelBuild(engine, jobs, rules, settings, seed);
        loading.Open(
            title,
            [
                new LoadingStep("Shaping the rift", static () => { }, StepPendingBuild),
                new LoadingStep("Arriving", CommitReadyBuild),
            ],
            HandleBuildFailure);
    }

    private LoadingShare StepPendingBuild()
    {
        if (pending is null) return LoadingShare.Over;
        LevelScene? built = pending.Advance(BuildSecondsPerUpdate);
        if (built is null) return LoadingShare.Of(pending.Progress);
        readyBuilt = built;
        readySettings = pending.Settings;
        readySeed = pending.Seed;
        readyReport = pending.Report;
        pending.Dispose();
        pending = null;
        return LoadingShare.Over;
    }

    private void CommitReadyBuild()
    {
        if (readyBuilt is null) return;
        LevelScene built = readyBuilt;
        readyBuilt = null;
        (Settings, Seed) = (readySettings, readySeed);
        long switching = System.Diagnostics.Stopwatch.GetTimestamp(); // load-cost evidence only
        Show(built);
        LastBuild = FormattableString.Invariant($"{readyReport}; switch {System.Diagnostics.Stopwatch.GetElapsedTime(switching).TotalMilliseconds:0.0} ms");
        onSceneEntered?.Invoke();
    }

    private void HandleBuildFailure(LoadingFailure failure)
    {
        string target = pending is not null ? $"{pending.Settings.Tileset} · {pending.Settings.Layout}" : failure.Title;
        LastBuild = $"{target} failed: {failure.Why.Message}";
        Console.Error.WriteLine($"Level build {LastBuild}");
        Cancel();
    }

    private void Cancel()
    {
        loading.Close();
        pending?.Dispose();
        pending = null;
        readyBuilt?.Dispose();
        readyBuilt = null;
    }

    // The current scene stays whole until the next one is built; a failure leaves the settings as they were.
    private void SwitchNow(LevelSettings settings, int seed)
    {
        Cancel();
        LevelScene next = LevelBuild.Now(engine, rules, settings, ref seed);
        (Settings, Seed) = (settings, seed);
        Show(next);
    }

    private void Show(IWalkScene next)
    {
        Current.Dispose();
        Current = next;
        (next as LevelScene)?.Show();
        atmosphere.Apply((next as LevelScene)?.Atmosphere ?? (next as RangeScene)?.Atmosphere ?? rules.Atmosphere);
        // A level's build leaves its builders' arrays behind, up to a gigabyte for a large stone kit, which the collector
        // could keep committed long into play; it is collected here, inside the switch, while little else lives.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private string WorldTitle(string tileset) =>
        rules.Worlds.FirstOrDefault(w => w.Tileset == tileset)?.Name ?? tileset;
}
