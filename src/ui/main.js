import { mountHud } from './hud.js';
import { mountInventoryScreen } from './inventory-screen.js';
import { mountSheetScreen } from './sheet-screen.js';
import { mountMenuScreen } from './menu-screen.js';
import { createDeveloperShell } from './developer.js';

/**
 * Composition, presentation and focus only. The HUD, main menu and each screen own their markup and drawing; the Engine
 * owns the canvas, pointer lock, input delivery, lifecycle and projection transport; and the C# owners own all game and
 * screen state (`facts.menu.open`, `facts.screen`). Keyboard and gamepad bindings for menu, inventory and character
 * sheet flow through Engine `PlayerControls` and C# `RidersActions` + `PlayTime.Screen`, while `riders.menu.v1` and
 * `riders.inventory.v1` intents stay preserved for clicks and pointer-lock release.
 */
const DEVELOPER_KEYS = new Set(['Backquote', 'F2']);

export function mountProductUi(root, context) {
  const document = root.ownerDocument;
  const layer = document.createElement('section');
  layer.className = 'riders-ui';
  layer.innerHTML = `<link rel="stylesheet" href="${new URL('./riders.css', import.meta.url)}">`;
  layer.style.setProperty('--art', `url("${new URL('./art/', import.meta.url).href}")`);

  const hud = mountHud(document);
  hud.element.hidden = true;

  const screens = Object.fromEntries([
    mountInventoryScreen(document, context?.intents),
    mountSheetScreen(document),
  ].map(view => [view.name, view]));

  const claimMenu = data => {
    try {
      context?.intents?.claim('riders.menu', { kind: 'product-payload', contract: 'riders.menu.v1', data });
    } catch (error) {
      console.warn('menu claim refused', error);
    }
  };

  let screen = null;
  let menuOpen = true;
  let menuResumable = false;
  let enteringPlay = false;
  let enterTimer = null;
  let disposed = false;
  let latest = null;
  let mode = null;
  let cursorMode = null;

  const needsInterface = () => menuOpen || developer.isOpen;
  const needsCursor = () => menuOpen || screen !== null || developer.isOpen;
  const syncInteraction = (focus = false) => {
    if (disposed) return;
    const nextMode = needsInterface() ? 'interface' : 'gameplay';
    const nextCursor = needsCursor() ? 'unlocked' : 'pointer-lock';
    const resuming = (nextMode === 'gameplay' && mode === 'interface')
      || (nextCursor === 'pointer-lock' && cursorMode === 'unlocked');
    if (nextMode !== mode) {
      mode = nextMode;
      context?.ui?.setInteractionMode?.(nextMode);
    }
    if (nextCursor !== cursorMode) {
      cursorMode = nextCursor;
      context?.ui?.setCursorMode?.(nextCursor);
    }
    if (nextMode === 'gameplay' && (focus || resuming || screen !== null)) context?.ui?.focusGameplay?.();
  };

  const enterPlayFromMenu = () => {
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
    onOpenDeveloper: () => void toggleDeveloper(),
  });

  const menuHost = document.createElement('div');
  menuHost.className = 'foreground menu-foreground';
  menuHost.setAttribute('data-rusty-ui-interactive', '');
  menuHost.append(menu.element);

  const foreground = document.createElement('div');
  foreground.className = 'foreground';
  foreground.hidden = true;
  foreground.setAttribute('data-rusty-ui-interactive', '');
  foreground.append(...Object.values(screens).map(view => view.element));

  const developerHost = document.createElement('div');
  developerHost.className = 'developer-host';

  layer.append(hud.element, foreground, menuHost, developerHost);
  root.append(layer);

  const developer = createDeveloperShell(developerHost, {
    viewport: context?.viewport,
    onClose: () => syncInteraction(),
  });

  const toggleDeveloper = async () => {
    if (developer.isOpen) {
      developer.close();
      return;
    }
    if (disposed) return;
    mode = 'interface';
    context?.ui?.setInteractionMode?.('interface');
    await developer.open();
    syncInteraction();
  };

  const present = next => {
    if (screen === next) return;
    for (const view of Object.values(screens)) view.leave();
    screen = next;
    foreground.hidden = next === null;
    for (const view of Object.values(screens)) view.element.hidden = view.name !== next;
    syncInteraction(next === null);
    if (next !== null) {
      if (latest) screens[next].draw(latest);
      screens[next].enter();
    }
  };

  const typing = () => {
    const active = document.activeElement;
    if (!active) return false;
    const tag = active.tagName;
    return tag === 'INPUT' || tag === 'TEXTAREA' || active.isContentEditable === true;
  };

  const onKey = event => {
    if (event.ctrlKey || event.altKey || event.metaKey || event.repeat) return;
    if (DEVELOPER_KEYS.has(event.code) && (event.code !== 'Backquote' || !typing())) {
      event.preventDefault();
      event.stopPropagation();
      void toggleDeveloper();
      return;
    }
    if (event.code === 'Escape') {
      if (developer.isOpen) {
        event.preventDefault();
        event.stopPropagation();
        developer.close();
      } else if (screen !== null) {
        event.preventDefault();
        event.stopPropagation();
        claimMenu({ action: 'closeScreen' });
      } else if (menuOpen) {
        event.preventDefault();
        event.stopPropagation();
        if (menuResumable) enterPlayFromMenu(), claimMenu({ action: 'resume' });
      }
    }
  };

  // In pointer-locked play, browsers spend Esc on releasing the pointer lock before keydown reaches the page.
  let pointerWasLocked = document.pointerLockElement !== null;
  const onPointerLockChange = () => {
    const locked = document.pointerLockElement !== null;
    if (pointerWasLocked && !locked && mode === 'gameplay' && !needsCursor() && !enteringPlay) {
      claimMenu({ action: 'openMenu' });
    }
    pointerWasLocked = locked;
  };

  let titleFont = '';
  const draw = envelope => {
    const facts = envelope?.value;
    if (disposed || facts === undefined || facts === null) return;
    latest = facts;
    if (facts.titleFont && facts.titleFont !== titleFont && typeof FontFace === 'function') {
      titleFont = facts.titleFont;
      new FontFace('Alagard', `url("${titleFont}")`).load().then(face => document.fonts.add(face), error => console.warn('title font', error));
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
    const serverScreen = typeof facts.screen === 'string' && Object.hasOwn(screens, facts.screen) ? facts.screen : null;
    present(menuOpen ? null : serverScreen);
    hud.draw(facts);
    if (screen !== null) screens[screen].draw(facts);
  };

  syncInteraction();
  document.addEventListener('keydown', onKey, true);
  document.addEventListener('pointerlockchange', onPointerLockChange);
  const unsubscribe = context?.projection?.subscribe?.(draw);
  draw(context?.projection?.current?.());

  return Object.freeze({
    dispose() {
      disposed = true;
      clearTimeout(enterTimer);
      unsubscribe?.();
      developer.dispose();
      document.removeEventListener('keydown', onKey, true);
      document.removeEventListener('pointerlockchange', onPointerLockChange);
      layer.remove();
    },
  });
}
