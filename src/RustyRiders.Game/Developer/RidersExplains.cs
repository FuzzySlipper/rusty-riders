using System.Globalization;
using System.Numerics;
using Rusty.Engine.Entities;
using Rusty.Engine.Mechanics;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Enemies;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Actors;
using RustyWorlds.Developing;
using RustyWorlds.Holding;
using RustyWorlds.Noticing;
using RustyWorlds.Walking;
using RidersItemDefinition = RustyRiders.Game.Items.ItemDefinition;

namespace RustyRiders.Game.Developer;

/// <summary>
/// Explains Rift Riders-owned actor state (<see cref="RiderActor"/>, <see cref="ActorStats"/>, <see cref="ActorEffects"/>,
/// enemy <see cref="EnemyRole"/>, awareness, pursuit/melee-turn state, and player held gear) inside
/// <see cref="Inspector"/> (<c>people.inspect</c> / <c>people.data</c>).
/// </summary>
internal sealed class RidersExplains(LevelRoster actors, PlayerCombat combat) : IExplains
{
    public void Explain(Inspected of)
    {
        if (actors.Disposed || of.Actor is not Actor actor || !actor.TryGet(out RiderActor? rider)) return;

        string side = actor.TryGet(out Side? s) ? s.Name : "none";
        string role = rider.Role switch
        {
            RiderRole.Player => "player",
            RiderRole.Enemy when rider.Enemy is { } e => $"{e.Role.ToString().ToLowerInvariant()} ({e.Kind.Id})",
            _ => "training dummy",
        };
        of.Add(About.Is, $"{role}, on the side of {side}");

        ActorStats stats = rider.Stats;
        Track health = stats.Health;
        double pace = stats.Stat(ActorStats.PaceStat).Value;
        double actionTime = stats.Stat(ActorStats.ActionTimeStat).Value;
        of.Add(About.Is, FormattableString.Invariant(
            $"health {health.Current:0.#} of {health.MaximumValue:0.#}, pace {pace:0.##}x, action time {actionTime:0.##}x"));

        if (rider.GuardConfig is not null)
        {
            of.Add(About.Is, FormattableString.Invariant(
                $"guard breath {rider.GuardBreath:0.#} of {rider.GuardMaxBreath:0.#}{(rider.Doing.Guard?.IsUp == true ? " (guarding)" : "")}"));
        }

        if (rider.Role == RiderRole.Player)
        {
            List<string> tracks = [];
            foreach (TrackDefinition def in stats.Mechanics.Tracks)
            {
                if (def.Id == ActorStats.HealthTrack) continue;
                Track track = stats.Track(def.Id);
                tracks.Add(FormattableString.Invariant($"{def.Name} {track.ValueInt}/{track.MaximumValue:0}"));
            }
            if (tracks.Count > 0) of.Add(About.Is, string.Join(", ", tracks));
        }

        if (stats.Effects.Active.Count > 0)
        {
            of.Add(About.Is, "effects: " + string.Join(", ", stats.Effects.Active.Select(e => FormattableString.Invariant(
                $"{e.Definition.Name}{(e.Stacks > 1 ? $" x{e.Stacks}" : "")} ({e.Remaining:0.0} s{(e.Definition.Ward is not null ? $", ward {e.WardLeft:0}" : "")})"))));
        }

        if (rider.Role == RiderRole.Player)
        {
            (RidersItemDefinition item, int loaded, int size) = combat.Held;
            HeldPhase phase = combat.Hands.Sample(Hands.Right, rider.Doing).Phase;
            string mag = size > 0 ? $" ({loaded}/{size})" : "";
            of.Add(About.Does, $"holds {item.Name}{mag}, hand {phase.ToString().ToLowerInvariant()}");
            return;
        }

        if (rider.Enemy is { } enemy)
        {
            string awareness = enemy.Awareness switch
            {
                Awareness.Knows => "knows player",
                Awareness.Uneasy => FormattableString.Invariant($"uneasy ({enemy.AwarenessShare * 100f:0}%)"),
                _ => "unaware",
            };
            string pursuit = enemy.Pursuit.State != PursuitState.Idle ? $", pursuit {enemy.Pursuit.State.ToString().ToLowerInvariant()}" : "";
            string turn = enemy.MeleeTurn is MeleeTurnKind.Slot or MeleeTurnKind.Wait ? $", melee {enemy.MeleeTurn.Value.ToString().ToLowerInvariant()}" : "";
            string waypoint = enemy.Waypoint is { } w ? FormattableString.Invariant($", toward {w.X:0.0} {w.Z:0.0} ({enemy.Route})") : "";
            of.Add(About.Does, $"{awareness}{pursuit}{turn}{waypoint}");
        }
    }
}

/// <summary>
/// Exposes Rift Riders' per-level <see cref="LevelRoster"/> actors and live <see cref="EnemyMind"/> tactical decisions
/// to <see cref="Following"/> (<c>follow.behind</c>). Zero allocations while nobody is followed.
/// </summary>
internal sealed class RidersFollowed(Inspector inspector, LevelRoster actors) : IFollowed
{
    private EnemyMind? observedMind;

    public IEnumerable<(ulong Who, string Name)> Everybody =>
        actors.Disposed
            ? []
            : inspector.Everybody
                .Where(who => who != inspector.Player && actors.Roster.PresenceOf(who) != Presence.Away)
                .Select(who => (who.Value, inspector.NameOf(who)));

    public string Now => actors.Disposed ? "0.0 s" : string.Create(CultureInfo.InvariantCulture, $"{actors.Roster.Now:0.0} s");

    public ulong? Find(string said) => actors.Disposed ? null : inspector.Find(said)?.Value;

    public FollowedNow Of(ulong who)
    {
        if (actors.Disposed) return new(null) { State = "is gone" };
        ActorId id = new(who);
        if (!actors.Ledger.Knows(id)) return new(null) { State = "is gone" };
        Fate fate = actors.Ledger.FateOf(id);
        if (!actors.Roster.TryGet(id, out Actor? actor))
            return new(null) { State = fate == Fate.Dead ? "is dead" : "is away" };

        Standing standing = actors.Roster.StandingOf(id);
        string? state = fate switch
        {
            Fate.Alive => null,
            Fate.Dead => "is dead",
            _ => "is down",
        };
        bool goes = false;
        bool silent = true;
        if (actor.TryGet(out RiderActor? rider) && rider.Enemy is { } enemy)
        {
            silent = !enemy.Mind.IsObserved;
            bool busy = enemy.Doing.IsActing || enemy.Doing.Is is DoingIs.Flinch or DoingIs.Stagger or DoingIs.Down;
            goes = state is null
                && !busy
                && !enemy.Stats.Effects.Stunned
                && (enemy.Pursuit.State is PursuitState.Chase or PursuitState.Search or PursuitState.Retreat or PursuitState.Strafe or PursuitState.Flee
                    || enemy.WanderGoal is not null);
        }
        return new(standing.Feet, standing.Yaw, fate == Fate.Alive ? standing.Body.Height : 0.3f)
        {
            State = state,
            Place = standing.Place,
            Goes = goes,
            Silent = silent,
        };
    }

    public void Tells(ulong who, Action<FollowedDecision>? to)
    {
        observedMind?.ObserveDecisions(null);
        observedMind = null;
        if (to is null || actors.Disposed) return;
        if (!actors.TryGetRider(new ActorId(who), out RiderActor rider) || rider.Enemy is not { } enemy) return;
        observedMind = enemy.Mind;
        enemy.Mind.ObserveDecisions((does, why, kind, toward) =>
            to(new FollowedDecision(Now, does, why) { Kind = kind, Toward = toward }));
    }
}

/// <summary>
/// Read-only <see cref="IMindRules"/> adapter for <see cref="Minds"/> decision history (<c>people.follow</c>):
/// mirrors each enemy's live awareness of the player into <see cref="Knowing.Others"/> and leaves movement and
/// combat execution owned by <see cref="EnemyDirector"/>.
/// </summary>
internal sealed class RidersMindRules(LevelRoster actors) : IMindRules
{
    public void Sense(ActorId who, Actor actor, List<Seen> others)
    {
        if (actors.Disposed
            || actors.Roster.PresenceOf(actors.Player) == Presence.Away
            || !actors.TryGetRider(who, out RiderActor rider)
            || rider.Enemy is not { Awareness: Awareness.Knows })
        {
            return;
        }
        Standing playerStanding = actors.Roster.StandingOf(actors.Player);
        others.Add(new Seen(actors.Player, playerStanding.Feet, true, Attitude.Hostile, actors.Ledger.FateOf(actors.Player)));
    }

    public void Carry(ActorId who, Actor actor, in Wish wish, float seconds) { }
}
