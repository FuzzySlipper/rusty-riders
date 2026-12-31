using System.Numerics;
using System.Text;
using Rusty.Engine;
using Rusty.Engine.Entities;
using Rusty.Engine.Input;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Combat;
using RustyRiders.Game.Content;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Range;
using RustyWorlds.Actors;
using RustyWorlds.Handling;
using RustyWorlds.Hotbars;
using RustyWorlds.Playing;
using RustyWorlds.Presentation;
using RustyWorlds.Pressing;
using RustyWorlds.Time;
using RustyWorlds.Walking;
using RidersItemDefinition = RustyRiders.Game.Items.ItemDefinition;
using WorldsActions = RustyWorlds.Playing.Actions;

namespace RustyRiders.Game.Items;

/// <summary>
/// Per-scene owner of <see cref="RustyWorlds.Handling"/> (<see cref="Things"/>, <see cref="People"/>,
/// <see cref="Contents"/>, <see cref="Wearing"/>, <see cref="Gear"/>, <see cref="Uses"/>, <see cref="Pointing"/>,
/// <see cref="UseKey"/>, <see cref="Search"/>, <see cref="UseActions"/>, <see cref="PackPlaces"/>) and
/// <see cref="RustyWorlds.Hotbars"/> (<see cref="Hotbar"/>, <see cref="Arranging"/>).
/// <para>Bridges Rift Riders' run-persistent <see cref="Inventory"/> (backed by Engine <see cref="Rusty.Engine.Mechanics.InventoryStore"/>)
/// with the active scene's <see cref="LevelRoster"/> without retiring the player's pack on scene transitions.</para>
/// </summary>
internal sealed class WorldHandling : IUseRules, ISightRules, IDisposable
{
    private const int HotbarSlotCount = 9;
    private const float PointingBesideRadians = 0.22f;
    private const float PointingSlipRadians = 0.30f;

    private readonly LevelRoster actors;
    private readonly Inventory inventory;
    private readonly PlayerCombat combat;
    private readonly Pickups pickups;
    private readonly MechanicsDefinition mechanics;
    private readonly PlayTime playTime;
    private readonly Action<LevelScene, RiftPoint> onRiftTravel;
    private readonly Func<RangeButtonDefinition, string> onRangeButton;
    private readonly Action<string> announce;
    private readonly List<Thing> sceneThings = [];
    private readonly List<Use> probeUses = [];
    private readonly List<(string Id, bool EmptyOpenedCache, float DistanceSq)> nearbyCandidates = [];
    private readonly Dictionary<string, string> thingTitles = new(StringComparer.Ordinal);
    private readonly HeldWay way;
    private readonly Things things;
    private readonly People people;
    private readonly Doorways doorways;
    private readonly Contents contents;
    private readonly Wearing wearing;
    private readonly Gear gear;
    private readonly Uses uses;
    private readonly Sight sight;
    private readonly WorldsActions actions;
    private readonly Pointing pointing;
    private readonly Search search;
    private readonly UseKey useKey;
    private readonly UseActions useActions;
    private readonly PackPlaces packPlaces;
    private readonly Hotbar hotbar;
    private readonly Arranging arranging;
    private readonly RidersPackWords packWords;
    private readonly PackPage packPage;
    private readonly HotbarPage hotbarPage;
    private HoldsThings? playerPackPart;
    private PackUses? playerPackUses;
    private Gaze lastGaze;
    private bool disposed;

    internal WorldHandling(
        LevelRoster actors,
        Inventory inventory,
        PlayerCombat combat,
        Pickups pickups,
        MechanicsDefinition mechanics,
        PlayTime playTime,
        Action<LevelScene, RiftPoint> onRiftTravel,
        Func<RangeButtonDefinition, string> onRangeButton,
        Action<string> announce)
    {
        this.actors = actors;
        this.inventory = inventory;
        this.combat = combat;
        this.pickups = pickups;
        this.mechanics = mechanics;
        this.playTime = playTime;
        this.onRiftTravel = onRiftTravel;
        this.onRangeButton = onRangeButton;
        this.announce = announce;

        things = new Things(actors.Store, actors, Console.Error.WriteLine)
        {
            Makes = (kind, actor) => kind == RidersGoods.DroppedPickupKind
                ? pickups.MakeDroppedPickup(actor)
                : throw new InvalidOperationException($"Unknown dropped thing kind '{kind}'."),
        };
        people = new People(actors.Roster, new BodySize(0.4f, 0.35f), actors.NameOf);
        doorways = new Doorways(new ClosedWays(), things, people, actors.Barriers, actors.Place);
        contents = new Contents(things, actors.Ledger, actors.Roster, inventory.Containers, inventory.Goods)
        {
            Drop = new Use(RidersGoods.DropVerb, "Drop"),
            InARow = 5,
            AtLeast = inventory.Slots,
        };
        wearing = new Wearing(contents, inventory.Goods);
        gear = new Gear(wearing, inventory.Goods);

        inventory.Goods.Contents = contents;
        inventory.Goods.Wearing = wearing;
        inventory.Goods.RequestedWeaponId = () => combat.Held.Item.Id;
        inventory.Goods.SelectWeapon = combat.Select;
        inventory.Goods.EquipmentChanged = inventory.SyncEquipmentStats;
        inventory.Goods.ConsumeItem = item =>
        {
            inventory.ApplyConsumableEffect(mechanics, item);
            announce(Template.Fill(pickups.Text.Used, ("item", item.Name)));
            return null;
        };

        uses = new Uses(actors.Ledger, actors.Roster, actors.Barriers, this, things, people) { Play = playTime };

        // Attach the persistent player pack onto this scene's player actor without taking ownership of its container lifetime.
        if (actors.Roster.TryGet(actors.Player, out Actor? playerActor))
        {
            playerPackPart = new HoldsThings(contents, inventory.Pack, actors.Player) { Layout = inventory.Layout };
            playerPackUses = new PackUses(contents, inventory.Goods);
            playerActor.Give(playerPackPart);
            playerActor.Give(playerPackUses);
            inventory.BindPackView(playerPackPart);
        }

        sight = new Sight(this, new WalkGround(actors.Barriers));
        actions = new WorldsActions(sight, _ => { })
        {
            Held = () => playTime.HeldBy is string by && by is not ("inventory" or "hotbar") ? $"The world is held by {by}." : null,
            Time = playTime,
        };

        pointing = new Pointing(uses, actors.Player, new PointingTuning
        {
            Far = MathF.Max(3.5f, pickups.Tuning.Reach + 1f),
            Things = new PointingHelp { Beside = PointingBesideRadians, Slip = PointingSlipRadians },
            People = new PointingHelp { Beside = PointingBesideRadians, Slip = PointingSlipRadians },
        });
        search = new Search(uses, contents, actors.Player, Ask)
        {
            Gear = gear,
            Filters = inventory.Goods.Filters,
            Far = MathF.Max(4f, pickups.Tuning.Reach + 1.5f),
        };
        useKey = new UseKey(uses, pointing, actors.Player, Ask) { Search = search };
        useActions = new UseActions(actions, sight, uses, useKey, actors.Player, search)
        {
            Held = () => playTime.HeldBy is string by && by is not ("inventory" or "hotbar") ? $"The world is held by {by}." : null,
            HeldFromPack = () => playTime.HeldBy is string by && by is not ("inventory" or "hotbar" or "paused") ? $"The world is held by {by}." : null,
        };
        useKey.WouldRefuse = (thing, verb) => useActions.WouldRefuse(thing, verb);

        packPlaces = new PackPlaces(actions, useActions, uses, actors.Player);
        hotbar = new Hotbar(HotbarSlotCount, asked => Ask(asked), actions.WouldRefuse)
        {
            Pack = packPlaces,
            OfThePack = HotbarSlotCount,
            GoesInHand = (_, lot) => lot is Lot one && inventory.IsWeapon(one),
        };
        inventory.BindHotbar(hotbar.AsksFor, hotbar.IsTaken);
        arranging = new Arranging(new ArrangedRow("Hotbar", hotbar))
        {
            Search = search,
            Call = DescribeHotbarEntry,
            Picture = PictureForHotbarEntry,
        };
        way = new HeldWay(HandleDirection);

        packWords = new RidersPackWords(
            inventory,
            mechanics,
            () => combat.Held.Item.Id,
            () => hotbar,
            () => arranging,
            TitleOf);
        packPage = new PackPage(packWords);
        hotbarPage = new HotbarPage();

        pickups.Bind(things, contents, doorways, inventory, actors.Place);
    }

    internal Things Things => things;
    internal Contents Contents => contents;
    internal Wearing Wearing => wearing;
    internal Gear Gear => gear;
    internal Uses Uses => uses;
    internal Pointing Pointing => pointing;
    internal UseKey UseKey => useKey;
    internal Search Search => search;
    internal WorldsActions Actions => actions;
    internal PackPlaces PackPlaces => packPlaces;
    internal Hotbar Hotbar => hotbar;
    internal Arranging Arranging => arranging;
    internal PackPage PackPage => packPage;
    internal HotbarPage HotbarPage => hotbarPage;

    internal bool PackOpen => search.IsOpen;
    internal bool HotbarOpen => arranging.IsOpen;
    internal bool AnyScreenOpen => search.IsOpen || arranging.IsOpen;
    internal bool IsUsing => uses.Busy(actors.Player);
    internal string UnderwayLabel => uses.TryGetUnderway(actors.Player, out Underway at) ? at.Named.Words : "";
    internal float UnderwayProgress => uses.TryGetUnderway(actors.Player, out Underway at) && at.Takes > 0f
        ? Math.Clamp(at.Into / at.Takes, 0f, 1f)
        : 0f;
    internal string LastSaid { get; private set; } = "";

    // ISightRules
    string ISightRules.Self => LevelRoster.PlayerName;

    void ISightRules.About(List<Thing> thingsList)
    {
        thingsList.Clear();
        thingsList.AddRange(sceneThings);
        pickups.ListThings(thingsList);
    }

    // IUseRules
    float IUseRules.Reach(ActorId who, Actor actor) => pickups.Tuning.Reach;
    bool IUseRules.IsBusy(ActorId who) => who == actors.Player && combat.Busy;

    void IUseRules.Told(in Used used)
    {
        if (used.Who != actors.Player) return;
        search.Told(used);

        IReadOnlyList<(RidersItemDefinition Item, int Count)> absorbed = inventory.AbsorbInstantItems();
        if (absorbed.Count > 0)
            announce(Template.Fill(pickups.Text.Took, ("item", string.Join(", ", absorbed.Select(a => Pickups.Named(a.Item, a.Count))))));

        if (used.How == UsedHow.Done)
        {
            if (used.Verb.Name == Pickups.TakeWholeVerb.Name && used.Hands is { Went.Count: > 0 } handed)
            {
                string summary = string.Join(", ", handed.Went.Select(h =>
                    Pickups.Named(inventory.Goods.RidersOf(h.Item), (int)h.Count)));
                if (summary.Length > 0 && absorbed.Count == 0)
                    announce(Template.Fill(pickups.Text.Took, ("item", summary)));
            }
            if (used.Hands is { Stayed: > 0 } stay)
                LastSaid = $"{stay.Stayed} stayed where they were. {stay.WhyStayed}";
            else
                LastSaid = "";
        }
        else if (used.How is UsedHow.Failed or UsedHow.BrokeOff && !string.IsNullOrEmpty(used.Why))
        {
            LastSaid = used.Why;
        }
        inventory.SyncEquipmentStats();
        combat.SyncWithInventory();
        pickups.SyncFromThings();
    }

    void IUseRules.Warn(string what) => Console.Error.WriteLine($"Handling: {what}");

    /// <summary>Registers a level's rifts as interactive <see cref="Things"/>.</summary>
    internal void RegisterLevelRifts(LevelScene level, Func<RiftPoint, string> describeRift)
    {
        BodySize riftBody = new(1.2f, 2.6f);
        Shape riftShape = new(new Extent(new(-riftBody.Radius, 0f, -riftBody.Radius), new(riftBody.Radius, riftBody.Height, riftBody.Radius)))
        {
            Reach = 3.0f,
        };
        foreach (RiftPoint rift in level.Points.Rifts)
        {
            string id = rift.Destination is { } dest ? $"rift-{rift.Index}-{dest.Tileset}" : $"rift-{rift.Index}-return";
            RiftPoint captured = rift;
            thingTitles[id] = describeRift(captured);
            sceneThings.Add(new Thing(id, ThingKind.Place, rift.Feet, riftBody) { Name = id });
            things.Add(id, new Spot(actors.Place, rift.Feet, 0f), riftShape, actor =>
            {
                actor.Give(new Called(id, Kind: ThingKind.Place));
                actor.Give(new RiftThingPart(level, captured, () => describeRift(captured), onRiftTravel));
            });
        }
    }

    /// <summary>Registers a combat range's console buttons as interactive <see cref="Things"/>.</summary>
    internal void RegisterRangeButtons(RangeScene range)
    {
        BodySize pedestal = new(0.35f, 1.25f);
        Shape buttonShape = new(new Extent(new(-0.35f, 0f, -0.35f), new(0.35f, 1.3f, 0.35f)))
        {
            Reach = range.Definition.ButtonReach,
        };
        foreach ((RangeButtonDefinition def, Vector3 pos) in range.Buttons)
        {
            thingTitles[def.Id] = def.Prompt;
            sceneThings.Add(new Thing(def.Id, ThingKind.Something, pos, pedestal) { Name = def.Id });
            RangeButtonDefinition captured = def;
            things.Add(def.Id, new Spot(actors.Place, pos, 0f), buttonShape, actor =>
            {
                actor.Give(new Called(captured.Id));
                actor.Give(new RangeButtonPart(captured, () =>
                {
                    range.PressButtonVisual(captured.Id);
                    onRangeButton(captured);
                }));
            });
        }
    }

    /// <summary>Updates crosshair pointing against registered <see cref="Things"/>.</summary>
    internal void Look(in Gaze gaze)
    {
        if (disposed) return;
        lastGaze = gaze;
        pointing.Look(gaze);
    }

    /// <summary>Advances active uses, container lids, cleanups, and open screen state on admitted world seconds.</summary>
    internal void StepWorld(float seconds)
    {
        if (disposed) return;
        doorways.Step(seconds);
        uses.Step(seconds);
        contents.Step();
        pickups.SyncFromThings();
    }

    /// <summary>Updates open screens and directional repeat on host seconds (works while world is held).</summary>
    internal void UpdateScreens(float hostSeconds, Vector2 stick)
    {
        if (disposed) return;
        if (AnyScreenOpen)
        {
            way.Push(stick, true);
            way.Step(hostSeconds);
        }
        else
        {
            way.Stop();
        }
        if (search.Update() is Refusal searchRefusal) LastSaid = searchRefusal.Why;
        if (arranging.Update() is Refusal arrRefusal) LastSaid = arrRefusal.Why;
    }

    /// <summary>Opens or closes the player's pack screen.</summary>
    internal void TogglePack()
    {
        if (search.IsOpen)
        {
            arranging.Close();
            search.Close();
            LastSaid = "";
        }
        else
        {
            arranging.Close();
            LastSaid = search.ShowPack()?.Why ?? "";
        }
    }

    /// <summary>Opens or closes hotbar arrangement directly (works from play or pack even when all pack slots are full).</summary>
    internal void ToggleHotbarArrange()
    {
        if (arranging.IsOpen)
        {
            arranging.Close();
            LastSaid = "";
        }
        else
        {
            arranging.Open();
            LastSaid = "";
        }
    }

    /// <summary>Carries the chosen or carried pack item onto the hotbar tray, or opens hotbar arrangement if on an empty place.</summary>
    internal void SendSelectedToHotbar()
    {
        if (arranging.IsOpen)
        {
            arranging.Close();
            LastSaid = "";
        }
        else if (search.IsOpen && search.OnOwn && (search.Carried is not null || search.Line is not null))
        {
            LastSaid = arranging.Take()?.Why ?? "";
        }
        else
        {
            arranging.Open();
            LastSaid = "";
        }
    }

    /// <summary>Closes pack and hotbar arrangement screens cleanly.</summary>
    internal void CloseScreens()
    {
        arranging.Close();
        search.Close();
        useKey.Close();
        way.Stop();
        LastSaid = "";
    }

    /// <summary>Whether there is a pointed-at usable thing or nearby eligible cache/pickup ready for the Use control.</summary>
    internal bool CanUseInWorld(Vector3 feet) => ResolveWorldUse(feet) is not null;

    /// <summary>Crosshair prompt for whatever the E / Use control would activate now.</summary>
    internal string Prompt(Vector3 feet) =>
        AnyScreenOpen ? "" : ResolveWorldUse(feet)?.Offered.Words ?? "";

    /// <summary>Executes the single E / Use control on the exact target and offered use resolved by <see cref="ResolveWorldUse"/>.</summary>
    internal Refusal? UseInWorld(Vector3 feet)
    {
        if (ResolveWorldUse(feet) is not { } target)
            return new Refusal(RefusalKind.TooFar, "Nothing in reach to use.");
        Refusal? refusal;
        if (target.FromPointing)
        {
            refusal = useKey.Update(true, 0f);
            useKey.Update(false, 0f);
        }
        else
        {
            refusal = uses.Begin(actors.Player, target.ThingId, target.Offered.Verb.Name);
        }
        if (refusal is not null) LastSaid = refusal.Why;
        return refusal;
    }

    /// <summary>
    /// Resolves the single target and offered <see cref="Use"/> through Handling for prompt, eligibility and activation:
    /// crosshair <see cref="Pointing"/> first, then nearest reachable underfoot/nearby thing offered by <see cref="Uses"/>.
    /// </summary>
    private (string ThingId, Use Offered, bool FromPointing)? ResolveWorldUse(Vector3 feet)
    {
        if (pointing.At is Usable at && pointing.Offered.Count > 0 && pointing.InHand == InHand.Yes)
            return (at.Id, pointing.Offered[0], true);

        pickups.CollectNearbyCandidates(feet, nearbyCandidates);
        for (int i = 0; i < nearbyCandidates.Count; i++)
        {
            (string id, bool emptyOpenedCache, _) = nearbyCandidates[i];
            if (emptyOpenedCache) continue;
            if (!things.TryGet(id, out Usable usable) || uses.Reaches(actors.Player, usable) != InHand.Yes) continue;
            probeUses.Clear();
            uses.Of(actors.Player, usable, probeUses);
            for (int u = 0; u < probeUses.Count; u++)
                if (probeUses[u].WhyNot is null)
                    return (id, probeUses[u], false);
        }
        return null;
    }

    /// <summary>Activates a 1-based hotbar slot through <see cref="Hotbar.Press"/> and <see cref="Playing.Actions"/>.</summary>
    internal Refusal? PressHotbar(int slot)
    {
        if (slot < 1 || slot > hotbar.Count) return new Refusal(RefusalKind.AgainstTheRules, "No hotbar slot.");
        Refusal? refusal = hotbar.Press(slot);
        if (refusal is null && hotbar.InHand is { Lot: Lot heldLot } && inventory.IsWeapon(heldLot))
            combat.Select(inventory.Goods.RidersOf(heldLot.Item).Id);
        if (refusal is not null) LastSaid = refusal.Why;
        return refusal;
    }

    /// <summary>Handles DOM pointer/drag intents for <see cref="PackPage"/> and <see cref="HotbarPage"/>.</summary>
    internal bool HandleUiIntents(ReadOnlySpan<ProductInputEvent> inputs)
    {
        bool changed = false;
        foreach (ProductInputEvent input in inputs)
        {
            if (packPage.Do(search, input, out Refusal? packRefusal))
            {
                LastSaid = packRefusal?.Why ?? search.Stayed ?? "";
                changed = true;
            }
            else if (hotbarPage.Do(arranging, input, out Refusal? hotbarRefusal))
            {
                LastSaid = hotbarRefusal?.Why ?? "";
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>Handles keyboard and controller screen-navigation actions while <see cref="Search"/> or <see cref="Arranging"/> is open.</summary>
    internal bool HandleScreenAction(ActionEvent happened)
    {
        if (!AnyScreenOpen) return false;
        bool down = happened.Edge == ActionEdge.Pressed;
        (int Right, int Down)? dir = Input.RidersControls.ScreenDirection(happened.Action);
        if (dir is (int right, int below))
        {
            if (down) way.Press(right, below);
            else way.Release(right, below);
            return true;
        }
        if (!down) return false;

        if (arranging.IsOpen)
        {
            if (happened.Action == Input.RidersControls.ScreenConfirm || happened.Action == Input.RidersControls.ScreenPick)
                LastSaid = arranging.PickUp()?.Why ?? "";
            else if (happened.Action == Input.RidersControls.ScreenSort)
                LastSaid = arranging.Empty()?.Why ?? "";
            else if (happened.Action == Input.RidersControls.ScreenArrangeHotbar)
                ToggleHotbarArrange();
            else if (happened.Action == Input.RidersControls.ScreenBack)
                arranging.Back();
            else
                return false;
            return true;
        }

        if (happened.Action == Input.RidersControls.ScreenConfirm)
            LastSaid = search.Do()?.Why ?? search.Stayed ?? "";
        else if (happened.Action == Input.RidersControls.ScreenPick)
            LastSaid = search.PickUp()?.Why ?? "";
        else if (happened.Action == Input.RidersControls.ScreenPickHalf)
            LastSaid = search.PickUp(half: true)?.Why ?? "";
        else if (happened.Action == Input.RidersControls.ScreenOtherSide)
            search.Turn();
        else if (happened.Action == Input.RidersControls.ScreenAnotherUse)
            search.Another();
        else if (happened.Action == Input.RidersControls.ScreenFewer)
            search.More(-1);
        else if (happened.Action == Input.RidersControls.ScreenMore)
            search.More(1);
        else if (happened.Action == Input.RidersControls.ScreenSort)
            LastSaid = search.Sort()?.Why ?? "";
        else if (happened.Action == Input.RidersControls.ScreenFilter)
            search.NextFilter();
        else if (happened.Action == Input.RidersControls.ScreenArrangeHotbar)
            SendSelectedToHotbar();
        else if (happened.Action == Input.RidersControls.ScreenBack)
            search.Back();
        else
            return false;
        return true;
    }

    /// <summary>Builds the compact HUD hotbar readout from <see cref="Hotbar.Look"/>.</summary>
    internal uint WriteHudHotbar(UiValueBuilder values)
    {
        uint[] entries = new uint[hotbar.Count];
        string? heldWeaponId = combat.Held.Item.Id;
        for (int i = 0; i < hotbar.Count; i++)
        {
            HotbarPlace place = hotbar.Look(i + 1);
            if (place.Lot is Lot lot && inventory.Goods.TryRidersOf(lot.Item, out RidersItemDefinition def))
            {
                bool active = def.Kind == ItemKind.Weapon && string.Equals(def.Id, heldWeaponId, StringComparison.Ordinal);
                entries[i] = values.Object(
                    ("slot", values.Number(i + 1)),
                    ("name", values.String(def.Name)),
                    ("icon", values.String(def.Icon)),
                    ("count", values.Number(lot.Unique is null ? lot.Count : 0)),
                    ("active", values.Boolean(active || place.Chosen)),
                    ("kind", values.String(def.Kind.ToString().ToLowerInvariant())));
            }
            else
            {
                entries[i] = values.Object(
                    ("slot", values.Number(i + 1)),
                    ("name", values.String(place.Asks?.ToString() ?? "")),
                    ("icon", values.String("")),
                    ("count", values.Number(0)),
                    ("active", values.Boolean(place.Chosen)),
                    ("kind", values.String("")));
            }
        }
        return values.Array(entries);
    }

    internal uint WritePackPage(UiValueBuilder values) =>
        packPage.Write(values, search, arranging.IsOpen ? "" : (LastSaid.Length > 0 ? LastSaid : search.Stayed ?? ""), PackKeysHelp());

    internal uint WriteHotbarPage(UiValueBuilder values) =>
        hotbarPage.Write(values, arranging, search.IsOpen, (_, place) => $"{place}", arranging.IsOpen ? LastSaid : "", HotbarKeysHelp());

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CloseScreens();
        inventory.BindPackView(null);
        inventory.BindHotbar(null, null);
        inventory.Goods.Contents = null;
        inventory.Goods.Wearing = null;
        inventory.Goods.RequestedWeaponId = null;
        inventory.Goods.SelectWeapon = null;
        inventory.Goods.ConsumeItem = null;
        inventory.Goods.EquipmentChanged = null;
        pickups.Bind(null, null, null, null, "");

        // Detach scene parts from the player actor without retiring the persistent player container.
        if (!actors.Disposed && actors.Roster.TryGet(actors.Player, out Actor? playerActor))
        {
            if (playerPackPart is not null) playerActor.Take<HoldsThings>();
            if (playerPackUses is not null) playerActor.Take<PackUses>();
        }
        // Leave scene things so their per-scene containers (caches & pickups) retire cleanly from InventoryStore.
        things.LeaveAll(actors.Place);
        sceneThings.Clear();
        thingTitles.Clear();
    }

    private Refusal? Ask(Asked asked)
    {
        sight.Look(lastGaze, actors.Roster.Now);
        Refusal? refusal = actions.Ask(asked);
        if (refusal is not null) LastSaid = refusal.Why;
        return refusal;
    }

    private void HandleDirection(int right, int down, bool goesOn)
    {
        if (arranging.IsOpen) arranging.Go(right, down, goesOn);
        else if (search.IsOpen) search.Go(right, down, goesOn);
    }

    private string? TitleOf(string thingId) =>
        thingTitles.TryGetValue(thingId, out string? title) ? title : pickups.TitleOf(thingId);

    private string DescribeHotbarEntry(Asked? asked, Lot? lot) =>
        lot is Lot one && inventory.Goods.TryRidersOf(one.Item, out RidersItemDefinition def)
            ? def.Name
            : asked?.ToString() ?? "";

    private string? PictureForHotbarEntry(Asked? asked, Lot? lot) =>
        lot is Lot one && inventory.Goods.TryRidersOf(one.Item, out RidersItemDefinition def)
            ? RidersPackWords.PictureOf(def)
            : null;

    private string PackKeysHelp()
    {
        if (!search.IsOpen) return "";
        StringBuilder sb = new("Arrows/D-pad/Stick: move · Enter/A: do · Space/X: pick up · Tab/LB: switch side · R/RT: sort · F/L3: filter · E/LT: send to hotbar · U/R3: arrange hotbar · Esc/B: back");
        return sb.ToString();
    }

    private static string HotbarKeysHelp() =>
        "Arrows/D-pad/Stick: move · Enter/Space/A/X: pick up or place · R/RT: clear slot · U/R3/Esc/B: back";

    private sealed class RangeButtonPart(RangeButtonDefinition definition, Action press) : IOffersUses
    {
        private static readonly Verb PressVerb = new("press", "Press a combat range console button.");
        public IReadOnlyList<Verb> Verbs { get; } = [PressVerb];

        public void Offer(in Asking asking, List<Use> uses) =>
            uses.Add(new Use(PressVerb, definition.Prompt));

        public string? Do(in Asking asking, Verb verb)
        {
            press();
            return null;
        }
    }

    private sealed class RiftThingPart(LevelScene level, RiftPoint rift, Func<string> words, Action<LevelScene, RiftPoint> travel) : IOffersUses
    {
        private static readonly Verb TravelVerb = new("travel", "Step through a rift.");
        public IReadOnlyList<Verb> Verbs { get; } = [TravelVerb];

        public void Offer(in Asking asking, List<Use> uses) =>
            uses.Add(new Use(TravelVerb, words()));

        public string? Do(in Asking asking, Verb verb)
        {
            travel(level, rift);
            return null;
        }
    }
}
