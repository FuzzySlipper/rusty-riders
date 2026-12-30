using System.Globalization;
using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Held;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Run;
using RustyWorlds.Actors;
using RustyWorlds.Developing;
using RustyWorlds.Flying;
using RustyWorlds.Noticing;
using RustyWorlds.Time;
using RustyWorlds.Walking;
using PlayerWalker = RustyRiders.Game.Player.Walker;

namespace RustyRiders.Game.Developer;

/// <summary>
/// Owns Rift Riders' <see cref="RustyWorlds.Developing"/> tooling: shared <see cref="Overlays"/> (including custom
/// <see cref="PlanDebugOverlay"/> and <see cref="HeldLandmarksOverlay"/>), <see cref="Timings"/> profiler,
/// <see cref="Meddling"/>, <see cref="Pace"/>, per-scene <see cref="Inspector"/>, <see cref="Following"/> over
/// <see cref="FlyingView"/>, <see cref="Jumps"/>, and C# <see cref="DeveloperPage"/> menus.
/// Zero steady-state allocations while overlays and timings are off.
/// </summary>
internal sealed class RidersDeveloper
{
    private readonly IEngineContext engine;
    private readonly Scenes scenes;
    private readonly PlayerWalker walker;
    private readonly Play play;
    private readonly PlayTime playTime;
    private readonly Overlays overlays;
    private readonly Timings timings;
    private readonly Meddling meddling;
    private readonly Pace pace;
    private readonly Following following;
    private readonly Jumps jumps;
    private readonly RidersDeveloperPages pages;
    private readonly HeldLandmarksOverlay heldLandmarks = new();

    private Inspector? inspector;
    private Minds? minds;
    private RidersFollowed? followed;

    internal RidersDeveloper(
        IEngineContext engine,
        Scenes scenes,
        PlayerWalker walker,
        Play play,
        PlayTime playTime,
        Func<double> worldSeconds,
        Action publish)
    {
        this.engine = engine;
        this.scenes = scenes;
        this.walker = walker;
        this.play = play;
        this.playTime = playTime;

        overlays = new Overlays(
            request =>
            {
                // HeldView.Reach() owns publishing LandmarkPairs for held.landmarks; Overlays only toggles visibility.
                if (request.Name != HeldView.LandmarkSet)
                    engine.Graphics.PublishOverlaySet(request);
            },
            request =>
            {
                if (request.Name == PlanDebugOverlay.OverlayName && scenes.Level is { } level)
                    level.ShowPlan = request.Shown;
                engine.Graphics.ShowOverlaySet(request);
            });
        timings = new Timings(() => string.Create(CultureInfo.InvariantCulture,
            $"{scenes.SceneId}, after {(int)worldSeconds() / 60}:{(int)worldSeconds() % 60:00} of play"));
        meddling = new Meddling();
        pace = new Pace(meddling);
        pace.Governs(playTime);
        following = new Following(walker.FlyingView, () => followed, overlays);
        jumps = new Jumps(new RidersJumpRules(scenes, walker, play, () => inspector, publish));
        pages = new RidersDeveloperPages(scenes, walker, play, playTime, this);
    }

    internal Overlays Overlays => overlays;
    internal Timings Timings => timings;
    internal Meddling Meddling => meddling;
    internal Pace Pace => pace;
    internal Following Following => following;
    internal Jumps Jumps => jumps;
    internal Inspector? Inspector => inspector;
    internal Minds? Minds => minds;
    internal bool? WaitingWorldOverride { get; set; }

    /// <summary>Whether the room-plan overlay is currently switched on (allocation-free).</summary>
    internal bool IsPlanOverlayOn
    {
        get
        {
            IReadOnlyList<string> on = overlays.On;
            for (int i = 0; i < on.Count; i++)
                if (on[i] == PlanDebugOverlay.OverlayName) return true;
            return false;
        }
    }

    /// <summary>Begins timing an update if <see cref="Timings"/> is enabled; returns <c>default</c> with zero allocations when off.</summary>
    internal Timings.Update BeginUpdate(in ProductUpdateFacts facts) => timings.Begin(facts);

    /// <summary>Computes admitted step count governed by <see cref="Pace"/> and <see cref="PlayTime"/>.</summary>
    internal uint Steps(PlayTime time, uint admitted, double hostElapsedSeconds) =>
        pace.Steps(time, admitted, hostElapsedSeconds);

    /// <summary>Rebuilds per-scene <see cref="Inspector"/>, <see cref="RidersFollowed"/> and <see cref="Overlays"/> when entering a scene.</summary>
    internal void OnSceneChanged()
    {
        following.LetGo();
        RebuildInspection();
        RebuildOverlays();
        if (scenes.Level is { } level)
        {
            if (level.ShowPlan && !IsPlanOverlayOn)
                overlays.Switch(PlanDebugOverlay.OverlayName, true);
            else
                level.ShowPlan = IsPlanOverlayOn;
        }
    }

    /// <summary>Resets developer pace, meddling and follow camera when a run restarts.</summary>
    internal void OnRestart()
    {
        following.LetGo();
        minds?.Follow(null);
        pace.Begin();
        meddling.Begin();
    }

    /// <summary>Records live mind decisions when <c>people.follow</c> is watching an actor; zero allocations while off.</summary>
    internal void StepFollowedMind(float seconds)
    {
        if (minds is { Followed: not null })
            minds.Step(seconds);
    }

    /// <summary>Advances the trailing follow camera before camera publication; no-op when nobody is followed.</summary>
    internal void Look(double passedWorldSeconds, float hostSeconds) =>
        following.Look(passedWorldSeconds, hostSeconds);

    /// <summary>Draws active overlays anchored at the player's feet or the ground beneath <see cref="FlyingView"/>; zero allocations while off.</summary>
    internal void DrawOverlays(int steps)
    {
        if (overlays.On.Count == 0) return;
        string place = play.Actors?.Place ?? "";
        Vector3 anchor = walker.Flying
            ? walker.FlyingView.Eyes with { Y = walker.GroundUnder(walker.FlyingView.Eyes) ?? walker.FlyingView.Eyes.Y }
            : walker.Feet;
        overlays.Draw(place, anchor, steps, fromWithin: !walker.Flying);
    }

    /// <summary>Registers all shared <see cref="RustyWorlds.Developing"/> and <see cref="FlyingDebugModule"/> command modules.</summary>
    internal void Register(IDebugCommandModuleRegistrar registrar)
    {
        registrar.Register(new OverlaysDebugModule(overlays));
        registrar.Register(new SlowDebugModule(timings));
        registrar.Register(new PaceDebugModule(pace, () => playTime));
        registrar.Register(new InspectDebugModule(() => inspector, () => minds));
        registrar.Register(new FollowDebugModule(following));
        registrar.Register(new BlowsDebugModule(() => play.Strikes?.Log));
        registrar.Register(new JumpDebugModule(() => jumps, meddling));
        registrar.Register(new FlyingDebugModule(walker.FlyingView));
        registrar.Register(new MenuDebugModule(pages.All));
    }

    private void RebuildInspection()
    {
        if (play.Actors is not { Disposed: false } actors)
        {
            inspector = null;
            minds = null;
            followed = null;
            return;
        }

        minds = new Minds(actors.Ledger, actors.Roster, new RidersMindRules(actors));
        List<IExplains> explainers = [minds, new RidersExplains(actors, play.Combat)];
        if (play.Enemies.Noticing is { } noticing)
            explainers.Add(new WhatTheySense(noticing, WatcherIdOf(actors), EnemyNoticing.PlayerSubjectId));
        if (play.Enemies.Knowledge is { } knowledge)
            explainers.Add(new WhatTheyKnow(knowledge, WatcherIdOf(actors)));

        inspector = new Inspector(
            actors.Roster,
            actors.Ledger,
            actors.NameOf,
            FormatWorldSeconds,
            () => actors.Player,
            explainers)
        {
            Looks = () => walker.Forward,
        };
        followed = new RidersFollowed(inspector, actors);
    }

    private void RebuildOverlays()
    {
        List<IOverlay> list = [];
        if (play.Actors is { Disposed: false } actors)
        {
            list.Add(new PeopleOverlay(actors.Roster, actors.NameOf, ExtraPeopleLine(actors)));
            list.Add(new BodiesOverlay(actors.Roster, play.Strikes?.Strikes));
            if (play.Strikes is { } strikes)
            {
                list.Add(new BlowsOverlay(strikes.Log, actors.Roster));
                list.Add(new BlastsOverlay(strikes.Blasts, actors.Roster));
            }
            if (play.Enemies.WalkGrid is not null)
            {
                list.Add(new GridOverlay(() => play.Enemies.WalkGrid, actors.Barriers));
                list.Add(new WaysOverlay(ActiveWayfinders, engine.Spatial, id => actors.NameOf(new ActorId(id))));
            }
            if (play.Enemies.Noticing is { } noticing)
            {
                list.Add(new NoticingOverlay(noticing, id => play.Enemies.Perception?.Name(id) ?? id));
            }
        }
        if (scenes.Level is { } level)
            list.Add(new PlanDebugOverlay(level));
        list.Add(heldLandmarks);
        overlays.Are(list);
    }

    private IEnumerable<(Wayfinder Ways, WalkGrid Grid)> ActiveWayfinders()
    {
        if (play.Enemies.Wayfinder is { } ways && play.Enemies.WalkGrid is { } grid)
            yield return (ways, grid);
    }

    private static Func<ActorId, string?> WatcherIdOf(LevelRoster actors) => who =>
        actors.TryGetRider(who, out RiderActor rider) && rider.Enemy is { Role: EnemyRole.Resident } enemy
            ? enemy.WatcherId
            : null;

    private static Func<ActorId, string?> ExtraPeopleLine(LevelRoster actors) => who =>
    {
        if (!actors.TryGetRider(who, out RiderActor rider) || rider.Enemy is not { } enemy) return null;
        string role = enemy.Role.ToString().ToLowerInvariant();
        string heart = enemy.Mind.Heart != Heart.Steady ? $", {enemy.Mind.Heart.ToString().ToLowerInvariant()}" : "";
        return FormattableString.Invariant($"{role}, hp {enemy.Health}/{enemy.MaxHealth:0}{heart}");
    };

    private static string FormatWorldSeconds(double seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"{seconds:0.0} s");
}
