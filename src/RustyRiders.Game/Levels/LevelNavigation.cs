using System.Numerics;
using Rusty.Engine;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Levels;

/// <summary>
/// The level's navigation: a <see cref="WalkGrid"/> derived from the session's collision for the body enemies walk
/// with, and the queries other owners use on it. A query names live foot positions; the Engine resolves each to the
/// nearest support within the tuning's snap. Routes are suggestions: character steps stay the authority for movement.
/// Derived at once, or on Engine workers (a level built in the background): then it answers nothing until
/// <see cref="Installed"/>.
/// </summary>
internal sealed class LevelNavigation
{
    internal const ulong DefaultGridId = 1;

    private readonly IEngineContext engine;
    private readonly SpatialSession session;
    private readonly NavigationTuning tuning;
    private readonly WalkGrid grid;

    /// <param name="deferred">Whether the grid is derived on the Engine's workers from the session's collision as it stands.</param>
    internal LevelNavigation(IEngineContext engine, SpatialSession session, NavigationTuning tuning, Vector3 floorMin, Vector3 floorMax, bool deferred)
    {
        this.engine = engine;
        this.session = session;
        this.tuning = tuning;
        CharacterControllerConfig character = engine.Spatial.DefaultCharacterControllerConfig();
        character = character with
        {
            Shape = character.Shape with { StandingHeight = tuning.AgentHeight, Radius = tuning.AgentRadius },
            Surface = character.Surface with { MaximumStepHeight = tuning.MaximumStepHeight },
        };
        CollisionNavigationConfig config = engine.Spatial.DefaultCollisionNavigationConfig() with
        {
            GridId = DefaultGridId,
            CellSize = tuning.CellSize,
            MaximumCells = tuning.MaximumCells,
            Character = character,
            MaximumDrop = tuning.MaximumStepHeight,
            DiagonalNeighbors = tuning.DiagonalNeighbors,
            SnapAcross = tuning.SnapAcrossMetres,
        };
        grid = new WalkGrid(engine.Spatial, session, config);
        grid.Derive(floorMin - Vector3.UnitY * tuning.BelowFloorMetres, floorMax + Vector3.UnitY * tuning.AboveFloorMetres, deferred);
    }

    internal WalkGrid Grid => grid;
    internal ulong GridId => grid.Id;
    internal NavigationTuning Tuning => tuning;
    internal uint QueryVisitedCells => tuning.QueryVisitedCells;
    internal CollisionNavigationReplaceReceipt Receipt => grid.Installed;

    /// <summary>Advances pending worker derivation and published cell rules; returns whether routes may have changed.</summary>
    internal bool Update() => grid.Update();

    /// <summary>Whether the grid is derived and answers queries; a derivation the Engine refused fails the level.</summary>
    internal bool Installed()
    {
        if (grid.Usable) return true;
        grid.Update();
        if (grid.Usable) return true;
        if (!grid.Pending)
            throw new InvalidOperationException("The level's navigation could not be derived; the host log says why.");
        return false;
    }

    internal string Summary => FormattableString.Invariant(
        $"nav {Receipt.WalkableCellCount} cells, {Receipt.ComponentCount} parts, {Receipt.DerivationMicroseconds / 1000.0:0} ms");

    /// <summary>
    /// The standing point navigation resolves a position to (the nearest support within the snap), or null when there is
    /// none: a step to itself reaches at once, and its waypoint is that support.
    /// </summary>
    internal Vector3? Nearest(Vector3 position)
    {
        if (!grid.Usable) return null;
        NavigationWaypointReadout result = engine.Spatial.EvaluateNavigationWaypoint(
            new NavigationStepRequest(session, position, position, tuning.CellSize, tuning.QueryVisitedCells, grid.Id));
        return result.Outcome == NavigationPathOutcome.Reached ? result.NextWaypoint : null;
    }

    /// <summary>
    /// How a walking body at <paramref name="fromFeet"/> fares toward <paramref name="targetFeet"/>, searching the whole
    /// grid if need be (a load-time check, not a per-step query).
    /// </summary>
    internal NavigationStepResult Route(Vector3 fromFeet, Vector3 targetFeet) =>
        engine.Spatial.EvaluateNavigationStep(new NavigationStepRequest(session, fromFeet, targetFeet, tuning.CellSize,
            checked((uint)Math.Max(tuning.QueryVisitedCells, Receipt.WalkableCellCount)), grid.Id));
}
