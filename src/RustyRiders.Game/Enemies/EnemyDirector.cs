using System.Numerics;
using Rusty.Engine;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Content;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Actors;
using RustyWorlds.Between;
using RustyWorlds.Developing;
using RustyWorlds.Noticing;
using RustyWorlds.Places;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Enemies;

/// <summary>
/// A level's enemies and its chase: residents perceive the player through <see cref="EnemyNoticing"/>
/// (<see cref="RustyWorlds.Noticing.Noticing"/> + <see cref="Knowledge"/> + <see cref="Barriers"/>) and progress from
/// unaware to uneasy (turning/investigating last-seen or heard disturbances) to knows (combat); chase waves come through
/// the entry portal on depth curves and know where the player is immediately; passive range wanderers stay unalerted.
/// Tactical combat choices flow through each enemy's <see cref="EnemyMind"/> (<see cref="Chooser{T}"/> + optional
/// <see cref="Courage"/>), walking/pursuit through <see cref="RustyWorlds.Walking"/>, and attacks/lunges/pressure through
/// <see cref="CombatStrikes"/>. Everything advances strictly on admitted world seconds.
/// </summary>
internal sealed class EnemyDirector : IDisposable
{
    private const ulong FirstObjectId = 4_900_000; // shots; bodies are EnemyView's
    private const float FaceTurn = MathF.PI * 4f; // radians a second an enemy turns toward its heading
    private const float WaypointReached = .6f;
    private const float SearchArrivalRadius = 1.6f; // how close a searcher gets to LastSeen before advancing search
    private const float GroundAcceleration = 40f;
    private const float GroundBraking = 40f;
    private const float RangeCellSize = 0.75f;
    private const float RangeAgentRadius = 0.35f;
    private const float RangeAgentHeight = 1.8f;
    private const float RangeStepHeight = 0.4f;
    private const uint RangeVisitedCells = 16_000;
    private const int CorpsesKept = 16;
    private const float Flinch = .4f; // world seconds an enemy flinches when hurt
    private const float FlankPaceScale = 0.65f; // prowling/circling speed share so flankers keep clean separation
    private static readonly Part decisionsPart = new("enemy-decisions");
    private static readonly Part noticingPart = new("enemy-noticing");
    private static readonly Part bodiesPart = new("enemy-bodies");

    private readonly IEngineContext engine;
    private readonly EnemyCatalog catalog;
    private readonly ActionCatalog actions;
    private readonly MechanicsDefinition mechanics;
    private readonly Dictionary<string, CharacterControllerConfig> bodies = [];
    private readonly EnemyView view;
    private readonly Appearance bolt;
    private readonly List<Enemy> fallen = [];
    private readonly List<Enemy> stepSnapshot = [];
    private readonly EnemyCrowd crowd;
    private readonly TacticContext tacticContext;
    private readonly ulong[] grids = new ulong[1];
    private LevelRoster? actors;
    private CombatStrikes? combat;
    private EnemyNoticing? noticing;
    private Func<PlayerSenseCue>? playerCue;
    private Action<int>? onTargetCountChanged;
    private LevelNavigation? navigation;
    private WalkGrid? rangeGrid;
    private Wayfinder? ways;
    private MeleeCircle? meleeCircle;
    private Pursuit? pursuit;
    private SpatialSession? session;
    private WanderArea? rangeArea;
    private Vector3 entry;
    private Random random = new(0);
    private int depth, wave;
    private float chaseLeft, waveLeft;
    private float gridAgentRadius = RangeAgentRadius;
    private uint queryVisitedCells = RangeVisitedCells;
    private ulong walkStep;

    internal EnemyDirector(IEngineContext engine, EnemyCatalog catalog, ActionCatalog actions, MechanicsDefinition mechanics)
    {
        this.engine = engine;
        this.catalog = catalog;
        this.actions = actions;
        this.mechanics = mechanics;
        crowd = new EnemyCrowd(() => actors is { Disposed: false } ? actors.LivingEnemies : []);
        tacticContext = new TacticContext(actions);
        CharacterControllerConfig baseline = engine.Spatial.DefaultCharacterControllerConfig();
        foreach (EnemyKind kind in catalog.Kinds)
        {
            float radius = MathF.Min(kind.Look.Size[0], kind.Look.Size[2]) / 2f;
            CharacterControllerConfig body = baseline with
            {
                Shape = baseline.Shape with { StandingHeight = kind.Look.Size[1], CrouchedHeight = kind.Look.Size[1] * .6f, Radius = radius },
                Ground = baseline.Ground with
                {
                    ForwardSpeed = kind.Speed,
                    BackwardSpeed = kind.Speed,
                    StrafeSpeed = kind.Speed,
                    Acceleration = GroundAcceleration,
                    Braking = GroundBraking,
                },
                Air = baseline.Air with { MaximumSpeed = kind.Speed, WishSpeedCap = kind.Speed },
            };
            engine.Spatial.ValidateCharacterControllerConfig(body);
            bodies[kind.Id] = body;
        }
        view = new EnemyView(engine, catalog);
        bolt = engine.Graphics.CreatePrimitive(new PrimitiveAppearanceRequest(PrimitiveGeometry.Sphere, false, new Color(.6f, .9f, 1, 1)));
    }

    internal EnemyCatalog Catalog => catalog;
    /// <summary>The typed live enemy roster projected from the active <see cref="LevelRoster"/>.</summary>
    internal IReadOnlyList<Enemy> Roster => actors is { Disposed: false } ? actors.LivingEnemies : [];
    /// <summary>Retained corpses currently projected from the active <see cref="LevelRoster"/>.</summary>
    internal IReadOnlyList<Enemy> Corpses => actors is { Disposed: false } ? actors.CorpseEnemies : [];
    internal MeleeCircle? MeleeCircle => meleeCircle;
    internal Wayfinder? Wayfinder => ways;
    internal WalkGrid? WalkGrid => navigation?.Grid ?? rangeGrid;
    internal EnemyNoticing? Perception => noticing;
    internal Noticing? Noticing => noticing?.Noticing;
    internal Knowledge? Knowledge => noticing?.Knowledge;
    internal int AliveCount => actors is { Disposed: false } ? actors.LivingEnemies.Count : 0;
    internal bool Active => session is not null;
    internal bool IsRange => rangeArea is not null;
    internal float ChaseLeft => chaseLeft;
    internal int Wave => wave;

    /// <summary>Binds this director to the active scene's <see cref="LevelRoster"/>, <see cref="CombatStrikes"/>, and live player movement cues.</summary>
    internal void Attach(
        LevelRoster? levelActors,
        CombatStrikes? levelCombat = null,
        Action<int>? targetCountChanged = null,
        Func<PlayerSenseCue>? playerSenseCue = null)
    {
        actors?.SetEnemyHandlers(null, null, null);
        actors = levelActors;
        combat = levelCombat;
        onTargetCountChanged = targetCountChanged;
        playerCue = playerSenseCue;
        tacticContext.BindCombat(levelCombat);
        actors?.SetEnemyHandlers(HandleHurt, HandleDied, HandleRemoved);
    }

    /// <summary>Enemies that fell since this was last read (what they drop is the loot owner's).</summary>
    internal IReadOnlyList<Enemy> TakeFallen()
    {
        Enemy[] taken = [.. fallen];
        fallen.Clear();
        return taken;
    }

    /// <summary>A level begins: its residents take their spots, <see cref="EnemyNoticing"/> starts, and the chase timer begins by run depth.</summary>
    internal void Enter(LevelScene level, int runDepth, int seed)
    {
        Clear();
        rangeArea = null;
        rangeGrid = null;
        session = level.Session;
        navigation = level.Navigation;
        entry = level.Points.Entry;
        depth = runDepth;
        random = new Random(seed);
        chaseLeft = catalog.Chase.ChaseSeconds.At(depth);
        wave = 0;
        waveLeft = 0;
        ConfigureWalking(level.Session, level.Navigation.Grid, level.Navigation.Tuning.AgentRadius,
            level.Navigation.Tuning.AgentHeight, level.Navigation.QueryVisitedCells, withPursuit: true);
        noticing = new EnemyNoticing(RequireRoster(), catalog.Chase.EffectiveNoticing, level.Navigation, level.NoticingLights);
        foreach (Vector3 spot in level.Points.Residents)
            for (int i = 0; i < catalog.Chase.ResidentsPerSpot; i++)
                Spawn(ChaseTuning.Pick(catalog.Chase.ResidentKinds, random), spot, EnemyRole.Resident);
        actors?.Settle();
    }

    /// <summary>A combat test range begins: passive wandering targets spawn without a chase timer or attacks.</summary>
    internal void EnterRange(SpatialSession rangeSession, WanderArea area, int seed, LightDescriptor[]? lights = null)
    {
        Clear();
        session = rangeSession;
        navigation = null;
        rangeArea = area;
        random = new Random(seed);

        CharacterControllerConfig character = engine.Spatial.DefaultCharacterControllerConfig();
        character = character with
        {
            Shape = character.Shape with { StandingHeight = RangeAgentHeight, Radius = RangeAgentRadius },
            Surface = character.Surface with { MaximumStepHeight = RangeStepHeight },
        };
        CollisionNavigationConfig config = engine.Spatial.DefaultCollisionNavigationConfig() with
        {
            GridId = LevelNavigation.DefaultGridId,
            CellSize = RangeCellSize,
            Character = character,
            MaximumDrop = RangeStepHeight,
            DiagonalNeighbors = true,
            SnapAcross = 4f,
        };
        rangeGrid = new WalkGrid(engine.Spatial, rangeSession, config);
        rangeGrid.Derive(new Vector3(area.Min.X - 2f, -1f, area.Min.Y - 2f), new Vector3(area.Max.X + 2f, 4f, area.Max.Y + 2f));
        ConfigureWalking(rangeSession, rangeGrid, RangeAgentRadius, RangeAgentHeight, RangeVisitedCells, withPursuit: true);
        noticing = new EnemyNoticing(RequireRoster(), catalog.Chase.EffectiveNoticing, null, lights);
        RespawnRange();
    }

    /// <summary>Clears any living or fallen range targets and spawns a fresh set of passive wanderers.</summary>
    internal int RespawnRange()
    {
        if (rangeArea is not { } area) return 0;
        ForgetAll();
        actors?.RemoveAllEnemies("respawn-range");
        fallen.Clear();
        view.RetireAll();
        actors?.Settle();
        foreach ((string kindId, Vector3 feet) in area.Spawns)
        {
            EnemyKind kind = catalog.Kind(kindId);
            float yaw = (float)(random.NextDouble() * Math.Tau);
            Enemy spawned = RequireRoster().SpawnEnemy(kind, mechanics, feet, yaw, EnemyRole.Wanderer, BodyFor(kind), settle: false);
            spawned.PauseLeft = float.Lerp(area.PauseMin, area.PauseMax, (float)random.NextDouble()) * .5f;
        }
        actors?.Settle();
        int count = AliveCount;
        onTargetCountChanged?.Invoke(count);
        return count;
    }

    /// <summary>Spawns one enemy of <paramref name="kindId"/> at an exact foot point (for deterministic setups and tests).</summary>
    internal Enemy SpawnAt(string kindId, Vector3 feet, EnemyRole role, float yaw = 0f)
    {
        EnemyKind kind = catalog.Kind(kindId);
        Enemy spawned = RequireRoster().SpawnEnemy(kind, mechanics, feet, yaw, role, BodyFor(kind), settle: true);
        if (role == EnemyRole.Chaser)
            combat?.MarkHostile(spawned.ActorId, actors!.Player);
        onTargetCountChanged?.Invoke(AliveCount);
        return spawned;
    }

    /// <summary>Propagates a player-originated combat noise (weapon fire, spell cast, blast, swing) into <see cref="Noticing"/>.</summary>
    internal void ReportCombatNoise(ActorId by, ActionDefinition action, Vector3 at)
    {
        if (noticing is null || actors is null || actors.Disposed || by != actors.Player) return;
        EnemyPerceptionTuning cfg = catalog.Chase.EffectiveNoticing;
        float carries = action.Delivery.Kind switch
        {
            DeliveryKind.Hitscan => cfg.GunshotSoundCarries,
            DeliveryKind.Area => cfg.BlastSoundCarries,
            DeliveryKind.Projectile => cfg.SpellSoundCarries,
            DeliveryKind.Melee => cfg.MeleeSoundCarries,
            _ => 0f,
        };
        if (carries <= 0f) return;
        noticing.EmitPlayerSound(at, carries, action.Id, CurrentPlayerCue());
    }

    /// <summary>Sets the time left before the chase begins (developer overrides); 0 brings the first wave at once.</summary>
    internal void SetChase(float seconds)
    {
        chaseLeft = seconds;
        if (seconds <= 0) waveLeft = 0;
    }

    /// <summary>One line per enemy: kind, role, awareness, heart, pursuit state, melee turn, health, place, and plain-text <see cref="Chooser{T}"/> decision reason.</summary>
    internal IEnumerable<string> Describe(Vector3 from) => Roster.Select(e => FormattableString.Invariant(
        $"{e.Entity} {e.Kind.Id} {e.Role}{DescribeAwareness(e)}{(e.Mind.Heart != Heart.Steady ? " heart:" + e.Mind.Heart : "")}{(e.Pursuit.State != PursuitState.Idle ? " " + e.Pursuit.State : "")}{(e.MeleeTurn is MeleeTurnKind.Slot or MeleeTurnKind.Wait ? " [" + e.MeleeTurn + "]" : "")} health {e.Health} at {e.Feet.X:0.0},{e.Feet.Z:0.0} ({Vector3.Distance(e.Feet, from):0.0} m){(e.Doing.Is != DoingIs.Free ? " " + e.Doing.Is : "")}{(e.Mind.Chosen is { } choice ? $" [{choice.Name}: {e.Mind.DecisionReason}]" : "")}{(e.Waypoint is { } w ? $" → {w.X:0.0},{w.Z:0.0} ({e.Route})" : "")}"));

    /// <summary>No level (the gallery): no enemies and no chase.</summary>
    internal void Leave()
    {
        Clear();
        noticing = null;
        navigation = null;
        rangeGrid = null;
        ways = null;
        meleeCircle = null;
        pursuit = null;
        rangeArea = null;
        session = null;
    }

    /// <summary>
    /// Standalone step used by focused walking/enemy tests: advances perception &amp; tactical decisions,
    /// steps <see cref="CombatStrikes"/>, steps enemy capsules with pushes, and reconciles vitals/effects.
    /// </summary>
    internal void Step(float seconds, bool advanceEffects = true)
    {
        if (seconds <= 0f || session is null || actors is null || actors.Disposed) return;
        actors.CheckVitals();
        if (advanceEffects)
        {
            actors.AdvanceEffects(seconds);
            actors.CheckVitals();
        }
        StepDecisions(seconds);
        combat?.Step(seconds);
        StepBodies(seconds);
        if (advanceEffects)
        {
            actors.CheckVitals();
            actors.Settle();
        }
    }

    /// <summary>
    /// Phase 1 of a world step (before <see cref="CombatStrikes.Step"/>): escalates the chase, steps
    /// <see cref="EnemyNoticing"/>, runs each hostile enemy's <see cref="EnemyMind"/> (<see cref="Chooser{T}"/> and
    /// optional <see cref="Courage"/>), updates pursuit/walking goals, and begins due attacks through <see cref="CombatStrikes"/>.
    /// </summary>
    internal void StepDecisions(float seconds)
    {
        if (seconds <= 0f || session is null || actors is null || actors.Disposed) return;
        using Timing timed = decisionsPart.Time();
        walkStep++;
        if (rangeArea is null && navigation is not null)
        {
            navigation.Update();
            Escalate(seconds);
        }
        else
        {
            rangeGrid?.Update();
        }

        using (noticingPart.Time()) noticing?.Step(seconds, CurrentPlayerCue());

        bool playerAlive = actors.Ledger.FateOf(actors.Player) == Fate.Alive;
        Standing playerStanding = actors.Roster.StandingOf(actors.Player);
        Vector3 playerFeet = playerStanding.Feet;
        Vector3 playerEye = playerFeet + Vector3.UnitY * (playerStanding.Body.Height * 0.9f);
        float playerRadius = MathF.Max(0.1f, playerStanding.Body.Radius);
        float playerHealthRatio = PlayerHealthRatio();
        bool playerGuarding = actors.PlayerDoing.Guard is { IsUp: true };
        bool playerAttacking = actors.PlayerDoing.Is is DoingIs.Warning or DoingIs.Committed;
        crowd.SetPlayer(playerAlive ? new Walker(actors.Player.Value, playerFeet, 0f, playerStanding.Body) : null);

        EnemyWalkingTuning walking = catalog.Chase.EffectiveWalking;
        PursuitSearch search = walking.ToSearch();

        IReadOnlyList<Enemy> living = Roster;
        stepSnapshot.Clear();
        for (int i = 0; i < living.Count; i++) stepSnapshot.Add(living[i]);

        for (int i = 0; i < stepSnapshot.Count; i++)
        {
            Enemy enemy = stepSnapshot[i];
            enemy.HurtFor = MathF.Max(0f, enemy.HurtFor - seconds);
            enemy.HasPendingWalk = false;
            if (!enemy.Alive) continue;
            if (enemy.Role == EnemyRole.Wanderer)
            {
                DecideWanderer(enemy, seconds);
                continue;
            }

            float distance = PlanarDistance(enemy.Feet, playerFeet);
            bool sees = playerAlive && !actors.Barriers.Stops(Reaching.Look, enemy.Eye, playerEye);

            if (enemy.Role == EnemyRole.Resident && enemy.Awareness != Awareness.Knows && enemy.Mind.Heart != Heart.Broken)
            {
                DecideUnalertOrUneasyResident(enemy, playerAlive, playerRadius, distance, sees, seconds, walking, search);
                continue;
            }

            if (playerAlive) combat?.MarkHostile(enemy.ActorId, actors.Player);
            bool currentlyPerceived = playerAlive && (enemy.Role == EnemyRole.Chaser
                || sees
                || (noticing?.FreshCueThisStep(enemy) ?? false)
                || enemy.Pursuit.Target is null);

            DecideCombat(enemy, playerAlive, playerFeet, playerRadius, playerHealthRatio, playerGuarding, playerAttacking,
                distance, sees, currentlyPerceived, seconds, walking, search);
        }
        stepSnapshot.Clear();
    }

    /// <summary>
    /// Phase 2 of a world step (after <see cref="CombatStrikes.Step"/>): steps physical capsules for every non-lunging
    /// enemy, feeding <see cref="Doing.Goes"/> pushes and knockback into <see cref="ISpatialService.ProposeCharacterStep"/>.
    /// </summary>
    internal void StepBodies(float seconds)
    {
        if (seconds <= 0f || session is null || actors is null || actors.Disposed) return;
        using Timing timed = bodiesPart.Time();
        IReadOnlyList<Enemy> living = Roster;
        stepSnapshot.Clear();
        for (int i = 0; i < living.Count; i++) stepSnapshot.Add(living[i]);

        for (int i = 0; i < stepSnapshot.Count; i++)
        {
            Enemy enemy = stepSnapshot[i];
            if (!enemy.Alive || enemy.Doing.IsComing) continue;
            bool cannotWalk = enemy.Doing.IsActing
                || enemy.Doing.Is is DoingIs.Flinch or DoingIs.Stagger or DoingIs.Down
                || enemy.Stats.Effects.Stunned;
            WalkStep walk = !cannotWalk && enemy.HasPendingWalk ? enemy.PendingWalk : Stay(enemy);
            float paceScale = enemy.HasPendingWalk ? enemy.PendingPaceScale : enemy.Pace;
            StepBody(enemy, in walk, seconds, paceScale, enemy.Doing.Goes());
        }
        stepSnapshot.Clear();
    }

    /// <summary>
    /// Callback wired to <see cref="IStrikeRules.Comes"/>: turns and lunges an enemy physically through Engine
    /// character steps (stopping cleanly at walls and obstacles) and syncs its transform immediately into <see cref="Roster"/>.
    /// </summary>
    internal void MoveLungeStep(Enemy enemy, in LungeStep step, float seconds)
    {
        if (session is null || actors is null || actors.Disposed || !enemy.Alive) return;
        enemy.Yaw = step.Yaw;
        Vector3 delta = step.By + enemy.Doing.Goes();
        Vector3 knockback = enemy.Stats.Effects.KnockbackVelocity(enemy.Feet);
        if (seconds < 1e-4f && delta.LengthSquared() < 1e-10f && knockback.LengthSquared() < 1e-8f)
        {
            actors.SyncTransform(enemy.ActorId, enemy.Feet, enemy.Yaw);
            return;
        }
        float dt = MathF.Max(1e-4f, seconds);
        Vector3 externalVelocity = delta / dt + knockback;
        ApplyCharacterStep(enemy, new CharacterControllerCommand(Vector2.Zero, enemy.Yaw, false, false, false, externalVelocity, Vector3.Zero, dt, ++enemy.Sequence), dt);
    }

    /// <summary>Enemies (as their models, or boxes) and retained corpses projected from <see cref="LevelRoster"/>, and enemy shots from <see cref="Strikes"/>.</summary>
    internal IEnumerable<AppearanceFact> Facts()
    {
        ulong id = FirstObjectId;
        foreach (AppearanceFact body in view.Facts(Roster, Corpses)) yield return body;
        if (combat is null || actors is null || actors.Disposed) yield break;
        foreach (Shot shot in combat.Strikes.Shots.ToArray())
        {
            if (shot.By == actors.Player) continue;
            yield return new AppearanceFact(id++, false, 0, new Transform(shot.At, Quaternion.Identity, new Vector3(.25f)), bolt, true, RenderLayer.Scene);
        }
    }

    /// <summary>Sets the models' clips from the <see cref="LevelRoster"/> projection; call after the snapshot holding their bodies is published.</summary>
    internal void Animate() => view.Animate(Roster, Corpses, combat);

    /// <summary>Models or clips that did not open (those kinds are drawn as boxes).</summary>
    internal IReadOnlyList<string> Problems => view.Problems;

    /// <summary>The chase line (time to the chase or the next wave, or the warning) and how many enemies are about.</summary>
    internal (string Chase, string Hostiles) Hud()
    {
        if (session is null) return ("", "");
        ChaseMessages text = catalog.Text;
        int alive = AliveCount;
        string hostiles = alive == 0 ? "" : Template.Fill(text.Alive, ("count", alive));
        if (rangeArea is not null) return ("", hostiles);
        string chase = chaseLeft > 0
            ? chaseLeft <= catalog.Chase.WarningSeconds ? text.Warning : Template.Fill(text.Chase, ("seconds", MathF.Ceiling(chaseLeft)))
            : Template.Fill(text.Wave, ("wave", wave + 1), ("seconds", MathF.Ceiling(waveLeft)));
        return (chase, hostiles);
    }

    public void Dispose()
    {
        Clear();
        view.Dispose();
        bolt.Dispose();
    }

    // --- Perception & Tactical Decisions ---

    // Unaware residents stand watch; uneasy residents turn toward what caught their eye during the warning window,
    // or walk to investigate the last-seen / heard disturbance spot via Walking.Pursuit when out of sight.
    private void DecideUnalertOrUneasyResident(Enemy enemy, bool playerAlive, float playerRadius, float distance,
        bool sees, float seconds, EnemyWalkingTuning walking, PursuitSearch search)
    {
        enemy.Doing.Guard?.Release();
        enemy.Mind.ClearRefuge();
        bool halted = enemy.Doing.IsActing
            || enemy.Doing.Is is DoingIs.Flinch or DoingIs.Stagger or DoingIs.Down
            || enemy.Stats.Effects.Stunned;

        if (enemy.Awareness == Awareness.Unaware)
        {
            if (enemy.Pursuit.Target is not null && playerAlive && !halted)
            {
                StepResidentSearch(enemy, playerRadius, distance, seconds, walking, search);
                return;
            }
            enemy.Pursuit = default;
            enemy.MeleeTurn = null;
            enemy.Waypoint = null;
            enemy.WalkKind = WalkKind.Stay;
            enemy.PendingWalk = Stay(enemy);
            enemy.PendingPaceScale = enemy.Pace;
            enemy.HasPendingWalk = true;
            return;
        }

        // Awareness.Uneasy: if currently looking at the player during the warning beat, stop and turn toward them;
        // if sight broke (player ducked behind a corner) or the cue was a sound, walk to investigate InvestigateAt.
        Vector3 spot = enemy.InvestigateAt ?? enemy.Pursuit.LastSeen;
        if (sees && enemy.CurrentlySeenInNoticing)
        {
            enemy.Pursuit = enemy.Pursuit with { Target = actors!.Player.Value, LastSeen = spot, Heading = Vector3.Zero, Searched = 0f };
            if (!halted) FaceToward(enemy, Facing.Yaw(spot - enemy.Feet, enemy.Yaw), seconds);
            enemy.MeleeTurn = null;
            enemy.Waypoint = null;
            enemy.WalkKind = WalkKind.Stay;
            enemy.PendingWalk = Stay(enemy);
            enemy.PendingPaceScale = enemy.Pace;
            enemy.HasPendingWalk = true;
            return;
        }

        if (enemy.InvestigateAt is Vector3 heardOrSeen
            && (enemy.Pursuit.Target != actors!.Player.Value || PlanarDistance(enemy.Pursuit.LastSeen, heardOrSeen) > 1.0f))
        {
            enemy.Pursuit = enemy.Pursuit with { Target = actors!.Player.Value, LastSeen = heardOrSeen, Heading = Vector3.Zero, Searched = 0f };
        }

        if (halted || !playerAlive || enemy.Pursuit.Target is null)
        {
            if (!halted) FaceToward(enemy, Facing.Yaw(spot - enemy.Feet, enemy.Yaw), seconds);
            enemy.PendingWalk = Stay(enemy);
            enemy.PendingPaceScale = enemy.Pace;
            enemy.HasPendingWalk = true;
            return;
        }

        StepResidentSearch(enemy, playerRadius, distance, seconds, walking, search);
    }

    private void StepResidentSearch(Enemy enemy, float playerRadius, float distance, float seconds,
        EnemyWalkingTuning walking, PursuitSearch search)
    {
        float pace = enemy.Pace * catalog.Chase.EffectiveNoticing.InvestigatePace;
        float stride = MathF.Max(1e-3f, enemy.Kind.Speed * MathF.Max(pace, 0.01f) * seconds);
        Gait gait = new(stride, seconds, grids, queryVisitedCells, walkStep);
        Quarry quarry = new(actors!.Player.Value, enemy.Pursuit.LastSeen, playerRadius, Noticed: false, InSight: false, distance);
        PursuitOrder order = new(PursuitMove.Chase, SearchArrivalRadius)
        {
            MayStrike = false,
            TakesTurn = false,
            Aside = walking.RetreatAside,
            Search = search,
        };
        PursuitStep next = pursuit!.Step(EnemyCrowd.Of(enemy), ref enemy.Pursuit, quarry, order, gait);
        enemy.Route = next.Walk.Route;
        enemy.WalkKind = next.Walk.Kind;
        enemy.MeleeTurn = null;
        enemy.Waypoint = next.State is PursuitState.Idle or PursuitState.Lost ? null : next.Walk.Waypoint ?? next.Walk.Feet;
        if (next.State == PursuitState.Search)
            FaceToward(enemy, next.Walk.Yaw, seconds);
        else if (enemy.InvestigateAt is Vector3 spot)
            FaceToward(enemy, Facing.Yaw(spot - enemy.Feet, enemy.Yaw), seconds);
        enemy.Doing.Guard?.Release();
        enemy.PendingWalk = next.Walk;
        enemy.PendingPaceScale = pace;
        enemy.HasPendingWalk = true;
    }

    private void DecideCombat(Enemy enemy, bool playerAlive, Vector3 playerFeet, float playerRadius, float playerHealthRatio,
        bool playerGuarding, bool playerAttacking, float distance, bool sees, bool currentlyPerceived, float seconds,
        EnemyWalkingTuning walking, PursuitSearch search)
    {
        Doing doing = enemy.Doing;
        bool stunned = enemy.Stats.Effects.Stunned;
        bool acting = doing.IsActing || doing.Is is DoingIs.Flinch or DoingIs.Stagger or DoingIs.Down || stunned;
        bool melee = enemy.Kind.KeepAway <= 0f;
        bool cornered = enemy.Pursuit.State == PursuitState.Blocked
            || (enemy.Pursuit.State == PursuitState.Retreat && enemy.WalkKind == WalkKind.Stay);

        tacticContext.BindActor(enemy, actors!.Player);
        ActionDefinition primaryAction = actions.Action(enemy.Kind.Action)!;
        bool hasPrimaryTurn = combat is null || !melee || combat.HasTurn(enemy, primaryAction, actors.Player);
        bool canGuard = enemy.Doing.Guard is not null && actors.TryGetRider(enemy.ActorId, out RiderActor rider)
            && rider.GuardBreath > (rider.GuardConfig?.CostPerBlow ?? 20f) * 0.5f;

        TacticsSituation situation = new(
            TargetAlive: playerAlive,
            SeesTarget: currentlyPerceived && sees,
            HasLineOfSight: currentlyPerceived && sees,
            Distance: distance,
            AttackRange: enemy.Kind.AttackRange,
            KeepAway: enemy.Kind.KeepAway,
            TargetHealthRatio: playerHealthRatio,
            TargetGuarding: sees && playerGuarding,
            TargetAttacking: sees && playerAttacking,
            Cornered: cornered,
            HasTurn: hasPrimaryTurn,
            Heart: enemy.Mind.Heart,
            BlastThreat: enemy.Mind.HasBlastThreat,
            CanGuard: canGuard,
            Context: tacticContext);

        int nearbyAllies = enemy.Mind.CourageTuning is { } cCfg ? CountNearbyAllies(enemy, cCfg.AllyRadius) : 0;
        bool isSafe = enemy.Mind.CourageTuning is { } safeCfg && (!sees || distance >= safeCfg.SafeDistance);
        TacticChoice? chosen = enemy.Mind.StepHostile(seconds, in situation, enemy.WoundsRatio, nearbyAllies, isSafe);
        EnemyTactic? tactic = chosen?.Definition;

        if (tactic?.Kind == TacticKind.Guard && !acting)
            enemy.Doing.Guard?.Press();
        else
            enemy.Doing.Guard?.Release();

        if (tactic?.Kind == TacticKind.Flee && !enemy.ReportedFlee)
        {
            enemy.ReportedFlee = true;
            NotifyAlliesOfLoss(enemy, Loss.Ran);
        }
        else if (tactic?.Kind != TacticKind.Flee)
        {
            enemy.ReportedFlee = false;
            enemy.Mind.ClearRefuge();
        }

        PursuitMove move;
        ActionDefinition? strikeAction = null;
        float? reach;
        bool mayStrike = false;
        bool takesTurn = melee;
        int side = 1;
        Vector3 refuge = default;

        if (tactic is null)
        {
            move = PursuitMove.Hold;
            reach = enemy.Kind.AttackRange;
            takesTurn = false;
        }
        else
        {
            switch (tactic.Kind)
            {
                case TacticKind.Flee:
                    move = PursuitMove.Flee;
                    reach = null;
                    takesTurn = false;
                    refuge = enemy.Mind.ResolveRefuge(enemy.Feet, playerFeet, walkStep,
                        blocked: enemy.Pursuit.State == PursuitState.Blocked,
                        NearestWalkable,
                        target => CanReachWalkable(enemy.Feet, target));
                    if (enemy.Mind.Heart != Heart.Broken)
                    {
                        // Cornered and chose to fight on: switch to closing/holding right away.
                        move = melee ? PursuitMove.Chase : PursuitMove.Hold;
                        reach = enemy.Kind.AttackRange;
                        takesTurn = melee;
                    }
                    break;

                case TacticKind.Attack:
                    strikeAction = actions.Action(tactic.Action!)!;
                    float attackReach = tactic.MaxRange > 0f ? tactic.MaxRange : enemy.Kind.AttackRange;
                    reach = currentlyPerceived ? attackReach : MathF.Min(attackReach, SearchArrivalRadius);
                    move = melee ? PursuitMove.Chase : PursuitMove.Hold;
                    mayStrike = !acting && playerAlive && combat is not null
                        && combat.Readiness(enemy.ActorId, strikeAction) == ActionRefusal.None;
                    break;

                case TacticKind.KeepAway:
                    move = acting ? PursuitMove.Hold : PursuitMove.Retreat;
                    reach = enemy.Kind.AttackRange;
                    takesTurn = false;
                    break;

                case TacticKind.Flank:
                    move = melee ? (acting ? PursuitMove.Chase : PursuitMove.Strafe) : (acting ? PursuitMove.Hold : PursuitMove.Strafe);
                    reach = enemy.Kind.AttackRange;
                    side = ChooseClearFlankSide(enemy, playerFeet, tactic.FlankSide != 0 ? tactic.FlankSide : enemy.Mind.FlankDirection);
                    break;

                case TacticKind.Hold or TacticKind.Guard:
                    move = melee ? PursuitMove.Chase : PursuitMove.Hold;
                    reach = currentlyPerceived ? enemy.Kind.AttackRange : MathF.Min(enemy.Kind.AttackRange, SearchArrivalRadius);
                    break;

                default: // TacticKind.Chase
                    move = melee ? PursuitMove.Chase : (acting ? PursuitMove.Hold : PursuitMove.Chase);
                    reach = currentlyPerceived ? enemy.Kind.AttackRange : MathF.Min(enemy.Kind.AttackRange, SearchArrivalRadius);
                    break;
            }
        }

        PursuitOrder order = new(move, reach)
        {
            MayStrike = mayStrike,
            TakesTurn = takesTurn,
            Aside = walking.RetreatAside,
            Side = side,
            Refuge = refuge,
            Search = enemy.Role == EnemyRole.Resident ? search : null,
        };
        float pace = move == PursuitMove.Strafe ? enemy.Pace * FlankPaceScale : enemy.Pace;
        float stride = MathF.Max(1e-3f, enemy.Kind.Speed * MathF.Max(pace, 0.01f) * seconds);
        Gait gait = new(stride, seconds, grids, queryVisitedCells, walkStep);
        Quarry? quarry = playerAlive ? new Quarry(actors.Player.Value, playerFeet, playerRadius, currentlyPerceived, sees, distance) : null;

        PursuitStep next = pursuit!.Step(EnemyCrowd.Of(enemy), ref enemy.Pursuit, quarry, order, gait);
        enemy.Route = next.Walk.Route;
        enemy.WalkKind = next.Walk.Kind;
        enemy.MeleeTurn = next.Turn?.Kind;
        enemy.Waypoint = next.State == PursuitState.Idle ? null : next.Walk.Waypoint ?? next.Walk.Feet;

        if (move == PursuitMove.Strafe && next.State == PursuitState.Blocked)
            enemy.Mind.FlipFlank();

        if (next.StrikeDue && strikeAction is not null && combat is not null)
        {
            if (combat.BeginEnemy(enemy, strikeAction, actors.Player))
                acting = true;
        }

        // While lunging, IStrikeRules.Comes owns turning and body motion directly.
        if (!doing.IsComing && !stunned && doing.Is is not (DoingIs.Flinch or DoingIs.Stagger or DoingIs.Down))
        {
            if (next.State == PursuitState.Flee)
                FaceToward(enemy, next.Walk.Yaw, seconds);
            else if (currentlyPerceived && sees && (acting || doing.Is == DoingIs.Guard || next.State is PursuitState.Strike or PursuitState.Retreat or PursuitState.Strafe or PursuitState.Wait or PursuitState.Idle))
                FaceToward(enemy, Facing.Yaw(playerFeet - enemy.Feet, enemy.Yaw), seconds);
            else if (next.State != PursuitState.Idle)
                FaceToward(enemy, next.Walk.Yaw, seconds);
        }

        enemy.PendingWalk = acting ? Stay(enemy) : next.Walk;
        enemy.PendingPaceScale = pace;
        enemy.HasPendingWalk = true;
    }

    // A range wanderer strolls calmly between random points inside its authored area, using Wayfinder + KeepApart so targets never stack.
    private void DecideWanderer(Enemy enemy, float seconds)
    {
        float pace = enemy.Pace;
        WalkStep walk = Stay(enemy);
        bool halted = enemy.Stats.Effects.Stunned || enemy.HurtFor > 0f || enemy.Doing.Is is DoingIs.Flinch or DoingIs.Stagger;
        if (rangeArea is { } area && !halted)
        {
            if (enemy.PauseLeft > 0f)
            {
                enemy.PauseLeft = MathF.Max(0f, enemy.PauseLeft - seconds);
                if (enemy.PauseLeft <= 0f) enemy.WanderGoal = PickWanderPoint(area);
            }
            else
            {
                enemy.WanderGoal ??= PickWanderPoint(area);
                if (PlanarDistance(enemy.WanderGoal.Value, enemy.Feet) < WaypointReached)
                {
                    enemy.WanderGoal = null;
                    enemy.Waypoint = null;
                    enemy.PauseLeft = float.Lerp(area.PauseMin, area.PauseMax, (float)random.NextDouble());
                }
                else if (ways is not null)
                {
                    float moveScale = pace * area.MoveScale;
                    float stride = MathF.Max(1e-3f, enemy.Kind.Speed * MathF.Max(moveScale, 0.01f) * seconds);
                    walk = ways.Step(EnemyCrowd.Of(enemy), new WalkRequest(enemy.WanderGoal.Value, stride, seconds, grids, queryVisitedCells, walkStep) { ToSpot = true });
                    enemy.Route = walk.Route;
                    enemy.WalkKind = walk.Kind;
                    enemy.Waypoint = walk.Waypoint ?? walk.Feet;
                    if (walk.Kind != WalkKind.Stay) FaceToward(enemy, walk.Yaw, seconds);
                }
            }
        }
        enemy.PendingWalk = walk;
        enemy.PendingPaceScale = pace * (rangeArea?.MoveScale ?? 1f);
        enemy.HasPendingWalk = true;
    }

    // --- Walking, Spawning & Handlers ---

    private void ConfigureWalking(SpatialSession walkSession, WalkGrid grid, float agentRadius, float agentHeight, uint visitedCells, bool withPursuit)
    {
        grids[0] = grid.Id;
        gridAgentRadius = agentRadius;
        queryVisitedCells = visitedCells;
        walkStep = 0;

        EnemyWalkingTuning walking = catalog.Chase.EffectiveWalking;
        WalkGround ground = new(actors?.Barriers ?? new Barriers(engine.Spatial, walkSession));
        StandInSearch standIn = new(Rings: 6, Level: 1.5f);
        WalkGrid[] gridList = [grid];
        Wayfinder finder = new(ground, new WalkRules
        {
            KeepApart = new BodiesApart(crowd, walking.ToBodiesApart()),
            Footing = new Footing(ground, gridList, standIn, within: 0f, againAfter: 0),
            WayOut = new NearestOut(ground, gridList, standIn),
            Backoff = new WalkBackoff(First: 8, Most: 64),
        });
        ways = finder;
        if (withPursuit)
        {
            meleeCircle = new MeleeCircle(walking.ToMeleeCircle(),
                (target, place, radius) => finder.Reaches(target.Feet, place, new BodySize(radius, agentHeight), grids));
            pursuit = new Pursuit(finder, meleeCircle);
        }
        else
        {
            meleeCircle = null;
            pursuit = null;
        }
    }

    private BodySize BodyFor(EnemyKind kind)
    {
        float radius = MathF.Min(kind.Look.Size[0], kind.Look.Size[2]) / 2f;
        float height = kind.Look.Size[1];
        return new BodySize(radius, height) { WalksIn = radius > gridAgentRadius ? gridAgentRadius : null };
    }

    // The chase timer, then waves through the entry portal, each larger and sooner than the last.
    private void Escalate(float seconds)
    {
        if (chaseLeft > 0)
        {
            chaseLeft -= seconds;
            if (chaseLeft > 0) return;
        }
        waveLeft -= seconds;
        if (waveLeft > 0) return;
        ChaseTuning chase = catalog.Chase;
        int size = (int)MathF.Round(chase.WaveSize.At(depth) + chase.WaveGrowth * wave);
        int alive = AliveCount;
        int spawned = 0;
        for (int i = 0; i < size && alive + spawned < chase.MaximumAlive; i++)
        {
            Spawn(ChaseTuning.Pick(chase.WaveKinds, random), entry, EnemyRole.Chaser);
            spawned++;
        }
        if (spawned > 0)
        {
            actors?.Settle();
            if (combat is not null && actors is not null)
                foreach (Enemy e in Roster)
                    if (e.Role == EnemyRole.Chaser) combat.MarkHostile(e.ActorId, actors.Player);
        }
        wave++;
        waveLeft = MathF.Max(chase.WaveSeconds.Minimum, chase.WaveSeconds.At(depth) - chase.WaveShrink * wave);
    }

    private void Spawn(string kindId, Vector3 around, EnemyRole role)
    {
        EnemyKind kind = catalog.Kind(kindId);
        float angle = (float)(random.NextDouble() * Math.Tau), reach = (float)random.NextDouble() * catalog.Chase.SpawnSpread;
        Vector3 at = around + new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * reach;
        Vector3 feet = navigation!.Nearest(at) ?? around;
        float yaw = (float)(random.NextDouble() * Math.Tau);
        RequireRoster().SpawnEnemy(kind, mechanics, feet, yaw, role, BodyFor(kind), settle: false);
    }

    private void HandleHurt(Enemy enemy)
    {
        enemy.HurtFor = Flinch;
        if (enemy.Role == EnemyRole.Resident)
        {
            noticing?.Touch(enemy, CurrentPlayerCue());
            if (actors is not null) combat?.MarkHostile(enemy.ActorId, actors.Player);
        }
    }

    private void HandleDied(Enemy enemy)
    {
        if (enemy.Role != EnemyRole.Wanderer)
            NotifyAlliesOfLoss(enemy, Loss.Fell);
        Forget(enemy);
        if (enemy.Role != EnemyRole.Wanderer) fallen.Add(enemy);
        if (actors is { Disposed: false })
        {
            int excess = actors.CorpseEnemies.Count - CorpsesKept;
            for (int i = 0; i < excess; i++)
                actors.ClearCorpse(actors.CorpseEnemies[i].ActorId);
        }
        onTargetCountChanged?.Invoke(AliveCount);
    }

    private void HandleRemoved(Enemy enemy)
    {
        Forget(enemy);
        onTargetCountChanged?.Invoke(AliveCount);
    }

    private void NotifyAlliesOfLoss(Enemy lost, Loss loss)
    {
        if (actors is null || actors.Disposed) return;
        IReadOnlyList<Enemy> living = Roster;
        for (int i = 0; i < living.Count; i++)
        {
            Enemy ally = living[i];
            if (ally == lost || !ally.Alive || ally.Mind.Courage is null) continue;
            if (PlanarDistance(ally.Feet, lost.Feet) > ally.Kind.Sight) continue;
            if (actors.Barriers.Stops(Reaching.Look, ally.Eye, lost.Eye)) continue;
            ally.Mind.NotifyAllyLoss(loss);
        }
    }

    private int ChooseClearFlankSide(Enemy self, Vector3 targetFeet, int preferred)
    {
        Vector3 toTarget = (targetFeet - self.Feet) with { Y = 0f };
        if (toTarget.LengthSquared() < 1e-4f) return preferred;
        Vector3 forward = Vector3.Normalize(toTarget);
        Vector3 right = new(-forward.Z, 0f, forward.X);
        int rightAllies = 0, leftAllies = 0;
        IReadOnlyList<Enemy> living = Roster;
        for (int i = 0; i < living.Count; i++)
        {
            Enemy other = living[i];
            if (other == self || !other.Alive) continue;
            Vector3 off = (other.Feet - self.Feet) with { Y = 0f };
            float distSq = off.LengthSquared();
            if (distSq > 6.25f || distSq < 1e-4f) continue; // within 2.5 m
            float sideDot = Vector3.Dot(off, right);
            if (sideDot > 0.1f) rightAllies++;
            else if (sideDot < -0.1f) leftAllies++;
        }
        if (preferred > 0 && rightAllies > leftAllies) return -1;
        if (preferred < 0 && leftAllies > rightAllies) return 1;
        return preferred;
    }

    private int CountNearbyAllies(Enemy self, float radius)
    {
        int count = 0;
        float radiusSq = radius * radius;
        IReadOnlyList<Enemy> living = Roster;
        for (int i = 0; i < living.Count; i++)
        {
            Enemy other = living[i];
            if (other == self || !other.Alive || other.Role == EnemyRole.Wanderer) continue;
            if (other.Mind.Heart == Heart.Broken) continue;
            Vector2 d = new(other.Feet.X - self.Feet.X, other.Feet.Z - self.Feet.Z);
            if (d.LengthSquared() <= radiusSq) count++;
        }
        return count;
    }

    // Advances the enemy's physical capsule with ProposeCharacterStep toward WalkStep.Feet, preserving Pace slow, Doing.Goes() push and knockback.
    private void StepBody(Enemy enemy, in WalkStep walk, float seconds, float paceScale, Vector3 push)
    {
        Vector2 movement = Vector2.Zero;
        float heading = enemy.Yaw;
        if (walk.Kind == WalkKind.SetDown)
        {
            enemy.Centre = walk.Feet + Vector3.UnitY * (enemy.Kind.Look.Size[1] * .5f);
        }
        else if (walk.Kind != WalkKind.Stay && paceScale > 0f)
        {
            Vector3 way = (walk.Feet - enemy.Feet) with { Y = 0f };
            float across = way.Length();
            float maxStep = enemy.Kind.Speed * seconds;
            if (across > 1e-4f && maxStep > 0f)
            {
                heading = Facing.Yaw(way, enemy.Yaw);
                movement = new Vector2(0f, MathF.Min(paceScale, across / maxStep));
            }
        }
        Vector3 externalVelocity = enemy.Stats.Effects.KnockbackVelocity(enemy.Feet);
        if (push.LengthSquared() > 1e-10f && seconds > 1e-5f)
            externalVelocity += push / seconds;
        ApplyCharacterStep(enemy, new CharacterControllerCommand(movement, heading, false, false, false, externalVelocity, Vector3.Zero,
            seconds, ++enemy.Sequence), seconds);
    }

    private void ApplyCharacterStep(Enemy enemy, CharacterControllerCommand command, float seconds)
    {
        CharacterControllerConfig body = bodies[enemy.Kind.Id];
        try
        {
            CharacterStepReceipt receipt = engine.Spatial.ProposeCharacterStep(new CharacterStepRequest(session!, enemy.Centre, enemy.Motion, default,
                ReadOnlyMemory<CharacterObstacle>.Empty, ReadOnlyMemory<CharacterMeshInstance>.Empty, body, command));
            enemy.Centre = receipt.Transform.Translation;
            enemy.Motion = receipt.Motion;
            actors?.SyncTransform(enemy.ActorId, enemy.Feet, enemy.Yaw);
        }
        catch (EngineCallException failure) when (BodyRecovery.IsUnresolvedPenetration(failure))
        {
            RecoverEnemyPenetration(enemy, body, seconds);
        }
    }

    private void RecoverEnemyPenetration(Enemy enemy, CharacterControllerConfig body, float seconds)
    {
        float halfH = enemy.Kind.Look.Size[1] * .5f;
        float dt = MathF.Max(1e-4f, seconds);
        Vector3 baseFeet = enemy.Feet;
        Vector3[] probes =
        [
            new(0.45f, 0f, 0f), new(-0.45f, 0f, 0f), new(0f, 0f, 0.45f), new(0f, 0f, -0.45f),
            new(0.90f, 0f, 0f), new(-0.90f, 0f, 0f), new(0f, 0f, 0.90f), new(0f, 0f, -0.90f),
            new(0.65f, 0f, 0.65f), new(-0.65f, 0f, 0.65f), new(0.65f, 0f, -0.65f), new(-0.65f, 0f, -0.65f),
        ];

        for (int i = 0; i <= probes.Length; i++)
        {
            Vector3 candidateFeet;
            if (i < probes.Length)
            {
                candidateFeet = baseFeet + probes[i];
            }
            else if (NearestWalkable(baseFeet) is Vector3 snapped)
            {
                candidateFeet = snapped;
            }
            else
            {
                break;
            }
            Vector3 centre = candidateFeet + Vector3.UnitY * (halfH + 0.05f);
            try
            {
                CharacterStepReceipt receipt = engine.Spatial.ProposeCharacterStep(new CharacterStepRequest(session!, centre, default, default,
                    ReadOnlyMemory<CharacterObstacle>.Empty, ReadOnlyMemory<CharacterMeshInstance>.Empty, body,
                    new CharacterControllerCommand(Vector2.Zero, enemy.Yaw, false, false, false, Vector3.Zero, Vector3.Zero, dt, ++enemy.Sequence)));
                enemy.Centre = receipt.Transform.Translation;
                enemy.Motion = receipt.Motion;
                actors?.SyncTransform(enemy.ActorId, enemy.Feet, enemy.Yaw);
                return;
            }
            catch (EngineCallException retry) when (BodyRecovery.IsUnresolvedPenetration(retry))
            {
            }
        }
        enemy.Motion = default;
        actors?.SyncTransform(enemy.ActorId, enemy.Feet, enemy.Yaw);
    }

    private Vector3? NearestWalkable(Vector3 spot)
    {
        if (navigation is not null) return navigation.Nearest(spot);
        if (rangeGrid is not null && session is not null && rangeGrid.Usable)
        {
            NavigationWaypointReadout result = engine.Spatial.EvaluateNavigationWaypoint(
                new NavigationStepRequest(session, spot, spot, RangeCellSize, RangeVisitedCells, rangeGrid.Id));
            return result.Outcome == NavigationPathOutcome.Reached ? result.NextWaypoint : null;
        }
        return null;
    }

    private bool CanReachWalkable(Vector3 from, Vector3 to) =>
        ways is not null && ways.Reaches(from, to, new BodySize(gridAgentRadius, RangeAgentHeight), grids);

    private PlayerSenseCue CurrentPlayerCue() => playerCue?.Invoke() ?? default;

    private float PlayerHealthRatio()
    {
        if (actors is null || !actors.TryGetRider(actors.Player, out RiderActor rider)) return 1f;
        var health = rider.Stats.Health;
        return health.MaximumValue > 0d ? Math.Clamp((float)(health.Current / health.MaximumValue), 0f, 1f) : 1f;
    }

    private Vector3 PickWanderPoint(WanderArea area) => new(
        float.Lerp(area.Min.X, area.Max.X, (float)random.NextDouble()), 0f,
        float.Lerp(area.Min.Y, area.Max.Y, (float)random.NextDouble()));

    private static string DescribeAwareness(Enemy e) => e.Awareness switch
    {
        Awareness.Knows => " aware",
        Awareness.Uneasy => FormattableString.Invariant($" uneasy({e.AwarenessShare * 100f:0}%)"),
        _ => "",
    };

    private static void FaceToward(Enemy enemy, float targetYaw, float seconds)
    {
        float turn = MathF.IEEERemainder(targetYaw - enemy.Yaw, MathF.Tau);
        enemy.Yaw += Math.Clamp(turn, -FaceTurn * seconds, FaceTurn * seconds);
    }

    private static WalkStep Stay(Enemy enemy) => new(WalkKind.Stay, enemy.Feet, enemy.Yaw, NavigationPathOutcome.Reached, null);

    private static float PlanarDistance(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    private void Forget(Enemy enemy)
    {
        noticing?.Forget(enemy);
        if (pursuit is not null) pursuit.Forget(enemy.Entity);
        else ways?.Forget(enemy.Entity);
    }

    private void ForgetAll()
    {
        IReadOnlyList<Enemy> living = Roster;
        for (int i = 0; i < living.Count; i++) Forget(living[i]);
    }

    private void Clear()
    {
        ForgetAll();
        actors?.RemoveAllEnemies("cleared");
        fallen.Clear();
        stepSnapshot.Clear();
        crowd.SetPlayer(null);
        view.Clear();
        actors?.Settle();
    }

    private LevelRoster RequireRoster() =>
        actors is not null && !actors.Disposed
            ? actors
            : throw new InvalidOperationException("Cannot spawn enemies without an active level roster.");

    private sealed class TacticContext(ActionCatalog actions) : ITacticContext
    {
        private CombatStrikes? combat;
        private Enemy? enemy;
        private ActorId target;

        internal void BindCombat(CombatStrikes? activeCombat) => combat = activeCombat;

        internal void BindActor(Enemy currentEnemy, ActorId currentTarget)
        {
            enemy = currentEnemy;
            target = currentTarget;
        }

        public ActionRefusal ActionReady(string actionId)
        {
            if (combat is null || enemy is null || actions.Action(actionId) is not { } action) return ActionRefusal.Busy;
            return combat.Readiness(enemy.ActorId, action);
        }

        public bool HasTurnFor(string actionId)
        {
            if (combat is null || enemy is null || actions.Action(actionId) is not { } action) return true;
            return combat.HasTurn(enemy, action, target);
        }
    }
}

/// <summary>An open wandering area for passive shooting-gallery targets: bounds in XZ, pause range, speed share and spawn spots.</summary>
internal sealed record WanderArea(Vector2 Min, Vector2 Max, float PauseMin, float PauseMax, float MoveScale,
    (string Kind, Vector3 Feet)[] Spawns);
