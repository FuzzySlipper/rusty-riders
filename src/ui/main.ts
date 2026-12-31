import { createLiveDebugHttpTransport, mountDeveloperShell, mountLiveDebugPanel, type DeveloperShellPanel } from '@rusty-engine/live-debug';
import { addOptionsMenu } from '@rusty-engine/options-menu';
import type { RustyApplicationUiMount } from '@rusty-engine/product-ui';
import type { RidersFacts } from './facts.js';
import { mountHud } from './hud.js';
import { mountMenuScreen, type MenuClaimPayload } from './menu-screen.js';
import { mountSheetScreen } from './sheet-screen.js';
import { linkHere, type CommandLink } from './worlds/words-line.js';
import { mountDeveloperMenu } from './worlds/worlds-developer.js';
import { mountEscape, type EscapeLayer } from './worlds/worlds-escape.js';
import { HOTBAR_CONTRACT, HOTBAR_INTENT, mountHotbar } from './worlds/worlds-hotbar.js';
import { LOADING_CONTRACT, LOADING_INTENT, mountLoading } from './worlds/worlds-loading.js';
import { mountPack, PACK_CONTRACT, PACK_INTENT } from './worlds/worlds-pack.js';

/**
 * Composition, presentation and focus only. Composes Rift Riders' ornamented HUD, character sheet and main menu
 * alongside shared Rusty Worlds screens (`worlds-pack`, `worlds-hotbar`, `worlds-loading`, `worlds-developer`,
 * `worlds-escape`) and the Engine Options menu (`addOptionsMenu`). C# owns all gameplay, pack, hotbar, loading and
 * screen state; the Engine owns canvas, pointer lock, input delivery, options persistence and projection transport.
 */
const DEVELOPER_KEYS = new Set(['Backquote', 'F2']);

export const mountProductUi: RustyApplicationUiMount = (root, context) => {
  const document = root.ownerDocument;
  const layer = document.createElement('section');
  layer.className = 'riders-ui';
  const stylesheet = document.createElement('link');
  stylesheet.rel = 'stylesheet';
  stylesheet.href = new URL('./riders.css', import.meta.url).href;
  layer.append(stylesheet);
  layer.style.setProperty('--art', `url("${new URL('./art/', import.meta.url).href}")`);

  const hud = mountHud(document);
  hud.element.hidden = true;

  const sheet = mountSheetScreen(document);
  sheet.element.hidden = true;

  const claimMenu = (data: MenuClaimPayload): void => {
    try {
      context.intents?.claim('riders.menu', { kind: 'product-payload', contract: 'riders.menu.v1', data: { ...data } });
    } catch (error) {
      console.warn('menu claim refused', error);
    }
  };

  let sheetOpen = false;
  let menuOpen = true;
  let menuResumable = false;
  let enteringPlay = false;
  let enterTimer: ReturnType<typeof setTimeout> | undefined;
  let disposed = false;
  let mode: 'gameplay' | 'interface' | null = null;
  let cursorMode: 'pointer-lock' | 'unlocked' | null = null;
  const shown = new Set<string>();

  const needsInterface = (): boolean => menuOpen || developer.hasKeys();
  const needsCursor = (): boolean => menuOpen || sheetOpen || shown.size > 0 || developer.isOpen();

  const syncInteraction = (focus = false): void => {
    if (disposed || optionsMenu.isOpen()) return;
    const nextMode = needsInterface() ? 'interface' : 'gameplay';
    const nextCursor = needsCursor() ? 'unlocked' : 'pointer-lock';
    const changed = nextMode !== mode || nextCursor !== cursorMode;
    const resuming = (nextMode === 'gameplay' && mode === 'interface')
      || (nextCursor === 'pointer-lock' && cursorMode === 'unlocked');
    if (nextMode !== mode) {
      mode = nextMode;
      context.ui.setInteractionMode(nextMode);
    }
    if (nextCursor !== cursorMode) {
      cursorMode = nextCursor;
      context.ui.setCursorMode(nextCursor);
    }
    if (nextMode === 'gameplay' && context.ui.active() && (focus || resuming || changed)) {
      context.ui.focusGameplay();
    }
  };

  const enterPlayFromMenu = (): void => {
    // Request gameplay focus inside the user click gesture so browser pointer lock takes cleanly on the first click.
    enteringPlay = true;
    menuOpen = false;
    clearTimeout(enterTimer);
    enterTimer = setTimeout(() => { enteringPlay = false; }, 500);
    menuHost.hidden = true;
    hud.element.hidden = false;
    syncInteraction(true);
  };

  const menu = mountMenuScreen(document, {
    claim: claimMenu,
    onEnterPlay: enterPlayFromMenu,
    onOpenOptions: () => optionsMenu.open(),
    onOpenDeveloper: () => void developer.toggle(),
  });

  const menuHost = document.createElement('div');
  menuHost.className = 'foreground menu-foreground';
  menuHost.setAttribute('data-rusty-ui-interactive', '');
  menuHost.append(menu.element);

  const sheetHost = document.createElement('div');
  sheetHost.className = 'foreground';
  sheetHost.hidden = true;
  sheetHost.setAttribute('data-rusty-ui-interactive', '');
  sheetHost.append(sheet.element);

  layer.append(hud.element, sheetHost, menuHost);
  root.append(layer);

  const opened = (name: string) => (isOpen: boolean): void => {
    if (isOpen) shown.add(name);
    else shown.delete(name);
  };

  // Shared Rusty Worlds screens mounted inside `layer` so Rift Riders' CSS tokens and `--u` scale apply cleanly.
  const filling = mountHotbar(layer, {
    ask: (data) => context.intents?.claim(HOTBAR_INTENT, { kind: 'product-payload', contract: HOTBAR_CONTRACT, data: { ...data } }),
    opened: opened('filling'),
  });
  const pack = mountPack(layer, {
    ask: (data) => context.intents?.claim(PACK_INTENT, { kind: 'product-payload', contract: PACK_CONTRACT, data: { ...data } }),
    opened: opened('pack'),
    onto: filling,
  });
  const loading = mountLoading(layer, {
    ask: (data) => context.intents?.claim(LOADING_INTENT, { kind: 'product-payload', contract: LOADING_CONTRACT, data: { ...data } }),
    opened: opened('loading'),
  });

  // Mount Escape stack BEFORE Engine's addOptionsMenu so Escape / controller Back steps back topmost overlays first.
  const escapeLayers: EscapeLayer[] = [];
  const escape = mountEscape(root, {
    layers: escapeLayers,
    paused: () => optionsMenu.isOpen(),
    ui: context.ui,
    input: context.input,
  });

  const optionsMenu = addOptionsMenu(root, {
    context,
    title: 'Rift Riders',
    buttons: [
      {
        label: 'Main Menu',
        press() {
          optionsMenu.close();
          claimMenu({ action: 'openMenu' });
        },
      },
    ],
    onClose() {
      mode = null;
      cursorMode = null;
      syncInteraction(!menuOpen && !sheetOpen && shown.size === 0);
    },
  });

  // Shared Worlds developer menu over MenuDebugModule (#13284) plus HeldWorkbench, grip views, Scene and Metrics.
  const host = createLiveDebugHttpTransport();
  const rawLink = linkHere(host);
  const hasHost = rawLink === host;
  // Rift Riders does not register RustyWorlds.Playing.Words; swallow worlds-developer's optional transcript echo cleanly.
  const link: CommandLink = {
    catalog: (signal) => rawLink.catalog(signal),
    execute: (command, signal) => command.startsWith('words.developer ')
      ? Promise.resolve({ succeeded: true, message: '' })
      : rawLink.execute(command, signal),
  };
  const developerPanels: DeveloperShellPanel[] = [
    { kind: 'tunables', title: 'Workbench' },
    ...(hasHost && context.viewport ? [
      { kind: 'view' as const, title: 'Main grip', options: { viewport: context.viewport, id: 'main', subject: 'target main-grip', framings: ['side', 'front', 'top', 'close'] } },
      { kind: 'view' as const, title: 'Off grip', options: { viewport: context.viewport, id: 'off', subject: 'target off-grip', framings: ['side', 'front', 'top', 'close'] } },
    ] : []),
    { kind: 'scene', title: 'Scene' },
    ...(hasHost ? [{ kind: 'metrics' as const, title: 'Metrics' }] : []),
  ];

  const developer = mountDeveloperMenu<DeveloperShellPanel>(layer, {
    mountShell: (shellHost, shellOptions) => mountDeveloperShell(shellHost, {
      ...shellOptions,
      onClose: () => {
        shellOptions.onClose();
        void link.execute('riders.dev.motion.off').catch(() => {});
        syncInteraction();
      },
    }),
    mountConsole: mountLiveDebugPanel,
    link,
    panels: developerPanels,
    focusGame: (clicked) => {
      if (!context.ui.active() || optionsMenu.isOpen()) return;
      mode = 'gameplay';
      context.ui.setInteractionMode('gameplay');
      if (!clicked && !needsCursor()) context.ui.focusGameplay();
      syncInteraction(!clicked);
    },
    leaveGame: () => {
      mode = 'interface';
      context.ui.setInteractionMode('interface');
      cursorMode = 'unlocked';
      context.ui.setCursorMode('unlocked');
    },
  });

  // Topmost to bottommost Escape / controller Back layers; when none is open, Escape opens Engine Options menu.
  escapeLayers.push(
    { back: () => developer.hasKeys() && developer.close() },
    { back: () => developer.close() },
    filling,
    pack,
    {
      back: () => {
        if (!sheetOpen) return false;
        claimMenu({ action: 'closeScreen' });
        return true;
      },
    },
    {
      back: () => {
        if (!menuOpen) return false;
        if (menuResumable) {
          enterPlayFromMenu();
          claimMenu({ action: 'resume' });
        }
        return true;
      },
    },
  );

  const isTypingTarget = (target: EventTarget | null): boolean =>
    target instanceof HTMLInputElement
    || target instanceof HTMLTextAreaElement
    || (target instanceof HTMLElement && target.isContentEditable);

  const onKeyDown = (event: KeyboardEvent): void => {
    if (event.ctrlKey || event.altKey || event.metaKey || event.repeat || optionsMenu.isOpen()) return;
    if (!DEVELOPER_KEYS.has(event.code)) return;
    if (event.code === 'Backquote' && isTypingTarget(event.target)) return;
    event.preventDefault();
    event.stopPropagation();
    void developer.toggle();
  };

  let titleFont = '';
  const draw = (envelope: { readonly stream?: string; readonly value?: unknown } | null | undefined): void => {
    if (disposed) return;
    if (envelope === null || envelope === undefined) {
      pack.show(null);
      filling.show(null);
      loading.show(null);
      syncInteraction();
      return;
    }
    if (envelope.stream && envelope.stream !== 'rusty-riders') return;
    const facts = envelope.value as RidersFacts | undefined;
    if (!facts) return;

    if (facts.titleFont && facts.titleFont !== titleFont && typeof FontFace === 'function') {
      titleFont = facts.titleFont;
      new FontFace('Alagard', `url("${titleFont}")`).load().then(
        (face) => document.fonts.add(face),
        (error) => console.warn('title font', error),
      );
    }

    if (facts.menu) {
      const serverMenuOpen = facts.menu.open === true;
      menuResumable = facts.menu.resumable === true;
      if (!serverMenuOpen && enteringPlay) {
        enteringPlay = false;
        clearTimeout(enterTimer);
      }
      if (!enteringPlay) {
        const changed = menuOpen !== serverMenuOpen;
        menuOpen = serverMenuOpen;
        menuHost.hidden = !menuOpen;
        hud.element.hidden = menuOpen && !menuResumable;
        if (changed) {
          syncInteraction();
          if (menuOpen) menu.focusPrimary();
        }
      }
      menu.draw(facts);
    }

    const nextSheetOpen = !menuOpen && facts.screen === 'sheet';
    if (nextSheetOpen !== sheetOpen) {
      sheetOpen = nextSheetOpen;
      sheetHost.hidden = !sheetOpen;
      sheet.element.hidden = !sheetOpen;
      if (sheetOpen) sheet.enter();
      else sheet.leave();
    }

    pack.show(menuOpen ? null : facts.pack);
    filling.show(menuOpen ? null : facts.filling);
    loading.show(facts.loading, () => context.projection?.shown(envelope as never) ?? Promise.resolve());
    hud.draw(facts);
    if (sheetOpen) sheet.draw(facts);
    syncInteraction();
  };

  syncInteraction();
  document.addEventListener('keydown', onKeyDown, true);
  const unsubscribe = context.projection?.subscribe(draw);
  draw(context.projection?.current());

  return Object.freeze({
    dispose() {
      disposed = true;
      clearTimeout(enterTimer);
      unsubscribe?.();
      document.removeEventListener('keydown', onKeyDown, true);
      escape.dispose();
      developer.dispose();
      pack.dispose();
      filling.dispose();
      loading.dispose();
      optionsMenu.dispose();
      layer.remove();
    },
  });
};
