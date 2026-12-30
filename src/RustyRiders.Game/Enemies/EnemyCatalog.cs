using System.Numerics;
using System.Text.Json.Serialization;
using Rusty.Engine;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Content;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Actors;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Enemies;

/// <summary>
/// The enemies' authored definitions: their kinds (content/enemies/kinds.json), how the chase escalates
/// (content/enemies/chase.json) and the chase HUD text (content/enemies/messages.json).
/// </summary>
internal sealed record EnemyCatalog(EnemyKind[] Kinds, ChaseTuning Chase, ChaseMessages Text)
{
    internal const string KindsPath = "enemies/kinds.json";

    internal static EnemyCatalog Load(IEngineContext engine, MechanicsDefinition mechanics, ActionCatalog actions)
    {
        EnemyKind[] kinds = Authored.Read(engine, KindsPath, EnemyJson.Default.EnemyKindFile).Kinds;
        Authored.Require(kinds.Length > 0, KindsPath, "kinds", "must name at least one kind.");
        string? repeated = kinds.GroupBy(k => k.Id).FirstOrDefault(g => g.Count() > 1)?.Key;
        Authored.Require(repeated is null, KindsPath, "kinds", $"id '{repeated}' appears more than once.");
        for (int i = 0; i < kinds.Length; i++) kinds[i].Validate($"kinds[{i}]", mechanics, actions);
        ChaseTuning chase = Authored.Read(engine, ChaseTuning.Path, EnemyJson.Default.ChaseTuning);
        chase.Validate(kinds);
        ChaseMessages text = Authored.Read(engine, ChaseMessages.Path, EnemyJson.Default.ChaseMessages);
        text.Validate();
        return new EnemyCatalog(kinds, chase, text);
    }

    internal EnemyKind Kind(string id) => Kinds.First(k => k.Id == id);
}

/// <summary>
/// One kind of enemy, composed from typed parts: its look (a box, and the colour it flashes while winding up), its stats,
/// the action it fights with and the reach it uses it from, the distance a ranged kind keeps (0 closes in), its speed in
/// metres a second, its senses, and optional authored <see cref="Lunge"/>, <see cref="Reels"/> and <see cref="Guard"/> curves.
/// </summary>
internal sealed record EnemyKind(string Id, string Name, EnemyLook Look, ActorStatBlock Stats, string Action, float AttackRange,
    float KeepAway, float Speed, float Sight, float FieldOfViewDegrees, float Hearing,
    EnemyLunge? Lunge = null, EnemyReels? Reels = null, GuardConfig? Guard = null,
    EnemyTactic[]? Tactics = null, EnemyChooserTuning? Chooser = null, EnemyCourageTuning? Courage = null,
    EnemyNoticingTuning? Noticing = null)
{
    internal ReelValues EffectiveReels => (Reels ?? EnemyReels.Default).ToReelValues();
    internal EnemyChooserTuning EffectiveChooser => Chooser ?? EnemyChooserTuning.Default;
    internal EnemyNoticingTuning EffectiveNoticing => Noticing ?? EnemyNoticingTuning.Default;

    /// <summary>The authored tactic list, or a default list synthesized from the kind's primary action and ranges.</summary>
    internal EnemyTactic[] EffectiveTactics => Tactics is { Length: > 0 } authored ? authored : BuildDefaultTactics();

    /// <summary>Returns the authored <see cref="EnemyLunge"/> for <paramref name="actionId"/>, preferring a tactic-specific curve.</summary>
    internal EnemyLunge? LungeFor(string actionId)
    {
        if (Tactics is { Length: > 0 })
        {
            for (int i = 0; i < Tactics.Length; i++)
                if (Tactics[i].Lunge is { } tacticLunge && string.Equals(Tactics[i].Action, actionId, StringComparison.Ordinal))
                    return tacticLunge;
        }
        return Lunge;
    }

    internal void Validate(string at, MechanicsDefinition mechanics, ActionCatalog actions)
    {
        const string path = EnemyCatalog.KindsPath;
        Template.Plain(path, ($"{at}.name", Name));
        Authored.Point(path, $"{at}.look.size", Look.Size);
        Authored.Colour(path, $"{at}.look.color", Look.Color);
        Authored.Colour(path, $"{at}.look.windupColor", Look.WindupColor);
        if (Look.Model is { } model)
        {
            Authored.Positive(path, $"{at}.look.model.height", model.Height);
            Authored.Finite(path, $"{at}.look.model.yawDegrees", model.YawDegrees);
            Authored.Within(path, $"{at}.look.model.strikeAt", model.StrikeAt, 0, 1);
        }
        mechanics.Validate(path, $"{at}.stats", Stats);
        actions.Require(path, $"{at}.action", Action);
        Authored.Positive(path, $"{at}.attackRange", AttackRange);
        Authored.Within(path, $"{at}.keepAway", KeepAway, 0, AttackRange);
        Authored.Positive(path, $"{at}.speed", Speed);
        Authored.Positive(path, $"{at}.sight", Sight);
        Authored.Within(path, $"{at}.fieldOfViewDegrees", FieldOfViewDegrees, 1, 360);
        Authored.AtLeast(path, $"{at}.hearing", Hearing, 0);
        Lunge?.Validate(path, $"{at}.lunge");
        Reels?.Validate(path, $"{at}.reels");
        Guard?.Validate(path, $"{at}.guard");
        Chooser?.Validate(path, $"{at}.chooser");
        Courage?.Validate(path, $"{at}.courage");
        Noticing?.Validate(path, $"{at}.noticing");
        if (Tactics is not null)
        {
            Authored.Require(Tactics.Length > 0, path, $"{at}.tactics", "must list at least one tactic when present.");
            string? duplicate = Tactics.GroupBy(t => t.Name).FirstOrDefault(g => g.Count() > 1)?.Key;
            Authored.Require(duplicate is null, path, $"{at}.tactics", $"tactic name '{duplicate}' appears more than once.");
            for (int i = 0; i < Tactics.Length; i++) Tactics[i].Validate(path, $"{at}.tactics[{i}]", actions);
        }
    }

    private EnemyTactic[] BuildDefaultTactics()
    {
        List<EnemyTactic> list = [];
        if (Courage is not null)
            list.Add(new EnemyTactic("flee", TacticKind.Flee, 0f, AtLeast: 1.2f, BrokenBonus: 120f));
        if (KeepAway > 0f)
        {
            list.Add(new EnemyTactic("keep-away", TacticKind.KeepAway, 80f, MaxRange: KeepAway, AtLeast: 0.4f, RequiresLineOfSight: true, CloseBonus: 15f));
            list.Add(new EnemyTactic("attack", TacticKind.Attack, 65f, Action: Action, MaxRange: AttackRange, RequiresLineOfSight: true, WhenCornered: true));
            list.Add(new EnemyTactic("hold-range", TacticKind.Hold, 42f, MinRange: KeepAway * 0.95f, MaxRange: AttackRange, AtLeast: 0.3f, RequiresLineOfSight: true));
            list.Add(new EnemyTactic("advance", TacticKind.Chase, 35f, AtLeast: 0.35f));
        }
        else
        {
            list.Add(new EnemyTactic("attack", TacticKind.Attack, 65f, Action: Action, MaxRange: AttackRange, RequiresLineOfSight: true, RequiresTurn: true));
            if (Guard is not null)
                list.Add(new EnemyTactic("guard", TacticKind.Guard, 32f, MaxRange: AttackRange + 1.5f, AtLeast: 0.4f, TargetAttackingBonus: 35f));
            list.Add(new EnemyTactic("chase", TacticKind.Chase, 35f, AtLeast: 0.3f));
        }
        return [.. list];
    }
}

/// <summary>Authored <see cref="Lunge"/> parameters for a melee enemy kind.</summary>
internal sealed record EnemyLunge(
    float Back,
    float Holds,
    float Strike,
    float Recovery,
    float[] HandFrom,
    float[] HandTo,
    float BladeRight,
    float BladeUp,
    float Drawn,
    float Climax,
    SwingsFrom From,
    float ComesTo,
    float ComesAtMost,
    float TurnsInWarning,
    float TurnsUntil,
    float TurnsBetween,
    float TurnsSmooth,
    float EndsUp = 0,
    float ToSide = 0.35f,
    float Leads = 16,
    float GrowsFrom = 0.35f,
    float OutAt = 1,
    float ComesAtSpeed = 9,
    float Leaps = 0,
    float AimsAhead = 0)
{
    internal void Validate(string path, string at)
    {
        Authored.Positive(path, $"{at}.back", Back);
        Authored.AtLeast(path, $"{at}.holds", Holds, 0);
        Authored.Positive(path, $"{at}.strike", Strike);
        Authored.AtLeast(path, $"{at}.recovery", Recovery, 0);
        Authored.Point(path, $"{at}.handFrom", HandFrom);
        Authored.Point(path, $"{at}.handTo", HandTo);
        Authored.Finite(path, $"{at}.bladeRight", BladeRight);
        Authored.Finite(path, $"{at}.bladeUp", BladeUp);
        Authored.Finite(path, $"{at}.endsUp", EndsUp);
        Authored.Positive(path, $"{at}.drawn", Drawn);
        Authored.Positive(path, $"{at}.climax", Climax);
        Authored.AtLeast(path, $"{at}.toSide", ToSide, 0);
        Authored.Within(path, $"{at}.leads", Leads, 0, 90);
        Authored.Within(path, $"{at}.growsFrom", GrowsFrom, 0, 1);
        Authored.Within(path, $"{at}.outAt", OutAt, GrowsFrom, 1);
        Authored.AtLeast(path, $"{at}.comesTo", ComesTo, 0);
        Authored.AtLeast(path, $"{at}.comesAtMost", ComesAtMost, 0);
        Authored.Positive(path, $"{at}.comesAtSpeed", ComesAtSpeed);
        Authored.AtLeast(path, $"{at}.leaps", Leaps, 0);
        Authored.Within(path, $"{at}.aimsAhead", AimsAhead, 0, 1);
        Authored.AtLeast(path, $"{at}.turnsInWarning", TurnsInWarning, 0);
        Authored.AtLeast(path, $"{at}.turnsUntil", TurnsUntil, 0);
        Authored.AtLeast(path, $"{at}.turnsBetween", TurnsBetween, 0);
        Authored.AtLeast(path, $"{at}.turnsSmooth", TurnsSmooth, 0);
    }

    internal Lunge ToLunge(float actionTimeScale)
    {
        float scale = MathF.Max(0.25f, actionTimeScale);
        return new Lunge(
            new BlowTimes(Back * scale, Strike * scale, Recovery * scale) { Holds = Holds * scale },
            new BlowPath(Authored.Vector(HandFrom), Authored.Vector(HandTo), BladeRight, BladeUp) { EndsUp = EndsUp },
            new BlowCurve(Drawn, Climax) { From = From, ToSide = ToSide, Leads = Leads, GrowsFrom = GrowsFrom, OutAt = OutAt },
            new TurnValues(TurnsInWarning, TurnsUntil, TurnsBetween, TurnsSmooth))
        {
            ComesTo = ComesTo,
            ComesAtMost = ComesAtMost,
            ComesAtSpeed = ComesAtSpeed,
            Leaps = Leaps,
            AimsAhead = AimsAhead,
        };
    }
}

/// <summary>Authored <see cref="ReelValues"/> (weight, flinch and stagger response) for an enemy kind.</summary>
internal sealed record EnemyReels(
    float Weight = 1f,
    float Lightest = 0.4f,
    float StandsFrom = 3f,
    bool FlinchStops = true,
    float FlinchesAgain = 1f,
    float Flinches = 0.3f,
    float Staggers = 0.9f,
    float Pushed = 0.15f)
{
    internal static EnemyReels Default { get; } = new();

    internal void Validate(string path, string at)
    {
        Authored.Positive(path, $"{at}.weight", Weight);
        Authored.Positive(path, $"{at}.lightest", Lightest);
        Authored.Positive(path, $"{at}.standsFrom", StandsFrom);
        Authored.AtLeast(path, $"{at}.flinchesAgain", FlinchesAgain, 0);
        Authored.Positive(path, $"{at}.flinches", Flinches);
        Authored.Positive(path, $"{at}.staggers", Staggers);
        Authored.Positive(path, $"{at}.pushed", Pushed);
    }

    internal ReelValues ToReelValues() => new()
    {
        Weight = Weight,
        Lightest = Lightest,
        StandsFrom = StandsFrom,
        FlinchStops = FlinchStops,
        FlinchesAgain = FlinchesAgain,
        Flinches = Flinches,
        Staggers = Staggers,
        Pushed = Pushed,
    };
}

/// <summary>
/// How an enemy is drawn: its body box (the size also sets its capsule and hitbox) and colours, used when it has no
/// converted model or the model did not open, and its <see cref="Model"/>.
/// </summary>
internal sealed record EnemyLook(float[] Size, float[] Color, float[] WindupColor, EnemyModel? Model = null);

/// <summary>
/// A kind's converted, animated model (a GLB under content/art): scaled to <see cref="Height"/> metres by its rest
/// bounds, turned by <see cref="YawDegrees"/> so it faces where the enemy faces, and the clips it plays for each state.
/// The attack clip is sampled at the action's progress, its strike at <see cref="StrikeAt"/> of the clip.
/// </summary>
internal sealed record EnemyModel(string Glb, float Height, float YawDegrees, EnemyClips Clips, float StrikeAt);
internal sealed record EnemyClips(string Idle, string Walk, string Attack, string Hit, string Death);

internal sealed record EnemyKindFile(EnemyKind[] Kinds);

/// <summary>A kind's share of a random pick.</summary>
internal sealed record KindWeight(string Kind, int Weight);

/// <summary>
/// Optional RustyWorlds walking, separation, melee-circle and pursuit-search tuning for enemies. Every field carries a
/// default so older chase files without a <c>walking</c> section remain valid.
/// </summary>
internal sealed record EnemyWalkingTuning(
    int MeleeSlots = 4,
    float BodyGap = 0.15f,
    float MeleeGap = 0.1f,
    float MeleeWaitMargin = 0.5f,
    float MeleeApproach = 2.0f,
    float MeleeKeepPace = 0.75f,
    float MeleePatienceSeconds = 4.0f,
    float SearchDistance = 6.0f,
    float SearchStride = 2.0f,
    float RetreatAside = 2.0f)
{
    internal static EnemyWalkingTuning Default { get; } = new();

    internal void Validate()
    {
        const string path = ChaseTuning.Path;
        Authored.Require(MeleeSlots >= 1, path, "walking.meleeSlots", "must be at least 1.");
        Authored.AtLeast(path, "walking.bodyGap", BodyGap, 0);
        Authored.AtLeast(path, "walking.meleeGap", MeleeGap, 0);
        Authored.AtLeast(path, "walking.meleeWaitMargin", MeleeWaitMargin, 0);
        Authored.AtLeast(path, "walking.meleeApproach", MeleeApproach, 0);
        Authored.Positive(path, "walking.meleeKeepPace", MeleeKeepPace);
        Authored.Positive(path, "walking.meleePatienceSeconds", MeleePatienceSeconds);
        Authored.Positive(path, "walking.searchDistance", SearchDistance);
        Authored.Positive(path, "walking.searchStride", SearchStride);
        Authored.Positive(path, "walking.retreatAside", RetreatAside);
    }

    internal MeleeCircleTuning ToMeleeCircle() =>
        new(MeleeSlots, MeleeGap, MeleeWaitMargin, MeleeApproach, MeleeKeepPace, MeleePatienceSeconds);

    internal BodiesApartTuning ToBodiesApart() => new(Gap: BodyGap);

    internal PursuitSearch ToSearch() => new(SearchDistance, SearchStride);
}

/// <summary>
/// Optional RustyWorlds <see cref="PressureValues"/> tuning on the player (turn-taking, post-hit recovery pause, and
/// unseen gunner first-shot-misses fairness during chase waves).
/// </summary>
internal sealed record EnemyPressureTuning(
    float Pause = 1.6f,
    int AtOnce = 2,
    float Knows = 5.0f,
    bool UnknownLast = true,
    bool FirstMisses = true,
    float Near = 4.5f,
    float Apart = 0.35f,
    float Patience = 2.0f,
    float FromBehind = 1.5f)
{
    internal static EnemyPressureTuning Default { get; } = new();

    internal void Validate()
    {
        const string path = ChaseTuning.Path;
        Authored.AtLeast(path, "pressure.pause", Pause, 0);
        Authored.Require(AtOnce >= 1, path, "pressure.atOnce", "must be at least 1.");
        Authored.Positive(path, "pressure.knows", Knows);
        Authored.AtLeast(path, "pressure.near", Near, 0);
        Authored.AtLeast(path, "pressure.apart", Apart, 0);
        Authored.AtLeast(path, "pressure.patience", Patience, 0);
        Authored.AtLeast(path, "pressure.fromBehind", FromBehind, 1);
    }

    internal PressureValues ToPressureValues() => new()
    {
        Pause = Pause,
        AtOnce = AtOnce,
        Knows = Knows,
        UnknownLast = UnknownLast,
        FirstMisses = FirstMisses,
        Near = Near,
        Apart = Apart,
        Patience = Patience,
        FromBehind = FromBehind,
    };
}

/// <summary>
/// How a level's chase escalates, in world seconds. On arrival a timer of <see cref="ChaseSeconds"/> runs; then waves
/// come through the entry portal, the first <see cref="WaveSize"/> strong and each later one <see cref="WaveGrowth"/>
/// larger, <see cref="WaveSeconds"/> apart and each interval <see cref="WaveShrink"/> shorter (never below the curve's
/// minimum), up to <see cref="MaximumAlive"/> enemies at once. Every curve takes the run's depth. Residents wait at each
/// resident spot, <see cref="ResidentsPerSpot"/> to a spot. Enemies spawn within <see cref="SpawnSpread"/> metres of their
/// point, and the HUD warns <see cref="WarningSeconds"/> before the chase begins.
/// </summary>
internal sealed record ChaseTuning(DepthCurve ChaseSeconds, DepthCurve WaveSize, float WaveGrowth, DepthCurve WaveSeconds, float WaveShrink,
    int MaximumAlive, KindWeight[] WaveKinds, int ResidentsPerSpot, KindWeight[] ResidentKinds, float SpawnSpread, float RepathSeconds,
    float Separation, float WarningSeconds, EnemyWalkingTuning? Walking = null, EnemyPressureTuning? Pressure = null,
    EnemyPerceptionTuning? Noticing = null)
{
    internal const string Path = "enemies/chase.json";

    internal EnemyWalkingTuning EffectiveWalking => Walking ?? EnemyWalkingTuning.Default;
    internal EnemyPressureTuning EffectivePressure => Pressure ?? EnemyPressureTuning.Default;
    internal EnemyPerceptionTuning EffectiveNoticing => Noticing ?? EnemyPerceptionTuning.Default;

    internal void Validate(EnemyKind[] kinds)
    {
        Authored.Positive(Path, "chaseSeconds.minimum", ChaseSeconds.Minimum);
        Authored.Positive(Path, "waveSize.minimum", WaveSize.Minimum);
        Authored.AtLeast(Path, "waveGrowth", WaveGrowth, 0);
        Authored.Positive(Path, "waveSeconds.minimum", WaveSeconds.Minimum);
        Authored.AtLeast(Path, "waveShrink", WaveShrink, 0);
        Authored.Require(MaximumAlive >= 1, Path, "maximumAlive", "must be at least 1.");
        Authored.Require(ResidentsPerSpot >= 0, Path, "residentsPerSpot", "must not be negative.");
        Weights("waveKinds", WaveKinds);
        Weights("residentKinds", ResidentKinds);
        Authored.AtLeast(Path, "spawnSpread", SpawnSpread, 0);
        Authored.Positive(Path, "repathSeconds", RepathSeconds);
        Authored.AtLeast(Path, "separation", Separation, 0);
        Authored.AtLeast(Path, "warningSeconds", WarningSeconds, 0);
        EffectiveWalking.Validate();
        EffectivePressure.Validate();
        EffectiveNoticing.Validate();

        void Weights(string field, KindWeight[] weights)
        {
            Authored.Require(weights.Length > 0 && weights.Sum(w => w.Weight) > 0, Path, field, "must give some kind a positive weight.");
            for (int i = 0; i < weights.Length; i++)
            {
                Authored.Require(kinds.Any(k => k.Id == weights[i].Kind), Path, $"{field}[{i}].kind", $"unknown kind '{weights[i].Kind}'.");
                Authored.Require(weights[i].Weight >= 0, Path, $"{field}[{i}].weight", "must not be negative.");
            }
        }
    }

    internal static string Pick(KindWeight[] weights, Random random)
    {
        int roll = random.Next(weights.Sum(w => w.Weight));
        foreach (KindWeight w in weights)
            if ((roll -= w.Weight) < 0) return w.Kind;
        return weights[^1].Kind;
    }
}

/// <summary>The chase HUD's text, as templates.</summary>
internal sealed record ChaseMessages(string Chase, string Wave, string Warning, string Alive)
{
    internal const string Path = "enemies/messages.json";

    internal void Validate()
    {
        Template.Check(Path, "chase", Chase, "seconds");
        Template.Check(Path, "wave", Wave, "wave", "seconds");
        Template.Check(Path, "warning", Warning);
        Template.Check(Path, "alive", Alive, "count");
    }
}

// Authored: missing constructor values, nulls in non-nullable fields and unknown members are errors, not defaults.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(EnemyKindFile))]
[JsonSerializable(typeof(EnemyTactic))]
[JsonSerializable(typeof(EnemyChooserTuning))]
[JsonSerializable(typeof(EnemyCourageTuning))]
[JsonSerializable(typeof(EnemyNoticingTuning))]
[JsonSerializable(typeof(ChaseTuning))]
[JsonSerializable(typeof(EnemyWalkingTuning))]
[JsonSerializable(typeof(EnemyPressureTuning))]
[JsonSerializable(typeof(EnemyPerceptionTuning))]
[JsonSerializable(typeof(ChaseMessages))]
internal sealed partial class EnemyJson : JsonSerializerContext;
