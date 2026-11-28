import { I18n, api, h, haptic, icon, pad, toast } from '../main.js';
import { W } from '../registry.js';
import { every, lines } from './helpers.js';

const text = (source) => (I18n && I18n.tc ? I18n.tc(source) : source);

function fmtCountdown(ms) {
  const totalSec = Math.max(0, Math.ceil(ms / 1000));
  const hrs = Math.floor(totalSec / 3600);
  const mins = Math.floor((totalSec % 3600) / 60);
  const secs = totalSec % 60;
  if (hrs > 0) return `${hrs}:${pad(mins)}:${pad(secs)}`;
  return `${pad(mins)}:${pad(secs)}`;
}

W['focus-lock'] = {
  needs: ['tick'],
  always: true,
  create(box, { o }) {
    const defaultMin = Math.min(480, Math.max(1, Number.parseInt(o.defaultMinutes, 10) || 25));
    const presets = lines(o.presets, ['15', '25', '45', '60'])
      .map((x) => Number.parseInt(x, 10))
      .filter((n) => n >= 1 && n <= 480)
      .slice(0, 6);
    const blockTaskbar = o.blockTaskbar !== false;

    let state = { active: false, supported: true, remainingSec: 0, totalSec: 0, untilUtcMs: null, blockedSwitches: 0, blockedCloses: 0, windows: [] };
    let promptOpen = false;
    let busy = false;
    let openWindows = [];
    let selectedHwnds = new Set();

    const pill = h('span', 'fl-pill', text('Off'));
    const titleBar = h('div', 'w-title', h('span', 'fl-heading', text('Focus lock')), pill);

    // Idle view: single trigger button "Force focus mode"
    const triggerBtn = h('button', 'fl-trigger');
    triggerBtn.type = 'button';
    triggerBtn.append(icon('lock', 'fl-btn-ico'), h('span', null, text('Force focus mode')));
    const idleHint = h('div', 'fl-hint', text('Locks your PC to your current open windows and blocks switching or closing them.'));
    const idleView = h('div', 'fl-idle', triggerBtn, idleHint);

    // Prompt view: asks how many minutes + lets user adjust locked windows
    const promptLabel = h('div', 'fl-prompt-label', text('Focus duration (minutes)'));
    const minInput = h('input', 'fl-min-inp');
    minInput.type = 'number';
    minInput.inputMode = 'numeric';
    minInput.min = '1';
    minInput.max = '480';
    minInput.value = String(defaultMin);
    minInput.setAttribute('aria-label', text('Focus duration (minutes)'));

    const presetRow = h('div', 'fl-presets', ...presets.map((m) => {
      const b = h('button', 'chip-btn', `${m}m`);
      b.type = 'button';
      b.addEventListener('click', (e) => {
        e.stopPropagation();
        haptic();
        minInput.value = String(m);
      });
      return b;
    }));

    const winList = h('div', 'fl-win-list');
    const cancelBtn = h('button', 'chip-btn', text('Cancel'));
    cancelBtn.type = 'button';
    const startBtn = h('button', 'chip-btn fl-start', text('Start lock'));
    startBtn.type = 'button';
    const promptView = h('div', 'fl-prompt',
      promptLabel,
      h('div', 'fl-min-row', minInput, presetRow),
      winList,
      h('div', 'fl-actions', cancelBtn, startBtn));
    promptView.hidden = true;

    // Active locked view: live countdown, locked window chips, blocked count, Turn off button
    const timerEl = h('div', 'fl-timer', '00:00');
    const barEl = h('div', 'fl-bar', h('i'));
    const lockedList = h('div', 'fl-locked-list');
    const statsEl = h('div', 'fl-stats');
    const stopBtn = h('button', 'fl-stop');
    stopBtn.type = 'button';
    stopBtn.append(icon('lock-open', 'fl-btn-ico'), h('span', null, text('Turn off focus mode')));
    const activeView = h('div', 'fl-active', timerEl, barEl, lockedList, statsEl, stopBtn);
    activeView.hidden = true;

    box.append(titleBar, idleView, promptView, activeView);

    const renderWinChoices = () => {
      if (!openWindows.length) {
        winList.replaceChildren(h('div', 'fl-empty', text('Locks all currently visible windows automatically.')));
        return;
      }
      winList.replaceChildren(...openWindows.map((w) => {
        const checked = selectedHwnds.has(w.hwnd);
        const cb = h('input', 'fl-cb');
        cb.type = 'checkbox';
        cb.checked = checked;
        cb.addEventListener('change', () => {
          if (cb.checked) selectedHwnds.add(w.hwnd);
          else selectedHwnds.delete(w.hwnd);
        });
        const label = w.app && w.title && w.title.toLowerCase() !== w.app.toLowerCase()
          ? `${w.app} — ${w.title}`
          : (w.title || w.app);
        return h('label', 'fl-win-row' + (w.minimized ? ' min' : ''), cb, h('span', 'fl-win-name', label));
      }));
    };

    const openPrompt = async () => {
      promptOpen = true;
      minInput.value = String(defaultMin);
      openWindows = [];
      selectedHwnds = new Set();
      renderWinChoices();
      render();
      try {
        const res = await api('/focus/windows', 'GET', 5000);
        if (res && Array.isArray(res.windows)) {
          openWindows = res.windows;
          // Pre-select all currently visible (non-minimized) windows (e.g. Brave + VS Code side by side)
          const visible = openWindows.filter((w) => !w.minimized);
          const initial = visible.length ? visible : openWindows.slice(0, 4);
          selectedHwnds = new Set(initial.map((w) => w.hwnd));
          renderWinChoices();
        }
      } catch (_) {}
    };

    const closePrompt = () => {
      promptOpen = false;
      render();
    };

    triggerBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      haptic();
      openPrompt();
    });

    cancelBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      haptic();
      closePrompt();
    });

    startBtn.addEventListener('click', async (e) => {
      e.stopPropagation();
      if (busy) return;
      const mins = Number.parseInt(minInput.value, 10);
      if (!Number.isFinite(mins) || mins < 1 || mins > 480) {
        toast(text('Enter between 1 and 480 minutes'), 'warn', text('Focus lock'), 4);
        return;
      }
      haptic();
      busy = true;
      startBtn.disabled = true;
      try {
        const hwnds = [...selectedHwnds].join(',');
        const q = `?minutes=${encodeURIComponent(String(mins))}`
          + (hwnds ? `&hwnds=${encodeURIComponent(hwnds)}` : '')
          + `&blockTaskbar=${blockTaskbar ? 'true' : 'false'}`;
        const res = await api('/focus/start' + q, 'POST', 8000);
        if (res && res.active) {
          state = res;
          promptOpen = false;
          render();
        } else {
          toast(res?.error || text('Could not start focus mode'), 'error', text('Focus lock'), 5);
        }
      } catch (err) {
        const detail = err?.status ? ` (HTTP ${err.status})` : '';
        toast(text('Could not start focus mode') + detail, 'error', text('Focus lock'), 5);
      } finally {
        busy = false;
        startBtn.disabled = false;
      }
    });

    stopBtn.addEventListener('click', async (e) => {
      e.stopPropagation();
      if (busy) return;
      haptic();
      busy = true;
      stopBtn.disabled = true;
      try {
        const res = await api('/focus/stop', 'POST', 8000);
        if (res) state = res;
        else state = { ...state, active: false, untilUtcMs: null, remainingSec: 0, windows: [] };
        render();
      } catch (_) {
        toast(text('Could not turn off focus mode'), 'error', text('Focus lock'), 4);
      } finally {
        busy = false;
        stopBtn.disabled = false;
      }
    });

    const fetchState = async () => {
      try {
        const res = await api('/focus', 'GET', 5000);
        if (res && typeof res.active === 'boolean') {
          state = res;
          if (state.active) promptOpen = false;
          render();
          return true;
        }
      } catch (_) {
        return false;
      }
      return false;
    };

    const render = () => {
      const nowMs = Date.now();
      const active = !!(state.active && (!state.untilUtcMs || state.untilUtcMs > nowMs));
      box.classList.toggle('fl-on', active);

      idleView.hidden = active || promptOpen;
      promptView.hidden = active || !promptOpen;
      activeView.hidden = !active;

      if (active) {
        pill.textContent = text('Locked');
        pill.className = 'fl-pill on';
        const remMs = state.untilUtcMs ? Math.max(0, state.untilUtcMs - nowMs) : (state.remainingSec || 0) * 1000;
        const totMs = Math.max(1000, (state.totalSec || 60) * 1000);
        const pct = Math.min(100, Math.max(0, ((totMs - remMs) / totMs) * 100));
        timerEl.textContent = fmtCountdown(remMs);
        barEl.firstElementChild.style.width = `${pct.toFixed(1)}%`;

        const wins = Array.isArray(state.windows) ? state.windows : [];
        lockedList.replaceChildren(...wins.slice(0, 6).map((w) => {
          const btn = h('button', 'fl-chip fl-chip-btn', w.app || w.title);
          btn.type = 'button';
          btn.addEventListener('click', (e) => {
            e.stopPropagation();
            haptic();
            api('/focus/switch?hwnd=' + encodeURIComponent(String(w.hwnd)), 'POST', 5000).catch(() => {});
          });
          return btn;
        }));
        if (wins.length > 6) lockedList.append(h('span', 'fl-chip', `+${wins.length - 6}`));

        const sw = state.blockedSwitches || 0;
        const cl = state.blockedCloses || 0;
        statsEl.textContent = `${text('Blocked')}: ${cl} ${text('closes')} · ${sw} ${text('switches')}`;
      } else {
        pill.textContent = state.supported === false ? text('Windows only') : text('Off');
        pill.className = 'fl-pill';
        triggerBtn.disabled = state.supported === false;
      }
    };

    const slowPoll = every(10_000, fetchState, 5_000);
    let lastFast = 0;

    render();
    slowPoll();

    return {
      update() {
        const now = Date.now();
        if (state.active && now - lastFast >= 2000) {
          lastFast = now;
          fetchState();
        } else {
          slowPoll();
        }
        if (!promptOpen) render();
      },
    };
  },
};
