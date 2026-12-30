using System.Text.Json.Serialization;
using Rusty.Engine;
using RustyRiders.Game.Content;
using RustyWorlds.Flying;
using RustyWorlds.Moving;

namespace RustyRiders.Game.Player;

/// <summary>The authored feel of the walker, from content/walker.json.</summary>
internal sealed record WalkerTuning(float Height, float CrouchedHeight, float Radius, float Speed, float SprintSpeed,
    float JumpSpeed, float Gravity, float MaximumStepHeight, float MaximumSlopeDegrees, float PointerRadiansPerUnit,
    float FlySpeed, float FlySprintSpeed, float FieldOfViewDegrees, float FarPlane)
{
    internal const string Path = "walker.json";
    internal const float EyeBelowTop = .15f;
    internal const double NearPlane = .05;

    internal static WalkerTuning Load(IEngineContext engine) => Authored.Read(engine, Path, WalkerJson.Default.WalkerTuning);

    /// <summary>Builds shared <see cref="MoveTuning"/> from this authored walker tuning.</summary>
    internal MoveTuning ToMoveTuning() => new()
    {
        WalkSpeed = Speed,
        SprintSpeed = SprintSpeed,
        StandingEyeBelowTop = EyeBelowTop,
        CrouchedEyeBelowTop = EyeBelowTop,
    };

    /// <summary>Builds shared <see cref="ViewTuning"/> from this authored walker tuning.</summary>
    internal ViewTuning ToViewTuning() => new()
    {
        StandingEyeBelowTop = EyeBelowTop,
        CrouchedEyeBelowTop = EyeBelowTop,
        WorldFovDegrees = FieldOfViewDegrees,
        NearPlane = NearPlane,
        FarPlane = FarPlane,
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
