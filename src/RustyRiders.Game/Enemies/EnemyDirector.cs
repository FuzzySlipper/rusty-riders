using System.Numerics;
using Rusty.Engine;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Content;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Between;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Enemies;

/// <summary>
/// A level's enemies and its chase: residents wait at the resident spots until they see or hear the player (or are
/// hurt), searching last-seen spots if line of sight breaks; after the chase timer, waves come through the entry portal,
/// larger and more often each time, and always know where the player is. Navigation, body separation, pursuit and melee
/// turn-taking run through <see cref="RustyWorlds.Walking"/> while each enemy's physical body advances via Engine
/// character steps. Everything advances only on the world seconds passed to <see cref="Step"/>.
/// </summary>
internal sealed class EnemyDirector : IDisposable
{
    private const ulong FirstObjectId = 4_900_000; // shots; bodies are EnemyView's
    private const float FaceTurn = MathF.PI * 4f; // radians a second an enemy turns toward its heading
    private const float WaypointReached = .6f;
    private const float SearchArrivalRadius = 1.6f; // how close a ranged searcher gets to LastSeen before looking further
    private const float GroundAcceleration = 40f;
    private const float GroundBraking = 40f;
    private const float RangeCellSize = 0.75f;
    private const float RangeAgentRadius = 0.35f;
    private const float RangeAgentHeight = 1.8f;
    private const float RangeStepHeight = 0.4f;
    private const uint RangeVisitedCells = 16_000;
    private const int CorpsesKept = 16;
    private const float Flinch = .4f; // world seconds an enemy flinches when hurt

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
    private readonly ulong[] grids = new ulong[1];
    private readonly IActionActor[] playerTarget = new IActionActor[1];
    private LevelRoster? actors;
    private Action<int>? onTargetCountChanged;
    private ActionResolution? resolution;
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
        CharacterControllerConfig baseline = engine.Spatial.DefaultCharacterControllerConfig();
        foreach (EnemyKind kind in catalog.Kinds)
        {
            float radius = MathF.Min(kind.Look.Size[0], kind.Look.Size[2]) / 2f;
            CharacterControllerConfig body = baseline with
            {
                Shape = baseline.Shape with { StandingHeight = kind.Look.Size[1], CrouchedHeight = kind.Look.Size[1] * .6f, Radius = radius }, // enemies never crouch; the Engine wants a lower crouch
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

    /// <summary>The living enemies projected from the active <see cref="LevelRoster"/>, for the player's actions to hit.</summary>
    internal IReadOnlyList<IActionActor> Living => actors is { Disposed: false } ? actors.LivingEnemyTargets : [];
    /// <summary>The typed live enemy roster projected from the active <see cref="LevelRoster"/>.</summary>
    internal IReadOnlyList<Enemy> Roster => actors is { Disposed: false } ? actors.LivingEnemies : [];
    /// <summary>Retained corpses currently projected from the active <see cref="LevelRoster"/>.</summary>
    internal IReadOnlyList<Enemy> Corpses => actors is { Disposed: false } ? actors.CorpseEnemies : [];
    internal MeleeCircle? MeleeCircle => meleeCircle;
    internal int AliveCount => actors is { Disposed: false } ? actors.LivingEnemies.Count : 0;
    internal bool Active => resolution is not null;

    /// <summary>Binds this director to the active scene's <see cref="LevelRoster"/> harm, fate and removal callbacks.</summary>
    internal void Attach(LevelRoster? levelActors, Action<int>? targetCountChanged = null)
    {
        actors?.SetEnemyHandlers(null, null, null);
        actors = levelActors;
        onTargetCountChanged = targetCountChanged;
        actors?.SetEnemyHandlers(HandleHurt, HandleDied, HandleRemoved);
    }

    /// <summary>Enemies that fell since this was last read (what they drop is the loot owner's).</summary>
    internal IReadOnlyList<Enemy> TakeFallen()
    {
        Enemy[] taken = [.. fallen];
        fallen.Clear();
        return taken;
    }

    /// <summary>A level begins: its residents take their spots and the chase timer starts, by the run's depth.</summary>
    internal void Enter(LevelScene level, int runDepth, int seed)
    {
        Clear();
        rangeArea = null;
        rangeGrid = null;
        session = level.Session;
        navigation = level.Navigation;
        resolution = new ActionResolution(engine, level.Session, mechanics, actors?.Barriers);
        entry = level.Points.Entry;
        depth = runDepth;
        random = new Random(seed);
        chaseLeft = catalog.Chase.ChaseSeconds.At(depth);
        wave = 0;
        waveLeft = 0;
        ConfigureWalking(level.Session, level.Navigation.Grid, level.Navigation.Tuning.AgentRadius,
            level.Navigation.Tuning.AgentHeight, level.Navigation.QueryVisitedCells, withPursuit: true);
        foreach (Vector3 spot in level.Points.Residents)
            for (int i = 0; i < catalog.Chase.ResidentsPerSpot; i++)
                Spawn(ChaseTuning.Pick(catalog.Chase.ResidentKinds, random), spot, EnemyRole.Resident);
        actors?.Settle();
    }

    /// <summary>A combat test range begins: passive wandering targets spawn without a chase timer or attacks.</summary>
    internal void EnterRange(SpatialSession rangeSession, WanderArea area, int seed)
    {
        Clear();
        session = rangeSession;
        navigation = null;
        rangeArea = area;
        resolution = new ActionResolution(engine, rangeSession, mechanics, actors?.Barriers);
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
        ConfigureWalking(rangeSession, rangeGrid, RangeAgentRadius, RangeAgentHeight, RangeVisitedCells, withPursuit: false);
        RespawnRange();
    }

    /// <summary>Clears any living or fallen range targets and spawns a fresh set of passive wanderers.</summary>
    internal int RespawnRange()
    {
        if (rangeArea is not { } area) return 0;
        ForgetAll();
        actors?.RemoveAllEnemies("respawn-range");
        fallen.Clear();
        resolution?.Clear();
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
        onTargetCountChanged?.Invoke(AliveCount);
        return spawned;
    }

    /// <summary>Sets the time left before the chase begins (developer overrides); 0 brings the first wave at once.</summary>
    internal void SetChase(float seconds)
    {
        chaseLeft = seconds;
        if (seconds <= 0) waveLeft = 0;
    }

    /// <summary>One line per enemy: kind, role, awareness, pursuit state, melee turn, health and place relative to a point.</summary>
    internal IEnumerable<string> Describe(Vector3 from) => Roster.Select(e => FormattableString.Invariant(
        $"{e.Entity} {e.Kind.Id} {e.Role}{(e.Aware ? " aware" : "")}{(e.Pursuit.State != PursuitState.Idle ? " " + e.Pursuit.State : "")}{(e.MeleeTurn is MeleeTurnKind.Slot or MeleeTurnKind.Wait ? " [" + e.MeleeTurn + "]" : "")} health {e.Health} at {e.Feet.X:0.0},{e.Feet.Z:0.0} ({Vector3.Distance(e.Feet, from):0.0} m){(e.User.Busy ? " " + e.User.Phase : "")}{(e.Waypoint is { } w ? $" → {w.X:0.0},{w.Z:0.0} ({e.Route})" : "")}"));

    /// <summary>No level (the gallery): no enemies and no chase.</summary>
    internal void Leave()
    {
        Clear();
        resolution = null;
        navigation = null;
        rangeGrid = null;
        ways = null;
        meleeCircle = null;
        pursuit = null;
        rangeArea = null;
        session = null;
    }

    /// <summary>
    /// Advances the chase, every enemy's senses, pursuit/walking step, physical body and action, and their shots, by
    /// admitted world seconds. <paramref name="player"/> is who they hunt and hit.
    /// </summary>
    internal void Step(float seconds, IActionActor player, bool advanceEffects = true)
    {
        if (seconds <= 0f || resolution is null || session is null) return;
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

        // Reconcile any externally depleted health (and advance effects when called standalone outside Play.Step).
        actors?.CheckVitals();
        if (advanceEffects)
        {
            actors?.AdvanceEffects(seconds);
            actors?.CheckVitals();
        }

        SpatialEntityCollider playerBox = player.Hitbox;
        Vector3 playerFeet = new((playerBox.Min.X + playerBox.Max.X) * .5f, playerBox.Min.Y, (playerBox.Min.Z + playerBox.Max.Z) * .5f);
        float playerRadius = MathF.Max(0.1f, MathF.Min(playerBox.Max.X - playerBox.Min.X, playerBox.Max.Z - playerBox.Min.Z) * .5f);
        float playerHeight = MathF.Max(0.2f, playerBox.Max.Y - playerBox.Min.Y);
        crowd.SetPlayer(player.Alive ? new Walker(player.Entity, playerFeet, 0f, new BodySize(playerRadius, playerHeight)) : null);
        playerTarget[0] = player;

        EnemyWalkingTuning walking = catalog.Chase.EffectiveWalking;
        PursuitSearch search = walking.ToSearch();

        IReadOnlyList<Enemy> living = Roster;
        stepSnapshot.Clear();
        for (int i = 0; i < living.Count; i++) stepSnapshot.Add(living[i]);

        for (int i = 0; i < stepSnapshot.Count; i++)
        {
            Enemy enemy = stepSnapshot[i];
            enemy.HurtFor = MathF.Max(0f, enemy.HurtFor - seconds);
            if (!enemy.Alive) continue;
            if (enemy.Role == EnemyRole.Wanderer)
            {
                MoveWanderer(enemy, seconds);
                continue;
            }

            float distance = PlanarDistance(enemy.Feet, playerFeet);
            bool sees = player.Alive && resolution.Clear(enemy.Eye, player.Eye);
            bool noticed = Sense(enemy, player, playerFeet, distance, sees);
            StepHostile(enemy, player, playerFeet, playerRadius, distance, sees, noticed, seconds, walking, search);
            if (enemy.User.Step(seconds) is { } landed && enemy.Alive)
                resolution.Land(landed, enemy, enemy.User.Aim, playerTarget, enemy.User.Scale);
        }
        stepSnapshot.Clear();

        resolution.Step(seconds, playerTarget);
        if (advanceEffects)
        {
            actors?.CheckVitals();
            actors?.Settle();
        }
        playerTarget[0] = null!;
    }

    /// <summary>Enemies (as their models, or boxes) and retained corpses projected from <see cref="LevelRoster"/>, and their shots.</summary>
    internal IEnumerable<AppearanceFact> Facts()
    {
        ulong id = FirstObjectId;
        foreach (AppearanceFact body in view.Facts(Roster, Corpses)) yield return body;
        foreach (Projectile shot in resolution?.Projectiles ?? [])
            yield return new AppearanceFact(id++, false, 0, new Transform(shot.Position, Quaternion.Identity, new Vector3(.25f)), bolt, true, RenderLayer.Scene);
    }

    /// <summary>Sets the models' clips from the <see cref="LevelRoster"/> projection; call after the snapshot holding their bodies is published.</summary>
    internal void Animate() => view.Animate(Roster, Corpses);

    /// <summary>Models or clips that did not open (those kinds are drawn as boxes).</summary>
    internal IReadOnlyList<string> Problems => view.Problems;

    /// <summary>The chase line (time to the chase or the next wave, or the warning) and how many enemies are about.</summary>
    internal (string Chase, string Hostiles) Hud()
    {
        if (resolution is null) return ("", "");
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
        if (spawned > 0) actors?.Settle();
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
        enemy.HurtSinceSense = true;
        if (enemy.Role == EnemyRole.Resident) enemy.Aware = true;
    }

    private void HandleDied(Enemy enemy)
    {
        Forget(enemy.Entity);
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
        Forget(enemy.Entity);
        onTargetCountChanged?.Invoke(AliveCount);
    }

    // A resident notices the player it sees (within sight & FOV until already aware), hears within hearing, or when hurt.
    // A wave chaser always knows where the living player is.
    private static bool Sense(Enemy enemy, IActionActor player, Vector3 playerFeet, float distance, bool sees)
    {
        bool hurtNow = enemy.HurtSinceSense;
        enemy.HurtSinceSense = false;
        if (!player.Alive) return false;
        if (enemy.Role == EnemyRole.Chaser)
        {
            enemy.Aware = true;
            return true;
        }
        bool heard = distance <= enemy.Kind.Hearing;
        bool spotted = false;
        if (sees && distance <= enemy.Kind.Sight)
        {
            if (enemy.Aware)
            {
                spotted = true;
            }
            else
            {
                Vector3 to = (playerFeet - enemy.Feet) with { Y = 0f };
                spotted = to.LengthSquared() <= 1e-6f
                    || Vector3.Dot(Vector3.Normalize(to), Facing.Forward(enemy.Yaw)) >= MathF.Cos(enemy.Kind.FieldOfViewDegrees * MathF.PI / 360f);
            }
        }
        if (hurtNow || heard || spotted)
        {
            enemy.Aware = true;
            return true;
        }
        // If Aware was enabled before Pursuit recorded a target, seed LastSeen once so it searches from there.
        return enemy.Aware && enemy.Pursuit.Target is null;
    }

    private void StepHostile(Enemy enemy, IActionActor player, Vector3 playerFeet, float playerRadius, float distance,
        bool sees, bool noticed, float seconds, EnemyWalkingTuning walking, PursuitSearch search)
    {
        ActionDefinition action = actions.Action(enemy.Kind.Action)!;
        bool acting = enemy.User.Busy || enemy.Stats.Effects.Stunned;
        bool ready = !acting && player.Alive && enemy.User.Readiness(action) == ActionRefusal.None;
        bool melee = enemy.Kind.KeepAway <= 0f;

        PursuitMove move;
        if (melee)
        {
            move = PursuitMove.Chase;
        }
        else if (acting)
        {
            move = PursuitMove.Hold;
        }
        else if (noticed && sees && distance < enemy.Kind.KeepAway)
        {
            move = PursuitMove.Retreat;
        }
        else if (noticed && sees && distance <= enemy.Kind.AttackRange)
        {
            move = PursuitMove.Hold;
        }
        else
        {
            move = PursuitMove.Chase;
        }

        // Ranged enemies prioritize backing out of KeepAway unless cornered (Blocked or held still by a niche),
        // since their action cooldown expires during recovery and shooting immediately would pin them at close range.
        bool cornered = enemy.Pursuit.State == PursuitState.Blocked
            || (enemy.Pursuit.State == PursuitState.Retreat && enemy.WalkKind == WalkKind.Stay);
        bool mayStrike = ready && (move != PursuitMove.Retreat || cornered);

        // While searching for an unseen target, cap Reach so ranged kinds walk close to LastSeen before advancing the search.
        float reach = noticed ? enemy.Kind.AttackRange : MathF.Min(enemy.Kind.AttackRange, SearchArrivalRadius);
        PursuitOrder order = new(move, reach)
        {
            MayStrike = mayStrike,
            TakesTurn = melee,
            Aside = walking.RetreatAside,
            Search = enemy.Role == EnemyRole.Resident ? search : null,
        };
        float pace = enemy.Pace;
        float stride = MathF.Max(1e-3f, enemy.Kind.Speed * MathF.Max(pace, 0.01f) * seconds);
        Gait gait = new(stride, seconds, grids, queryVisitedCells, walkStep);
        Quarry? quarry = player.Alive ? new Quarry(player.Entity, playerFeet, playerRadius, noticed, sees, distance) : null;

        PursuitStep next = pursuit!.Step(EnemyCrowd.Of(enemy), ref enemy.Pursuit, quarry, order, gait);
        enemy.Route = next.Walk.Route;
        enemy.WalkKind = next.Walk.Kind;
        enemy.MeleeTurn = next.Turn?.Kind;
        enemy.Waypoint = next.State == PursuitState.Idle ? null : next.Walk.Waypoint ?? next.Walk.Feet;
        if (next.State == PursuitState.Lost) enemy.Aware = false;

        if (next.StrikeDue)
        {
            Vector3 toEye = player.Eye - enemy.Eye;
            Vector3 aim = toEye.LengthSquared() > 1e-6f ? Vector3.Normalize(toEye) : Facing.Forward(enemy.Yaw);
            enemy.User.Begin(action, aim, enemy.ActionTime);
            acting = true;
        }

        if (!enemy.Stats.Effects.Stunned)
        {
            if (noticed && sees && (acting || next.State is PursuitState.Strike or PursuitState.Retreat or PursuitState.Wait or PursuitState.Idle))
                FaceToward(enemy, Facing.Yaw(playerFeet - enemy.Feet, enemy.Yaw), seconds);
            else if (next.State != PursuitState.Idle)
                FaceToward(enemy, next.Walk.Yaw, seconds);
        }

        StepBody(enemy, acting ? Stay(enemy) : next.Walk, seconds, pace);
    }

    // A range wanderer strolls calmly between random points inside its authored area, using Wayfinder + KeepApart so targets never stack.
    private void MoveWanderer(Enemy enemy, float seconds)
    {
        float pace = enemy.Pace;
        WalkStep walk = Stay(enemy);
        if (rangeArea is { } area && !enemy.Stats.Effects.Stunned && enemy.HurtFor <= 0f)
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
        StepBody(enemy, walk, seconds, pace * (rangeArea?.MoveScale ?? 1f));
    }

    // Advances the enemy's physical capsule with ProposeCharacterStep toward WalkStep.Feet, preserving Pace slow and knockback.
    private void StepBody(Enemy enemy, in WalkStep walk, float seconds, float paceScale)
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
        CharacterStepReceipt receipt = engine.Spatial.ProposeCharacterStep(new CharacterStepRequest(session!, enemy.Centre, enemy.Motion, default,
            ReadOnlyMemory<CharacterObstacle>.Empty, ReadOnlyMemory<CharacterMeshInstance>.Empty, bodies[enemy.Kind.Id],
            new CharacterControllerCommand(movement, heading, false, false, false, enemy.Stats.Effects.KnockbackVelocity(enemy.Feet), Vector3.Zero,
                seconds, ++enemy.Sequence)));
        enemy.Centre = receipt.Transform.Translation;
        enemy.Motion = receipt.Motion;
        actors?.SyncTransform(enemy.ActorId, enemy.Feet, enemy.Yaw);
    }

    private Vector3 PickWanderPoint(WanderArea area) => new(
        float.Lerp(area.Min.X, area.Max.X, (float)random.NextDouble()), 0f,
        float.Lerp(area.Min.Y, area.Max.Y, (float)random.NextDouble()));

    private static void FaceToward(Enemy enemy, float targetYaw, float seconds)
    {
        float turn = MathF.IEEERemainder(targetYaw - enemy.Yaw, MathF.Tau);
        enemy.Yaw += Math.Clamp(turn, -FaceTurn * seconds, FaceTurn * seconds);
    }

    private static WalkStep Stay(Enemy enemy) => new(WalkKind.Stay, enemy.Feet, enemy.Yaw, NavigationPathOutcome.Reached, null);

    private static float PlanarDistance(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    private void Forget(ulong entity)
    {
        if (pursuit is not null) pursuit.Forget(entity);
        else ways?.Forget(entity);
    }

    private void ForgetAll()
    {
        IReadOnlyList<Enemy> living = Roster;
        for (int i = 0; i < living.Count; i++) Forget(living[i].Entity);
    }

    private void Clear()
    {
        ForgetAll();
        actors?.RemoveAllEnemies("cleared");
        fallen.Clear();
        stepSnapshot.Clear();
        crowd.SetPlayer(null);
        playerTarget[0] = null!;
        view.Clear();
        resolution?.Clear();
        actors?.Settle();
    }

    private LevelRoster RequireRoster() =>
        actors is not null && !actors.Disposed
            ? actors
            : throw new InvalidOperationException("Cannot spawn enemies without an active level roster.");
}

/// <summary>An open wandering area for passive shooting-gallery targets: bounds in XZ, pause range, speed share and spawn spots.</summary>
internal sealed record WanderArea(Vector2 Min, Vector2 Max, float PauseMin, float PauseMax, float MoveScale,
    (string Kind, Vector3 Feet)[] Spawns);
