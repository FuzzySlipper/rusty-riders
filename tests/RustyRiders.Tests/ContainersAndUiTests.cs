using System.Numerics;
using System.Text;
using Rusty.Engine;
using Rusty.Engine.Input;
using Rusty.Engine.Mechanics;
using RustyRiders.Game;
using RustyRiders.Game.Items;
using RustyRiders.Game.Levels;
using RustyRiders.Game.Mechanics;
using RustyRiders.Game.Range;
using RustyRiders.Game.Ui;
using RustyWorlds.Containers;
using RustyWorlds.Handling;
using RustyWorlds.Presentation;
using Xunit;

namespace RustyRiders.Tests;

/// <summary>
/// Verifies Rift Riders' migration onto <see cref="RustyWorlds.Containers"/>, <see cref="RustyWorlds.Handling"/>,
/// <see cref="RustyWorlds.Hotbars"/>, <see cref="RustyWorlds.Loading"/>, and <see cref="RustyWorlds.Presentation"/>:
/// slot limits, <see cref="Container.WearsApart"/> armour stat sources, atomic cache-to-pack transfers, walk-over
/// ammo/supplies, <see cref="Pointing"/> + <see cref="UseKey"/> across range buttons/caches/pickups, retirement of
/// <c>riders.inventory.v1</c>, <see cref="PackPage"/>/<see cref="HotbarPage"/>/<see cref="LoadingPage"/> projections
/// and intents, and clean starter-kit <see cref="Inventory.Reset"/> on run defeat.
/// </summary>
public sealed class ContainersAndUiTests
{
    [Fact]
    public void Container_slot_limits_duplicate_weapon_rejection_and_worn_armour_apart()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            Inventory inventory = product.Play.Inventory;
            ItemCatalog items = product.Play.Items;
            ActorStats stats = product.Play.Vitals.Stats;

            // Starter kit: 2 weapons + 1 medkit = 3 of 10 slots, nothing worn.
            Assert.Equal(10, inventory.Slots);
            Assert.Equal(3, inventory.SlotsUsed);
            Assert.Empty(inventory.Worn);

            // Duplicate weapon is refused and consumes no slot.
            Assert.False(inventory.Take(items.Item("laser-flintlock")!, 1));
            Assert.Equal(3, inventory.SlotsUsed);

            // Wearing armour places items in Engine Equipment slots (WearsApart = true -> 0 pack slots) and updates ActorStats.
            double baseGrit = stats.Stat("grit").Value;
            double basePhys = stats.Resistance("physical");
            double baseBurn = stats.Resistance("burn");
            double baseFocus = stats.Stat("focus").Value;

            Assert.True(inventory.Take(items.Item("plated-coat")!, 1));
            Assert.True(inventory.Take(items.Item("ember-charm")!, 1));
            Assert.True(inventory.Take(items.Item("focus-ring")!, 1));
            Assert.Equal(3, inventory.Worn.Count);
            Assert.Equal(3, inventory.SlotsUsed); // worn armour takes zero pack slots
            Assert.Equal(baseGrit + 3d, stats.Stat("grit").Value, precision: 3);
            Assert.Equal(basePhys + 0.15d, stats.Resistance("physical"), precision: 3);
            Assert.Equal(baseBurn + 0.30d, stats.Resistance("burn"), precision: 3);
            Assert.Equal(baseFocus + 4d, stats.Stat("focus").Value, precision: 3);

            // Fill remaining 7 pack slots to reach the exact 10-slot cap.
            Assert.True(inventory.Take(items.Item("maul")!, 1));          // 4
            Assert.True(inventory.Take(items.Item("coach-gun")!, 1));     // 5
            Assert.True(inventory.Take(items.Item("ember-wand")!, 1));    // 6
            Assert.True(inventory.Take(items.Item("frost-sigil")!, 1));   // 7
            Assert.True(inventory.Take(items.Item("regen-tonic")!, 1));   // 8
            Assert.True(inventory.Take(items.Item("shield-cell")!, 1));   // 9
            Assert.True(inventory.Take(items.Item("insulated-boots")!, 1)); // 10 (both accessory slots full -> spare in pack)
            Assert.Equal(10, inventory.SlotsUsed);

            // 11th distinct item is refused at cap; taking off worn armour is also refused while pack is full.
            Assert.False(inventory.Take(items.Item("plated-coat")!, 1));
            Assert.False(inventory.TakeOff(0));
            Assert.Equal(10, inventory.SlotsUsed);

            // Stackable consumable already in pack still stacks onto its existing slot.
            Assert.True(inventory.Take(items.Item("medkit")!, 2));
            Assert.Equal(10, inventory.SlotsUsed);
            Assert.Equal(3, inventory.Ready!.Value.Count);

            // Freeing one slot (consuming regen-tonic) allows taking off worn plated-coat and drops its stat bonuses.
            int tonicIndex = inventory.Stacks.ToList().FindIndex(s => s.Item.Id == "regen-tonic");
            Assert.NotNull(inventory.UseAt(product.Play.Mechanics, tonicIndex));
            Assert.Equal(9, inventory.SlotsUsed);
            Assert.True(inventory.TakeOff(0)); // removes plated-coat into the freed slot
            Assert.Equal(10, inventory.SlotsUsed);
            Assert.Equal(2, inventory.Worn.Count);
            Assert.Equal(baseGrit, stats.Stat("grit").Value, precision: 3);
            Assert.Equal(basePhys, stats.Resistance("physical"), precision: 3);
        });
    }

    [Fact]
    public void Atomic_cache_to_pack_transfer_moves_what_fits_and_leaves_remainder_in_cache()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            LevelScene level = product.Scenes.Level!;
            Inventory inventory = product.Play.Inventory;
            ItemCatalog items = product.Play.Items;
            WorldHandling handling = product.Play.Handling!;

            // Fill player pack to 9 of 10 slots (exactly 1 free slot left).
            Assert.True(inventory.Take(items.Item("maul")!, 1));          // 4
            Assert.True(inventory.Take(items.Item("coach-gun")!, 1));     // 5
            Assert.True(inventory.Take(items.Item("ember-wand")!, 1));    // 6
            Assert.True(inventory.Take(items.Item("frost-sigil")!, 1));   // 7
            Assert.True(inventory.Take(items.Item("regen-tonic")!, 1));   // 8
            Assert.True(inventory.Take(items.Item("shield-cell")!, 1));   // 9
            Assert.Equal(9, inventory.SlotsUsed);

            // Stand beside cache-0 and press E: first open charges the authored OpenSeconds (0.6 s) of admitted
            // gameplay time before opening two-sided Search, after which PlayTime.Screen("inventory") holds the world.
            Assert.NotEmpty(level.Points.Caches);
            Vector3 cacheAt = level.Points.Caches[0];
            product.Walker.Place(cacheAt + new Vector3(0f, 0f, 1.0f), yawDegrees: 0f, onFloor: true);
            double worldBeforeOpen = product.WorldSeconds;
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyE), RidersHost.KeyUp(KeyboardControl.KeyE)]);

            Assert.True(handling.IsUsing, "Expected fresh supply cache to charge authored OpenSeconds via Uses.");
            Assert.False(handling.PackOpen);
            Assert.Equal(1d, driver.GameplayRate);

            for (int i = 0; i < 60 && handling.IsUsing; i++) driver.Tick();
            double openDuration = product.WorldSeconds - worldBeforeOpen;
            Assert.InRange(openDuration, product.Play.Pickups.Tuning.OpenSeconds - 0.03, product.Play.Pickups.Tuning.OpenSeconds + 0.05);
            Assert.True(handling.PackOpen);
            Assert.Equal("cache-0", handling.Search.Showing);
            Assert.Equal(ActiveScreen.Inventory, product.OpenScreen);
            Assert.Equal("inventory", product.PlayTime.HeldBy);
            Assert.Equal(0d, driver.GameplayRate);

            // Closing and re-opening the same already-opened cache charges 0 extra world time (paid once on first open).
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Escape), RidersHost.KeyUp(KeyboardControl.Escape)]);
            Assert.False(handling.PackOpen);
            double worldBeforeReopen = product.WorldSeconds;
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyE), RidersHost.KeyUp(KeyboardControl.KeyE)]);
            Assert.False(handling.IsUsing);
            Assert.True(handling.PackOpen);
            Assert.Equal("cache-0", handling.Search.Showing);
            Assert.Equal(worldBeforeReopen, product.WorldSeconds);
            Assert.Equal(0d, driver.GameplayRate);

            // Put deterministic contents into cache-0 (two unique spare armour pieces that each need 1 pack slot).
            Assert.True(handling.Contents.TryGet("cache-0", out HoldsThings? cacheHolds));
            Container cacheContainer = cacheHolds!.Container;
            using (ContainerEdit edit = inventory.Containers.Edit())
            {
                EmptyContainer(inventory.Store, edit, cacheContainer);
                inventory.AddToContainer(edit, cacheContainer, items.Item("plated-coat")!, 1);
                inventory.AddToContainer(edit, cacheContainer, items.Item("ember-charm")!, 1);
                Assert.True(edit.Publish());
            }
            handling.Search.Update();
            Assert.Equal(2, handling.Search.Inside.Count);

            // Execute "Take everything" via Search / Playing.Actions: exactly 1 fits into the 1 free pack slot,
            // and the other stays atomically in cache-0 with zero items lost or duplicated.
            handling.Search.Choose(ofOwn: false, 0);
            int takeAllIndex = -1;
            for (int i = 0; i < handling.Search.Offered.Count; i++)
                if (handling.Search.Offered[i].Words == handling.Contents.TakeAll) { takeAllIndex = i; break; }
            Assert.True(takeAllIndex >= 0, "Expected 'Take everything' to be offered on the open cache.");
            Assert.Null(handling.Search.Do(takeAllIndex));

            Assert.Equal(10, inventory.SlotsUsed);
            Assert.Single(cacheHolds.Lots);
            Assert.NotNull(handling.Search.Stayed);

            // Also verify ammo & supply placed in the cache absorb cleanly into track and Haul when taken (once 1 slot frees).
            int shieldIndex = inventory.Stacks.ToList().FindIndex(s => s.Item.Id == "shield-cell");
            Assert.NotNull(inventory.UseAt(product.Play.Mechanics, shieldIndex));
            Assert.Equal(9, inventory.SlotsUsed);

            using (ContainerEdit edit = inventory.Containers.Edit())
            {
                EmptyContainer(inventory.Store, edit, cacheContainer);
                inventory.AddToContainer(edit, cacheContainer, items.Item("rift-shard")!, 2);
                Assert.True(edit.Publish());
            }
            handling.Search.Update();
            int haulBefore = inventory.Haul;
            handling.Search.Choose(ofOwn: false, 0);
            Assert.Null(handling.Search.Do(0)); // Take rift-shard x2 -> absorbs immediately into Haul (+10)
            Assert.Equal(haulBefore + 10, inventory.Haul);
            Assert.Equal(9, inventory.SlotsUsed); // absorbed supplies do not occupy a pack slot
            Assert.Empty(cacheHolds.Lots);
        });
    }

    private static void EmptyContainer(InventoryStore store, ContainerEdit edit, Container container)
    {
        InventoryView view = store.View(container.Owner);
        foreach (InventoryStack stack in view.Stacks)
            Assert.True(edit.UseStack(container, stack.Id, stack.Quantity));
        foreach (UniqueInventoryItem item in view.UniqueItems)
            Assert.True(edit.UseUnique(container, item.Entity));
    }

    [Fact]
    public void Wearing_and_swapping_armour_via_PackPage_updates_ActorStats_and_retires_legacy_inventory_intent()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            Inventory inventory = product.Play.Inventory;
            ItemCatalog items = product.Play.Items;
            ActorStats stats = product.Play.Vitals.Stats;
            WorldHandling handling = product.Play.Handling!;

            // Equip ember-charm + focus-ring into Accessory 1 & 2, and keep insulated-boots as spare in pack.
            Assert.True(inventory.Take(items.Item("ember-charm")!, 1));
            Assert.True(inventory.Take(items.Item("focus-ring")!, 1));
            Assert.True(inventory.Take(items.Item("insulated-boots")!, 1));
            double baseLightning = stats.Resistance("lightning");
            double baseBurn = stats.Resistance("burn");

            // Legacy riders.inventory.v1 payload is retired and changes nothing.
            ProductInputEvent retiredIntent = new()
            {
                Kind = InputEventKind.DirectProductPayload,
                ValueKind = InputValueKind.ProductPayload,
                Intent = Encoding.UTF8.GetBytes("riders.inventory"),
                PayloadContract = Encoding.UTF8.GetBytes("riders.inventory.v1"),
                PayloadData = Encoding.UTF8.GetBytes("{\"action\":\"hold\",\"index\":1}"),
            };
            driver.Tick(input: retiredIntent);
            Assert.Equal("laser-flintlock", product.Play.Combat.Held.Item.Id);

            // Open PackPage via KeyI and wear insulated-boots via worlds.pack.v1 intent (swapping Accessory 1).
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyI), RidersHost.KeyUp(KeyboardControl.KeyI)]);
            Assert.True(handling.PackOpen);

            int bootsPlace = -1;
            string bootsKey = "";
            for (int i = 0; i < handling.Search.Mine.Places.Count; i++)
            {
                if (handling.Search.Mine.Places[i] is SearchLine line && line.Lot.Item.Value == "insulated-boots")
                {
                    bootsPlace = i;
                    bootsKey = line.Lot.Key;
                    break;
                }
            }
            Assert.True(bootsPlace >= 0, "Expected spare insulated-boots in pack places.");

            driver.Tick(input: RidersHost.PackIntent($"{{\"act\":\"use\",\"own\":true,\"place\":{bootsPlace},\"key\":\"{bootsKey}\",\"verb\":\"wear\",\"words\":\"Wear\"}}"));
            Assert.Equal(baseLightning + 0.30d, stats.Resistance("lightning"), precision: 3);
            Assert.Equal(baseBurn - 0.30d, stats.Resistance("burn"), precision: 3);
            Assert.Contains(inventory.Worn, w => w.Id == "insulated-boots");

            // Take off insulated-boots via PackPage worn-slot intent and verify lightning resistance returns to base.
            WornPlace wornBoots = handling.Search.Mine.Worn.Single(w => w.Line?.Lot.Item.Value == "insulated-boots");
            driver.Tick(input: RidersHost.PackIntent($"{{\"act\":\"use\",\"worn\":\"{wornBoots.Place.Id.Value}\",\"key\":\"{wornBoots.Line!.Value.Lot.Key}\",\"verb\":\"take-off\",\"words\":\"Take off\"}}"));
            Assert.Equal(baseLightning, stats.Resistance("lightning"), precision: 3);
            Assert.DoesNotContain(inventory.Worn, w => w.Id == "insulated-boots");
        });
    }

    [Fact]
    public void Walk_over_ammo_and_supplies_and_Pointing_UseKey_for_range_buttons_and_hotbar()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            Inventory inventory = product.Play.Inventory;
            ItemCatalog items = product.Play.Items;
            ActorStats stats = product.Play.Vitals.Stats;

            // 1. Walk-over ammo and supply drops absorb automatically on settle.
            stats.Track("tech-ammo").Spend(12);
            int ammoBefore = stats.Track("tech-ammo").ValueInt;
            int haulBefore = inventory.Haul;
            product.Play.Pickups.Place(items.Item("tech-cell")!, 1, product.Walker.Feet);
            product.Play.Pickups.Place(items.Item("rift-shard")!, 1, product.Walker.Feet);
            driver.Tick(0);
            Assert.Equal(ammoBefore + 12, stats.Track("tech-ammo").ValueInt);
            Assert.Equal(haulBefore + 5, inventory.Haul);

            // 2. Hotbar slot 3 holds the starting medkit and pressing Digit3 consumes it through Playing.Actions.
            stats.TakeDamage(new DamagePacket(40, "physical"), ActorStats.HealthTrack, "test");
            double hurtHealth = stats.Health.Current;
            Assert.NotNull(inventory.Ready);
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Digit3), RidersHost.KeyUp(KeyboardControl.Digit3)]);
            Assert.Null(inventory.Ready);
            Assert.True(stats.Health.Current > hurtHealth);
            Assert.True(product.Play.Using);
            for (int i = 0; i < 60 && product.Play.Using; i++) driver.Tick();
            Assert.False(product.Play.Using);

            // 3. HotbarPage (worlds.hotbar.v1) opens Arranging and closes cleanly on back.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyU), RidersHost.KeyUp(KeyboardControl.KeyU)]);
            Assert.True(product.Play.Handling!.HotbarOpen);
            Assert.Equal(ActiveScreen.Hotbar, product.OpenScreen);
            Assert.Equal("hotbar", product.PlayTime.HeldBy);
            driver.Tick(input: RidersHost.HotbarIntent("{\"act\":\"back\"}"));
            Assert.False(product.Play.Handling.HotbarOpen);
            Assert.Equal(ActiveScreen.None, product.OpenScreen);

            // 4. Combat Range console buttons register in Things and work through Pointing + UseKey (KeyE).
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyK), RidersHost.KeyUp(KeyboardControl.KeyK)]);
            Assert.True(product.Scenes.ShowingRange);
            RangeScene range = product.Scenes.Range!;
            (RangeButtonDefinition armoryDef, Vector3 armoryPos) = range.Buttons.First(b => b.Definition.Action == RangeButtonAction.Armory);

            // Stand 1.2 m south of the Armory pedestal looking directly at its cap.
            product.Walker.Place(armoryPos + new Vector3(0f, 0f, 1.2f), yawDegrees: 0f, pitchDegrees: -20f, onFloor: true);
            product.Play.Look();
            Assert.NotNull(product.Play.Handling!.Pointing.At);
            Assert.Equal(armoryDef.Id, product.Play.Handling.Pointing.At!.Value.Id);
            Assert.Equal(armoryDef.Prompt, product.Play.Prompt(product.Walker.Feet, product.Walker.EyePosition, product.Walker.Forward));

            stats.TakeDamage(new DamagePacket(30, "physical"), ActorStats.HealthTrack, "test");
            double hurtInRange = stats.Health.Current;
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyE), RidersHost.KeyUp(KeyboardControl.KeyE)]);
            Assert.True(stats.Health.Current > hurtInRange, "Expected E on pointed Armory console button to refill health.");
        });
    }

    [Fact]
    public void LoadingScreen_drives_background_build_and_Reset_restores_starter_kit_on_defeat()
    {
        using RidersHost.Session host = RidersHost.Create();
        (RustyRidersProduct product, RidersHost.Driver driver) = host.Call(engine =>
        {
            RustyRidersProduct created = new(engine, new PreparationJobs());
            RidersHost.Driver d = new(engine, created);
            d.EnterPlayAndSettle();
            return (created, d);
        });

        try
        {
            host.Call(engine =>
            {
                // Verify LoadingScreen + LoadingPage activate during background level builds (KeyN).
                driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyN), RidersHost.KeyUp(KeyboardControl.KeyN)]);
                Assert.True(product.Scenes.Loading.IsOpen);
                Assert.NotNull(product.Scenes.Loading.Facts);
                Assert.Equal("Rebuilding level", product.Scenes.Loading.Facts!.Title);
                Assert.Equal("building", product.PlayTime.HeldBy);

                UiValueBuilder builder = new();
                _ = LoadingPage.Write(builder, product.Scenes.Loading);
                string loadingText = Encoding.UTF8.GetString(builder.Utf8);
                Assert.Contains("Rebuilding level", loadingText, StringComparison.Ordinal);
            });

            System.Diagnostics.Stopwatch wait = System.Diagnostics.Stopwatch.StartNew();
            while (product.Scenes.Building && wait.Elapsed < TimeSpan.FromSeconds(30))
            {
                bool still = host.Call(_ => { driver.Tick(); return product.Scenes.Building; });
                if (still) Thread.Sleep(10);
            }

            host.Call(_ =>
            {
                Assert.False(product.Scenes.Loading.IsOpen);
                Assert.Null(product.Scenes.Loading.Facts);

                // Dirty inventory with extra weapon, worn armour, spare consumables and haul, then reset (run defeat/restart).
                Inventory inventory = product.Play.Inventory;
                ItemCatalog items = product.Play.Items;
                ActorStats stats = product.Play.Vitals.Stats;
                double baseGrit = stats.Stat("grit").Value;

                Assert.True(inventory.Take(items.Item("maul")!, 1));
                Assert.True(inventory.Take(items.Item("plated-coat")!, 1));
                Assert.True(inventory.Take(items.Item("rift-shard")!, 3));
                Assert.Equal(15, inventory.Haul);
                Assert.Single(inventory.Worn);
                Assert.Equal(baseGrit + 3d, stats.Stat("grit").Value, precision: 3);

                product.Restart();

                Assert.Equal(0, inventory.Haul);
                Assert.Empty(inventory.Worn);
                Assert.Equal(3, inventory.SlotsUsed);
                Assert.Equal(["laser-flintlock", "rift-blade"], inventory.Weapons.Select(w => w.Id).ToArray());
                Assert.Equal("medkit", inventory.Ready!.Value.Item.Id);
                Assert.Equal(1, inventory.Ready!.Value.Count);
                Assert.Equal(baseGrit, stats.Stat("grit").Value, precision: 3);
            });
        }
        finally
        {
            host.Call(_ => product.Dispose());
        }
    }

    [Fact]
    public void Controller_only_pack_flow_navigates_with_all_dpad_sorts_arranges_hotbar_and_clears_slots()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            Inventory inventory = product.Play.Inventory;
            ItemCatalog items = product.Play.Items;
            WorldHandling handling = product.Play.Handling!;

            // Fill enough slots to span two pack rows (5 columns -> 6+ items).
            Assert.True(inventory.Take(items.Item("maul")!, 1));
            Assert.True(inventory.Take(items.Item("coach-gun")!, 1));
            Assert.True(inventory.Take(items.Item("ember-wand")!, 1));
            Assert.True(inventory.Take(items.Item("frost-sigil")!, 1));

            // 1. Open pack using ONLY controller Button8 (Select/View).
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button8), RidersHost.ControllerButtonUp(ControllerButton.Button8)]);
            Assert.True(handling.PackOpen);
            Assert.Equal(ActiveScreen.Inventory, product.OpenScreen);
            Assert.Equal(0, handling.Search.Chosen);

            // 2. Navigate down (Button13) into row 2, then back up with D-pad Up (Button12):
            //    Button12 must move up in Pack and MUST NOT open the Character Sheet.
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button13), RidersHost.ControllerButtonUp(ControllerButton.Button13)]);
            Assert.Equal(5, handling.Search.Chosen);
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button12), RidersHost.ControllerButtonUp(ControllerButton.Button12)]);
            Assert.Equal(ActiveScreen.Inventory, product.OpenScreen);
            Assert.True(handling.PackOpen);
            Assert.Equal(0, handling.Search.Chosen);

            // 3. Sort the pack via controller RT (Button7) after moving an item into an empty later slot (place 8) using X (Button2).
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button2), RidersHost.ControllerButtonUp(ControllerButton.Button2)]);
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button13), RidersHost.ControllerButtonUp(ControllerButton.Button13)]);
            for (int step = 0; step < 3; step++)
                driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button15), RidersHost.ControllerButtonUp(ControllerButton.Button15)]);
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button2), RidersHost.ControllerButtonUp(ControllerButton.Button2)]);
            Assert.Null(handling.Search.Mine.Places[0]);
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button7), RidersHost.ControllerButtonUp(ControllerButton.Button7)]);
            Assert.NotNull(handling.Search.Mine.Places[0]);

            // 4. Move back onto place 0 using D-pad Up (Button12) + D-pad Left (Button14), then press controller LT (Button6)
            //    to carry that selected pack item onto the hotbar tray (opens at first empty slot 8).
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button12), RidersHost.ControllerButtonUp(ControllerButton.Button12)]);
            for (int step = 0; step < 3; step++)
                driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button14), RidersHost.ControllerButtonUp(ControllerButton.Button14)]);
            Assert.Equal(0, handling.Search.Chosen);
            Assert.NotNull(handling.Search.Line);
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button6), RidersHost.ControllerButtonUp(ControllerButton.Button6)]);
            Assert.True(handling.HotbarOpen);
            Assert.NotNull(handling.Arranging.Carried);
            Assert.Equal(8, handling.Arranging.Place);
            Assert.Equal(ActiveScreen.Hotbar, product.OpenScreen);

            // Step right once with D-pad Right (Button15) onto slot 9 and place with A (Button0); returns cleanly to Pack.
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button15), RidersHost.ControllerButtonUp(ControllerButton.Button15)]);
            Assert.Equal(9, handling.Arranging.Place);
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button0), RidersHost.ControllerButtonUp(ControllerButton.Button0)]);
            Assert.NotNull(handling.Hotbar.Look(9).Lot);
            Assert.False(handling.HotbarOpen);
            Assert.True(handling.PackOpen);

            // 5. Open full hotbar arrangement from Pack via controller R3 (Button11), wrap left to slot 9 (Button14),
            //    clear slot 9 with RT (Button7), then back out cleanly with B (Button1).
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button11), RidersHost.ControllerButtonUp(ControllerButton.Button11)]);
            Assert.True(handling.HotbarOpen);
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button14), RidersHost.ControllerButtonUp(ControllerButton.Button14)]);
            Assert.Equal(9, handling.Arranging.Place);
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button7), RidersHost.ControllerButtonUp(ControllerButton.Button7)]);
            Assert.Null(handling.Hotbar.Look(9).Lot);

            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button1), RidersHost.ControllerButtonUp(ControllerButton.Button1)]);
            Assert.False(handling.HotbarOpen);
            Assert.True(handling.PackOpen);
            driver.Tick(input: [RidersHost.ControllerButtonDown(ControllerButton.Button1), RidersHost.ControllerButtonUp(ControllerButton.Button1)]);
            Assert.False(handling.PackOpen);
            Assert.Equal(ActiveScreen.None, product.OpenScreen);
        });
    }

    [Fact]
    public void Dropping_or_stashing_active_weapon_switches_hand_so_attacks_agree_with_pack()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            LevelScene level = product.Scenes.Level!;
            Inventory inventory = product.Play.Inventory;
            WorldHandling handling = product.Play.Handling!;

            Assert.Equal("laser-flintlock", product.Play.Combat.Held.Item.Id);
            int flintlockLoadedBefore = product.Play.Combat.Held.Loaded;

            // 1. Drop the currently equipped laser-flintlock through PackPage (worlds.pack.v1).
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyI), RidersHost.KeyUp(KeyboardControl.KeyI)]);
            int flintlockPlace = -1;
            string flintlockKey = "";
            for (int i = 0; i < handling.Search.Mine.Places.Count; i++)
            {
                if (handling.Search.Mine.Places[i] is { } line && line.Lot.Item.Value == "laser-flintlock")
                {
                    flintlockPlace = i;
                    flintlockKey = line.Lot.Key;
                    break;
                }
            }
            Assert.True(flintlockPlace >= 0);
            driver.Tick(input: RidersHost.PackIntent($"{{\"act\":\"use\",\"own\":true,\"place\":{flintlockPlace},\"key\":\"{flintlockKey}\",\"verb\":\"drop\",\"words\":\"Drop\"}}"));
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyI), RidersHost.KeyUp(KeyboardControl.KeyI)]);

            Assert.False(inventory.HasWeapon("laser-flintlock"));
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);
            Assert.Equal("rift-blade", product.Play.Combat.Hands.ShownOf(RustyWorlds.Actors.Hands.Right));

            // Attacking now swings rift-blade (0 magazine size) instead of firing the dropped flintlock.
            ulong actionsBefore = product.Play.Combat.ActionCount;
            driver.Tick(input: [RidersHost.PointerDown(PointerButton.Primary), RidersHost.PointerUp(PointerButton.Primary)]);
            Assert.True(product.Play.Combat.ActionCount > actionsBefore);
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);
            for (int i = 0; i < 40 && product.Play.Combat.Busy; i++) driver.Tick();

            // 2. Re-acquire laser-flintlock, equip it, open a supply cache, and stash it into the cache.
            Assert.True(inventory.Take(product.Play.Items.Item("laser-flintlock")!, 1));
            product.Play.Combat.Select("laser-flintlock");
            for (int i = 0; i < 40 && product.Play.Combat.ChangingHands; i++) driver.Tick();
            Assert.Equal("laser-flintlock", product.Play.Combat.Held.Item.Id);
            Assert.Equal(flintlockLoadedBefore, product.Play.Combat.Held.Loaded);

            Vector3 cacheAt = level.Points.Caches[0];
            product.Walker.Place(cacheAt + new Vector3(0f, 0f, 1.0f), yawDegrees: 0f, onFloor: true);
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyE), RidersHost.KeyUp(KeyboardControl.KeyE)]);
            for (int i = 0; i < 60 && handling.IsUsing; i++) driver.Tick();
            Assert.True(handling.PackOpen);
            Assert.Equal("cache-0", handling.Search.Showing);

            // Find laser-flintlock in pack and put it into cache-0 via Search.Do("put").
            flintlockPlace = -1;
            for (int i = 0; i < handling.Search.Mine.Places.Count; i++)
            {
                if (handling.Search.Mine.Places[i] is { } line && line.Lot.Item.Value == "laser-flintlock")
                {
                    flintlockPlace = i;
                    break;
                }
            }
            Assert.True(flintlockPlace >= 0);
            handling.Search.Choose(ofOwn: true, flintlockPlace);
            int putIndex = -1;
            for (int i = 0; i < handling.Search.Offered.Count; i++)
                if (handling.Search.Offered[i].Verb.Name == "put") { putIndex = i; break; }
            Assert.True(putIndex >= 0, "Expected 'put' verb when a supply cache is open beside the pack.");
            Assert.Null(handling.Search.Do(putIndex));

            Assert.False(inventory.HasWeapon("laser-flintlock"));
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);
            Assert.Equal("rift-blade", product.Play.Combat.Hands.ShownOf(RustyWorlds.Actors.Hands.Right));

            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Escape), RidersHost.KeyUp(KeyboardControl.Escape)]);
            Assert.False(handling.PackOpen);
            ulong actionsAfterStash = product.Play.Combat.ActionCount;
            driver.Tick(input: [RidersHost.PointerDown(PointerButton.Primary), RidersHost.PointerUp(PointerButton.Primary)]);
            Assert.True(product.Play.Combat.ActionCount > actionsAfterStash);
            Assert.Equal("rift-blade", product.Play.Combat.Held.Item.Id);
        });
    }

    [Fact]
    public void World_use_prompt_eligibility_and_activation_resolve_the_same_target_including_underfoot_and_empty_caches()
    {
        using RidersHost.Session host = RidersHost.Create();
        host.Call(engine =>
        {
            using RustyRidersProduct product = new(engine, new PreparationJobs());
            RidersHost.Driver driver = new(engine, product);
            driver.EnterPlayAndSettle();

            LevelScene level = product.Scenes.Level!;
            Pickups pickups = product.Play.Pickups;
            WorldHandling handling = product.Play.Handling!;

            // Escape in live play belongs to Engine Options menu and must not open Riders' Main Menu.
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Escape), RidersHost.KeyUp(KeyboardControl.Escape)]);
            Assert.False(product.InMenu);

            // Place player near cache-0 (0.9 m away) and place a ground item slightly farther (1.6 m away),
            // facing AWAY from both so crosshair Pointing is null and underfoot resolution decides.
            Vector3 cacheAt = level.Points.Caches[0];
            Vector3 playerPos = cacheAt + new Vector3(0f, 0f, 0.9f);
            Vector3 pickupPos = playerPos + new Vector3(1.6f, 0f, 0f);
            pickups.Place(product.Play.Items.Item("ember-charm")!, 1, pickupPos);
            product.Walker.Place(playerPos, yawDegrees: 180f, onFloor: true);
            product.Play.Look();

            Assert.Null(handling.Pointing.At);
            string prompt = product.Play.Prompt(product.Walker.Feet, product.Walker.EyePosition, product.Walker.Forward);
            Assert.Equal(pickups.Text.Cache, prompt);
            Assert.True(handling.CanUseInWorld(product.Walker.Feet));

            // Pressing E must activate the prompted cache (timed open), NOT take the farther ember-charm.
            int slotsBefore = product.Play.Inventory.SlotsUsed;
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyE), RidersHost.KeyUp(KeyboardControl.KeyE)]);
            Assert.True(handling.IsUsing, "Expected E to begin opening the prompted nearest cache, not grab the farther pickup.");
            Assert.Equal(slotsBefore, product.Play.Inventory.SlotsUsed);

            // Finish opening cache-0, empty it, close Search, remove the ground item, and face away again:
            // an empty opened cache must neither prompt nor activate via underfoot fallback.
            for (int i = 0; i < 60 && handling.IsUsing; i++) driver.Tick();
            Assert.True(handling.PackOpen);
            Assert.True(handling.Contents.TryGet("cache-0", out HoldsThings? cacheHolds));
            using (ContainerEdit edit = product.Play.Inventory.Containers.Edit())
            {
                EmptyContainer(product.Play.Inventory.Store, edit, cacheHolds!.Container);
                Assert.True(edit.Publish());
            }
            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.Escape), RidersHost.KeyUp(KeyboardControl.Escape)]);
            Assert.False(handling.PackOpen);

            // Move to the opposite side of cache-0 (away from ember-charm) facing away from the emptied cache.
            Vector3 farSide = cacheAt + new Vector3(-0.9f, 0f, -0.9f);
            product.Walker.Place(farSide, yawDegrees: 45f, onFloor: true);
            product.Play.Look();
            Assert.Null(handling.Pointing.At);
            Assert.Equal("", product.Play.Prompt(product.Walker.Feet, product.Walker.EyePosition, product.Walker.Forward));
            Assert.False(handling.CanUseInWorld(product.Walker.Feet));

            driver.Tick(input: [RidersHost.KeyDown(KeyboardControl.KeyE), RidersHost.KeyUp(KeyboardControl.KeyE)]);
            Assert.False(handling.PackOpen);
            Assert.False(handling.IsUsing);
        });
    }
}
