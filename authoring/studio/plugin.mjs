// Rusty Riders (Rift Riders) Plugin for Asset Studio Hub (`uiModule: "plugin.mjs"`).
// Self-contained zero-dependency ESM module communicating with `ctx.extBase`.

function esc(s) {
  return String(s ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;');
}

function browserReachableUrl(rawUrl) {
  if (!rawUrl) return '';
  try {
    const u = new URL(rawUrl);
    const pageHost = window.location.hostname;
    if (
      (u.hostname === '127.0.0.1' || u.hostname === 'localhost' || u.hostname === '0.0.0.0') &&
      pageHost &&
      pageHost !== '127.0.0.1' &&
      pageHost !== 'localhost'
    ) {
      u.hostname = pageHost;
    }
    return u.toString();
  } catch {
    return rawUrl;
  }
}

async function fetchJson(url, init) {
  const res = await fetch(url, {
    headers: { 'Content-Type': 'application/json', ...(init?.headers ?? {}) },
    ...init,
  });
  const text = await res.text();
  let body = {};
  try {
    body = text ? JSON.parse(text) : {};
  } catch {
    body = { raw: text };
  }
  if (!res.ok) {
    throw new Error(body.error || `HTTP ${res.status}: ${text.slice(0, 180)}`);
  }
  return body;
}

export function mount(container, ctx) {
  let disposed = false;
  let activeView = ctx.route && ctx.route.startsWith('/content') ? '/content' : '/playtest';
  let playStatus = null;
  let contentData = null;
  let busy = false;
  let drawerOpen = false;
  let consoleLines = [];
  let activeIframeUrl = '';

  const ext = (path, init) => fetchJson(`${ctx.extBase}${path}`, init);

  container.innerHTML = `
    <div style="display:flex;flex-direction:column;width:100%;height:100%;min-height:0;overflow:hidden">
      <div class="as-toolbar" style="flex-wrap:wrap;gap:6px 10px;padding:6px 12px;flex-shrink:0">
        <div class="as-toolbar-group" style="gap:6px">
          <strong style="font-size:13px">🎮 Rift Riders</strong>
          <button type="button" class="as-pill-btn" data-nav="/playtest">Playtest &amp; Gallery</button>
          <button type="button" class="as-pill-btn" data-nav="/content">Game Content</button>
          <span class="as-pill as-pill-muted" data-role="state-pill">Checking…</span>
        </div>
        <div class="as-toolbar-group" data-role="play-actions" style="gap:6px;flex-wrap:wrap">
          <button type="button" class="as-btn as-btn-sm as-btn-primary" data-act="start">▶ Start Playtest</button>
          <button type="button" class="as-btn as-btn-sm" data-act="stop" style="display:none">■ Stop</button>
          <button type="button" class="as-btn as-btn-sm" data-act="refresh" title="Refresh status">↻</button>
          <a class="as-btn as-btn-sm" data-role="open-tab" target="_blank" rel="noreferrer" style="display:none">↗ Pop Out</a>
          <button type="button" class="as-btn as-btn-sm" data-act="toggle-drawer">&gt;_ Live Debug</button>
        </div>
      </div>

      <div data-role="view-playtest" style="position:relative;flex:1;min-height:0;width:100%;background:#0a0c10;overflow:hidden;display:flex">
        <div data-role="empty-stage" style="padding:28px;max-width:720px;width:100%;margin:auto;display:flex;flex-direction:column;gap:14px">
          <div class="as-panel">
            <h3 style="margin:0">Streamed Rift Riders Playtest &amp; Gallery</h3>
            <p class="as-muted" style="margin:6px 0 0;font-size:12.5px;line-height:1.5">
              Start a browser-streamed <code>rusty dev --output stream --live-debug</code> session (managed via
              <code>rusty dev start/stop</code>) to walk generated levels, press <code>G</code> for the converted art
              gallery, <code>B</code> to cycle build modes (tiles/shells/sweeps/kit), or <code>V</code> to cycle floor
              texture candidates.
            </p>
            <div data-role="session-list" style="margin-top:12px;display:flex;flex-direction:column;gap:6px"></div>
          </div>
        </div>

        <iframe
          data-role="stream-frame"
          title="Rift Riders Live Playtest"
          style="display:none;width:100%;height:100%;border:0;background:#0a0c10;flex:1"
          allow="autoplay; fullscreen"
        ></iframe>

        <aside
          data-role="debug-drawer"
          style="display:none;position:absolute;top:10px;right:10px;bottom:10px;width:390px;max-width:calc(100% - 20px);z-index:25;background:rgba(15,19,26,0.95);backdrop-filter:blur(8px);border:1px solid var(--border);border-radius:10px;box-shadow:0 14px 40px rgba(0,0,0,0.65);padding:12px;flex-direction:column;gap:10px;overflow:hidden"
        >
          <div class="as-row-head" style="flex-shrink:0">
            <strong style="font-size:12.5px">&gt;_ Live Debug Console</strong>
            <button type="button" class="as-btn as-btn-sm" data-act="close-drawer">✕</button>
          </div>
          <div style="display:flex;flex-wrap:wrap;gap:5px;flex-shrink:0">
            <button type="button" class="as-btn as-btn-sm" data-cmd="riders.dev.build tiles">Build: Tiles</button>
            <button type="button" class="as-btn as-btn-sm" data-cmd="riders.dev.build shells">Build: Shells</button>
            <button type="button" class="as-btn as-btn-sm" data-cmd="riders.dev.build sweeps">Build: Sweeps</button>
            <button type="button" class="as-btn as-btn-sm" data-cmd="riders.dev.build kit">Build: Kit</button>
            <button type="button" class="as-btn as-btn-sm" data-cmd="riders.dev.plan true">Show Plan</button>
            <button type="button" class="as-btn as-btn-sm" data-cmd="riders.dev.plan false">Hide Plan</button>
            <button type="button" class="as-btn as-btn-sm" data-cmd="riders.arms">Arms Status</button>
          </div>
          <div data-role="console-log" class="as-mono" style="flex:1;min-height:0;overflow:auto;background:var(--bg);border:1px solid var(--border);border-radius:6px;padding:8px;font-size:11px;white-space:pre-wrap"></div>
          <form data-role="cmd-form" style="display:flex;gap:6px;flex-shrink:0">
            <input class="as-select as-mono" data-role="cmd-input" style="flex:1" placeholder="riders.level.plan" />
            <button type="submit" class="as-btn as-btn-sm as-btn-primary">Run</button>
          </form>
        </aside>
      </div>

      <div data-role="view-content" style="display:none;flex:1;min-height:0;overflow:auto;padding:16px"></div>
    </div>
  `;

  const statePill = container.querySelector('[data-role="state-pill"]');
  const playActions = container.querySelector('[data-role="play-actions"]');
  const startBtn = container.querySelector('[data-act="start"]');
  const stopBtn = container.querySelector('[data-act="stop"]');
  const openTabLink = container.querySelector('[data-role="open-tab"]');
  const viewPlaytest = container.querySelector('[data-role="view-playtest"]');
  const viewContent = container.querySelector('[data-role="view-content"]');
  const emptyStage = container.querySelector('[data-role="empty-stage"]');
  const sessionList = container.querySelector('[data-role="session-list"]');
  const streamFrame = container.querySelector('[data-role="stream-frame"]');
  const debugDrawer = container.querySelector('[data-role="debug-drawer"]');
  const consoleLog = container.querySelector('[data-role="console-log"]');
  const cmdForm = container.querySelector('[data-role="cmd-form"]');
  const cmdInput = container.querySelector('[data-role="cmd-input"]');

  const appendLog = (text) => {
    const stamp = new Date().toLocaleTimeString([], { hour12: false });
    consoleLines.push(`[${stamp}] ${text}`);
    if (consoleLines.length > 120) consoleLines = consoleLines.slice(-120);
    consoleLog.textContent = consoleLines.join('\n');
    consoleLog.scrollTop = consoleLog.scrollHeight;
  };

  const syncView = () => {
    container.querySelectorAll('[data-nav]').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.nav === activeView);
    });
    viewPlaytest.style.display = activeView === '/playtest' ? 'flex' : 'none';
    playActions.style.display = activeView === '/playtest' ? 'flex' : 'none';
    viewContent.style.display = activeView === '/content' ? 'block' : 'none';
    if (activeView === '/content' && !contentData) {
      void loadContent();
    }
  };

  const renderPlaytest = () => {
    const active = playStatus?.active;
    const running = Boolean(playStatus?.running && active);
    statePill.textContent = busy
      ? 'Working…'
      : running
        ? `Running :${active.port || '?'}`
        : 'Stopped';
    statePill.className = `as-pill ${busy ? 'as-pill-gold' : running ? 'as-pill-ok' : 'as-pill-muted'}`;
    startBtn.disabled = busy;
    startBtn.style.display = running ? 'none' : '';
    stopBtn.disabled = busy;
    stopBtn.style.display = running ? '' : 'none';

    if (running) {
      const rawUrl = active.url || `http://127.0.0.1:${active.port}/`;
      const lanUrl = browserReachableUrl(rawUrl);
      openTabLink.href = lanUrl;
      openTabLink.style.display = '';
      emptyStage.style.display = 'none';
      streamFrame.style.display = 'block';
      if (activeIframeUrl !== lanUrl) {
        activeIframeUrl = lanUrl;
        streamFrame.src = lanUrl;
      }
    } else {
      openTabLink.style.display = 'none';
      streamFrame.style.display = 'none';
      if (activeIframeUrl) {
        activeIframeUrl = '';
        streamFrame.src = 'about:blank';
      }
      emptyStage.style.display = 'flex';
      const sessions = playStatus?.sessions ?? [];
      sessionList.innerHTML = sessions.length === 0
        ? '<div class="as-muted" style="font-size:12px">No active <code>rusty dev</code> sessions for rusty-riders. Click <strong>Start Playtest</strong> above.</div>'
        : sessions.map((s) => `<div class="as-list-row"><code>${esc(s.instance || 'default')}</code><span>${esc(s.url || `:${s.port}`)}</span></div>`).join('');
    }
    debugDrawer.style.display = drawerOpen ? 'flex' : 'none';
  };

  const refreshStatus = async () => {
    try {
      playStatus = await ext('/api/playtest/status');
    } catch (e) {
      playStatus = null;
      statePill.textContent = 'Offline';
      statePill.className = 'as-pill as-pill-err';
      return;
    }
    if (!disposed) renderPlaytest();
  };

  const runLiveCmd = async (command) => {
    appendLog(`> ${command}`);
    try {
      const res = await ext('/api/playtest/command', {
        method: 'POST',
        body: JSON.stringify({ command }),
      });
      appendLog(res.output || '(ok)');
    } catch (e) {
      appendLog(`ERROR: ${e.message}`);
    }
  };

  const renderContent = () => {
    if (!contentData) return;
    const lv = contentData.level || {};
    const tilesets = contentData.tilesets || [];
    const shells = contentData.shells || [];
    const kits = contentData.kits || [];
    const enemies = contentData.enemies || [];
    const items = contentData.items || [];
    const looks = contentData.heldLooks || [];
    const rows = contentData.galleryRows || [];

    viewContent.innerHTML = `
      <div style="display:flex;flex-direction:column;gap:14px;max-width:1180px">
        <div class="as-panel">
          <div class="as-row-head">
            <h3 style="margin:0">Active Level Config (<code>content/level.json</code>)</h3>
            <span class="as-pill as-pill-gold">${esc(lv.build || 'tiles')}</span>
          </div>
          <div style="display:flex;flex-wrap:wrap;gap:12px;margin-top:8px;font-size:12.5px">
            <span><strong>Tileset:</strong> <code>${esc(lv.tileset || '—')}</code></span>
            <span><strong>Layout:</strong> <code>${esc(lv.layout || '—')}</code></span>
            <span><strong>Seed:</strong> <code>${esc(lv.seed ?? '—')}</code></span>
          </div>
        </div>

        <div style="display:grid;grid-template-columns:repeat(auto-fit,minmax(260px,1fr));gap:12px">
          <div class="as-panel">
            <h3 style="margin:0 0 8px">Tilesets (${tilesets.length}) · Shells (${shells.length}) · Kits (${kits.length})</h3>
            <div style="display:flex;flex-wrap:wrap;gap:5px">
              ${tilesets.map((t) => `<span class="as-pill as-pill-muted">${esc(t)}</span>`).join('')}
              ${shells.map((s) => `<span class="as-pill as-pill-gold">shell: ${esc(s)}</span>`).join('')}
              ${kits.map((k) => `<span class="as-pill as-pill-ok">kit: ${esc(k)}</span>`).join('')}
            </div>
          </div>

          <div class="as-panel">
            <h3 style="margin:0 0 8px">Enemies (${enemies.length})</h3>
            <div class="as-list">
              ${enemies.length === 0 ? '<div class="as-muted">None</div>' : enemies.map((e) => `
                <div class="as-list-row" style="padding:4px 6px;font-size:12px">
                  <strong>${esc(e.name)}</strong>
                  <span class="as-muted as-mono">${esc(e.id)}</span>
                </div>
              `).join('')}
            </div>
          </div>

          <div class="as-panel">
            <h3 style="margin:0 0 8px">Held Looks (${looks.length})</h3>
            <div class="as-list">
              ${looks.length === 0 ? '<div class="as-muted">None</div>' : looks.map((l) => `
                <div class="as-list-row" style="padding:4px 6px;font-size:12px">
                  <strong>${esc(l.id)}</strong>
                  <span class="as-muted as-mono">${esc(l.motion || l.model || '')}</span>
                </div>
              `).join('')}
            </div>
          </div>

          <div class="as-panel">
            <h3 style="margin:0 0 8px">Items (${items.length})</h3>
            <div class="as-list" style="max-height:220px;overflow:auto">
              ${items.length === 0 ? '<div class="as-muted">None</div>' : items.map((it) => `
                <div class="as-list-row" style="padding:4px 6px;font-size:12px">
                  <strong>${esc(it.name)}</strong>
                  <span class="as-muted as-mono">${esc(it.kind || it.id)}</span>
                </div>
              `).join('')}
            </div>
          </div>
        </div>

        <div class="as-panel">
          <h3 style="margin:0 0 8px">Converted Art Gallery Exhibits (${rows.reduce((n, r) => n + r.count, 0)} exhibits across ${rows.length} rows)</h3>
          <div style="display:grid;grid-template-columns:repeat(auto-fill,minmax(240px,1fr));gap:8px">
            ${rows.map((r) => `
              <div style="padding:8px;border:1px solid var(--border);border-radius:6px;background:var(--bg)">
                <div class="as-row-head">
                  <strong>${esc(r.label)}</strong>
                  <span class="as-badge">${r.count}</span>
                </div>
                <div class="as-muted as-mono" style="font-size:10.5px;margin-top:4px;line-height:1.4">
                  ${r.exhibits.slice(0, 5).map((ex) => esc(ex.split('/').pop())).join(', ')}${r.exhibits.length > 5 ? ` +${r.exhibits.length - 5} more` : ''}
                </div>
              </div>
            `).join('')}
          </div>
        </div>
      </div>
    `;
  };

  const loadContent = async () => {
    viewContent.innerHTML = '<div class="as-muted">Loading Rift Riders content…</div>';
    try {
      contentData = await ext('/api/content/summary');
      if (!disposed) renderContent();
    } catch (e) {
      if (!disposed) {
        viewContent.innerHTML = `<div class="as-error">Failed to load content: ${esc(e.message)}</div>`;
      }
    }
  };

  container.addEventListener('click', (ev) => {
    const target = ev.target.closest('[data-nav],[data-act],[data-cmd]');
    if (!target) return;
    if (target.dataset.nav) {
      activeView = target.dataset.nav;
      ctx.navigate(activeView);
      syncView();
      return;
    }
    if (target.dataset.cmd) {
      drawerOpen = true;
      renderPlaytest();
      void runLiveCmd(target.dataset.cmd);
      return;
    }
    const act = target.dataset.act;
    if (act === 'refresh') {
      void refreshStatus();
    } else if (act === 'toggle-drawer') {
      drawerOpen = !drawerOpen;
      renderPlaytest();
    } else if (act === 'close-drawer') {
      drawerOpen = false;
      renderPlaytest();
    } else if (act === 'start') {
      busy = true;
      renderPlaytest();
      ctx.toast('Starting rusty dev playtest session…');
      void ext('/api/playtest/start', { method: 'POST', body: '{}' })
        .then((res) => {
          playStatus = res.status;
          ctx.toast('Rift Riders playtest running');
        })
        .catch((e) => ctx.toast(`Start failed: ${e.message}`))
        .finally(() => {
          busy = false;
          if (!disposed) renderPlaytest();
        });
    } else if (act === 'stop') {
      busy = true;
      renderPlaytest();
      const inst = playStatus?.active?.instance || 'studio';
      void ext('/api/playtest/stop', { method: 'POST', body: JSON.stringify({ instance: inst }) })
        .then((res) => {
          playStatus = res.status;
          ctx.toast('Stopped playtest session');
        })
        .catch((e) => ctx.toast(`Stop failed: ${e.message}`))
        .finally(() => {
          busy = false;
          if (!disposed) renderPlaytest();
        });
    }
  });

  cmdForm.addEventListener('submit', (ev) => {
    ev.preventDefault();
    const cmd = cmdInput.value.trim();
    if (!cmd) return;
    cmdInput.value = '';
    void runLiveCmd(cmd);
  });

  const unsubRoute = ctx.onRouteChange((next) => {
    activeView = next && next.startsWith('/content') ? '/content' : '/playtest';
    syncView();
  });

  syncView();
  void refreshStatus();
  const poll = window.setInterval(() => {
    if (!busy && activeView === '/playtest') void refreshStatus();
  }, 15000);

  return () => {
    disposed = true;
    window.clearInterval(poll);
    unsubRoute();
  };
}

/**
 * Inspector slot mounted inside AssetDetailView's right sidebar.
 * Displays `sources.json` provenance (seed, route, checks, review note, target hex) and `content/` JSON references.
 */
export async function mountInspector(container, ctx) {
  const path = ctx.asset?.path;
  if (!path) return;
  const info = await fetchJson(`${ctx.extBase}/api/inspector?path=${encodeURIComponent(path)}`);
  const entry = info.sourceEntry;
  const refs = info.references || [];
  if (!entry && refs.length === 0 && !info.sourcesAbout) {
    return;
  }

  const parts = [];
  if (entry) {
    const chips = [];
    if (entry.seed != null) chips.push(`<span class="as-pill as-pill-muted">seed ${esc(entry.seed)}</span>`);
    if (entry.host) chips.push(`<span class="as-pill as-pill-muted">${esc(entry.host)}</span>`);
    if (entry.metres != null) chips.push(`<span class="as-pill as-pill-muted">${esc(entry.metres)}m</span>`);
    if (entry.target_hex) {
      chips.push(
        `<span class="as-pill as-pill-muted"><span style="display:inline-block;width:9px;height:9px;border-radius:2px;background:${esc(entry.target_hex)};vertical-align:middle;margin-right:4px"></span>${esc(entry.target_hex)}</span>`,
      );
    }
    if (entry.role) parts.push(`<div style="font-size:12px"><strong>${esc(entry.role)}</strong></div>`);
    if (chips.length) parts.push(`<div style="display:flex;flex-wrap:wrap;gap:4px">${chips.join('')}</div>`);
    if (entry.review) parts.push(`<div class="as-pill as-pill-gold" style="align-self:flex-start">${esc(entry.review)}</div>`);
    if (entry.route) parts.push(`<div class="as-muted" style="font-size:11px;line-height:1.35">${esc(entry.route)}</div>`);
    if (entry.checks && typeof entry.checks === 'object') {
      const c = entry.checks;
      const metrics = ['seam', 'repeat', 'gradient', 'perspective']
        .filter((k) => c[k] != null)
        .map((k) => `${k} ${c[k]}`)
        .join(' · ');
      if (metrics) {
        const flags = Array.isArray(c.flags) && c.flags.length ? ` · ⚠ ${c.flags.join(', ')}` : '';
        parts.push(`<div class="as-mono" style="font-size:10.5px;color:var(--text-dim)">${esc(metrics + flags)}</div>`);
      }
    }
    if (entry.prompt) {
      parts.push(
        `<details style="font-size:11px"><summary class="as-muted" style="cursor:pointer">Prompt</summary><div style="margin-top:4px;line-height:1.4;color:var(--text-dim)">${esc(entry.prompt)}</div></details>`,
      );
    }
  } else if (info.sourcesAbout) {
    parts.push(`<div class="as-muted" style="font-size:11px;line-height:1.4">${esc(info.sourcesAbout.slice(0, 240))}</div>`);
  }

  if (info.sourcesFile) {
    parts.push(`<div class="as-muted as-mono" style="font-size:10.5px">Provenance: ${esc(info.sourcesFile)}</div>`);
  }

  if (refs.length > 0) {
    parts.push(
      `<div style="margin-top:4px"><div class="as-muted" style="font-size:11px;margin-bottom:3px">Referenced in content/ (${refs.length}):</div>${refs
        .map((r) => `<div class="as-mono" style="font-size:10.5px">${esc(r)}</div>`)
        .join('')}</div>`,
    );
  }

  container.innerHTML = `<div style="display:flex;flex-direction:column;gap:6px;padding:8px;border:1px solid var(--border);border-radius:6px;background:var(--bg)">${parts.join('')}</div>`;
}
