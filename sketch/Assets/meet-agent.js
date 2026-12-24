// DOM-Automation für Google Meet. Wird bei jedem Poll per Runtime.evaluate (neu) definiert.
// Alle Selektoren kommen als Regex-Listen aus meet-selectors.json, damit UI-Änderungen von Google
// ohne Rebuild angepasst werden können. Gematcht wird auf aria-label, data-tooltip und sichtbaren Text.
window.__mr = (() => {
  const CANDIDATES = 'button,[role="button"],[role="menuitem"],[role="menuitemradio"],[role="radio"],[role="option"],label,a';
  const visible = (e) => {
    if (!e || e.closest('[aria-hidden="true"]')) return false;
    const r = e.getBoundingClientRect();
    if (r.width < 2 || r.height < 2) return false;
    const st = getComputedStyle(e);
    return st.visibility !== 'hidden' && st.display !== 'none' && st.opacity !== '0';
  };
  const labels = (e) => [
    e.getAttribute('aria-label') || '',
    e.getAttribute('data-tooltip') || '',
    (e.innerText || '').trim().split('\n')[0]
  ].filter(Boolean);
  const rx = (pats) => (pats || []).map(p => new RegExp(p, 'i'));

  function find(pats) {
    const rs = rx(pats);
    const els = [...document.querySelectorAll(CANDIDATES)].filter(visible);
    for (const r of rs) for (const e of els) if (labels(e).some(l => r.test(l))) return e;
    return null;
  }
  function hasText(pats) {
    const t = document.body ? document.body.innerText : '';
    return rx(pats).some(r => r.test(t));
  }
  function click(pats) {
    const e = find(pats);
    if (!e || e.disabled || e.getAttribute('aria-disabled') === 'true') return false;
    e.click();
    return true;
  }
  const sleep = (ms) => new Promise(r => setTimeout(r, ms));

  // Ein Schritt der Join-State-Machine. want = { mic: bool, cam: bool }
  function step(sel, want) {
    if (find(sel.leave)) return { s: 'in-call' };
    if (hasText(sel.deniedText)) return { s: 'denied' };
    if (hasText(sel.endedText)) return { s: 'ended' };
    if (click(sel.dismiss)) return { s: 'dismissed' };
    if (want.mic === false && click(sel.micTurnOff)) return { s: 'mic-off' };
    if (want.mic === true && click(sel.micTurnOn)) return { s: 'mic-on' };
    if (want.cam === false && click(sel.camTurnOff)) return { s: 'cam-off' };
    if (want.cam === true && click(sel.camTurnOn)) return { s: 'cam-on' };
    if (hasText(sel.waitingText)) return { s: 'waiting' };
    for (const group of sel.join) {
      if (click([group])) return { s: 'clicked-join', which: group };
    }
    return { s: 'loading', title: document.title };
  }

  async function setLayout(sel, name) {
    const target = (sel.layouts || {})[name];
    if (!target) return 'unknown-layout';
    if (!click(sel.moreOptions)) return 'no-more-options';
    await sleep(600);
    if (!click(sel.changeLayout)) { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' })); return 'no-change-layout'; }
    await sleep(900);
    const ok = click(target);
    await sleep(400);
    click(sel.closeDialog) || document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    return ok ? 'ok' : 'layout-not-found';
  }

  function state(sel) {
    return {
      inCall: !!find(sel.leave),
      micOn: !!find(sel.micTurnOff),
      camOn: !!find(sel.camTurnOff),
      ended: hasText(sel.endedText),
      title: document.title,
      url: location.href
    };
  }

  function setMic(sel, on) { return on ? click(sel.micTurnOn) : click(sel.micTurnOff); }
  function leave(sel) { return click(sel.leave); }

  return { find, hasText, click, step, setLayout, state, setMic, leave };
})();
true;
