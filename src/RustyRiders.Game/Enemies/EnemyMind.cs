using System.Numerics;
using RustyWorlds.Actors;
using RustyWorlds.Developing;
using RustyWorlds.Noticing;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Enemies;

/// <summary>
/// Per-enemy <see cref="IMind"/> and <see cref="IExplains"/> attached on each enemy actor in <see cref="Actors.LevelRoster"/>:
/// owns one <see cref="Chooser{T}"/> over the kind's authored <see cref="TacticChoice"/> list, optional <see cref="Courage"/>
/// for wavering and fleeing via <see cref="Fleeing.Refuge"/>, deterministic <see cref="Dice"/>, and <see cref="News"/>
/// delivery from <see cref="Strikes"/>, <see cref="Blasts"/>, <see cref="Harm"/>, and <see cref="Noticing"/>.
/// Advances strictly on Engine-admitted world seconds.
/// </summary>
internal sealed class EnemyMind : IMind, IExplains
{
    private const float CourageLookInterval = 0.33f;
    private const float BlastThreatWindowSeconds = 2.0f;
    private const float RefugeThreatMoveMetres = 4.0f;
    private const float RefugeArrivalMetres = 1.5f;
    private const ulong RefugeKeepSteps = 180;

    private readonly EnemyKind kind;
    private readonly EnemyCourageTuning? courageTuning;
    private readonly Dice dice;
    private readonly Chooser<TacticsSituation> chooser;
    private readonly Courage? courage;
    private bool initializedObservations;
    private bool lastSees;
    private bool lastHasTurn;
    private bool lastTargetAttacking;
    private bool lastTargetGuarding;
    private bool courageDue;
    private float courageLookIn;
    private float blastThreatSeconds;
    private int flankDirection;
    private int refugeAttempt;
    private (Vector3 To, Vector3 Threat, ulong UntilStep)? activeRefuge;
    private Action<string, string?, string, Vector3?>? decisionObserver;
    private string? observedChoice;
    private Heart observedHeart = Heart.Steady;

    internal EnemyMind(ActorId actorId, EnemyKind kind, EnemyRole role, TacticChoice[] choices)
    {
        this.kind = kind;
        uint seed = unchecked((uint)(actorId.Value * 2654435761u ^ 0x9E3779B9u));
        if (seed == 0u) seed = 0x517CC1B7u;
        dice = new Dice(seed);
        flankDirection = dice.Next() < 0.5f ? -1 : 1;
        chooser = new Chooser<TacticsSituation>(choices, kind.EffectiveChooser.ToChooserValues(), dice);

        if (role != EnemyRole.Wanderer
            && kind.Courage is { } cfg
            && (role != EnemyRole.Chaser || cfg.AppliesToChasers))
        {
            courageTuning = cfg;
            courage = new Courage(cfg.ToCourageValues());
            courageDue = true;
        }
    }

    internal Chooser<TacticsSituation> Chooser => chooser;
    internal Courage? Courage => courage;
    internal EnemyCourageTuning? CourageTuning => courageTuning;
    internal TacticChoice? Chosen => chooser.Chosen as TacticChoice;
    internal string? DecisionReason => chooser.Why();
    internal string? HeartReason => courage?.Why();
    internal Heart Heart => courage?.Is ?? Heart.Steady;
    internal float LooksIn => chooser.Until;
    internal bool HasBlastThreat => blastThreatSeconds > 0f;
    internal Vector3? BlastThreatAt { get; private set; }
    internal News? LastNews { get; private set; }
    internal int NewsCount { get; private set; }
    internal int FlankDirection => flankDirection;
    internal bool IsObserved => decisionObserver is not null;

    /// <summary>Subscribes or clears a live observer for <see cref="Following"/> decision reports (zero cost when null).</summary>
    internal void ObserveDecisions(Action<string, string?, string, Vector3?>? observer)
    {
        decisionObserver = observer;
        observedChoice = Chosen?.Name;
        observedHeart = Heart;
    }

    /// <summary>Flips flanking direction when a strafe direction hits a wall or obstacle.</summary>
    internal void FlipFlank() => flankDirection = -flankDirection;

    /// <summary>Notifies the mind when <see cref="Noticing"/> changes awareness of the player.</summary>
    internal void NotifyAwareness(Awareness was, Awareness now)
    {
        if (now == Awareness.Knows && was != Awareness.Knows)
            chooser.Happens();
        else if (was == Awareness.Knows && now != Awareness.Knows)
            chooser.Ends();
        if (decisionObserver is { } tell && now != was)
        {
            string does = now switch
            {
                Awareness.Knows => "spotted player and engages",
                Awareness.Uneasy => "grew uneasy and investigates",
                _ => "returned to watch",
            };
            tell(does, null, does, null);
        }
    }

    /// <summary>Notifies <see cref="Courage"/> when this enemy observes an ally fall or flee.</summary>
    internal void NotifyAllyLoss(Loss loss, float delaySeconds = 0f)
    {
        if (courage is null) return;
        float stagger = delaySeconds > 0f ? delaySeconds : 0.15f + 0.35f * dice.Next();
        courage.Sees(loss, stagger);
    }

    /// <summary>
    /// Advances <see cref="Courage"/> and <see cref="Chooser{T}"/> by admitted world <paramref name="seconds"/> and
    /// returns the current <see cref="TacticChoice"/>. Never called while the world is held/waiting.
    /// </summary>
    internal TacticChoice? StepHostile(float seconds, in TacticsSituation situation, float woundsRatio, int nearbyAllies, bool isSafe)
    {
        if (blastThreatSeconds > 0f)
        {
            blastThreatSeconds = MathF.Max(0f, blastThreatSeconds - seconds);
            if (blastThreatSeconds <= 0f) BlastThreatAt = null;
        }

        if (initializedObservations)
        {
            if (situation.SeesTarget != lastSees || situation.HasTurn != lastHasTurn)
                chooser.Happens();
            if (situation.TargetAttacking != lastTargetAttacking || situation.TargetGuarding != lastTargetGuarding)
                chooser.Sees();
        }
        initializedObservations = true;
        lastSees = situation.SeesTarget;
        lastHasTurn = situation.HasTurn;
        lastTargetAttacking = situation.TargetAttacking;
        lastTargetGuarding = situation.TargetGuarding;

        Heart heartNow = StepCourage(seconds, woundsRatio, nearbyAllies, isSafe);
        TacticsSituation current = heartNow == situation.Heart ? situation : situation with { Heart = heartNow };
        chooser.Step(seconds, current, static s => s);
        TacticChoice? picked = Chosen;
        if (decisionObserver is { } tell)
        {
            if (heartNow != observedHeart)
            {
                observedHeart = heartNow;
                string heartDoes = $"heart {heartNow.ToString().ToLowerInvariant()}";
                tell(heartDoes, courage?.Why(), heartDoes, null);
            }
            string? name = picked?.Name;
            if (!string.Equals(name, observedChoice, StringComparison.Ordinal))
            {
                observedChoice = name;
                if (name is not null)
                    tell(name, chooser.Why(), name, activeRefuge?.To);
            }
        }
        return picked;
    }

    /// <summary>
    /// Picks or holds a walkable <see cref="Fleeing.Refuge"/> destination while broken; if every direction is blocked,
    /// calls <see cref="Courage.Stands"/> so the cornered enemy turns and fights on.
    /// </summary>
    internal Vector3 ResolveRefuge(
        Vector3 from,
        Vector3 threat,
        ulong walkStep,
        bool blocked,
        Func<Vector3, Vector3?> nearest,
        Func<Vector3, bool> reaches)
    {
        float fleeDist = courageTuning?.FleeDistance ?? 12f;
        if (!blocked
            && activeRefuge is { } kept
            && walkStep < kept.UntilStep
            && PlanarDistance(threat, kept.Threat) < RefugeThreatMoveMetres
            && PlanarDistance(from, kept.To) > RefugeArrivalMetres)
        {
            return kept.To;
        }

        int startAttempt = blocked ? (refugeAttempt + 1) % Fleeing.Ways : 0;
        for (int tries = 0; tries < Fleeing.Ways; tries++)
        {
            int attempt = (startAttempt + tries) % Fleeing.Ways;
            Vector3 candidate = Fleeing.Refuge(from, threat, fleeDist, attempt);
            if (nearest(candidate) is Vector3 snapped && PlanarDistance(snapped, from) > RefugeArrivalMetres && reaches(snapped))
            {
                refugeAttempt = attempt;
                activeRefuge = (snapped, threat, walkStep + RefugeKeepSteps);
                return snapped;
            }
        }

        // Nowhere left to run: stand and fight on without wavering again.
        activeRefuge = null;
        if (courage is not null)
        {
            courage.Stands();
            chooser.Happens();
        }
        return from;
    }

    internal void ClearRefuge() => activeRefuge = null;

    /// <inheritdoc />
    public void Told(in News news)
    {
        LastNews = news;
        NewsCount++;
        switch (news.Kind)
        {
            case NewsKind.Hurt:
                courageDue = true;
                chooser.Happens();
                break;
            case NewsKind.Ready or NewsKind.Refused:
                chooser.Happens();
                break;
            case NewsKind.GotUp or NewsKind.Landed or NewsKind.Missed or NewsKind.Used or NewsKind.BrokeOff or NewsKind.Lost or NewsKind.PutAway or NewsKind.Ended:
                chooser.Ends();
                break;
            case NewsKind.AboutToGoOff:
                BlastThreatAt = news.Where;
                blastThreatSeconds = BlastThreatWindowSeconds;
                chooser.Sees();
                break;
        }
    }

    /// <inheritdoc />
    public Wish Choose(Knowing knowing)
    {
        if (Chosen is not { } choice) return default;
        ActorId? foe = null;
        Vector3 foeFeet = knowing.Here.Feet;
        for (int i = 0; i < knowing.Others.Count; i++)
        {
            Seen seen = knowing.Others[i];
            if (seen.Fate == Fate.Alive && seen.Feeling == Attitude.Hostile)
            {
                foe = seen.Who;
                foeFeet = seen.Feet;
                break;
            }
        }
        return choice.Definition.Kind switch
        {
            TacticKind.Attack => new Wish(Way.After, Do: choice.Definition.Action, At: foe),
            TacticKind.Chase => new Wish(Way.After, At: foe),
            TacticKind.KeepAway or TacticKind.Flee => new Wish(Way.From, Toward: foeFeet, At: foe),
            TacticKind.Flank => new Wish(Way.To, Toward: foeFeet, At: foe),
            _ => new Wish(Way.Stay, At: foe),
        };
    }

    /// <inheritdoc />
    public void Explain(Inspected of)
    {
        chooser.Explain(of);
        courage?.Explain(of);
    }

    private Heart StepCourage(float seconds, float woundsRatio, int nearbyAllies, bool isSafe)
    {
        if (courage is null || courageTuning is null) return Heart.Steady;
        bool news = courage.Step(seconds, isSafe);
        courageLookIn -= seconds;
        if (news || courageDue || courageLookIn <= 0f)
        {
            courageDue = false;
            courageLookIn = CourageLookInterval;
            Worth sum = EvaluateHeart(woundsRatio, nearbyAllies);
            if (courage.Look(in sum))
                chooser.Happens();
        }
        return courage.Is;
    }

    private Worth EvaluateHeart(float woundsRatio, int nearbyAllies)
    {
        EnemyCourageTuning cfg = courageTuning!;
        float allyBonus = MathF.Min(cfg.MaxAllyBonus, nearbyAllies * cfg.NearbyAllyBonus);
        int fell = courage!.Of(Loss.Fell);
        int ran = courage.Of(Loss.Ran);
        return Worth.Of(cfg.Starts, kind.Name)
            .And(-cfg.WoundsWeight * Math.Clamp(woundsRatio, 0f, 1f), "wounds")
            .And(allyBonus, "allies nearby")
            .And(-cfg.AllyFellPenalty * fell, "saw allies fall")
            .And(-cfg.AllyRanPenalty * ran, "saw allies flee");
    }

    private static float PlanarDistance(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
}
