using Rusty.Engine.Entities;
using Rusty.Engine.Mechanics;
using RustyRiders.Game.Actors;
using RustyWorlds.Actors;

namespace RustyRiders.Game.Mechanics;

/// <summary>
/// One actor's live stats: an Engine <see cref="StatsComponent"/> built from the vocabulary and the actor's block.
/// Attributes are base stats; each derived stat carries one intrinsic Engine source holding its attributes'
/// contributions, so <see cref="Explain"/> names where a value came from; tracks share their derived maximum; and a
/// resistance stat per damage kind decides how much of a hit lands. The actor's <see cref="Effects"/> add their own
/// Engine sources beside those, and wards among them take their share of a hit first. One model for the player and
/// every enemy.
/// </summary>
internal sealed class ActorStats
{
    // Resource pools count in whole points.
    private const double WholePoints = 1;
    /// <summary>The track hits land on, and the derived stat movement is scaled by, by vocabulary id.</summary>
    internal const string HealthTrack = "health", PaceStat = "pace";
    /// <summary>The derived stat an actor's action phases are scaled by.</summary>
    internal const string ActionTimeStat = "action-time";
    private readonly MechanicsDefinition mechanics;
    private readonly ActorStatBlock block;
    private readonly EntityId? owner;
    private readonly (TrackDefinition Definition, Track Track)[] regeneratingTracks;
    private readonly float[] regenerationOwed;
    private IHealthHarm? healthHarm;
    private ActorId healthTarget;

    internal ActorStats(MechanicsDefinition mechanics, ActorStatBlock block, EntityId? owner)
    {
        this.mechanics = mechanics;
        this.block = block;
        this.owner = owner;
        foreach (AttributeDefinition a in mechanics.Attributes)
            Stats.AddStat(StatOf(a.Id), new Stat(block.Attributes[a.Id], a.Minimum, a.Maximum));
        foreach (DerivedStatDefinition d in mechanics.Derived)
            Stats.AddStat(StatOf(d.Id), new Stat(BaseOf(d), d.Minimum, d.Maximum, d.Quantum));
        foreach (DamageKindDefinition k in mechanics.DamageKinds)
            Stats.AddStat(ResistanceOf(k.Id), new Stat(block.Resistances.GetValueOrDefault(k.Id), k.MinimumResistance, k.MaximumResistance));
        RefreshDerived();
        List<(TrackDefinition, Track)> regen = [];
        foreach (TrackDefinition t in mechanics.Tracks)
        {
            Stat maximum = Stats.GetStat(StatOf(t.Maximum));
            Track track = new(maximum, InitialOf(t, maximum), quantum: WholePoints);
            Stats.AddTrack(TrackOf(t.Id), track);
            if (t.Regeneration > 0) regen.Add((t, track));
        }
        Health = Stats.GetTrack(TrackOf(HealthTrack));
        regeneratingTracks = [.. regen];
        regenerationOwed = new float[regeneratingTracks.Length];
        Effects = new(mechanics, this, owner);
    }

    internal StatsComponent Stats { get; } = new();
    internal ActorEffects Effects { get; }
    internal MechanicsDefinition Mechanics => mechanics;
    internal Track Health { get; }
    /// <summary>The factor this actor's movement is scaled by.</summary>
    internal float Pace => (float)Stat(PaceStat).Value;

    /// <summary>Binds health-track damage and healing to the active <see cref="LevelRoster"/>'s <see cref="Harm"/>.</summary>
    internal void BindHealth(IHealthHarm sink, ActorId target)
    {
        healthHarm = sink;
        healthTarget = target;
    }

    /// <summary>Detaches health routing and clears scene-local effect attacker IDs when the owning <see cref="LevelRoster"/> unmakes or disposes.</summary>
    internal void UnbindHealth(IHealthHarm sink)
    {
        if (!ReferenceEquals(healthHarm, sink)) return;
        healthHarm = null;
        healthTarget = ActorId.Nobody;
        Effects.ClearSceneAttribution();
    }

    internal Stat Stat(string id) => Stats.GetStat(StatOf(id));
    internal Track Track(string id) => Stats.GetTrack(TrackOf(id));
    internal double Resistance(string kind) => Stats.GetStat(ResistanceOf(kind)).Value;
    internal StatEvaluation Explain(string id) => Stat(id).Explain();

    /// <summary>Recovers each regenerating track by world seconds, a whole point at a time, without allocating.</summary>
    internal void Regenerate(float seconds)
    {
        for (int i = 0; i < regeneratingTracks.Length; i++)
        {
            (TrackDefinition t, Track track) = regeneratingTracks[i];
            if (track.Value >= track.MaximumValue) { regenerationOwed[i] = 0f; continue; }
            float due = regenerationOwed[i] + t.Regeneration * seconds;
            int whole = (int)due;
            if (whole > 0)
            {
                if (t.Id == HealthTrack && healthHarm is not null)
                    healthHarm.Heal(healthTarget, whole, "regeneration", null);
                else
                    track.Restore(whole);
            }
            regenerationOwed[i] = due - whole;
        }
    }

    /// <summary>Restores points to a track, routing health restores through <see cref="Harm.Heal"/> when bound.</summary>
    internal double Restore(string track, double amount, string cause = "restore", ActorId? by = null)
    {
        if (amount <= 0) return 0;
        if (track == HealthTrack && healthHarm is not null)
            return healthHarm.Heal(healthTarget, amount, cause, by);
        return Track(track).Restore(amount);
    }

    /// <summary>Lands damage on a track after this actor's resistance to its kind; returns what was taken.</summary>
    internal int TakeDamage(DamagePacket packet, string track, string cause = "damage", ActorId? by = null) =>
        Apply(Resist(packet), packet.Kind, track, cause: cause, by: by);

    /// <summary>What a packet comes to after this actor's resistance to its kind.</summary>
    internal float Resist(DamagePacket packet) => Math.Max(0, packet.Amount * (float)(1 - Resistance(packet.Kind)));

    /// <summary>
    /// Applies damage already resisted: wards against its kind take their share, then the track, never below empty. When it
    /// would take the last point, <paramref name="defeating"/> may name health to keep. Health losses route through
    /// <see cref="Harm.Hurt"/> when bound. Returns what was taken.
    /// </summary>
    internal int Apply(float amount, string kind, string track, Func<int>? defeating = null, string cause = "hit", ActorId? by = null)
    {
        int landed = (int)Math.Round(amount, MidpointRounding.AwayFromZero);
        if (landed <= 0) return 0;
        Track target = track == HealthTrack ? Health : Track(track);
        landed = Effects.Absorb(kind, landed);
        int applied = Math.Clamp(landed, 0, target.ValueInt);
        if (applied > 0 && applied >= target.ValueInt && defeating?.Invoke() is int keep and > 0)
            applied = Math.Max(0, target.ValueInt - keep);
        if (applied <= 0) return 0;
        if (track == HealthTrack && healthHarm is not null)
            return (int)Math.Round(healthHarm.Hurt(healthTarget, applied, cause, by), MidpointRounding.AwayFromZero);
        target.Spend(applied);
        return applied;
    }

    /// <summary>
    /// Gives every stat the effect sources aimed at it, attributes first, then recomputes the derived stats from the
    /// attributes as they now stand.
    /// </summary>
    internal void ApplyEffectSources()
    {
        // Equipment and effect sources are rebuilt by their owners, never saved.
        foreach (AttributeDefinition a in mechanics.Attributes) Stats.GetStat(StatOf(a.Id)).SetSources(StatOf(a.Id), EffectSources(a.Id));
        foreach (DamageKindDefinition k in mechanics.DamageKinds)
            Stats.GetStat(ResistanceOf(k.Id)).SetSources(ResistanceOf(k.Id), EffectSources(ResistanceStat(k.Id)));
        RefreshDerived();
    }

    /// <summary>Recomputes each derived stat's attribute source from the attributes as they stand, beside its effect sources.</summary>
    internal void RefreshDerived()
    {
        foreach (DerivedStatDefinition d in mechanics.Derived)
        {
            StatContributionDefinition[] contributions = d.From.Select(f => new StatContributionDefinition(StatOf(d.Id),
                StackingGroupId.Parse($"{d.Id}.{f.Attribute}"), MechanicsStackingPolicy.Sum,
                new StatContribution.Add(Stats.GetStat(StatOf(f.Attribute)).Value * f.PerPoint))).ToArray();
            StatSource[] derived = contributions.Length == 0 ? [] :
                [new StatSource(new IntrinsicSourceIdentity(owner, SourceInstanceId.Parse($"derived.{d.Id}")),
                    SourceDefinitionId.Parse($"derived.{d.Id}"), 0, contributions)];
            Stats.GetStat(StatOf(d.Id)).SetSources(StatOf(d.Id), [.. derived, .. EffectSources(d.Id)]);
        }
    }

    private IEnumerable<StatSource> EffectSources(string stat) =>
        (Effects?.Sources ?? []).Concat(equipment).Where(s => s.Contributions.Any(c => c.Stat.Value == stat));

    private StatSource[] equipment = [];

    /// <summary>Replaces the sources worn equipment holds (see <see cref="Items.Inventory.Sources"/>) and re-evaluates.</summary>
    internal void SetEquipmentSources(StatSource[] sources)
    {
        equipment = sources;
        ApplyEffectSources();
    }

    /// <summary>The block's starting values: bases as authored and tracks at their initial points.</summary>
    internal void Reset()
    {
        Effects.Clear();
        Array.Clear(regenerationOwed);
        foreach (AttributeDefinition a in mechanics.Attributes) Stats.GetStat(StatOf(a.Id)).BaseValue = block.Attributes[a.Id];
        foreach (DerivedStatDefinition d in mechanics.Derived) Stats.GetStat(StatOf(d.Id)).BaseValue = BaseOf(d);
        RefreshDerived();
        foreach (TrackDefinition t in mechanics.Tracks)
        {
            Track track = Track(t.Id);
            track.SetCurrent(InitialOf(t, track.Maximum), true);
        }
    }

    private float BaseOf(DerivedStatDefinition d) => block.Bases.TryGetValue(d.Id, out float authored) ? authored : d.Base;

    private double InitialOf(TrackDefinition t, Stat maximum) => block.Initial.TryGetValue(t.Id, out float initial)
        ? Math.Min(initial, maximum.Value) : maximum.Value;

    private static StatId StatOf(string id) => StatId.Parse(id);
    private static TrackId TrackOf(string id) => TrackId.Parse(id);
    private static StatId ResistanceOf(string kind) => StatId.Parse(ResistanceStat(kind));
    /// <summary>The id of the stat holding an actor's resistance to a damage kind.</summary>
    internal static string ResistanceStat(string kind) => $"resistance.{kind}";
}
