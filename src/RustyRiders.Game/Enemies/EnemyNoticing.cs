using System.Globalization;
using System.Numerics;
using Rusty.Engine;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Levels;
using RustyWorlds.Actors;
using RustyWorlds.Between;
using RustyWorlds.Noticing;
using RustyWorlds.Playing;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Enemies;

/// <summary>Live player movement and stance cues fed into <see cref="EnemyNoticing"/> on admitted world time.</summary>
internal readonly record struct PlayerSenseCue(Vector3 Velocity, bool Crouched, bool Sprinting);

/// <summary>
/// Owns one scene's <see cref="Noticing"/> and <see cref="Knowledge"/> for <see cref="EnemyRole.Resident"/> perception:
/// probes active scene lights via <see cref="Barriers.Lit"/>, propagates sound around corners via <see cref="LevelNavigation"/>
/// <see cref="WalkGrid"/> paths (falling back to <see cref="Barriers.Around"/>), emits player footsteps and combat noise,
/// and advances strictly on admitted world seconds so held/waiting time freezes all awareness buildup.
/// </summary>
internal sealed class EnemyNoticing : INoticingRules, IKnowingRules
{
    internal const string PlayerSubjectId = "player";
    private const float TeleportThresholdMetres = 3.0f;
    private const float LightFilterMarginMetres = 2.5f;
    private const float MinimumMovingSpeed = 0.25f;

    private readonly LevelRoster actors;
    private readonly EnemyPerceptionTuning tuning;
    private readonly LevelNavigation? navigation;
    private readonly LightDescriptor[] sceneLights;
    private readonly LightDescriptor[] activeLights;
    private readonly Knowledge knowledge;
    private readonly Noticing noticing;
    private readonly Dictionary<string, Enemy> residentsById = new(StringComparer.Ordinal);
    private readonly HashSet<ulong> heardThisStep = [];
    private readonly HashSet<ulong> touchedThisStep = [];

    private double clock;
    private bool playerAlive;
    private Vector3 playerFeet;
    private BodySize playerBody;
    private float playerSpeed;
    private bool playerCrouched;
    private int activeLightCount;
    private Vector3? lastFootstepFeet;
    private float footstepAccumulated;

    internal EnemyNoticing(
        LevelRoster actors,
        EnemyPerceptionTuning tuning,
        LevelNavigation? navigation,
        LightDescriptor[]? sceneLights)
    {
        this.actors = actors;
        this.tuning = tuning;
        this.navigation = navigation;
        this.sceneLights = sceneLights ?? [];
        activeLights = this.sceneLights.Length > 0 ? new LightDescriptor[this.sceneLights.Length] : [];
        knowledge = new Knowledge(this);
        noticing = new Noticing(this, actors.Barriers, knowledge);
    }

    internal Noticing Noticing => noticing;
    internal Knowledge Knowledge => knowledge;
    internal double Clock => clock;

    /// <summary>Advances resident perception by admitted world <paramref name="seconds"/>, updating footsteps, touches, looks and awareness.</summary>
    internal void Step(float seconds, in PlayerSenseCue cue)
    {
        if (seconds <= 0f || actors.Disposed) return;
        heardThisStep.Clear();
        touchedThisStep.Clear();
        clock += seconds;

        CaptureState(in cue);
        EmitFootsteps(seconds, in cue);
        CheckTouches();
        noticing.Step(clock);
        SyncResidents();
    }

    /// <summary>Immediately alerts a resident who was struck or touched by the player (<see cref="Noticing.Touches"/>).</summary>
    internal void Touch(Enemy enemy, in PlayerSenseCue cue)
    {
        if (actors.Disposed || enemy.Role != EnemyRole.Resident || !enemy.Alive) return;
        CaptureState(in cue);
        if (!playerAlive) return;
        noticing.Touches(enemy.WatcherId, PlayerSubjectId, clock);
        touchedThisStep.Add(enemy.Entity);
        SyncResident(enemy);
    }

    /// <summary>Propagates a player-made combat sound (gunshot, spell cast, blast, melee swing) through <see cref="Noticing.Sounds"/>.</summary>
    internal void EmitPlayerSound(Vector3 where, float carries, string what, in PlayerSenseCue cue)
    {
        if (actors.Disposed || carries <= 0f) return;
        CaptureState(in cue);
        if (!playerAlive) return;
        Account account = new(PlayerSubjectId, what)
        {
            At = clock,
            Where = new Spot(actors.Place, where),
            Within = 4f,
            Sure = Sure.Fairly,
        };
        int before = noticing.Changes.Count;
        noticing.Sounds(new Sound(PlayerSubjectId, where, carries, account), clock);
        for (int i = before; i < noticing.Changes.Count; i++)
        {
            Change change = noticing.Changes[i];
            if (residentsById.TryGetValue(change.Watcher, out Enemy? resident))
                heardThisStep.Add(resident.Entity);
        }
        SyncResidents();
    }

    /// <summary>Whether <paramref name="enemy"/> heard or felt a fresh player cue during this world step.</summary>
    internal bool FreshCueThisStep(Enemy enemy) => heardThisStep.Contains(enemy.Entity) || touchedThisStep.Contains(enemy.Entity);

    /// <summary>Forgets a dead or removed resident from <see cref="Noticing"/> and <see cref="Knowledge"/>.</summary>
    internal void Forget(Enemy enemy)
    {
        noticing.Forget(enemy.WatcherId);
        knowledge.Forget(enemy.WatcherId);
        residentsById.Remove(enemy.WatcherId);
    }

    // --- INoticingRules ---

    public ReadOnlyMemory<LightDescriptor> Lights => activeLightCount > 0 ? activeLights.AsMemory(0, activeLightCount) : default;

    public float Lit(in Subject subject, float luminance)
    {
        float normalized = luminance / MathF.Max(0.1f, tuning.ReferenceLuminance);
        return Math.Clamp(MathF.Max(tuning.AmbientLightFloor, normalized), tuning.AmbientLightFloor, 1f);
    }

    public void Watchers(List<Watcher> watchers)
    {
        IReadOnlyList<Enemy> living = actors.LivingEnemies;
        for (int i = 0; i < living.Count; i++)
        {
            Enemy enemy = living[i];
            if (!enemy.Alive || enemy.Role != EnemyRole.Resident) continue;
            watchers.Add(new Watcher(enemy.WatcherId, new Gaze(enemy.Eye, Facing.Forward(enemy.Yaw)))
            {
                Looks = !enemy.Stats.Effects.Stunned,
                Keen = enemy.Awareness != Awareness.Unaware,
            });
        }
    }

    public void Subjects(List<Subject> subjects)
    {
        if (!playerAlive) return;
        subjects.Add(new Subject(new Thing(PlayerSubjectId, ThingKind.Someone, playerFeet, playerBody))
        {
            Speed = playerSpeed,
            Crouched = playerCrouched,
            Light = tuning.FallbackLight,
            Against = Backdrop.Much,
        });
    }

    public bool Minds(in Watcher watcher, in Subject subject) =>
        string.Equals(subject.Thing.Id, PlayerSubjectId, StringComparison.Ordinal);

    public void Sees(in Watcher watcher, in Subject subject, float metres, Influences influences)
    {
        if (!residentsById.TryGetValue(watcher.Id, out Enemy? enemy)) return;
        if (metres > enemy.Kind.Sight)
        {
            influences.Add("beyond sight", 0f);
            return;
        }

        // Enforce every enemy kind's authored full field-of-view arc (e.g. ripper 140° -> ±70°, gunner/brute 120° -> ±60°).
        if (enemy.Kind.FieldOfViewDegrees < 360f)
        {
            Vector3 way = (subject.Thing.Middle - watcher.From.Eyes) with { Y = 0f };
            Vector3 ahead = watcher.From.Forward with { Y = 0f };
            float lengths = way.Length() * ahead.Length();
            if (lengths >= 1e-4f)
            {
                float cosine = Vector3.Dot(way, ahead) / lengths;
                float halfArcRadians = enemy.Kind.FieldOfViewDegrees * (MathF.PI / 360f);
                if (cosine < MathF.Cos(halfArcRadians))
                {
                    influences.Add("outside field of view", 0f);
                    return;
                }
                float sharpRadians = MathF.Min(MathF.PI / 4f, halfArcRadians * 0.65f);
                if (cosine < MathF.Cos(sharpRadians))
                    influences.Add("in the corner of the eye", 1f / 3f);
            }
        }

        Influencing.Distance(metres, influences);
        Influencing.Size(subject, influences);
        Influencing.Moving(subject, influences);
        Influencing.Open(watcher, subject, influences);
        influences.Add("dark", subject.Light);
        if (influences.All <= 0f) return;

        float authoredSight = enemy.Kind.EffectiveNoticing.SightFactor;
        float sightFactor = authoredSight > 0f ? authoredSight : enemy.Kind.Sight / 20f;
        if (MathF.Abs(sightFactor - 1f) > 0.01f)
            influences.Add("sight", sightFactor);
    }

    public void Hears(in Watcher watcher, in Sound sound, float metres, Influences influences)
    {
        if (!residentsById.TryGetValue(watcher.Id, out Enemy? enemy)) return;
        float hearingFactor = (enemy.Kind.Hearing / 8f) * enemy.Kind.EffectiveNoticing.HearingFactor;
        if (hearingFactor <= 0f)
            influences.Add("deaf", 0f);
        else if (MathF.Abs(hearingFactor - 1f) > 0.01f)
            influences.Add("hearing", hearingFactor);
    }

    public Account Knows(in Watcher watcher, in Subject subject, double at) =>
        new(subject.Thing.Id, "spotted")
        {
            By = subject.Thing.Id,
            At = at,
            Where = SpotOf(subject.Thing),
        };

    public Spot? SpotOf(in Thing thing) => new(actors.Place, thing.Feet);

    public float? Round(Vector3 from, Vector3 to, float within)
    {
        if (navigation is null || !navigation.Grid.Usable) return null;
        // Noticing passes eye/source height above the floor; snap both ends onto the WalkGrid floor under them.
        Vector3 fromFloor = SnapToWalkGrid(from);
        Vector3 toFloor = SnapToWalkGrid(to);
        NavigationStepResult route = navigation.Route(fromFloor, toFloor);
        if (route.Outcome != NavigationPathOutcome.Reached || route.Path.Length == 0)
            return float.PositiveInfinity;

        ReadOnlySpan<PlanarNavCell> path = route.Path.Span;
        float cell = (float)navigation.Grid.Config.CellSize;
        float total = 0f;
        for (int i = 1; i < path.Length; i++)
        {
            long dx = path[i].X - path[i - 1].X;
            long dy = path[i].Y - path[i - 1].Y;
            long dz = path[i].Z - path[i - 1].Z;
            total += MathF.Sqrt(dx * dx + dy * dy + dz * dz) * cell;
        }
        total = MathF.Max(total, Vector3.Distance(from, to));
        return total <= within ? total : float.PositiveInfinity;
    }

    private Vector3 SnapToWalkGrid(Vector3 point)
    {
        Vector3 floor = FloorUnder(point);
        if (navigation!.Nearest(floor) is Vector3 snapped) return snapped;
        Vector3 deeper = FloorUnder(floor - Vector3.UnitY * 0.15f);
        if (navigation.Nearest(deeper) is Vector3 deeperSnapped) return deeperSnapped;
        return navigation.Nearest(point with { Y = 0f }) ?? floor;
    }

    private Vector3 FloorUnder(Vector3 point)
    {
        actors.Barriers.Clear(Reaching.Body, point, point - Vector3.UnitY * 5f, out SpatialHit hit);
        return hit.Present && !hit.StartSolid ? hit.Point : point with { Y = 0f };
    }

    public Taking By(string watcher) =>
        residentsById.TryGetValue(watcher, out Enemy? enemy)
            ? enemy.Kind.EffectiveNoticing.ToTaking()
            : EnemyNoticingTuning.Default.ToTaking();

    // --- IKnowingRules ---

    public double Lasts(string holder, Learned learned) => tuning.MemorySeconds;

    public string Name(string id) =>
        string.Equals(id, PlayerSubjectId, StringComparison.Ordinal)
            ? LevelRoster.PlayerName
            : residentsById.TryGetValue(id, out Enemy? enemy) ? actors.NameOf(enemy.ActorId) : id;

    public string Time(double at) => string.Create(CultureInfo.InvariantCulture, $"{at:0.0} s");

    public string Say(Account account) => $"{Name(account.Matter)} {account.What}";

    // --- Internal Helpers ---

    private void CaptureState(in PlayerSenseCue cue)
    {
        playerAlive = actors.Ledger.FateOf(actors.Player) == Fate.Alive;
        Standing standing = actors.Roster.StandingOf(actors.Player);
        playerFeet = standing.Feet;
        playerBody = standing.Body;
        playerSpeed = new Vector2(cue.Velocity.X, cue.Velocity.Z).Length();
        playerCrouched = cue.Crouched;

        residentsById.Clear();
        IReadOnlyList<Enemy> living = actors.LivingEnemies;
        for (int i = 0; i < living.Count; i++)
        {
            Enemy enemy = living[i];
            if (enemy.Alive && enemy.Role == EnemyRole.Resident)
                residentsById[enemy.WatcherId] = enemy;
        }

        FilterNearbyLights();
    }

    private void FilterNearbyLights()
    {
        activeLightCount = 0;
        if (sceneLights.Length == 0 || !playerAlive) return;
        Vector3 probe = playerFeet + Vector3.UnitY * (playerBody.Height * 0.5f);
        for (int i = 0; i < sceneLights.Length; i++)
        {
            LightDescriptor light = sceneLights[i];
            if (!light.Enabled) continue;
            if (light.Kind is LightKind.Hemisphere or LightKind.Directional)
            {
                activeLights[activeLightCount++] = light;
                continue;
            }
            float reach = light.Range > 0f ? light.Range + LightFilterMarginMetres : 25f;
            if (Vector3.DistanceSquared(probe, light.Position) <= reach * reach)
                activeLights[activeLightCount++] = light;
        }
    }

    private void EmitFootsteps(float seconds, in PlayerSenseCue cue)
    {
        if (!playerAlive)
        {
            lastFootstepFeet = null;
            footstepAccumulated = 0f;
            return;
        }

        float moved = 0f;
        if (lastFootstepFeet is Vector3 prev)
        {
            float planar = PlanarDistance(prev, playerFeet);
            if (planar <= TeleportThresholdMetres) moved = planar;
            else footstepAccumulated = 0f;
        }
        lastFootstepFeet = playerFeet;

        // Also honour instantaneous velocity when standing/running on fixed steps before Walker updates feet.
        float stepDistance = MathF.Max(moved, playerSpeed >= MinimumMovingSpeed ? playerSpeed * seconds : 0f);
        if (stepDistance <= 1e-4f) return;

        float stride = cue.Sprinting ? tuning.SprintStride : tuning.FootstepStride;
        footstepAccumulated += stepDistance;
        if (footstepAccumulated < stride) return;
        footstepAccumulated -= stride;

        float carries = cue.Crouched ? tuning.CrouchStepCarries
            : cue.Sprinting ? tuning.SprintStepCarries
            : tuning.WalkStepCarries;
        if (carries <= 0f) return;

        string what = cue.Sprinting ? "running footsteps" : "footsteps";
        Account account = new(PlayerSubjectId, what)
        {
            At = clock,
            Where = new Spot(actors.Place, playerFeet),
            Within = 3f,
            Sure = Sure.Fairly,
        };
        int before = noticing.Changes.Count;
        noticing.Sounds(new Sound(PlayerSubjectId, playerFeet, carries, account), clock);
        for (int i = before; i < noticing.Changes.Count; i++)
        {
            if (residentsById.TryGetValue(noticing.Changes[i].Watcher, out Enemy? resident))
                heardThisStep.Add(resident.Entity);
        }
    }

    private void CheckTouches()
    {
        if (!playerAlive) return;
        IReadOnlyList<Enemy> living = actors.LivingEnemies;
        for (int i = 0; i < living.Count; i++)
        {
            Enemy enemy = living[i];
            if (!enemy.Alive || enemy.Role != EnemyRole.Resident) continue;
            float contact = enemy.Body.Radius + playerBody.Radius + tuning.TouchMargin;
            if (PlanarDistance(enemy.Feet, playerFeet) <= contact && MathF.Abs(enemy.Feet.Y - playerFeet.Y) <= enemy.Body.Height)
            {
                noticing.Touches(enemy.WatcherId, PlayerSubjectId, clock);
                touchedThisStep.Add(enemy.Entity);
            }
        }
    }

    private void SyncResidents()
    {
        IReadOnlyList<Enemy> living = actors.LivingEnemies;
        for (int i = 0; i < living.Count; i++)
        {
            Enemy enemy = living[i];
            if (enemy.Alive && enemy.Role == EnemyRole.Resident)
                SyncResident(enemy);
        }
    }

    private void SyncResident(Enemy enemy)
    {
        Awareness was = enemy.Awareness;
        Aware? aware = noticing.Of(enemy.WatcherId, PlayerSubjectId);
        Awareness now = aware?.How ?? Awareness.Unaware;
        enemy.Awareness = now;
        enemy.AwarenessShare = aware?.Share ?? 0f;
        enemy.InvestigateAt = now == Awareness.Unaware ? null : aware?.Where;
        enemy.CurrentlySeenInNoticing = aware is { Brought: > 0f };
        if (aware?.Why is { } why)
            enemy.AwarenessWhy = why.ToString();
        else if (now == Awareness.Unaware)
            enemy.AwarenessWhy = null;

        if (now != was)
            enemy.Mind.NotifyAwareness(was, now);
    }

    private static float PlanarDistance(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
}
