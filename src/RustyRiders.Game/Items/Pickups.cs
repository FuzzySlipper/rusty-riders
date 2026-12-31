using System.Numerics;
using System.Text.Json.Serialization;
using Rusty.Engine;
using Rusty.Engine.Entities;
using RustyRiders.Game.Content;
using RustyWorlds.Actors;
using RustyWorlds.Containers;
using RustyWorlds.Handling;
using RustyWorlds.Playing;
using RustyWorlds.Walking;
using RidersItemDefinition = RustyRiders.Game.Items.ItemDefinition;

namespace RustyRiders.Game.Items;

/// <summary>
/// A level's supply caches and ground pickups: closed caches register as <see cref="HoldsThings"/> containers in
/// <see cref="Things"/> and roll their <see cref="LootTable"/> on first open into an Engine <see cref="Container"/>
/// for two-sided <see cref="Search"/> looting; non-walk-over enemy drops and player-dropped items register as
/// take-whole <see cref="HoldsThings"/> ground pickups; walk-over ammunition and supplies are taken automatically
/// when the player walks over them.
/// </summary>
internal sealed class Pickups : IDisposable
{
    private const ulong FirstObjectId = 5_000_000;

    internal static readonly Verb SearchVerb = new("search", "Search a supply cache.");
    internal static readonly Verb TakeWholeVerb = new("take-pickup", "Take a ground item.") { Takes = Verb.AtIt };

    private readonly IEngineContext engine;
    private readonly ItemCatalog items;
    private readonly LootTables loot;
    private readonly PickupTuning tuning;
    private readonly PickupMessages text;
    private readonly Dictionary<string, Appearance> looks = [];
    private readonly Appearance cache, opened;
    private readonly List<CacheEntry> caches = [];
    private readonly List<WalkOverDrop> walkOvers = [];
    private readonly List<GroundPickup> groundPickups = [];
    private readonly Dictionary<string, string> titles = new(StringComparer.Ordinal);
    private Things? things;
    private Contents? contents;
    private Inventory? inventory;
    private string place = "";
    private LootTable cacheTable;
    private Random random = new(0);
    private float rewardMultiplier = 1;
    private int nextPickupNumber;

    internal Pickups(IEngineContext engine, ItemCatalog items, LootTables loot, PickupTuning tuning, PickupMessages text)
    {
        this.engine = engine;
        this.items = items;
        this.loot = loot;
        this.tuning = tuning;
        this.text = text;
        foreach (RidersItemDefinition item in items.Items) looks[item.Id] = Primitive(item.Color);
        cache = Primitive(tuning.CacheColor);
        opened = Primitive(tuning.OpenedColor);
        cacheTable = loot.Table(LootTables.CacheTable)!;
    }

    internal PickupTuning Tuning => tuning;
    internal PickupMessages Text => text;
    internal int ClosedCaches => caches.Count(c => !c.Opened);

    internal string? TitleOf(string thingId) => titles.TryGetValue(thingId, out string? title) ? title : null;

    /// <summary>Binds this pickup manager to the active scene's <see cref="Things"/> and <see cref="Contents"/>.</summary>
    internal void Bind(Things? sceneThings, Contents? sceneContents, Inventory? playerInventory, string scenePlace)
    {
        things = sceneThings;
        contents = sceneContents;
        inventory = playerInventory;
        place = scenePlace;
    }

    /// <summary>A level's caches register at its cache points, rolling from its world's table on first open.</summary>
    internal void Enter(IEnumerable<Vector3> cachePoints, string tileset, int seed, float multiplier)
    {
        ClearLocal();
        cacheTable = loot.Cache(tileset);
        random = new Random(seed);
        rewardMultiplier = multiplier;
        int index = 0;
        foreach (Vector3 point in cachePoints)
        {
            string id = $"cache-{index++}";
            CacheEntry entry = new(id, point);
            caches.Add(entry);
            titles[id] = "Supply cache";
            RegisterCacheThing(entry);
        }
    }

    /// <summary>No level: clear all caches and ground drops.</summary>
    internal void Leave() => ClearLocal();

    /// <summary>An enemy fell at <paramref name="feet"/>: by the drop chance, its drop table's items lie around it.</summary>
    internal void Drop(Vector3 feet)
    {
        if (random.NextDouble() >= tuning.DropChance) return;
        foreach ((string item, int count) in loot.Roll(loot.Table(LootTables.DropTable)!, random, rewardMultiplier))
            Place(items.Item(item)!, count, Scatter(feet));
    }

    /// <summary>Lays <paramref name="count"/> of an item on the ground at a point (drops or developer setups).</summary>
    internal string Place(RidersItemDefinition item, int count, Vector3 at)
    {
        if (item.WalkOver)
        {
            walkOvers.Add(new WalkOverDrop(item, count, at));
            return $"walkover-{walkOvers.Count}";
        }
        string id = $"pickup-{++nextPickupNumber}";
        GroundPickup pickup = new(id, item, count, at);
        groundPickups.Add(pickup);
        titles[id] = Named(item, count);
        RegisterPickupThing(pickup);
        return id;
    }

    /// <summary>Creates parts and shape for a player-dropped <see cref="Things.Put"/> pickup bag.</summary>
    internal Shape MakeDroppedPickup(Actor actor)
    {
        actor.Give(new HoldsThings(contents!)
        {
            Whole = new Use(TakeWholeVerb, "Take dropped item") { Keeps = tuning.OpenSeconds },
            GoesWhenEmpty = true,
            TakesIn = false,
            KnownAtOnce = true,
        });
        float half = tuning.ItemSize * 0.5f;
        return new Shape(new Extent(new(-half, 0f, -half), new(half, tuning.ItemSize * 2f, half))) { Reach = tuning.Reach };
    }

    /// <summary>Removes ground pickup visual entries whose backing <see cref="Things"/> container has been emptied.</summary>
    internal void SyncFromThings()
    {
        if (things is null) return;
        for (int i = groundPickups.Count - 1; i >= 0; i--)
            if (!things.TryGet(groundPickups[i].Id, out Usable _))
                groundPickups.RemoveAt(i);
    }

    /// <summary>Takes every walk-over item the feet are on; returns the notice of what was taken, if anything.</summary>
    internal string? WalkOver(Vector3 feet, Inventory targetInventory)
    {
        List<string> took = [];
        for (int i = walkOvers.Count - 1; i >= 0; i--)
        {
            WalkOverDrop drop = walkOvers[i];
            if (!Near(drop.At, feet, tuning.WalkOverRadius)) continue;
            if (targetInventory.Take(drop.Item, drop.Count))
            {
                walkOvers.RemoveAt(i);
                took.Add(Named(drop.Item, drop.Count));
            }
        }
        return took.Count == 0 ? null : Template.Fill(text.Took, ("item", string.Join(", ", took)));
    }

    /// <summary>Returns the <see cref="Things"/> id of a ground pickup standing directly underfoot within reach, or null.</summary>
    internal string? UnderfootPickupId(Vector3 feet)
    {
        SyncFromThings();
        GroundPickup? best = null;
        float bestDistSq = float.MaxValue;
        for (int i = 0; i < groundPickups.Count; i++)
        {
            GroundPickup pickup = groundPickups[i];
            if (!Near(pickup.At, feet, tuning.Reach)) continue;
            float distSq = Vector3.DistanceSquared(pickup.At, feet);
            if (distSq < bestDistSq) { bestDistSq = distSq; best = pickup; }
        }
        return best?.Id;
    }

    /// <summary>Returns the <see cref="Things"/> id of the nearest supply cache within reach, or null.</summary>
    internal string? NearbyCacheId(Vector3 feet)
    {
        CacheEntry? best = null;
        float bestDistSq = float.MaxValue;
        for (int i = 0; i < caches.Count; i++)
        {
            CacheEntry entry = caches[i];
            if (!Near(entry.At, feet, tuning.Reach)) continue;
            float distSq = Vector3.DistanceSquared(entry.At, feet);
            if (distSq < bestDistSq) { bestDistSq = distSq; best = entry; }
        }
        return best?.Id;
    }

    /// <summary>What the use control would take now near <paramref name="feet"/> (for fallback prompt and tests).</summary>
    internal string Prompt(Vector3 feet)
    {
        SyncFromThings();
        object? nearest = null;
        float bestDistSq = float.MaxValue;
        for (int i = 0; i < caches.Count; i++)
        {
            CacheEntry c = caches[i];
            if (c.Opened || !Near(c.At, feet, tuning.Reach)) continue;
            float d = Vector3.DistanceSquared(c.At, feet);
            if (d < bestDistSq) { bestDistSq = d; nearest = c; }
        }
        for (int i = 0; i < groundPickups.Count; i++)
        {
            GroundPickup p = groundPickups[i];
            if (!Near(p.At, feet, tuning.Reach)) continue;
            float d = Vector3.DistanceSquared(p.At, feet);
            if (d < bestDistSq) { bestDistSq = d; nearest = p; }
        }
        return nearest switch
        {
            CacheEntry => text.Cache,
            GroundPickup item => Template.Fill(text.PickUp, ("item", Named(item.Item, item.Count))),
            _ => "",
        };
    }

    internal IEnumerable<AppearanceFact> Facts()
    {
        SyncFromThings();
        ulong id = FirstObjectId;
        Vector3 cacheSize = Authored.Vector(tuning.CacheSize);
        foreach (CacheEntry c in caches)
            yield return new AppearanceFact(id++, false, 0, new Transform(c.At + Vector3.UnitY * cacheSize.Y / 2, Quaternion.Identity,
                c.Opened ? cacheSize with { Y = cacheSize.Y * .4f } : cacheSize), c.Opened ? opened : cache, true, RenderLayer.Scene);
        foreach (WalkOverDrop drop in walkOvers)
            yield return new AppearanceFact(id++, false, 0, new Transform(drop.At + Vector3.UnitY * tuning.ItemSize, Quaternion.Identity,
                new Vector3(tuning.ItemSize)), looks[drop.Item.Id], true, RenderLayer.Scene);
        foreach (GroundPickup pickup in groundPickups)
            yield return new AppearanceFact(id++, false, 0, new Transform(pickup.At + Vector3.UnitY * tuning.ItemSize, Quaternion.Identity,
                new Vector3(tuning.ItemSize)), looks[pickup.Item.Id], true, RenderLayer.Scene);
        if (things is not null && contents is not null && inventory is not null)
        {
            foreach (string droppedId in things.Lying)
            {
                if (!things.TryGet(droppedId, out Usable usable) || !usable.Actor.TryGet(out HoldsThings? holds) || holds.Lots.Count == 0)
                    continue;
                RidersItemDefinition first = inventory.Goods.RidersOf(holds.Lots[0].Item);
                yield return new AppearanceFact(id++, false, 0, new Transform(usable.Placed.At + Vector3.UnitY * tuning.ItemSize, Quaternion.Identity,
                    new Vector3(tuning.ItemSize)), looks[first.Id], true, RenderLayer.Scene);
            }
        }
    }

    /// <summary>Every lying item and cache, for inspection.</summary>
    internal IEnumerable<string> Describe()
    {
        SyncFromThings();
        return caches.Select(c => FormattableString.Invariant($"cache at {c.At.X:0.0},{c.At.Z:0.0}{(c.Opened ? " (opened)" : "")}"))
            .Concat(walkOvers.Select(l => FormattableString.Invariant($"{Named(l.Item, l.Count)} at {l.At.X:0.0},{l.At.Z:0.0}")))
            .Concat(groundPickups.Select(l => FormattableString.Invariant($"{Named(l.Item, l.Count)} at {l.At.X:0.0},{l.At.Z:0.0}")));
    }

    /// <summary>Adds every cache and ground pickup to <paramref name="thingsList"/> for <see cref="RustyWorlds.Developing.Jumps"/>.</summary>
    internal void ListThings(List<Thing> thingsList)
    {
        SyncFromThings();
        Vector3 cacheSize = Authored.Vector(tuning.CacheSize);
        BodySize cacheBody = new(MathF.Max(cacheSize.X, cacheSize.Z) * 0.5f, cacheSize.Y);
        for (int i = 0; i < caches.Count; i++)
            thingsList.Add(new Thing(caches[i].Id, ThingKind.Something, caches[i].At, cacheBody) { Name = caches[i].Id });
        BodySize itemBody = new(tuning.ItemSize, tuning.ItemSize);
        for (int i = 0; i < walkOvers.Count; i++)
            thingsList.Add(new Thing($"walkover-{i}", ThingKind.Something, walkOvers[i].At, itemBody) { Name = $"{walkOvers[i].Item.Id}-{i}" });
        for (int i = 0; i < groundPickups.Count; i++)
            thingsList.Add(new Thing(groundPickups[i].Id, ThingKind.Something, groundPickups[i].At, itemBody) { Name = $"{groundPickups[i].Item.Id}-{i}" });
    }

    public void Dispose()
    {
        foreach (Appearance look in looks.Values) look.Dispose();
        cache.Dispose();
        opened.Dispose();
    }

    private void ClearLocal()
    {
        caches.Clear();
        walkOvers.Clear();
        groundPickups.Clear();
        titles.Clear();
        nextPickupNumber = 0;
    }

    private void RegisterCacheThing(CacheEntry entry)
    {
        if (things is null || contents is null || inventory is null) return;
        Vector3 size = Authored.Vector(tuning.CacheSize);
        Shape shape = new(new Extent(new(-size.X * 0.5f, 0f, -size.Z * 0.5f), new(size.X * 0.5f, size.Y, size.Z * 0.5f)))
        {
            Reach = tuning.Reach,
        };
        LootTable table = cacheTable;
        float multiplier = rewardMultiplier;
        things.Add(entry.Id, new Spot(place, entry.At, 0f), shape, actor =>
        {
            actor.Give(new Called(Sort: "cache"));
            HoldsThings holds = new(contents)
            {
                Look = new Use(SearchVerb, text.Cache),
                LookEmpty = new Use(SearchVerb, $"{text.Cache} (empty)"),
                TakesIn = true,
                Fills = filling =>
                {
                    foreach ((string itemId, int count) in loot.Roll(table, random, multiplier))
                        if (items.Item(itemId) is { } def)
                            inventory.AddToContainer(filling.Edit, filling.Container, def, count);
                },
            };
            entry.Holds = holds;
            actor.Give(holds);
        });
    }

    private void RegisterPickupThing(GroundPickup pickup)
    {
        if (things is null || contents is null || inventory is null) return;
        float half = tuning.ItemSize * 0.5f;
        Shape shape = new(new Extent(new(-half, 0f, -half), new(half, tuning.ItemSize * 2f, half)))
        {
            Reach = tuning.Reach,
        };
        things.Add(pickup.Id, new Spot(place, pickup.At, 0f), shape, actor =>
        {
            actor.Give(new Called(Sort: pickup.Item.Id));
            HoldsThings holds = new(contents)
            {
                Whole = new Use(TakeWholeVerb, Template.Fill(text.PickUp, ("item", Named(pickup.Item, pickup.Count))))
                {
                    Keeps = tuning.OpenSeconds,
                },
                GoesWhenEmpty = true,
                TakesIn = false,
                KnownAtOnce = true,
                Fills = filling => inventory.AddToContainer(filling.Edit, filling.Container, pickup.Item, pickup.Count),
            };
            actor.Give(holds);
        });
    }

    private Vector3 Scatter(Vector3 around)
    {
        float angle = (float)(random.NextDouble() * Math.Tau), reach = (float)random.NextDouble() * tuning.DropSpread;
        return around + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * reach;
    }

    private static bool Near(Vector3 a, Vector3 b, float reach) =>
        Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z)) <= reach && MathF.Abs(a.Y - b.Y) <= 2;

    internal static string Named(RidersItemDefinition item, int count) => count > 1 ? $"{item.Name} ×{count}" : item.Name;

    private Appearance Primitive(float[] rgb) =>
        engine.Graphics.CreatePrimitive(new PrimitiveAppearanceRequest(PrimitiveGeometry.Cube, false, Authored.Color(rgb)));

    private sealed class CacheEntry(string id, Vector3 at)
    {
        internal string Id { get; } = id;
        internal Vector3 At { get; } = at;
        internal HoldsThings? Holds { get; set; }
        internal bool Opened => Holds is { Filled: not null };
    }

    private sealed record WalkOverDrop(RidersItemDefinition Item, int Count, Vector3 At);
    private sealed record GroundPickup(string Id, RidersItemDefinition Item, int Count, Vector3 At);
}

/// <summary>
/// How things are taken (content/items/pickups.json): the use control's reach, the walk-over radius, the world seconds
/// opening or taking costs, the sizes and colours drawn, and an enemy's drop chance and scatter.
/// </summary>
internal sealed record PickupTuning(float Reach, float WalkOverRadius, float OpenSeconds, float ItemSize, float[] CacheSize,
    float[] CacheColor, float[] OpenedColor, float DropChance, float DropSpread)
{
    internal const string Path = "items/pickups.json";

    internal void Validate()
    {
        Authored.Positive(Path, "reach", Reach);
        Authored.Positive(Path, "walkOverRadius", WalkOverRadius);
        Authored.AtLeast(Path, "openSeconds", OpenSeconds, 0);
        Authored.Positive(Path, "itemSize", ItemSize);
        Authored.Point(Path, "cacheSize", CacheSize);
        Authored.Colour(Path, "cacheColor", CacheColor);
        Authored.Colour(Path, "openedColor", OpenedColor);
        Authored.Within(Path, "dropChance", DropChance, 0, 1);
        Authored.AtLeast(Path, "dropSpread", DropSpread, 0);
    }
}

/// <summary>The item HUD's text (content/items/messages.json), as templates.</summary>
internal sealed record PickupMessages(string Found, string Took, string Full, string Used, string Cache, string PickUp, string Haul, string Consumable,
    string Nothing)
{
    internal const string Path = "items/messages.json";

    internal void Validate()
    {
        Template.Check(Path, "found", Found, "items");
        Template.Check(Path, "took", Took, "item");
        Template.Check(Path, "full", Full, "item");
        Template.Check(Path, "used", Used, "item");
        Template.Check(Path, "cache", Cache);
        Template.Check(Path, "pickUp", PickUp, "item");
        Template.Check(Path, "haul", Haul, "value");
        Template.Check(Path, "consumable", Consumable, "item", "count");
        Template.Check(Path, "nothing", Nothing);
    }
}

// Authored: missing constructor values, nulls in non-nullable fields and unknown members are errors, not defaults.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PickupTuning))]
[JsonSerializable(typeof(PickupMessages))]
internal sealed partial class PickupJson : JsonSerializerContext;
