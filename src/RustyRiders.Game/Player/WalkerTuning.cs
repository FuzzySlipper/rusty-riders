using System.Text.Json.Serialization;
using Rusty.Engine;
using RustyRiders.Game.Content;
using RustyWorlds.Flying;
using RustyWorlds.Moving;

namespace RustyRiders.Game.Player;

/// <summary>The authored feel of the walker, from content/walker.json.</summary>
internal sealed record WalkerTuning(float Height, float CrouchedHeight, float Radius, float Speed, float SprintSpeed,
    float JumpSpeed, float Gravity, float MaximumStepHeight, float MaximumSlopeDegrees, float PointerRadiansPerUnit,
    float FlySpeed, float FlySprintSpeed, float FieldOfViewDegrees, float HandFieldOfViewDegrees, float FarPlane,
    float FineLookScale, float FineLookThresholdRadiansPerSecond, float FineAimTurnScale)
{
    internal const string Path = "walker.json";
    internal const float EyeBelowTop = .15f;
    internal const double NearPlane = .05;

    internal static WalkerTuning Load(IEngineContext engine)
    {
        WalkerTuning tuning = Authored.Read(engine, Path, WalkerJson.Default.WalkerTuning);
        Authored.Require(tuning.FieldOfViewDegrees is > 1f and < 179f, Path, "fieldOfViewDegrees", "must be in (1, 179)");
        Authored.Require(tuning.HandFieldOfViewDegrees is > 1f and < 179f, Path, "handFieldOfViewDegrees", "must be in (1, 179)");
        Authored.Require(tuning.FineLookScale is > 0f and <= 1f, Path, "fineLookScale", "must be in (0, 1]");
        Authored.Require(tuning.FineLookThresholdRadiansPerSecond > 0f && float.IsFinite(tuning.FineLookThresholdRadiansPerSecond), Path, "fineLookThresholdRadiansPerSecond", "must be positive");
        Authored.Require(tuning.FineAimTurnScale is > 0f and <= 1f, Path, "fineAimTurnScale", "must be in (0, 1]");
        return tuning;
    }

    /// <summary>Builds shared <see cref="MoveTuning"/> from this authored walker tuning.</summary>
    internal MoveTuning ToMoveTuning() => new()
    {
        WalkSpeed = Speed,
        SprintSpeed = SprintSpeed,
        StandingEyeBelowTop = EyeBelowTop,
        CrouchedEyeBelowTop = EyeBelowTop,
    };

    /// <summary>Builds shared <see cref="ViewTuning"/> with separate authored world and held-item lenses.</summary>
    internal ViewTuning ToViewTuning() => new()
    {
        StandingEyeBelowTop = EyeBelowTop,
        CrouchedEyeBelowTop = EyeBelowTop,
        WorldFovDegrees = FieldOfViewDegrees,
        HandFovDegrees = HandFieldOfViewDegrees,
        NearPlane = NearPlane,
        FarPlane = FarPlane,
    };

    /// <summary>Builds shared <see cref="StickTuning"/> for stick-only low-deflection fine look and fine-aim turn scaling.</summary>
    internal StickTuning ToStickTuning() => new()
    {
        FineLookScale = FineLookScale,
        FineLookThresholdRadiansPerSecond = FineLookThresholdRadiansPerSecond,
        FineAimTurnScale = FineAimTurnScale,
        AssistEnabled = false,
    };

    /// <summary>Builds <see cref="FlyingTuning"/> speeds including the authored normal and sprint flight speeds.</summary>
    internal FlyingTuning ToFlyingTuning()
    {
        float[] speeds = [.. new[] { 4f, 7f, FlySpeed, 20f, FlySprintSpeed, 60f, 100f, 170f, 300f, 500f }
            .Where(s => float.IsFinite(s) && s > 0f)
            .Distinct()
            .Order()];
        return new FlyingTuning { Speeds = speeds };
    }
}

// Authored: missing constructor values, nulls in non-nullable fields and unknown members are errors, not defaults.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(WalkerTuning))]
internal sealed partial class WalkerJson : JsonSerializerContext;
