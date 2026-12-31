# DOM companion

`src/ui/main.ts` exports `mountProductUi` and compiles with TypeScript (`src/ui/tsconfig.json`, built via
`RustyEngineProductUiSourceRoot` / `RustyEngineProductUiBuildCommand` in `src/RustyRiders.Game/RustyRiders.Game.csproj`)
into `obj/ui/main.js` for SDK staging. Shared Rusty Worlds UI modules (`worlds-*.ts`) and Engine UI type definitions
are copied into the ignored `src/ui/worlds/` and `src/ui/engine-types/` directories during build.

It holds no game state: everything it draws comes from the single projection C# publishes each update (stream
`rusty-riders`, contract `rusty.riders.hud`, written by `Ui/Hud.cs` via Engine `UiValueBuilder` and
`UiProjectionPublisher`). Every change the player makes on a screen is a semantic intent claim to a C# owner (or to the
Engine's own Options menu).

## Modules

| Module | Owns |
| --- | --- |
| `main.ts` | Composition, interaction/cursor focus, Alagard title font registration, `worlds-escape` layering ahead of Engine `addOptionsMenu` (with `"Main Menu"` button), shared Worlds overlays (`worlds-pack`, `worlds-hotbar`, `worlds-loading`, `worlds-developer`), and developer shell toggle keys (`` ` `` / `F2`) |
| `facts.ts` | Typed projection contract (`RidersFacts`, `HudHand`, `HudHotbarSlot`, `SheetFacts`, `MenuFacts`, plus shared `PackFacts`, `HotbarFacts`, `LoadingFacts`) |
| `menu-screen.ts` | Main / resumable title menu: Play / Resume / Restart Rift Run, **Options** (opens Engine `addOptionsMenu`), Combat Range, Art Gallery, FP arm rig selector, and Developer Menu |
| `hud.ts` | In-view HUD: vitals, skull-socket active hand and ready consumable, numbered `.strip` hotbar, chase banner, world-time ring, notice, prompt, action progress, rift label, run summary, and compact top-left developer block |
| `sheet-screen.ts` | Character sheet: attributes, derived stats with contributor breakdowns, and resistances by damage kind |
| `art.ts` | URLs of Rift Riders' own UI art and icons (`./art/icons/<name>.png`) |
| `riders.css` | The look: the functional layer from its tokens (`--u`), pinned ornaments, and Rift Riders styling over `.worlds-pack`, `.worlds-hotbar`, `.worlds-loading`, and `.worlds-developer` |

Shared modules mounted from `RustyWorlds` (`src/ui/worlds/`, ignored build copy) and `Rusty.Engine`:
- `worlds-pack` (`PackPage` / `Search` / `Gear` / `Wearing`): carried pack grid, worn armour slots (`Body`, `Accessory 1`, `Accessory 2`), two-sided supply-cache looting, filters, sorting, and drag-and-drop onto the hotbar tray.
- `worlds-hotbar` (`HotbarPage` / `Arranging`): compact tray visible alongside the pack and full arrangement mode (`U`).
- `worlds-loading` (`LoadingPage` / `LoadingScreen`): background level-build progress overlay (next seed, rift travel, rebuild).
- `worlds-developer` (`MenuDebugModule` + Engine `mountDeveloperShell`): live-debug tabs (`Level`, `Combat range`, `Chase & combat`, `Time`, `Overlays`, `People`, `Blows`, `Follow`, `Jump`, `Slow`), `Console`, `Workbench` (`HeldWorkbench`), `Main grip` / `Off grip` views, `Scene`, and `Metrics`; resets `riders.dev.motion.off` on close.
- `worlds-escape` + `@rusty-engine/options-menu` (`addOptionsMenu`): `Esc` / controller Back steps back topmost overlays one layer at a time (`worlds-developer` -> `worlds-hotbar` -> `worlds-pack` -> character sheet -> resumable menu) and opens the Engine Options menu (Controls/Rebinding, Look/FOV/Sensitivity/Camera Motion, Interface/UI Scale) when no overlay is open.

Retired in `#13285`: `pause.js`, `developer.js`, `inventory-screen.js`, `Ui/InventoryFacts.cs`, `Ui/UiValueWriter.cs`, and the `riders.inventory.v1` intent.

Menu, pack, hotbar arrangement, and character sheet open/close are owned in C# through Engine `PlayerControls`
(`RidersControls` / `RidersActions`) and registered with `PlayTime.Screen(..., Behind.Held)`. The DOM companion keeps
`interactionMode = 'gameplay'` with `cursorMode = 'unlocked'` while pack, hotbar, or character sheet overlays are open
so both pointer interaction and keyboard/gamepad `ScreenSet` navigation work together.

## Facts and intents

- **Facts** are written directly with Engine `UiValueBuilder` (`Ui/Hud.cs` and `Ui/SheetFacts.cs`):
  - flat text (status, time, chase, notice, prompt, depth, bank, summary);
  - numbers (health and its maximum, action progress);
  - arrays (`tracks`, `effects`, `hands`, `hotbarStrip`);
  - objects (`menu`, `sheet`, `pack`, `filling`, `loading`).
  - Item and damage-kind icons are names from content (`icon` in `content/items/items.json` and
    `content/mechanics/damage.json`). The HUD and character sheet resolve `art/icons/<name>.png`; `PackPage` and
    `HotbarPage` resolve `content/ui/icons/<name>.png` (`RustyEngineProductUiContent` via `Pictures.AddressOf`).
- **Intents.** Declared in `src/RustyRiders.Game/RustyRiders.Game.csproj` as `RustyEngineProductInputIntent`; an
  undeclared intent is dropped by the host:
  - `riders.menu` (`riders.menu.v1`): `{ action, rig? }` with `action` one of `play`, `resume`, `restart`, `range`,
    `gallery`, `armRig`, `openMenu`, `openInventory`, `openSheet`, `toggleInventory`, `toggleSheet`, `closeScreen`, or
    `quit` (`RustyRidersProduct.HandleMenuIntents`).
  - `worlds.pack` (`worlds.pack.v1`): pack, equipment, and two-sided cache actions (`WorldHandling.HandlePack`).
  - `worlds.hotbar` (`worlds.hotbar.v1`): hotbar arrangement actions (`WorldHandling.HandleHotbar`).
  - `worlds.loading` (`worlds.loading.v1`): loading-screen acknowledgement (`Scenes.HandleLoading`).

## Look: function first, ornaments on top

The art never carries layout. The UI has two layers:

- **Function**: plain DOM and CSS drawn from the tokens at the top of `riders.css`: colours, spacing, text sizes and
  one scale, `--u`. Wells, chips, bars, slots, panels and lists are CSS and read whole with every ornament gone.
- **Ornaments**: the old game's art, pinned to an element at a fixed scale (`<i class="orn …">`, `pointer-events:
  none`). An ornament keeps its own proportions and never stretches; changing, adding or regenerating one cannot move
  anything else. Pieces that run along a length are repeating rails or fills, never stretched middles:
  - the chase banner: the red bar's skull caps at both ends and a rail that repeats between them, upside down, its
    legs' flat feet on the screen's top edge and its horns facing into the view;
  - framed panels (`.framed`): a quiet bone frame, a 9-slice with small horned corners and repeating double rails,
    for the hands (standing on the bottom edge) and for the screens to come (map, base/meta);
  - the vitals: the skull corner mirrored to face the centre, flush in the screen's bottom-left corner: its leg's flat
    foot on the bottom edge, its horn arm a rail along the bars' top that runs to the screen's left edge. It stays in
    the screen's own corner on ultrawide screens, outside the HUD band;
  - panels (screens, the run summary): the violet horned frame as a 9-slice whose corners keep their size and whose
    rails repeat, drawn outside the box with its rail on the box's edge;
  - the round skull socket behind each hand, the horned ring round the clock, the crest over a screen's title, and
    the brushed fill that repeats inside wells;
  - generated in the old style: horned caps on two corners of each slot, the divider under a screen's title, and the
    ammunition icon.

The developer block (status, problems, the controls and the position) is one compact box in the screen's top-left
corner, so it can be switched off as one.

`--u` steps with the viewport (0.65 to 2 px) so the whole UI scales together. The HUD keeps to a centred band no
wider than 2:1, so ultrawide screens keep it in view. It was checked at 16:9, 21:9, 4:3 and a 960×540 window.

### Art

`authoring/tools/old-game/import-ui-art.py` cuts the old Rift Riders UI sprites into `src/ui/art/` (and item/damage
icons are mirrored in `content/ui/icons/` for `RustyWorlds` `Pictures`):
- the ornaments above, each exported at twice its display size at `--u: 1px`, so it stays sharp up to the largest step;
- rails and the fill, taken from a flat run of the art and cross-faded over their ends so they repeat without a seam;
- icons (equipment, items, junk and damage kinds), at 128 px.

Line-art icons are tinted green, as the old game's hotbar icons were; painted ones show as they are. Rerun the script
to regenerate the folder from `authoring/assets/old-game/`.

Ornaments the old art lacks are generated in its style (GPT image through the `codex-image-gen` skill, with crops of
the old art as references) on flat green, then keyed and cropped. The masters and their prompts are in
`content/art/ui/` (`sources.json`); the import script exports them with the old pieces. They are experiments, not a
house-style recipe. The generated pieces are the slot corners, the title divider, the ammunition icon and the bone
frame.

Fonts are not UI-root files: the host refuses font files there. The title face (Alagard, the old game's pixel
fantasy font) is `content/ui/alagard.ttf`, granted by `Ui/UiFonts.cs` through `Ui.OpenFont`. Its URL arrives as
`titleFont` in the facts, and `main.ts` registers it with `FontFace`.

Keep only browser assets and TypeScript sources in `src/ui/`. Keep this lane to DOM presentation, accessibility and
semantic actions. Game state lives in C#; input delivery, projection transport, the canvas and rendering belong to the
Engine. Dispose event listeners and subscriptions when the host unmounts the UI.
