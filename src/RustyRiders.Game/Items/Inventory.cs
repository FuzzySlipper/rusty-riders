using Rusty.Engine.Entities;
using Rusty.Engine.Mechanics;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Containers;
using RustyWorlds.Handling;
using EngineItemDefinition = Rusty.Engine.Mechanics.ItemDefinition;
using EngineItemKind = Rusty.Engine.Mechanics.ItemKind;
using RidersItemDefinition = RustyRiders.Game.Items.ItemDefinition;
using RidersItemKind = RustyRiders.Game.Items.ItemKind;

namespace RustyRiders.Game.Items;

/// <summary>
/// The player's carried things across a run's levels, backed by Engine <see cref="InventoryStore"/> and
/// <see cref="RustyWorlds.Containers.ItemContainers"/>: carried weapons and spare armour as unique items, consumables
/// as fungible stacks inside a slot-capped <see cref="RidersPackContainer"/> (<see cref="Kit.Slots"/>), worn armour
/// in Engine equipment slots (<see cref="Container.WearsApart"/> = true, driving <see cref="ActorStats.SetEquipmentSources"/>),
/// and the run's haul of supplies. Taking ammunition refills its track and taking a supply adds to the haul at once.
/// Starts from the kit; a fall empties and retires the container cleanly back to the kit.
/// </summary>
internal sealed class Inventory
{
    private const int PackColumns = 5;
    private const ulong PersistentEntityBase = 1UL << 40;

    private readonly ItemCatalog items;
    private readonly Kit kit;
    private readonly ActorStats stats;
    private readonly InventoryStore store = new();
    private readonly RidersGoods goods;
    private readonly ItemContainers containers;
    private readonly List<RidersItemDefinition> weaponCache = [];
    private readonly List<(RidersItemDefinition Item, int Count)> stackCache = [];
    private readonly List<RidersItemDefinition> wornCache = [];
    private ulong nextEntity = PersistentEntityBase;
    private RidersPackContainer pack = null!;
    private PackLayout layout = null!;
    private HoldsThings? packView;
    private Func<int, bool>? isLaidReady;
    private Func<int, bool>? isHotbarTaken;
    private ulong cachedRevision = ulong.MaxValue;
    private int cachedLayoutRevision = -1;

    internal Inventory(ItemCatalog items, Kit kit, ActorStats stats)
    {
        this.items = items;
        this.kit = kit;
        this.stats = stats;
        goods = new RidersGoods(items, NextEntity, Console.Error.WriteLine);
        containers = new ItemContainers(store, goods.Define);
        goods.Containers = containers;
        goods.PlayerPack = () => packView;
        Reset();
    }

    internal InventoryStore Store => store;
    internal ItemContainers Containers => containers;
    internal RidersGoods Goods => goods;
    internal RidersPackContainer Pack => pack;
    internal PackLayout Layout => layout;
    internal int Haul { get; private set; }
    internal int Slots => kit.Slots;

    internal IReadOnlyList<RidersItemDefinition> Weapons
    {
        get { EnsureCache(); return weaponCache; }
    }

    internal IReadOnlyList<(RidersItemDefinition Item, int Count)> Stacks
    {
        get { EnsureCache(); return stackCache; }
    }

    internal IReadOnlyList<RidersItemDefinition> Worn
    {
        get { EnsureCache(); return wornCache; }
    }

    /// <summary>Slots in use: one per carried weapon, consumable stack, and unworn spare armour item (worn armour takes 0 slots).</summary>
    internal int SlotsUsed
    {
        get
        {
            InventoryView view = store.View(pack.Owner);
            int unwornUniques = 0;
            for (int i = 0; i < view.UniqueItems.Count; i++)
                if (!containers.IsWorn(pack.Owner, view.UniqueItems[i].Entity)) unwornUniques++;
            return view.Stacks.Count + unwornUniques;
        }
    }

    /// <summary>The consumable the use-item control uses: the first carried.</summary>
    internal (RidersItemDefinition Item, int Count)? Ready
    {
        get
        {
            IReadOnlyList<(RidersItemDefinition Item, int Count)> list = Stacks;
            for (int i = 0; i < list.Count; i++)
                if (list[i].Item.Kind == RidersItemKind.Consumable) return list[i];
            return null;
        }
    }

    internal bool IsWeapon(in Lot lot) => goods.TryRidersOf(lot.Item, out RidersItemDefinition def) && def.Kind == RidersItemKind.Weapon;

    internal EntityId NextEntity() => new(++nextEntity);

    /// <summary>Binds hotbar slot preferences used by <see cref="RidersPackContainer.FillOrder"/> and <see cref="RidersPackContainer.EmptyOrder"/>.</summary>
    internal void BindHotbar(Func<int, bool>? laidReady, Func<int, bool>? hotbarTaken)
    {
        isLaidReady = laidReady;
        isHotbarTaken = hotbarTaken;
    }

    /// <summary>Binds the active scene's <see cref="HoldsThings"/> view of the player pack (cleared when leaving a scene).</summary>
    internal void BindPackView(HoldsThings? view)
    {
        packView = view;
        InvalidateCache();
    }

    /// <summary>The kit as it starts, retiring any prior container cleanly, nothing worn and no haul.</summary>
    internal void Reset()
    {
        if (pack is not null) containers.Retire(pack);
        Haul = 0;
        pack = new RidersPackContainer(
            NextEntity(),
            kit.Slots,
            goods,
            store,
            place => isLaidReady?.Invoke(place) == true,
            place => isHotbarTaken?.Invoke(place) == true);
        layout = new PackLayout(PackColumns, kit.Slots);
        containers.Restore(pack, new ContainerContents([], []));
        if (!store.TryGetEquipment(pack.Owner, out _)) store.RegisterEquipment(new EquipmentState(pack.Owner));

        foreach (string id in kit.Carried)
            if (items.Item(id) is { } weapon) Take(weapon, 1);
        int stackSlot = kit.Carried.Length + 1;
        foreach (KitStack stack in kit.Items)
        {
            if (items.Item(stack.Item) is not { } item) continue;
            if (item.Kind == RidersItemKind.Consumable && stackSlot <= kit.Slots)
            {
                using ContainerEdit edit = containers.Edit();
                edit.Inventory.Grant(pack.Owner, goods.Define(RidersGoods.IdOf(item)), InventoryStackId.Parse($"stack.{stackSlot++}"), (ulong)stack.Count);
                edit.Publish();
            }
            else
            {
                Take(item, stack.Count);
            }
        }

        InvalidateCache();
        SyncEquipmentStats();
    }

    /// <summary>
    /// Adds every authored weapon into the carried pack (for the combat test range armory) and ensures weapons sit in
    /// the front pack places so direct number keys match <see cref="Weapons"/> order.
    /// </summary>
    internal void EquipAllWeapons()
    {
        foreach (RidersItemDefinition item in items.Items)
        {
            if (item.Kind != RidersItemKind.Weapon || HasWeapon(item.Id)) continue;
            using ContainerEdit edit = containers.Edit();
            edit.AddUnique(pack, new ItemState(NextEntity(), goods.Define(RidersGoods.IdOf(item))));
            edit.Publish();
        }
        ArrangeWeaponsFirst();
        InvalidateCache();
    }

    /// <summary>
    /// Takes <paramref name="count"/> of an item. Returns false, taking nothing, when it needs a slot and none is free
    /// (a weapon already carried is not taken twice).
    /// </summary>
    internal bool Take(RidersItemDefinition item, int count)
    {
        if (count <= 0) return false;
        switch (item.Kind)
        {
            case RidersItemKind.Ammo:
                stats.Track(item.Ammo!.Track).Restore(item.Ammo.Amount * count);
                return true;
            case RidersItemKind.Supply:
                Haul += item.Supply!.Value * count;
                return true;
            case RidersItemKind.Weapon:
            {
                if (HasWeapon(item.Id) || SlotsUsed >= Slots) return false;
                using ContainerEdit edit = containers.Edit();
                if (!edit.AddUnique(pack, new ItemState(NextEntity(), goods.Define(RidersGoods.IdOf(item)))) || !edit.Publish()) return false;
                InvalidateCache();
                return true;
            }
            case RidersItemKind.Armour:
                return TakeArmour(item, count);
            case RidersItemKind.Consumable:
            {
                ItemDefinitionId id = RidersGoods.IdOf(item);
                bool hasExisting = store.View(pack.Owner).Stacks.Any(s => s.Definition == id);
                if (!hasExisting && SlotsUsed >= Slots) return false;
                using ContainerEdit edit = containers.Edit();
                ContainerAddition added = edit.Add(pack, id, (ulong)count, WhenFull.RefuseAll);
                if (added.Added == 0 || !edit.Publish()) return false;
                InvalidateCache();
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>Adds <paramref name="count"/> of <paramref name="item"/> into any Engine <see cref="Container"/> (e.g. a supply cache or ground pickup).</summary>
    internal void AddToContainer(ContainerEdit edit, Container target, RidersItemDefinition item, int count)
    {
        if (count <= 0) return;
        EngineItemDefinition def = goods.Define(RidersGoods.IdOf(item));
        if (def.Kind == EngineItemKind.Fungible)
            edit.Add(target, def.Id, (ulong)count, WhenFull.MoveWhatFits);
        else
            for (int i = 0; i < count; i++)
                edit.AddUnique(target, new ItemState(NextEntity(), def));
    }

    /// <summary>
    /// Absorbs any <see cref="RidersItemKind.Ammo"/> or <see cref="RidersItemKind.Supply"/> stacks that entered the
    /// player's pack via a container transfer (e.g. looting a supply cache), restoring tracks / incrementing
    /// <see cref="Haul"/> and freeing their pack slots immediately.
    /// </summary>
    internal IReadOnlyList<(RidersItemDefinition Item, int Count)> AbsorbInstantItems()
    {
        InventoryView view = store.View(pack.Owner);
        List<(InventoryStack Stack, RidersItemDefinition Item)> instant = [];
        for (int i = 0; i < view.Stacks.Count; i++)
        {
            InventoryStack stack = view.Stacks[i];
            if (goods.TryRidersOf(stack.Definition, out RidersItemDefinition def) && def.WalkOver)
                instant.Add((stack, def));
        }
        if (instant.Count == 0) return [];

        List<(RidersItemDefinition Item, int Count)> absorbed = [];
        using ContainerEdit edit = containers.Edit();
        foreach ((InventoryStack stack, RidersItemDefinition def) in instant)
        {
            if (edit.UseStack(pack, stack.Id, stack.Quantity))
                absorbed.Add((def, (int)stack.Quantity));
        }
        if (!edit.Publish()) return [];

        foreach ((RidersItemDefinition def, int qty) in absorbed)
        {
            if (def.Kind == RidersItemKind.Ammo) stats.Track(def.Ammo!.Track).Restore(def.Ammo.Amount * qty);
            else if (def.Kind == RidersItemKind.Supply) Haul += def.Supply!.Value * qty;
        }
        InvalidateCache();
        return absorbed;
    }

    /// <summary>Uses one of the ready consumable: restores its track and applies its effects. Returns it, or null when none is carried.</summary>
    internal RidersItemDefinition? Use(MechanicsDefinition mechanics) =>
        Ready is { } ready ? ConsumeOne(mechanics, ready.Item) : null;

    /// <summary>Uses one of the consumable stack at <paramref name="index"/> in <see cref="Stacks"/>; null when that is no consumable.</summary>
    internal RidersItemDefinition? UseAt(MechanicsDefinition mechanics, int index) =>
        index >= 0 && index < Stacks.Count && Stacks[index].Item.Kind == RidersItemKind.Consumable
            ? ConsumeOne(mechanics, Stacks[index].Item)
            : null;

    /// <summary>Applies a consumable's gameplay effects (track restore and timed effects) to the player's <see cref="ActorStats"/>.</summary>
    internal void ApplyConsumableEffect(MechanicsDefinition mechanics, RidersItemDefinition item)
    {
        ConsumableDefinition use = item.Consumable!;
        if (use.Restore is { } restore) stats.Restore(restore.Track, restore.Amount, $"item.{item.Id}");
        foreach (string effect in use.Effects ?? []) stats.Effects.Apply(mechanics.Effect(effect)!, $"item.{item.Id}");
    }

    /// <summary>
    /// Puts on the spare armour at stack <paramref name="index"/> (in <see cref="Stacks"/> order), swapping any
    /// occupant back into the pack atomically and syncing <see cref="ActorStats.SetEquipmentSources"/>.
    /// </summary>
    internal bool Wear(int index)
    {
        IReadOnlyList<(RidersItemDefinition Item, int Count)> list = Stacks;
        if (index < 0 || index >= list.Count || list[index].Item.Armour is not { } armour) return false;
        RidersItemDefinition item = list[index].Item;
        ItemDefinitionId defId = RidersGoods.IdOf(item);
        InventoryView view = store.View(pack.Owner);
        UniqueInventoryItem? spare = null;
        for (int i = 0; i < view.UniqueItems.Count; i++)
        {
            UniqueInventoryItem candidate = view.UniqueItems[i];
            if (candidate.Definition == defId && !containers.IsWorn(pack.Owner, candidate.Entity))
            {
                spare = candidate;
                break;
            }
        }
        if (spare is null) return false;

        EquipmentSlotDefinition targetSlot;
        EntityId? displace = null;
        if (armour.Slot == WearSlot.Body)
        {
            targetSlot = RidersGoods.SlotDefinitions[0];
            displace = EquippedEntityIn(RidersGoods.BodySlot);
        }
        else
        {
            if (IsWearingKind(defId)) return false;
            EntityId? acc1 = EquippedEntityIn(RidersGoods.Accessory1Slot);
            EntityId? acc2 = EquippedEntityIn(RidersGoods.Accessory2Slot);
            if (acc1 is null) targetSlot = RidersGoods.SlotDefinitions[1];
            else if (acc2 is null) targetSlot = RidersGoods.SlotDefinitions[2];
            else { targetSlot = RidersGoods.SlotDefinitions[1]; displace = acc1; }
        }

        using ContainerEdit edit = containers.Edit();
        if (displace is EntityId oldEntity) edit.Inventory.Unequip(pack.Owner, oldEntity);
        edit.Inventory.Equip(pack.Owner, spare.Value.Entity, [targetSlot]);
        if (!edit.Publish()) return false;

        InvalidateCache();
        SyncEquipmentStats();
        return true;
    }

    /// <summary>Takes off worn piece <paramref name="index"/> (in <see cref="Worn"/> order) into the pack if a slot is free.</summary>
    internal bool TakeOff(int index)
    {
        List<(EquipmentSlotId Slot, EntityId Entity, RidersItemDefinition Item)> wornEntries = ReadWornEntries();
        if (index < 0 || index >= wornEntries.Count || SlotsUsed >= Slots) return false;

        using ContainerEdit edit = containers.Edit();
        edit.Inventory.Unequip(pack.Owner, wornEntries[index].Entity);
        if (!edit.Publish()) return false;

        InvalidateCache();
        SyncEquipmentStats();
        return true;
    }

    /// <summary>Pushes worn armour stat sources to <see cref="ActorStats.SetEquipmentSources"/>.</summary>
    internal void SyncEquipmentStats()
    {
        InvalidateCache();
        stats.SetEquipmentSources(Sources());
    }

    /// <summary>The Engine stat sources the worn armour holds, one per piece and slot.</summary>
    internal StatSource[] Sources() => Worn.Select((item, index) => new StatSource(
        new IntrinsicSourceIdentity(null, SourceInstanceId.Parse($"worn.{index}.{item.Id}")), SourceDefinitionId.Parse($"item.{item.Id}"), 0,
        item.Armour!.Adds.Select(add => new StatContributionDefinition(StatId.Parse(add.Stat),
            StackingGroupId.Parse($"worn.{index}.{add.Stat}"), MechanicsStackingPolicy.Sum, new StatContribution.Add(add.Amount))).ToArray())).ToArray();

    private bool TakeArmour(RidersItemDefinition item, int count)
    {
        ItemDefinitionId defId = RidersGoods.IdOf(item);
        EngineItemDefinition engineDef = goods.Define(defId);
        EquipmentSlotDefinition? freeSlot = FindFreeSlotFor(item.Armour!, defId);

        int spareNeeded = freeSlot is not null ? count - 1 : count;
        if (SlotsUsed + spareNeeded > Slots) return false;

        using ContainerEdit edit = containers.Edit();
        if (freeSlot is not null)
        {
            ItemState wornItem = new(NextEntity(), engineDef);
            edit.Inventory.MaterializeUnique(wornItem, pack.Owner);
            edit.Inventory.Equip(pack.Owner, wornItem.Entity, [freeSlot]);
            count--;
        }
        for (int i = 0; i < count; i++)
        {
            if (!edit.AddUnique(pack, new ItemState(NextEntity(), engineDef))) return false;
        }
        if (!edit.Publish()) return false;

        InvalidateCache();
        if (freeSlot is not null) SyncEquipmentStats();
        return true;
    }

    private RidersItemDefinition? ConsumeOne(MechanicsDefinition mechanics, RidersItemDefinition item)
    {
        ItemDefinitionId defId = RidersGoods.IdOf(item);
        using ContainerEdit edit = containers.Edit();
        if (!edit.Use(pack, defId, 1) || !edit.Publish()) return null;
        ApplyConsumableEffect(mechanics, item);
        InvalidateCache();
        return item;
    }

    internal bool HasWeapon(string id)
    {
        ItemDefinitionId defId = RidersGoods.IdOf(id);
        InventoryView view = store.View(pack.Owner);
        for (int i = 0; i < view.UniqueItems.Count; i++)
            if (view.UniqueItems[i].Definition == defId) return true;
        return false;
    }

    private EquipmentSlotDefinition? FindFreeSlotFor(ArmourDefinition armour, ItemDefinitionId defId)
    {
        if (armour.Slot == WearSlot.Body)
            return EquippedEntityIn(RidersGoods.BodySlot) is null ? RidersGoods.SlotDefinitions[0] : null;
        if (IsWearingKind(defId)) return null;
        if (EquippedEntityIn(RidersGoods.Accessory1Slot) is null) return RidersGoods.SlotDefinitions[1];
        if (EquippedEntityIn(RidersGoods.Accessory2Slot) is null) return RidersGoods.SlotDefinitions[2];
        return null;
    }

    private bool IsWearingKind(ItemDefinitionId defId)
    {
        if (!store.TryGetEquipment(pack.Owner, out EquipmentState? eq) || eq is null) return false;
        InventoryView view = store.View(pack.Owner);
        for (int i = 0; i < eq.Assignments.Count; i++)
        {
            EntityId entity = eq.Assignments[i].Item;
            for (int u = 0; u < view.UniqueItems.Count; u++)
                if (view.UniqueItems[u].Entity == entity && view.UniqueItems[u].Definition == defId) return true;
        }
        return false;
    }

    private EntityId? EquippedEntityIn(EquipmentSlotId slot)
    {
        if (!store.TryGetEquipment(pack.Owner, out EquipmentState? eq) || eq is null) return null;
        for (int i = 0; i < eq.Assignments.Count; i++)
            if (eq.Assignments[i].Slot == slot) return eq.Assignments[i].Item;
        return null;
    }

    private void ArrangeWeaponsFirst()
    {
        InventoryView view = store.View(pack.Owner);
        int weaponCount = 0;
        for (int i = 0; i < view.UniqueItems.Count; i++)
            if (goods.TryRidersOf(view.UniqueItems[i].Definition, out RidersItemDefinition d) && d.Kind == RidersItemKind.Weapon)
                weaponCount++;

        // Relocate any fungible stack occupying stack.1..stack.<weaponCount> to free trailing slots so weapons occupy 1..N.
        if (weaponCount > 0 && pack.Slots is { } slots)
        {
            List<InventoryStack> blocking = [];
            for (int i = 0; i < view.Stacks.Count; i++)
            {
                int slotIdx = SlotIndex(slots, view.Stacks[i].Id);
                if (slotIdx >= 0 && slotIdx < weaponCount) blocking.Add(view.Stacks[i]);
            }
            if (blocking.Count > 0)
            {
                HashSet<InventoryStackId> occupied = [.. view.Stacks.Select(s => s.Id)];
                using ContainerEdit edit = containers.Edit();
                foreach (InventoryStack stack in blocking)
                {
                    InventoryStackId? target = null;
                    for (int s = weaponCount; s < slots.Count; s++)
                        if (!occupied.Contains(slots[s])) { target = slots[s]; occupied.Add(slots[s]); break; }
                    if (target is null) break;
                    edit.UseStack(pack, stack.Id, stack.Quantity);
                    edit.Inventory.Grant(pack.Owner, goods.Define(stack.Definition), target, stack.Quantity);
                }
                edit.Publish();
            }
        }

        if (packView is not { } holds) return;
        IReadOnlyList<Lot> lots = holds.Lots;
        int weaponSlot = 0;
        int otherSlot = weaponCount;
        int[] saved = new int[lots.Count];
        for (int i = 0; i < lots.Count; i++)
        {
            if (IsWeapon(lots[i])) saved[i] = weaponSlot++;
            else if (lots[i].Unique is EntityId e && containers.IsWorn(pack.Owner, e)) saved[i] = -1;
            else saved[i] = otherSlot++;
        }
        layout.Restore(holds, saved);
    }

    private static int SlotIndex(IReadOnlyList<InventoryStackId> slots, InventoryStackId id)
    {
        for (int i = 0; i < slots.Count; i++)
            if (slots[i] == id) return i;
        return -1;
    }

    private List<(EquipmentSlotId Slot, EntityId Entity, RidersItemDefinition Item)> ReadWornEntries()
    {
        List<(EquipmentSlotId Slot, EntityId Entity, RidersItemDefinition Item)> result = [];
        if (!store.TryGetEquipment(pack.Owner, out EquipmentState? eq) || eq is null) return result;
        InventoryView view = store.View(pack.Owner);
        foreach (EquipmentSlotDefinition def in RidersGoods.SlotDefinitions)
        {
            for (int i = 0; i < eq.Assignments.Count; i++)
            {
                if (eq.Assignments[i].Slot != def.Id) continue;
                EntityId entity = eq.Assignments[i].Item;
                for (int u = 0; u < view.UniqueItems.Count; u++)
                {
                    if (view.UniqueItems[u].Entity == entity)
                    {
                        result.Add((def.Id, entity, goods.RidersOf(view.UniqueItems[u].Definition)));
                        break;
                    }
                }
            }
        }
        return result;
    }

    private void InvalidateCache() => cachedRevision = ulong.MaxValue;

    private void EnsureCache()
    {
        int layoutRev = packView is not null ? layout.GetHashCode() : 0;
        if (cachedRevision == store.Revision && cachedLayoutRevision == layoutRev) return;

        weaponCache.Clear();
        stackCache.Clear();
        wornCache.Clear();

        foreach ((_, _, RidersItemDefinition wornItem) in ReadWornEntries())
            wornCache.Add(wornItem);

        // Preserve pack layout order for weapons when attached so Weapons[i] matches hotbar place order.
        if (packView is { } holds)
        {
            IReadOnlyList<Lot?> places = holds.Places;
            for (int i = 0; i < places.Count; i++)
            {
                if (places[i] is not Lot lot) continue;
                if (lot.Unique is EntityId e && containers.IsWorn(pack.Owner, e)) continue;
                RidersItemDefinition def = goods.RidersOf(lot.Item);
                if (def.Kind == RidersItemKind.Weapon) weaponCache.Add(def);
                else if (def.Kind == RidersItemKind.Consumable) stackCache.Add((def, (int)lot.Count));
                else if (def.Kind == RidersItemKind.Armour) AddSpareStack(def);
            }
        }
        else
        {
            InventoryView view = store.View(pack.Owner);
            for (int i = 0; i < view.UniqueItems.Count; i++)
            {
                UniqueInventoryItem u = view.UniqueItems[i];
                if (containers.IsWorn(pack.Owner, u.Entity)) continue;
                RidersItemDefinition def = goods.RidersOf(u.Definition);
                if (def.Kind == RidersItemKind.Weapon) weaponCache.Add(def);
                else if (def.Kind == RidersItemKind.Armour) AddSpareStack(def);
            }
            for (int i = 0; i < view.Stacks.Count; i++)
            {
                InventoryStack s = view.Stacks[i];
                RidersItemDefinition def = goods.RidersOf(s.Definition);
                if (def.Kind == RidersItemKind.Consumable) stackCache.Add((def, (int)s.Quantity));
            }
        }

        cachedRevision = store.Revision;
        cachedLayoutRevision = layoutRev;
    }

    private void AddSpareStack(RidersItemDefinition armour)
    {
        for (int i = 0; i < stackCache.Count; i++)
        {
            if (stackCache[i].Item == armour)
            {
                stackCache[i] = (armour, stackCache[i].Count + 1);
                return;
            }
        }
        stackCache.Add((armour, 1));
    }
}
