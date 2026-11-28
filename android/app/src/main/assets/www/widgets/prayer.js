import {
  I18n, PREVIEW, api, cfg, cfgVersion, configMark, configReadSince,
  fmtClock, h, haptic, icon, localWriteStored, pad, store, toast,
} from '../main.js';
import { W } from '../registry.js';
import { every } from './helpers.js';

const text = (source) => (I18n && I18n.tc ? I18n.tc(source) : source);

let placesPromise = null;
function loadPlaces() {
  if (!placesPromise) {
    placesPromise = api('/prayer/places', 'GET', 5000).catch((err) => {
      placesPromise = null;
      throw err;
    });
  }
  return placesPromise;
}

function fmtPrayerHm(hm) {
  if (!hm || typeof hm !== 'string') return '—';
  const parts = hm.split(':');
  if (parts.length < 2) return hm;
  const hh = Number.parseInt(parts[0], 10);
  const mm = Number.parseInt(parts[1], 10);
  if (!Number.isFinite(hh) || !Number.isFinite(mm)) return hm;
  return fmtClock(hh, mm);
}

function fmtCountdown(ms) {
  const totalSec = Math.max(0, Math.ceil(ms / 1000));
  const hrs = Math.floor(totalSec / 3600);
  const mins = Math.floor((totalSec % 3600) / 60);
  const secs = totalSec % 60;
  if (hrs > 0) return `${hrs}h ${pad(mins)}m ${pad(secs)}s`;
  return `${pad(mins)}:${pad(secs)}`;
}

W.prayer = {
  needs: ['tick'],
  always: true,
  create(box, { o, page, w }) {
    const widgetKey = `${page.id}/${w.id}`;
    const cacheKey = `prayer:${widgetKey}`;
    let data = PREVIEW ? null : store.get(cacheKey, null);
    let pickerOpen = false;
    let saving = false;

    const locBtn = h('button', 'pr-loc-btn');
    locBtn.type = 'button';
    locBtn.setAttribute('aria-label', text('Select region and place'));

    const titleBar = h('div', 'w-title', h('span', 'pr-heading', text('Prayer times')), locBtn);

    const statusBadge = h('div', 'pr-status');
    statusBadge.hidden = true;
    const statusText = h('span', 'pr-status-text');
    const statusTimer = h('span', 'pr-status-timer');
    const statusBar = h('div', 'pr-status-bar', h('i'));
    statusBadge.append(h('div', 'pr-status-row', statusText, statusTimer), statusBar);

    const nextLabel = h('span', 'pr-next-label', text('Next prayer'));
    const nextName = h('strong', 'pr-next-name', '—');
    const nextTime = h('span', 'pr-next-time', '—');
    const nextCd = h('span', 'pr-next-cd', '');
    const hero = h('div', 'pr-hero',
      h('div', 'pr-hero-top', nextLabel, nextCd),
      h('div', 'pr-hero-main', nextName, nextTime));

    const list = h('div', 'pr-list');
    const meta = h('div', 'pr-meta');

    // Inline region & place picker
    const picker = h('div', 'pr-picker');
    picker.hidden = true;
    const modeMyBtn = h('button', 'chip-btn', text('Malaysia'));
    modeMyBtn.type = 'button';
    const modeGlBtn = h('button', 'chip-btn', text('Global'));
    modeGlBtn.type = 'button';
    const modeRow = h('div', 'pr-picker-modes', modeMyBtn, modeGlBtn);

    const regionSel = h('select', 'pr-sel');
    regionSel.setAttribute('aria-label', text('Region'));
    const customRegion = h('input', 'pr-inp');
    customRegion.type = 'text';
    customRegion.placeholder = text('Country / Region');
    customRegion.hidden = true;

    const placeSel = h('select', 'pr-sel');
    placeSel.setAttribute('aria-label', text('Place'));
    const customPlace = h('input', 'pr-inp');
    customPlace.type = 'text';
    customPlace.placeholder = text('City / Place');
    customPlace.hidden = true;

    const cancelBtn = h('button', 'chip-btn', text('Cancel'));
    cancelBtn.type = 'button';
    const saveBtn = h('button', 'chip-btn pr-save', text('Save'));
    saveBtn.type = 'button';
    const pickerActions = h('div', 'pr-picker-actions', cancelBtn, saveBtn);
    picker.append(modeRow, regionSel, customRegion, placeSel, customPlace, pickerActions);

    const body = h('div', 'pr-body', statusBadge, hero, list, meta);
    box.append(titleBar, body, picker);

    const CUSTOM = '\u0001custom';
    let catalog = null;
    let draftMode = (o.mode || 'malaysia') === 'global' ? 'global' : 'malaysia';

    const syncModeButtons = () => {
      modeMyBtn.classList.toggle('active', draftMode === 'malaysia');
      modeGlBtn.classList.toggle('active', draftMode === 'global');
    };

    const fillPlaces = (groups, regionName, keepPlace) => {
      const grp = groups.find((g) => g.region === regionName) || groups[0];
      const items = grp ? grp.places || [] : [];
      const curPlace = keepPlace ? String(data?.place || o.place || '') : '';
      const found = items.find((p) => p.id === curPlace);
      const opts = items.map((p) => {
        const opt = h('option', null, p.label);
        opt.value = p.id;
        if (p.id === (found ? found.id : items[0]?.id)) opt.selected = true;
        return opt;
      });
      if (draftMode === 'global') {
        const customOpt = h('option', null, text('Custom city…'));
        customOpt.value = CUSTOM;
        if (!found && curPlace) customOpt.selected = true;
        opts.push(customOpt);
      }
      placeSel.replaceChildren(...opts);
      if (draftMode === 'global' && !found && curPlace) {
        placeSel.value = CUSTOM;
        customPlace.hidden = false;
        customPlace.value = curPlace;
      } else {
        customPlace.hidden = true;
      }
    };

    const populatePicker = () => {
      syncModeButtons();
      if (!catalog) return;
      const groups = (draftMode === 'malaysia' ? catalog.malaysia : catalog.global) || [];
      const curRegion = String(data?.region || o.region || '');
      const curPlace = String(data?.place || o.place || '');
      const matched = groups.find((g) => g.region === curRegion)
        || groups.find((g) => (g.places || []).some((p) => p.id === curPlace));

      const rOpts = groups.map((g) => {
        const opt = h('option', null, g.region);
        opt.value = g.region;
        if (matched && g.region === matched.region) opt.selected = true;
        return opt;
      });
      if (draftMode === 'global') {
        const otherOpt = h('option', null, text('Other country…'));
        otherOpt.value = CUSTOM;
        if (!matched && curRegion) otherOpt.selected = true;
        rOpts.push(otherOpt);
      }
      regionSel.replaceChildren(...rOpts);

      if (draftMode === 'global' && !matched && curRegion) {
        regionSel.value = CUSTOM;
        customRegion.hidden = false;
        customPlace.hidden = false;
        placeSel.hidden = true;
        customRegion.value = curRegion;
        customPlace.value = curPlace;
      } else {
        customRegion.hidden = true;
        placeSel.hidden = false;
        const pickedRegion = matched ? matched.region : (groups[0]?.region || '');
        regionSel.value = pickedRegion;
        fillPlaces(groups, pickedRegion, true);
      }
    };

    modeMyBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      haptic();
      draftMode = 'malaysia';
      populatePicker();
    });
    modeGlBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      haptic();
      draftMode = 'global';
      populatePicker();
    });

    regionSel.addEventListener('change', () => {
      if (!catalog) return;
      if (regionSel.value === CUSTOM) {
        customRegion.hidden = false;
        customPlace.hidden = false;
        placeSel.hidden = true;
        customRegion.focus();
        return;
      }
      customRegion.hidden = true;
      placeSel.hidden = false;
      const groups = (draftMode === 'malaysia' ? catalog.malaysia : catalog.global) || [];
      fillPlaces(groups, regionSel.value, false);
    });

    placeSel.addEventListener('change', () => {
      if (placeSel.value === CUSTOM) {
        customPlace.hidden = false;
        customPlace.focus();
        return;
      }
      customPlace.hidden = true;
    });

    const setPickerOpen = async (open) => {
      pickerOpen = open;
      picker.hidden = !open;
      body.hidden = open;
      box.classList.toggle('pr-editing', open);
      if (!open) return;
      draftMode = (data?.mode || o.mode || 'malaysia') === 'global' ? 'global' : 'malaysia';
      syncModeButtons();
      try {
        catalog = await loadPlaces();
        populatePicker();
      } catch (_) {
        toast(text('Could not load prayer places'), 'warn', text('Prayer times'), 4);
      }
    };

    locBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      haptic();
      setPickerOpen(!pickerOpen);
    });

    cancelBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      haptic();
      setPickerOpen(false);
    });

    const fetchPrayer = async () => {
      try {
        let query = '/prayer?widget=' + encodeURIComponent(widgetKey);
        if (PREVIEW || !w.id) {
          query += '&mode=' + encodeURIComponent(o.mode || 'malaysia')
            + '&region=' + encodeURIComponent(o.region || '')
            + '&place=' + encodeURIComponent(o.place || '');
        }
        const res = await api(query, 'GET', 8000);
        if (res && Array.isArray(res.prayers)) {
          data = res;
          if (!PREVIEW) store.set(cacheKey, data);
          render();
          return true;
        }
      } catch (_) {
        return false;
      }
      return false;
    };

    const postLocation = (chosenRegion, chosenPlace, version) => {
      const q = `?mode=${encodeURIComponent(draftMode)}`
        + `&region=${encodeURIComponent(chosenRegion)}`
        + `&place=${encodeURIComponent(chosenPlace)}`
        + `&version=${encodeURIComponent(version ?? '')}`;
      return api(`/widget/${encodeURIComponent(page.id)}/${encodeURIComponent(w.id)}/prayer-location${q}`, 'POST', 8000);
    };

    saveBtn.addEventListener('click', async (e) => {
      e.stopPropagation();
      if (saving) return;
      haptic();
      const chosenRegion = regionSel.value === CUSTOM ? customRegion.value.trim() : regionSel.value;
      const chosenPlace = (placeSel.hidden || placeSel.value === CUSTOM) ? customPlace.value.trim() : placeSel.value;
      if (!chosenPlace || (draftMode === 'global' && !chosenRegion)) {
        toast(text('Select a region and place'), 'warn', text('Prayer times'), 4);
        return;
      }
      saving = true;
      saveBtn.disabled = true;
      try {
        if (PREVIEW || !w.id) {
          o.mode = draftMode;
          o.region = chosenRegion;
          o.place = chosenPlace;
          await setPickerOpen(false);
          await fetchPrayer();
          return;
        }
        const mark = configMark();
        let result;
        try {
          result = await postLocation(chosenRegion, chosenPlace, cfgVersion);
        } catch (err) {
          if (err && err.status === 409) {
            const current = await api('/config', 'GET', 8000).catch(() => null);
            result = await postLocation(chosenRegion, chosenPlace, current?.version ?? '');
          } else {
            throw err;
          }
        }
        o.mode = draftMode;
        o.region = chosenRegion;
        o.place = chosenPlace;
        if (!configReadSince(mark)) {
          const pg = (cfg.pages || []).find((p) => p.id === page.id);
          const colon = String(w.id || '').indexOf(':');
          if (colon > 0) {
            const stackId = w.id.slice(0, colon);
            const cardId = w.id.slice(colon + 1);
            const stack = pg?.widgets?.find((x) => x.id === stackId && x.type === 'stack');
            const cards = Array.isArray(stack?.options?.widgets) ? stack.options.widgets : null;
            const card = cards?.find((c, idx) => (c.id || `card-${idx}`) === cardId && c.type === 'prayer');
            if (card) {
              card.options = { ...(card.options || {}), mode: draftMode, region: chosenRegion, place: chosenPlace };
              store.set('cfg', cfg);
            }
          } else {
            const saved = pg?.widgets?.find((x) => x.id === w.id);
            if (saved) {
              saved.options = { ...(saved.options || {}), mode: draftMode, region: chosenRegion, place: chosenPlace };
              store.set('cfg', cfg);
            }
          }
          localWriteStored(result?.version);
        }
        await setPickerOpen(false);
        await fetchPrayer();
      } catch (err) {
        const detail = err?.status ? ` (HTTP ${err.status})` : '';
        toast(text('Could not save prayer location') + detail, 'error', text('Prayer times'), 5);
      } finally {
        saving = false;
        saveBtn.disabled = false;
      }
    });

    const render = () => {
      const nowMs = Date.now();
      const labelText = data?.placeLabel || data?.place || o.place || text('Select place');
      locBtn.replaceChildren(h('span', 'pr-loc-label', labelText), icon('chevron-down', 'pr-loc-ico'));

      if (!data || !Array.isArray(data.prayers) || !data.prayers.length) {
        statusBadge.hidden = true;
        hero.hidden = false;
        nextName.textContent = text('Loading…');
        nextTime.textContent = '—';
        nextCd.textContent = '';
        list.replaceChildren();
        meta.textContent = '';
        return;
      }

      const lockState = data.lockState;
      const lockActive = !!(lockState && lockState.active && lockState.untilUtcMs > nowMs);
      const isPlaying = !lockActive && data.status === 'playing' && !!data.playingPrayer;

      box.classList.toggle('pr-locked', lockActive);
      box.classList.toggle('pr-playing', isPlaying);

      if (lockActive) {
        const remMs = Math.max(0, lockState.untilUtcMs - nowMs);
        const totMs = Math.max(1000, (lockState.totalSec || 600) * 1000);
        const pct = Math.min(100, Math.max(0, ((totMs - remMs) / totMs) * 100));
        statusBadge.hidden = false;
        statusBadge.className = 'pr-status locked';
        statusText.replaceChildren(icon('lock', 'pr-st-ico'), `${text('PC locked')} · ${lockState.prayer || text('Prayer')}`);
        statusTimer.textContent = fmtCountdown(remMs);
        statusBar.firstElementChild.style.width = `${pct.toFixed(1)}%`;
        statusBar.hidden = false;
      } else if (isPlaying) {
        statusBadge.hidden = false;
        statusBadge.className = 'pr-status playing';
        statusText.replaceChildren(icon('bell', 'pr-st-ico'), `${text('Prayer sound playing')} · ${data.playingPrayer}`);
        statusTimer.textContent = data.lockPc ? `${data.lockMinutes || 10}m` : '';
        statusBar.hidden = true;
      } else {
        statusBadge.hidden = true;
      }

      // Compute next prayer live on the client clock between polls
      const obligatory = data.prayers.filter((p) => p.obligatory !== false);
      let next = obligatory.find((p) => p.epochMs > nowMs);
      let nextTomorrow = false;
      if (!next && data.next) {
        next = data.next;
        nextTomorrow = !!data.next.tomorrow || (data.next.epochMs <= nowMs);
      }

      if (next) {
        nextLabel.textContent = nextTomorrow ? text('Next prayer (tomorrow)') : text('Next prayer');
        nextName.textContent = text(next.name);
        nextTime.textContent = fmtPrayerHm(next.time);
        const rem = next.epochMs - nowMs;
        nextCd.textContent = rem > 0 ? `${text('in')} ${fmtCountdown(rem)}` : text('Now');
      } else {
        nextLabel.textContent = text('Next prayer');
        nextName.textContent = '—';
        nextTime.textContent = '—';
        nextCd.textContent = '';
      }

      list.replaceChildren(...data.prayers.map((p) => {
        const isNext = !!(next && !nextTomorrow && p.name === next.name && p.epochMs === next.epochMs);
        const passed = p.epochMs <= nowMs;
        const activeLocked = lockActive && lockState.prayer === p.name;
        const activePlaying = isPlaying && data.playingPrayer === p.name;
        const cls = 'pr-item'
          + (isNext ? ' next' : '')
          + (passed && !activeLocked && !activePlaying ? ' passed' : '')
          + (activeLocked || activePlaying ? ' active' : '')
          + (p.obligatory === false ? ' optional' : '');
        return h('div', cls,
          h('span', 'pr-item-name', text(p.name)),
          h('span', 'pr-item-time', fmtPrayerHm(p.time)));
      }));

      const metaBits = [];
      if (data.hijri) metaBits.push(data.hijri);
      if (data.lockPc) metaBits.push(`${text('Lock')} ${data.lockMinutes || 10}m`);
      if (data.source) metaBits.push(data.source);
      meta.textContent = metaBits.join(' · ');
    };

    // Poll faster (every 2s) when a prayer is near, playing, or locked; otherwise every 30s.
    const poll = every(30_000, fetchPrayer, 10_000);
    let lastFastPoll = 0;

    render();
    poll();

    return {
      update() {
        const now = Date.now();
        const activeOrNear = data && (
          data.status === 'playing' ||
          data.status === 'locked' ||
          (data.next && Math.abs(data.next.epochMs - now) < 90_000)
        );
        if (activeOrNear && now - lastFastPoll >= 2000) {
          lastFastPoll = now;
          fetchPrayer();
        } else {
          poll();
        }
        if (!pickerOpen) render();
      },
    };
  },
};
