using System.Text.Json.Serialization;
using Rusty.Engine;
using Rusty.Engine.FirstPerson;
using RustyRiders.Game.Content;
using RustyWorlds.Holding;

namespace RustyRiders.Game.Held;

/// <summary>
/// Authored <see cref="BodyMotion"/> configuration (content/held/body-motion.json): independent channel amounts,
/// Engine <see cref="HeadBobTuning"/> and <see cref="SwayTuning"/>, optional impact hitstop settings, and relative blow
/// weights for melee, shots, and incoming hits.
/// </summary>
internal sealed record BodyMotionDefinition(
    BodyMotionAmounts Amounts,
    HeadBobTuning HeadBob,
    SwayTuning HeldSway,
    HitstopDefinition Hitstop,
    BlowWeights BlowWeights)
{
    internal const string Path = "held/body-motion.json";

    public BodyMotionAmounts Amounts { get; set; } = Amounts;
    public HitstopDefinition Hitstop { get; set; } = Hitstop;
    public BlowWeights BlowWeights { get; set; } = BlowWeights;

    internal static BodyMotionDefinition Load(IEngineContext engine)
    {
        BodyMotionDefinition definition = Authored.Read(engine, Path, BodyMotionJson.Default.BodyMotionDefinition);
        definition.Validate();
        return definition;
    }

    internal void Validate()
    {
        Amounts.Validate(Path, "amounts");
        Authored.Require(Path, "headBob", HeadBob.Problems());
        Authored.Require(Path, "heldSway", HeldSway.Problems());
        Hitstop.Validate(Path, "hitstop");
        BlowWeights.Validate(Path, "blowWeights");
    }

    internal MotionAmounts ToMotionAmounts() => new()
    {
        EyeBob = Amounts.EyeBob,
        HandSway = Amounts.HandSway,
        LandingDip = Amounts.LandingDip,
        IdleBreath = Amounts.IdleBreath,
        ViewBlow = Amounts.ViewBlow,
        HandBlow = Amounts.HandBlow,
        HitstopScale = Amounts.HitstopScale,
    };

    internal BodyMotionTuning ToTuning(HeldLoops? loops = null) => new()
    {
        HeadBob = HeadBob,
        HeldSway = HeldSway,
        WalkLoops = loops is not null ? new HeldLoops(Idle: null, Walk: loops.Walk, Sprint: loops.Sprint) : BodyMotionTuning.DefaultWalkLoops(),
        IdleLoops = loops is not null ? new HeldLoops(Idle: loops.Idle, Walk: null, Sprint: null) : BodyMotionTuning.DefaultIdleLoops(),
        HitstopSlowSpeed = Hitstop.SlowSpeed,
        LightHitstopSeconds = Hitstop.LightSeconds,
        HeavyHitstopSeconds = Hitstop.HeavySeconds,
        MaxHitstopSeconds = Hitstop.MaxSeconds,
    };

    internal BodyMotion Create(HeldLoops? loops = null) => new(ToTuning(loops), ToMotionAmounts());

    /// <summary>
    /// Applies live-reloaded values in place (updating <see cref="HeldSway"/>, <see cref="Amounts"/>, and
    /// <see cref="BlowWeights"/> live) and reports whether structural <see cref="HeadBob"/> or <see cref="Hitstop"/>
    /// settings changed.
    /// </summary>
    internal bool Take(BodyMotionDefinition fresh)
    {
        bool sameStructural = HeadBob == fresh.HeadBob && Hitstop == fresh.Hitstop;
        Amounts = fresh.Amounts;
        Hitstop = fresh.Hitstop;
        BlowWeights = fresh.BlowWeights;
        (HeldSway.BlendSeconds, HeldSway.Acting, HeldSway.LongestStride) =
            (fresh.HeldSway.BlendSeconds, fresh.HeldSway.Acting, fresh.HeldSway.LongestStride);
        return sameStructural;
    }
}

/// <summary>Authored <see cref="MotionAmounts"/> channels, each in [0, 1].</summary>
internal sealed record BodyMotionAmounts(
    float EyeBob,
    float HandSway,
    float LandingDip,
    float IdleBreath,
    float ViewBlow,
    float HandBlow,
    float HitstopScale)
{
    internal void Validate(string path, string field)
    {
        Authored.Within(path, $"{field}.eyeBob", EyeBob, 0f, 1f);
        Authored.Within(path, $"{field}.handSway", HandSway, 0f, 1f);
        Authored.Within(path, $"{field}.landingDip", LandingDip, 0f, 1f);
        Authored.Within(path, $"{field}.idleBreath", IdleBreath, 0f, 1f);
        Authored.Within(path, $"{field}.viewBlow", ViewBlow, 0f, 1f);
        Authored.Within(path, $"{field}.handBlow", HandBlow, 0f, 1f);
        Authored.Within(path, $"{field}.hitstopScale", HitstopScale, 0f, 1f);
    }
}

/// <summary>Authored impact catch settings wired to <see cref="RustyWorlds.Time.PlayTime.Changes"/>.</summary>
internal sealed record HitstopDefinition(double SlowSpeed, float LightSeconds, float HeavySeconds, float MaxSeconds)
{
    internal void Validate(string path, string field)
    {
        Authored.Require(double.IsFinite(SlowSpeed) && SlowSpeed > 0d && SlowSpeed <= 1d, path, $"{field}.slowSpeed", "must be in (0, 1].");
        Authored.AtLeast(path, $"{field}.lightSeconds", LightSeconds, 0f);
        Authored.AtLeast(path, $"{field}.heavySeconds", HeavySeconds, LightSeconds);
        Authored.AtLeast(path, $"{field}.maxSeconds", MaxSeconds, HeavySeconds);
    }
}

/// <summary>Authored relative blow weights fed into <see cref="BlowCue"/>.</summary>
internal sealed record BlowWeights(float Light, float Heavy, float Shot, float HeavyShot, float Hurt)
{
    internal void Validate(string path, string field)
    {
        Authored.Within(path, $"{field}.light", Light, 0f, 3f);
        Authored.Within(path, $"{field}.heavy", Heavy, 0f, 3f);
        Authored.Within(path, $"{field}.shot", Shot, 0f, 3f);
        Authored.Within(path, $"{field}.heavyShot", HeavyShot, 0f, 3f);
        Authored.Within(path, $"{field}.hurt", Hurt, 0f, 3f);
    }
}

// Authored: missing constructor values, nulls in non-nullable fields and unknown members are errors, not defaults.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(BodyMotionDefinition))]
internal sealed partial class BodyMotionJson : JsonSerializerContext;
