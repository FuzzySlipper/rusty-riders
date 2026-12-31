using System.Globalization;
using Rusty.Engine.Entities;
using Rusty.Engine.Mechanics;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Actors;
using RustyWorlds.Containers;
using RustyWorlds.Handling;
using RustyWorlds.Playing;
using EngineItemDefinition = Rusty.Engine.Mechanics.ItemDefinition;
using EngineItemKind = Rusty.Engine.Mechanics.ItemKind;
using RidersItemDefinition = RustyRiders.Game.Items.ItemDefinition;
using RidersItemKind = RustyRiders.Game.Items.ItemKind;

namespace RustyRiders.Game.Items;

/// <summary>
/// Translates Rift Riders' authored <see cref="ItemCatalog"/> into Engine <see cref="EngineItemDefinition"/>s,
/// worn gear slots (<see cref="IWearRules"/>, <see cref="IGearRules"/>), container serialization (<see cref="IContentRules"/>),
/// pack verbs (<see cref="IPackUseRules"/>: hold weapon, wear/take-off armour, use consumable), and pack filters.
/// </summary>
internal sealed class RidersGoods : IContentRules, IWearRules, IGearRules, IPackUseRules
{
    internal const string DroppedPickupKind = "pickup";
    private const ulong ConsumableStackLimit = 99;
    private const ulong InstantStackLimit = 999;

    internal static readonly ItemClassificationId WeaponClass = ItemClassificationId.Parse("weapon");
    internal static readonly ItemClassificationId BodyClass = ItemClassificationId.Parse("body");
    internal static readonly ItemClassificationId AccessoryClass = ItemClassificationId.Parse("accessory");
    internal static readonly ItemClassificationId ConsumableClass = ItemClassificationId.Parse("consumable");
    internal static readonly ItemClassificationId AmmoClass = ItemClassificationId.Parse("ammo");
    internal static readonly ItemClassificationId SupplyClass = ItemClassificationId.Parse("supply");

    internal static readonly EquipmentSlotId BodySlot = EquipmentSlotId.Parse("body");
    internal static readonly EquipmentSlotId Accessory1Slot = EquipmentSlotId.Parse("accessory-1");
    internal static readonly EquipmentSlotId Accessory2Slot = EquipmentSlotId.Parse("accessory-2");

    internal static readonly EquipmentSlotDefinition[] SlotDefinitions =
    [
        new(BodySlot, [BodyClass]),
        new(Accessory1Slot, [AccessoryClass]),
        new(Accessory2Slot, [AccessoryClass]),
    ];

    internal static readonly Verb HoldVerb = new("hold", "Hold a carried weapon in hand.") { Portions = true };
    internal static readonly Verb WearVerb = new("wear", "Wear armour from your pack.") { Portions = true };
    internal static readonly Verb TakeOffVerb = new("take-off", "Take off worn armour back into your pack.") { Portions = true };
    internal static readonly Verb ConsumeVerb = new("consume", "Use a carried consumable.") { Portions = true, OneAtATime = true, Takes = Verb.AtIt };
    internal static readonly Verb DropVerb = new("drop", "Drop an item on the ground.") { Portions = true };

    private static readonly Use HoldUse = new(HoldVerb, "Hold");
    private static readonly Use WearUse = new(WearVerb, "Wear");
    private static readonly Use TakeOffUse = new(TakeOffVerb, "Take off");

    private readonly ItemCatalog catalog;
    private readonly Dictionary<ItemDefinitionId, EngineItemDefinition> engineDefs = [];
    private readonly Dictionary<ItemDefinitionId, RidersItemDefinition> ridersDefs = [];
    private readonly Func<EntityId> nextEntity;
    private readonly Action<string> warn;

    internal RidersGoods(ItemCatalog catalog, Func<EntityId> nextEntity, Action<string> warn)
    {
        this.catalog = catalog;
        this.nextEntity = nextEntity;
        this.warn = warn;

        foreach (RidersItemDefinition item in catalog.Items)
        {
            ItemDefinitionId id = ItemDefinitionId.Parse(item.Id);
            ridersDefs[id] = item;
            engineDefs[id] = item.Kind switch
            {
                RidersItemKind.Weapon => new EngineItemDefinition(id, EngineItemKind.Unique, 1, [WeaponClass]),
                RidersItemKind.Armour => new EngineItemDefinition(
                    id,
                    EngineItemKind.Unique,
                    1,
                    [item.Armour!.Slot == WearSlot.Body ? BodyClass : AccessoryClass],
                    equipment: new ItemEquipmentPolicy(1)),
                RidersItemKind.Consumable => new EngineItemDefinition(id, EngineItemKind.Fungible, ConsumableStackLimit, [ConsumableClass]),
                RidersItemKind.Ammo => new EngineItemDefinition(id, EngineItemKind.Fungible, InstantStackLimit, [AmmoClass]),
                _ => new EngineItemDefinition(id, EngineItemKind.Fungible, InstantStackLimit, [SupplyClass]),
            };
        }

        Filters =
        [
            new PackFilter("Weapons", lot => RidersOf(lot.Item).Kind == RidersItemKind.Weapon),
            new PackFilter("Armour", lot => RidersOf(lot.Item).Kind == RidersItemKind.Armour),
            new PackFilter("Consumables", lot => RidersOf(lot.Item).Kind == RidersItemKind.Consumable),
        ];
    }

    internal ItemCatalog Catalog => catalog;
    internal IReadOnlyList<PackFilter> Filters { get; }

    // Bound by Inventory and per active scene by WorldHandling.
    internal ItemContainers? Containers { get; set; }
    internal Func<HoldsThings?>? PlayerPack { get; set; }
    internal Contents? Contents { get; set; }
    internal Wearing? Wearing { get; set; }
    internal Func<string?>? RequestedWeaponId { get; set; }
    internal Action<string>? SelectWeapon { get; set; }
    internal Func<RidersItemDefinition, string?>? ConsumeItem { get; set; }
    internal Action? EquipmentChanged { get; set; }

    internal EngineItemDefinition Define(ItemDefinitionId id) => engineDefs[id];
    internal RidersItemDefinition RidersOf(ItemDefinitionId id) => ridersDefs[id];
    internal bool TryRidersOf(ItemDefinitionId id, out RidersItemDefinition item) => ridersDefs.TryGetValue(id, out item!);
    internal static ItemDefinitionId IdOf(RidersItemDefinition item) => ItemDefinitionId.Parse(item.Id);
    internal static ItemDefinitionId IdOf(string id) => ItemDefinitionId.Parse(id);

    // IWearRules
    public IReadOnlyList<EquipmentSlotDefinition> PlacesOf(ActorId who) => SlotDefinitions;

    public string? WhyNot(ActorId who, in Lot lot)
    {
        if (Wearing is null || PlayerPack?.Invoke() is not { } pack) return null;
        RidersItemDefinition item = RidersOf(lot.Item);
        if (item.Armour is not { Slot: WearSlot.Accessory }) return null;
        foreach (Worn worn in Wearing.Of(pack))
            if (worn.Lot.Item == lot.Item && worn.Lot.Unique != lot.Unique)
                return "Already wearing one of those.";
        return null;
    }

    // IGearRules
    IReadOnlyList<GearPlace> IGearRules.Places { get; } =
    [
        new(BodySlot, "Body", 0, 0),
        new(Accessory1Slot, "Accessory 1", 0, 1),
        new(Accessory2Slot, "Accessory 2", 0, 2),
    ];

    Verb? IGearRules.PutsOn(in Lot lot) => RidersOf(lot.Item).Kind == RidersItemKind.Armour ? WearVerb : null;
    Verb IGearRules.TakesOff => TakeOffVerb;

    // IPackUseRules
    IReadOnlyList<Verb> IPackUseRules.Verbs { get; } = [HoldVerb, WearVerb, TakeOffVerb, ConsumeVerb];

    void IPackUseRules.Offer(in Asking asking, in Lot lot, List<Use> uses)
    {
        RidersItemDefinition item = RidersOf(lot.Item);
        switch (item.Kind)
        {
            case RidersItemKind.Weapon:
            {
                bool heldNow = string.Equals(RequestedWeaponId?.Invoke(), item.Id, StringComparison.Ordinal);
                uses.Add(heldNow ? HoldUse with { WhyNot = "Already in hand." } : HoldUse);
                break;
            }
            case RidersItemKind.Armour when Wearing is not null && lot.Unique is not null:
            {
                if (Wearing.IsWorn(lot))
                    uses.Add(TakeOffUse with { WhyNot = SayRefused(asking, Wearing.WhyNotOff(lot)) });
                else
                    uses.Add(WearUse with { WhyNot = SayRefused(asking, Wearing.WhyNot(lot, asking.What?.Worn)) });
                break;
            }
            case RidersItemKind.Consumable when item.Consumable is { } consumable:
            {
                uses.Add(new Use(ConsumeVerb, "Use") { Keeps = consumable.Seconds });
                break;
            }
        }
    }

    bool IPackUseRules.UsesUp(Verb verb, in Lot lot) => verb == ConsumeVerb;

    string? IPackUseRules.Do(in Asking asking, Verb verb, in Lot lot, ulong many)
    {
        RidersItemDefinition item = RidersOf(lot.Item);
        if (verb == HoldVerb)
        {
            if (item.Kind != RidersItemKind.Weapon) return "That is not a weapon.";
            SelectWeapon?.Invoke(item.Id);
            return null;
        }
        if (verb == WearVerb)
        {
            if (Wearing is null) return "Cannot wear armour here.";
            Refused? refused = Wearing.PutOn(lot, asking.What?.Worn);
            if (SayRefused(asking, refused) is string why) return why;
            EquipmentChanged?.Invoke();
            return null;
        }
        if (verb == TakeOffVerb)
        {
            if (Wearing is null) return "Cannot remove armour here.";
            Refused? refused = Wearing.TakeOff(lot);
            if (SayRefused(asking, refused) is string why) return why;
            EquipmentChanged?.Invoke();
            return null;
        }
        if (verb == ConsumeVerb)
        {
            if (item.Kind != RidersItemKind.Consumable) return "That cannot be used.";
            return ConsumeItem?.Invoke(item);
        }
        return "You cannot do that.";
    }

    // IContentRules
    public string Call(in Lot lot) => RidersOf(lot.Item).Id;

    public string More(in Lot lot)
    {
        RidersItemDefinition item = RidersOf(lot.Item);
        if (item.Kind == RidersItemKind.Weapon && string.Equals(RequestedWeaponId?.Invoke(), item.Id, StringComparison.Ordinal))
            return ", in hand";
        if (Wearing?.IsWorn(lot) == true) return ", worn";
        return "";
    }

    public int Compare(in Lot one, in Lot other)
    {
        RidersItemDefinition a = RidersOf(one.Item), b = RidersOf(other.Item);
        int kindOrder = a.Kind.CompareTo(b.Kind);
        return kindOrder != 0 ? kindOrder : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
    }

    public string? KindOf(in Lot lot) => DroppedPickupKind;

    public string Write(Container container)
    {
        if (Containers is null) return "";
        ContainerContents contents = Containers.Read(container);
        return string.Join(';', contents.Stacks.Select(stack =>
            string.Create(CultureInfo.InvariantCulture, $"{stack.Id.Value},{stack.Definition.Value},{stack.Quantity}"))
            .Concat(contents.UniqueItems.Select(item =>
            {
                string worn = string.Join(' ', contents.Worn.Where(one => one.Item == item.Entity).Select(one => one.Slot.Value));
                return worn.Length == 0 ? $"*,{item.Definition.Id.Value},1" : $"*,{item.Definition.Id.Value},1,{worn}";
            })));
    }

    public void Read(Container container, string written)
    {
        if (Containers is null) return;
        string[][] rows = [.. written.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(row => row.Split(','))];
        List<InventoryStack> stacks = [];
        List<ItemState> uniques = [];
        List<EquipmentAssignment> worn = [];
        foreach (string[] row in rows)
        {
            if (row[0] == "*")
            {
                ItemState item = new(nextEntity(), Define(ItemDefinitionId.Parse(row[1])));
                uniques.Add(item);
                if (row.Length > 3)
                    foreach (string slot in row[3].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        worn.Add(new EquipmentAssignment(EquipmentSlotId.Parse(slot), item.Entity));
            }
            else
            {
                stacks.Add(new InventoryStack(InventoryStackId.Parse(row[0]), ItemDefinitionId.Parse(row[1]), ulong.Parse(row[2], CultureInfo.InvariantCulture)));
            }
        }
        Containers.Restore(container, new ContainerContents(stacks, uniques) { Worn = worn });
    }

    public void Warn(string what) => warn(what);

    private string? SayRefused(in Asking asking, Refused? refused) =>
        refused is Refused no && Contents is not null ? Contents.Say(asking, no) : refused?.Said;
}

/// <summary>
/// The player's slot-capped pack container (<see cref="Kit.Slots"/> from <c>content/player/kit.json</c>) with
/// <see cref="Container.WearsApart"/> enabled so worn armour occupies gear slots rather than pack slots, duplicate
/// carried weapons are refused, and the final carried weapon cannot be dropped.
/// </summary>
internal sealed class RidersPackContainer : Container
{
    private readonly RidersGoods goods;
    private readonly InventoryStore store;
    private readonly Func<int, bool>? isHotbarTaken;
    private readonly Func<int, bool>? isLaidReady;

    internal RidersPackContainer(
        EntityId owner,
        int slotCount,
        RidersGoods goods,
        InventoryStore store,
        Func<int, bool>? isLaidReady = null,
        Func<int, bool>? isHotbarTaken = null)
        : base(owner)
    {
        this.goods = goods;
        this.store = store;
        this.isLaidReady = isLaidReady;
        this.isHotbarTaken = isHotbarTaken;
        WearsApart = true;
        Slots = [.. Enumerable.Range(1, slotCount).Select(i => InventoryStackId.Parse($"stack.{i}"))];
    }

    public override bool Takes(EngineItemDefinition item)
    {
        // A weapon already carried is not taken twice.
        if (goods.TryRidersOf(item.Id, out RidersItemDefinition def) && def.Kind == RidersItemKind.Weapon)
        {
            if (store.TryGetInventory(Owner, out _))
            {
                InventoryView view = store.View(Owner);
                for (int i = 0; i < view.UniqueItems.Count; i++)
                    if (view.UniqueItems[i].Definition == item.Id) return false;
            }
        }
        return true;
    }

    public override bool LetsGo(UniqueInventoryItem item)
    {
        // Keep the player from dropping or stashing their very last weapon.
        if (goods.TryRidersOf(item.Definition, out RidersItemDefinition def) && def.Kind == RidersItemKind.Weapon)
        {
            InventoryView view = store.View(Owner);
            int weaponCount = 0;
            for (int i = 0; i < view.UniqueItems.Count; i++)
                if (goods.TryRidersOf(view.UniqueItems[i].Definition, out RidersItemDefinition other) && other.Kind == RidersItemKind.Weapon)
                    weaponCount++;
            if (weaponCount <= 1) return false;
        }
        return true;
    }

    public override IEnumerable<InventoryStackId> FillOrder(InventoryView contents, InventoryStack arriving) =>
        isHotbarTaken is null || Slots is not { } slots
            ? base.FillOrder(contents, arriving)
            : base.FillOrder(contents, arriving).OrderBy(stack =>
                Enumerable.Range(1, slots.Count).Any(place => slots[place - 1] == stack && isHotbarTaken(place)));

    public override IEnumerable<InventoryStack> EmptyOrder(InventoryView contents) =>
        isLaidReady is null || Slots is not { } slots
            ? base.EmptyOrder(contents)
            : base.EmptyOrder(contents).OrderBy(stack =>
                Enumerable.Range(1, slots.Count).Any(place => slots[place - 1] == stack.Id && isLaidReady(place)));
}
