using System.Text.Json.Serialization;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Content;
using RustyWorlds.Actors;
using RustyWorlds.Noticing;

namespace RustyRiders.Game.Enemies;

/// <summary>What kind of tactical move an authored <see cref="EnemyTactic"/> performs when selected by <see cref="Chooser{T}"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TacticKind>))]
internal enum TacticKind
{
    /// <summary>Execute an authored action (melee, lunge, shot, spell, self-buff) through <see cref="CombatStrikes"/>.</summary>
    Attack,
    /// <summary>Close distance toward the target via <see cref="RustyWorlds.Walking.PursuitMove.Chase"/>.</summary>
    Chase,
    /// <summary>Circle or reposition around the target via <see cref="RustyWorlds.Walking.PursuitMove.Strafe"/>.</summary>
    Flank,
    /// <summary>Back away while facing a close target via <see cref="RustyWorlds.Walking.PursuitMove.Retreat"/>.</summary>
    KeepAway,
    /// <summary>Hold ground inside preferred firing range via <see cref="RustyWorlds.Walking.PursuitMove.Hold"/>.</summary>
    Hold,
    /// <summary>Raise guard on <see cref="Doing.Guard"/> for shielded/guarding kinds.</summary>
    Guard,
    /// <summary>Break off and run toward <see cref="RustyWorlds.Walking.Fleeing.Refuge"/> via <see cref="RustyWorlds.Walking.PursuitMove.Flee"/>.</summary>
    Flee,
}

/// <summary>
/// One authored entry on an enemy kind's <see cref="Chooser{T}"/> list: its unique name, move kind, base worth, range
/// and line-of-sight eligibility, commitment duration (<see cref="AtLeast"/>), situational worth bonuses, and optional
/// action / per-action <see cref="EnemyLunge"/> curve.
/// </summary>
internal sealed record EnemyTactic(
    string Name,
    TacticKind Kind,
    float BaseWorth,
    string? Action = null,
    float MinRange = 0f,
    float MaxRange = 0f,
    float AtLeast = 0f,
    bool RequiresLineOfSight = false,
    bool RequiresTurn = false,
    bool WhenNoTurn = false,
    bool WhenCornered = false,
    float TargetGuardingBonus = 0f,
    float TargetAttackingBonus = 0f,
    float TargetHurtBonus = 0f,
    float CloseBonus = 0f,
    float WaveringBonus = 0f,
    float BrokenBonus = 0f,
    float BlastThreatBonus = 0f,
    int FlankSide = 0,
    EnemyLunge? Lunge = null)
{
    internal void Validate(string path, string at, ActionCatalog actions)
    {
        Authored.Require(!string.IsNullOrWhiteSpace(Name), path, $"{at}.name", "must name the tactic.");
        Authored.Finite(path, $"{at}.baseWorth", BaseWorth);
        Authored.AtLeast(path, $"{at}.minRange", MinRange, 0f);
        Authored.AtLeast(path, $"{at}.maxRange", MaxRange, 0f);
        Authored.Require(MaxRange == 0f || MaxRange >= MinRange, path, $"{at}.maxRange", "must be 0 (unbounded) or at least minRange.");
        Authored.AtLeast(path, $"{at}.atLeast", AtLeast, 0f);
        Authored.Finite(path, $"{at}.targetGuardingBonus", TargetGuardingBonus);
        Authored.Finite(path, $"{at}.targetAttackingBonus", TargetAttackingBonus);
        Authored.Finite(path, $"{at}.targetHurtBonus", TargetHurtBonus);
        Authored.Finite(path, $"{at}.closeBonus", CloseBonus);
        Authored.Finite(path, $"{at}.waveringBonus", WaveringBonus);
        Authored.Finite(path, $"{at}.brokenBonus", BrokenBonus);
        Authored.Finite(path, $"{at}.blastThreatBonus", BlastThreatBonus);
        Authored.Require(FlankSide is -1 or 0 or 1, path, $"{at}.flankSide", "must be -1, 0, or 1.");
        if (Kind == TacticKind.Attack)
        {
            Authored.Require(!string.IsNullOrWhiteSpace(Action), path, $"{at}.action", "an Attack tactic must name an action.");
            actions.Require(path, $"{at}.action", Action!);
        }
        else if (Action is not null)
        {
            actions.Require(path, $"{at}.action", Action);
        }
        Lunge?.Validate(path, $"{at}.lunge");
    }
}

/// <summary>Authored <see cref="ChooserValues"/> for an enemy kind.</summary>
internal sealed record EnemyChooserTuning(
    float Nearly = 0.8f,
    float Clearly = 1.25f,
    float Every = 0.33f,
    float Answers = 0.28f)
{
    internal static EnemyChooserTuning Default { get; } = new();

    internal void Validate(string path, string at)
    {
        Authored.Within(path, $"{at}.nearly", Nearly, 0f, 1f);
        Authored.AtLeast(path, $"{at}.clearly", Clearly, 1f);
        Authored.AtLeast(path, $"{at}.every", Every, 0.01f);
        Authored.AtLeast(path, $"{at}.answers", Answers, 0f);
    }

    internal ChooserValues ToChooserValues() => new()
    {
        Nearly = Nearly,
        Clearly = Clearly,
        Every = Every,
        Answers = Answers,
    };
}

/// <summary>
/// Optional authored <see cref="Courage"/> tuning for an enemy kind. Omitted (null) means fearless; when present,
/// <see cref="AppliesToChasers"/> still defaults to false so chase-wave chasers stay relentless unless explicitly opted in.
/// </summary>
internal sealed record EnemyCourageTuning(
    float Starts = 55f,
    float WoundsWeight = 45f,
    float AllyFellPenalty = 12f,
    float AllyRanPenalty = 8f,
    float NearbyAllyBonus = 5f,
    float MaxAllyBonus = 15f,
    float AllyRadius = 10f,
    float Wavers = 40f,
    float Breaks = 20f,
    float Clearly = 5f,
    float WaversFor = 0.8f,
    float Rests = 6f,
    int Returns = 1,
    float FleeDistance = 12f,
    float SafeDistance = 14f,
    bool AppliesToChasers = false)
{
    internal void Validate(string path, string at)
    {
        Authored.Finite(path, $"{at}.starts", Starts);
        Authored.AtLeast(path, $"{at}.woundsWeight", WoundsWeight, 0f);
        Authored.AtLeast(path, $"{at}.allyFellPenalty", AllyFellPenalty, 0f);
        Authored.AtLeast(path, $"{at}.allyRanPenalty", AllyRanPenalty, 0f);
        Authored.AtLeast(path, $"{at}.nearbyAllyBonus", NearbyAllyBonus, 0f);
        Authored.AtLeast(path, $"{at}.maxAllyBonus", MaxAllyBonus, 0f);
        Authored.Positive(path, $"{at}.allyRadius", AllyRadius);
        Authored.Finite(path, $"{at}.wavers", Wavers);
        Authored.Finite(path, $"{at}.breaks", Breaks);
        Authored.Require(Breaks <= Wavers, path, $"{at}.breaks", "must not exceed wavers.");
        Authored.AtLeast(path, $"{at}.clearly", Clearly, 0f);
        Authored.AtLeast(path, $"{at}.waversFor", WaversFor, 0f);
        Authored.AtLeast(path, $"{at}.rests", Rests, 0f);
        Authored.Require(Returns >= 0, path, $"{at}.returns", "must not be negative.");
        Authored.Positive(path, $"{at}.fleeDistance", FleeDistance);
        Authored.Positive(path, $"{at}.safeDistance", SafeDistance);
    }

    internal CourageValues ToCourageValues() => new()
    {
        Wavers = Wavers,
        Breaks = Breaks,
        Clearly = Clearly,
        WaversFor = WaversFor,
        Rests = Rests,
        Returns = Returns,
    };
}

/// <summary>Optional per-kind <see cref="RustyWorlds.Noticing.Taking"/> and sensory scaling overrides.</summary>
internal sealed record EnemyNoticingTuning(
    float Fades = 0.05f,
    float Warns = 0.5f,
    float Follows = 1.5f,
    float Chance = 0.2f,
    float SightFactor = 0f,
    float HearingFactor = 1f)
{
    internal static EnemyNoticingTuning Default { get; } = new();

    internal void Validate(string path, string at)
    {
        Authored.AtLeast(path, $"{at}.fades", Fades, 0f);
        Authored.AtLeast(path, $"{at}.warns", Warns, 0f);
        Authored.AtLeast(path, $"{at}.follows", Follows, 0f);
        Authored.Within(path, $"{at}.chance", Chance, 0f, 0.9f);
        Authored.AtLeast(path, $"{at}.sightFactor", SightFactor, 0f);
        Authored.AtLeast(path, $"{at}.hearingFactor", HearingFactor, 0f);
    }

    internal Taking ToTaking() => new()
    {
        Fades = Fades,
        Warns = Warns,
        Follows = Follows,
        Chance = Chance,
    };
}

/// <summary>
/// Optional scene-wide <see cref="RustyWorlds.Noticing.Noticing"/> lighting, sound attenuation, player noise and
/// investigation tuning authored in <c>content/enemies/chase.json</c>. Defaults preserve legacy chase files.
/// </summary>
internal sealed record EnemyPerceptionTuning(
    float AmbientLightFloor = 0.55f,
    float FallbackLight = 0.8f,
    float ReferenceLuminance = 2.0f,
    float WallSoundLeft = 0.25f,
    float FootstepStride = 2.0f,
    float SprintStride = 1.6f,
    float CrouchStepCarries = 0f,
    float WalkStepCarries = 7f,
    float SprintStepCarries = 14f,
    float MeleeSoundCarries = 6f,
    float GunshotSoundCarries = 28f,
    float SpellSoundCarries = 18f,
    float BlastSoundCarries = 32f,
    double MemorySeconds = 30.0,
    float InvestigatePace = 0.72f,
    float TouchMargin = 0.15f)
{
    internal static EnemyPerceptionTuning Default { get; } = new();

    internal void Validate()
    {
        const string path = ChaseTuning.Path;
        Authored.Within(path, "noticing.ambientLightFloor", AmbientLightFloor, 0.05f, 1f);
        Authored.Within(path, "noticing.fallbackLight", FallbackLight, 0.05f, 1f);
        Authored.Positive(path, "noticing.referenceLuminance", ReferenceLuminance);
        Authored.Within(path, "noticing.wallSoundLeft", WallSoundLeft, 0f, 1f);
        Authored.Positive(path, "noticing.footstepStride", FootstepStride);
        Authored.Positive(path, "noticing.sprintStride", SprintStride);
        Authored.AtLeast(path, "noticing.crouchStepCarries", CrouchStepCarries, 0f);
        Authored.AtLeast(path, "noticing.walkStepCarries", WalkStepCarries, 0f);
        Authored.AtLeast(path, "noticing.sprintStepCarries", SprintStepCarries, 0f);
        Authored.AtLeast(path, "noticing.meleeSoundCarries", MeleeSoundCarries, 0f);
        Authored.AtLeast(path, "noticing.gunshotSoundCarries", GunshotSoundCarries, 0f);
        Authored.AtLeast(path, "noticing.spellSoundCarries", SpellSoundCarries, 0f);
        Authored.AtLeast(path, "noticing.blastSoundCarries", BlastSoundCarries, 0f);
        Authored.Require(double.IsFinite(MemorySeconds) && MemorySeconds > 0d, path, "noticing.memorySeconds", "must be positive.");
        Authored.Within(path, "noticing.investigatePace", InvestigatePace, 0.1f, 1.5f);
        Authored.AtLeast(path, "noticing.touchMargin", TouchMargin, 0f);
    }
}
