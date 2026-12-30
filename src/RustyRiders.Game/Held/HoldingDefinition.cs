using System.Text.Json.Serialization;
using Rusty.Engine;
using RustyRiders.Game.Content;
using RustyRiders.Game.Items;
using RustyWorlds.Holding;
using ActorHands = RustyWorlds.Actors.Hands;

namespace RustyRiders.Game.Held;

/// <summary>
/// Authored <see cref="HeldHands"/> transition rules (content/held/hands.json): when a hand may start lowering relative
/// to an active deed (<see cref="SwitchWhen"/>), default and per-weapon lower/raise/regrip timings, empty-hand timings,
/// and the camera-space dip/pitch applied while lowering or raising a held item.
/// </summary>
internal sealed record HoldingDefinition(
    SwitchWhen SwitchWhen,
    HandTimings Default,
    HandTimings Empty,
    Dictionary<string, HandTimings> Weapons,
    float LowerDropMetres,
    float LowerPitchDegrees)
{
    internal const string Path = "held/hands.json";

    private readonly Dictionary<string, HeldItemSpec> specCache = new(StringComparer.Ordinal);
    private HeldItemSpec? emptySpecCache;

    public SwitchWhen SwitchWhen { get; set; } = SwitchWhen;
    public HandTimings Default { get; set; } = Default;
    public HandTimings Empty { get; set; } = Empty;
    public float LowerDropMetres { get; set; } = LowerDropMetres;
    public float LowerPitchDegrees { get; set; } = LowerPitchDegrees;

    internal static HoldingDefinition Load(IEngineContext engine)
    {
        HoldingDefinition definition = Authored.Read(engine, Path, HoldingJson.Default.HoldingDefinition);
        definition.Validate();
        return definition;
    }

    internal void Validate()
    {
        Authored.Require(Enum.IsDefined(SwitchWhen), Path, "switchWhen", "must be a valid SwitchWhen value.");
        Default.Validate(Path, "default");
        Empty.Validate(Path, "empty");
        foreach (var (id, timings) in Weapons)
            timings.Validate(Path, $"weapons.{id}");
        Authored.AtLeast(Path, "lowerDropMetres", LowerDropMetres, 0f);
        Authored.Finite(Path, "lowerPitchDegrees", LowerPitchDegrees);
    }

    /// <summary>Verifies every weapon override names a weapon item authored in <see cref="ItemCatalog"/>.</summary>
    internal void ValidateWeapons(ItemCatalog items)
    {
        foreach (string id in Weapons.Keys)
        {
            ItemDefinition? item = items.Item(id);
            Authored.Require(item?.Weapon is not null, Path, $"weapons.{id}", $"unknown weapon item '{id}'; see content/{ItemCatalog.Path}.");
        }
    }

    /// <summary>Builds and caches a <see cref="HeldItemSpec"/> for <paramref name="itemId"/> (null for an empty hand).</summary>
    internal HeldItemSpec SpecOf(string? itemId, ItemCatalog items)
    {
        if (itemId is null)
        {
            return emptySpecCache ??= new HeldItemSpec
            {
                Occupies = ActorHands.None,
                LowerSeconds = Empty.LowerSeconds,
                RaiseSeconds = Empty.RaiseSeconds,
                RegripSeconds = Empty.RegripSeconds,
                SwitchWhen = Empty.SwitchWhen ?? SwitchWhen,
            };
        }

        if (specCache.TryGetValue(itemId, out HeldItemSpec cached))
            return cached;

        HandTimings timings = Weapons.TryGetValue(itemId, out HandTimings? custom) ? custom : Default;
        ItemDefinition? item = items.Item(itemId);
        ActorHands occupies = item?.Weapon?.TwoHanded == true ? ActorHands.Both : ActorHands.None;
        HeldItemSpec built = new()
        {
            Occupies = occupies,
            UsesSupport = timings.UsesSupport,
            LowerSeconds = timings.LowerSeconds,
            RaiseSeconds = timings.RaiseSeconds,
            RegripSeconds = timings.RegripSeconds,
            SwitchWhen = timings.SwitchWhen ?? SwitchWhen,
        };
        specCache[itemId] = built;
        return built;
    }

    /// <summary>Takes reloaded values from <paramref name="fresh"/> in place for live content reload.</summary>
    internal void Take(HoldingDefinition fresh)
    {
        SwitchWhen = fresh.SwitchWhen;
        Default = fresh.Default;
        Empty = fresh.Empty;
        LowerDropMetres = fresh.LowerDropMetres;
        LowerPitchDegrees = fresh.LowerPitchDegrees;
        Weapons.Clear();
        foreach (var (id, timings) in fresh.Weapons) Weapons[id] = timings;
        specCache.Clear();
        emptySpecCache = null;
    }
}

/// <summary>Authored lower, raise and regrip timings (seconds) for one held weapon or empty hand.</summary>
internal sealed record HandTimings(
    float LowerSeconds,
    float RaiseSeconds,
    float RegripSeconds,
    SwitchWhen? SwitchWhen = null,
    bool UsesSupport = false)
{
    internal void Validate(string path, string field)
    {
        Authored.AtLeast(path, $"{field}.lowerSeconds", LowerSeconds, 0f);
        Authored.AtLeast(path, $"{field}.raiseSeconds", RaiseSeconds, 0f);
        Authored.AtLeast(path, $"{field}.regripSeconds", RegripSeconds, 0f);
        if (SwitchWhen is { } custom)
            Authored.Require(Enum.IsDefined(custom), path, $"{field}.switchWhen", "must be a valid SwitchWhen value.");
    }
}

// Authored: missing constructor values, nulls in non-nullable fields and unknown members are errors, not defaults.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(HoldingDefinition))]
internal sealed partial class HoldingJson : JsonSerializerContext;
