'use strict';
const $ = id => document.getElementById(id);
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const newId = () => Math.random().toString(36).slice(2, 10);
const uniq = a => [...new Set(a.filter(Boolean))];

let cfg = null, dev = { audioSources: [], audioSinks: [], videoDevices: [], monitors: [], chromePath: '' };
let status = null, seen = {}, dirty = false, restartNeeded = false, measuring = false;
const shots = {}; // camera id -> { url } | { error } | { busy }

const ROLE = { Participants: 'Participants (Meet)', Presentation: 'Presentation (Meet)', Calendar: 'Controls (touch)', Info: 'Room info / door sign' };
const isMeet = r => r === 'Participants' || r === 'Presentation';
const PRESETS = {
  'Axis': '/axis-media/media.amp', 'Hikvision': '/Streaming/Channels/101', 'Lumens': '/stream1', 'Panasonic': '/MediaInput/h264', 'PTZOptics': '/1'
};
const RTSP_BASE = 'rtsp://{user}:{pass}@{ip}:{port}';

// ---------- Server ----------
async function api(path, method = 'GET', body){
  const r = await fetch(path, {
    method, headers: body !== undefined ? { 'Content-Type': 'application/json' } : {},
    body: body === undefined ? undefined : typeof body === 'string' ? body : JSON.stringify(body)
  });
  if (!r.ok){
    let m = r.statusText || `HTTP ${r.status}`;
    try { const j = await r.json(); m = j.error || j.detail || j.title || m; } catch {}
    throw new Error(m);
  }
  const ct = r.headers.get('content-type') || '';
  return ct.includes('json') ? r.json() : ct.includes('image') ? r.blob() : r.text();
}
function toast(text, bad){
  const t = $('toast'); t.textContent = text; t.className = `toast show ${bad ? 'bad' : ''}`;
  clearTimeout(t.h); t.h = setTimeout(() => t.classList.remove('show'), bad ? 7000 : 3500);
}
async function save(quiet){
  if (!dirty) { if (!quiet) toast('Nothing to save'); return true; }
  try {
    await api('/api/admin/config', 'PUT', cfg);
    cfg = await api('/api/admin/config');
    dirty = false; restartNeeded = true; render();
    if (!quiet) toast('Saved. Restart services to apply changes to screens, cameras and audio.');
    return true;
  } catch (e) { toast(e.message, true); return false; }
}
/** Runs an action that needs the server to know the current form values. */
const saved = async fn => { if (!dirty || await save(true)) return fn(); };
const touch = () => { dirty = true; shell(); };

// ---------- Form fields bound to configuration objects ----------
let binds = [];
function field(obj, key, label, type = 'text', opts, extra = {}){
  const id = 'f' + binds.length, v = obj[key];
  binds.push({ id, obj, key, type, onchange: extra.onchange });
  const help = extra.help ? `<small>${extra.help}</small>` : '';
  if (type === 'bool') return `<label class="chk ${extra.cls ?? ''}"><input id="${id}" type="checkbox" ${v ? 'checked' : ''}><span>${label}${help}</span></label>`;
  if (type === 'select'){
    const list = opts.map(o => Array.isArray(o) ? o : [o, o]);
    if (!list.some(([val]) => String(val ?? '') === String(v ?? ''))) list.push([v, `${v} (not found)`]);
    return `<label class="lbl ${extra.cls ?? ''}">${label}<select class="in" id="${id}">${list.map(([val, txt]) =>
      `<option value="${esc(val)}" ${String(val ?? '') === String(v ?? '') ? 'selected' : ''}>${esc(txt)}</option>`).join('')}</select></label>`;
  }
  return `<label class="lbl ${extra.cls ?? ''}">${label}<input class="in" id="${id}" type="${type === 'int' ? 'number' : type}" value="${esc(v)}" placeholder="${esc(extra.ph)}" ${type === 'password' ? 'autocomplete="new-password"' : ''}></label>`;
}
function wire(){
  for (const b of binds){
    const el = $(b.id);
    el.addEventListener(b.type === 'bool' || b.type === 'select' ? 'change' : 'input', () => {
      let v = b.type === 'bool' ? el.checked : el.value;
      if (b.type === 'int'){ v = parseInt(el.value, 10); if (Number.isNaN(v)) return; }
      if (b.key === 'cameraId' && v === '') v = null;
      if (b.key === 'daysAhead') v = Number(v);
      b.obj[b.key] = v;
      touch();
      if (b.onchange){ b.onchange(v); render(); }
    });
  }
}

// ---------- Derived state ----------
const enabledCams = () => cfg.cameras.filter(c => c.enabled);
const camState = c => status?.cameras.find(s => s.id === c.id);
const CAM_STATE = { running: ['ok', 'Running'], connecting: ['warn', 'Connecting'], fallback: ['bad', 'No signal, placeholder image'], 'device-missing': ['bad', 'Device missing'] };
const BROWSER_STATE = { starting: ['warn', 'Starting'], running: ['ok', 'Running'], restarting: ['bad', 'Restarting'], stopped: ['', 'Stopped'], 'waiting-for-display': ['warn', 'Waiting for X display'] };
const browserPill = b => pill(...(b.loginMode && b.state === 'running' ? ['warn', 'Sign-in window open'] : BROWSER_STATE[b.state] ?? ['', b.state]));
const displayProblem = () => status?.browsers.find(b => b.state === 'waiting-for-display')?.message;
const pill = (cls, text) => `<span class="pill ${cls}"><i></i>${esc(text)}</span>`;
const sourceName = a => a.kind === 'Aes67Rtp' ? `AES67 ${a.multicastGroup}:${a.port}` : dev.audioSources.find(s => s.name === a.pulseSource)?.description ?? a.pulseSource;

const PROFILES = {
  huddle: { name: 'Huddle room', size: '2–4 seats', summary: '1 screen, 1 camera, room tablet', roles: ['Participants'], cams: 1, tablet: true,
    items: ['1 screen for Meet', '1 camera (USB or IP)', 'Room tablet for controls', 'USB speakerphone'] },
  meeting: { name: 'Meeting room', size: '6–10 seats', summary: '2 screens, 1 camera, room tablet', roles: ['Participants', 'Presentation'], cams: 1, tablet: true,
    items: ['2 screens: participants + presentation', 'PTZ camera over RTSP', 'Room tablet for controls', 'Ceiling microphone'] },
  conference: { name: 'Conference room', size: '10+ seats', summary: '3 screens, 2 cameras, touchscreen', roles: ['Participants', 'Presentation', 'Calendar'], cams: 2, tablet: false,
    items: ['3 screens incl. touch controls', 'PTZ camera + second camera', 'Microphone hub or USB microphone', 'Optional door sign next to the door'] }
};
function profileKey(){
  const roles = cfg.screens.map(s => s.role).filter(r => r !== 'Info').sort().join();
  return Object.keys(PROFILES).find(k => [...PROFILES[k].roles].sort().join() === roles && enabledCams().length === PROFILES[k].cams);
}
function checks(){
  const s = status, cams = enabledCams(), up = cams.filter(c => camState(c)?.state === 'running').length;
  const brs = s?.browsers ?? [], run = brs.filter(b => b.state === 'running').length, login = brs.some(b => b.loginMode);
  return [
    { name: 'Camera streams running', note: cams.length ? `${up} of ${cams.length}` : 'No camera set up', ok: !s ? null : cams.length > 0 && up === cams.length },
    { name: 'Audio chain ready', note: s?.audio ?? '', ok: !s ? null : s.audio.startsWith('ok') },
    { name: 'Screens running', note: displayProblem() ?? (login ? 'Sign-in window is open' : `${run} of ${cfg.screens.length}`), ok: !s ? null : !login && run === cfg.screens.length && run > 0 },
    { name: 'Calendar reachable', note: !s?.calendarEnabled ? 'Turned off' : s.calendarError ?? 'Connected', ok: !s ? null : s.calendarEnabled && !s.calendarError }
  ];
}

// ---------- Room setup steps ----------
const plural = (n, w) => `${n} ${w}${n === 1 ? '' : 's'}`;
const STEPS = [
  { name: 'Room type', hint: () => PROFILES[profileKey()]?.name ?? 'Custom', view: viewType },
  { name: 'Screens', hint: () => `${dev.monitors.length} detected`, view: viewScreens, ok: () => checks()[2].ok },
  { name: 'Cameras', hint: () => plural(enabledCams().length, 'camera'), view: viewCameras, ok: () => checks()[0].ok },
  { name: 'Audio', hint: () => uniq(cfg.audio.inputs.filter(a => a.enabled).map(sourceName))[0] ?? 'No microphone selected', view: viewAudio, ok: () => checks()[1].ok },
  { name: 'Calendar & accounts', hint: () => cfg.calendar.enabled ? 'Room calendar' : 'Turned off', view: viewCalendar, ok: () => checks()[3].ok },
  { name: 'Door sign & displays', hint: () => plural(cfg.panels.filter(p => p.kind === 'Info').length, 'door sign'), view: viewDoor },
  { name: 'Test run', hint: () => 'Check everything', view: viewTest }
];
const title = (h, p) => `<div><h1>${h}</h1><p class="lead">${p}</p></div>`;

function viewType(){
  const cur = profileKey();
  return title('What kind of room is this?', 'Pick a setup to start from. You can adjust everything in the next steps.') + `
    <div class="grid">${Object.entries(PROFILES).map(([k, p]) => `
      <button type="button" class="prof" data-act="profile" data-arg="${k}" aria-pressed="${k === cur}">
        <span class="t">${p.name}<span class="pill">${p.size}</span></span>
        <span class="pic">${p.roles.map(() => '<span></span>').join('')}${p.tablet ? '<span class="tab"></span>' : ''}</span>
        <ul>${p.items.map(i => `<li>${i}</li>`).join('')}</ul>
      </button>`).join('')}</div>
    <div class="card info">
      <svg width="20" height="20" viewBox="0 0 20 20" aria-hidden="true" fill="none" stroke="#1D4ED8" stroke-width="1.8" stroke-linecap="round"><circle cx="10" cy="10" r="8"/><path d="M10 9v5M10 6v.5"/></svg>
      <span>${cur ? `Selected: <b>${PROFILES[cur].name}</b> · ${PROFILES[cur].summary}` : `Custom setup: ${plural(cfg.screens.length, 'screen')}, ${plural(enabledCams().length, 'camera')}`}</span>
    </div>
    <div class="card stack"><h2>Room</h2><div class="grid">
      ${field(cfg, 'roomName', 'Room name')}
      ${field(cfg, 'roomDescription', 'Description', 'text', null, { ph: 'e.g. Floor 2 · 8 seats' })}
      ${field(cfg, 'uiLanguage', 'Language of the room displays', 'select', [['en', 'English'], ['de', 'Deutsch']])}
      ${field(cfg, 'meetLanguage', 'Language of Google Meet', 'select', [['en', 'English'], ['de', 'Deutsch']])}
    </div>
    <details><summary>Meeting behaviour</summary><div class="grid">
      ${field(cfg.meet, 'participantsLayout', 'Layout, participants', 'select', LAYOUTS)}
      ${field(cfg.meet, 'presentationLayout', 'Layout, presentation', 'select', LAYOUTS)}
      ${field(cfg.meet, 'startMinutesBefore', 'Can start … minutes early', 'int')}
      ${field(cfg.meet, 'autoLeaveMinutesAfterEnd', 'Leave … minutes after the end (0 = never)', 'int')}
      ${field(cfg.meet, 'admissionTimeoutSeconds', 'Wait for admission (seconds)', 'int')}
    </div></details>
    <details><summary>System</summary><div class="grid">
      ${field(cfg, 'xDisplay', 'X display')}
      ${field(cfg, 'chromePath', 'Chrome path', 'text', null, { ph: `automatic: ${dev.chromePath}` })}
    </div></details></div>`;
}
const LAYOUTS = [['Tiled', 'Tiled'], ['Spotlight', 'Spotlight'], ['Sidebar', 'Sidebar'], ['Auto', 'Auto'], ['', 'Leave as is']];

const monitorOf = s => dev.monitors.find(m => m.x === s.x && m.y === s.y);
function viewScreens(){
  const free = dev.monitors.filter(m => !cfg.screens.some(s => s.x === m.x && s.y === m.y));
  const roles = [...Object.entries(ROLE), ['', 'not used']];
  const select = (cur, act, arg) => `<label class="lbl">Role<select class="in" data-change="${act}" data-arg="${arg}">${roles.map(([v, t]) => `<option value="${v}" ${v === cur ? 'selected' : ''}>${t}</option>`).join('')}</select></label>`;
  return title('Assign screens', `Detected on the room PC: ${plural(dev.monitors.length, 'screen')}. Give each screen a job. Identify shows each screen’s number in large type for a few seconds.`) + `
    ${displayProblem() ? `<p class="help">${pill('warn', displayProblem())} Turn on the kiosk session on the room PC with <code>sudo g-room-setup-kiosk enable</code> and reboot, or check the X display under Room type › System.</p>` : ''}
    <div class="row"><button type="button" class="btn" data-act="identify">Identify screens</button>
      <button type="button" class="btn" data-act="adopt">Use detected positions</button>
      ${Object.keys(ROLE).filter(r => !cfg.screens.some(s => s.role === r)).map(r => `<button type="button" class="btn" data-act="addScreen" data-arg="${r}">+ ${ROLE[r]}</button>`).join('')}</div>
    <div class="grid">${cfg.screens.map((s, i) => `
      <div class="card stack">
        <div class="mon">${i + 1}</div>
        <div class="help">${esc(monitorOf(s)?.name ?? `Position ${s.x}, ${s.y}`)} · ${s.width} × ${s.height}</div>
        ${select(s.role, 'role', i)}
        ${isMeet(s.role) ? field(s, 'cameraId', 'Camera', 'select', [['', 'none'], ...cfg.cameras.map(c => [c.id, c.name])]) : ''}
        <details><summary>Advanced</summary><div class="grid">
          ${field(s, 'x', 'X', 'int')}${field(s, 'y', 'Y', 'int')}${field(s, 'width', 'Width', 'int')}${field(s, 'height', 'Height', 'int')}
          ${field(s, 'debugPort', 'Debug port', 'int')}
          ${isMeet(s.role) ? field(s, 'micEnabled', 'Microphone', 'bool') + field(s, 'audioOutput', 'Sound output', 'bool') : ''}
        </div></details>
      </div>`).join('')}${free.map(m => `
      <div class="card stack">
        <div class="mon off">–</div><div class="help">${esc(m.name)} · ${m.width} × ${m.height}</div>
        ${select('', 'assign', esc(m.name))}
      </div>`).join('')}</div>
    <p class="help">Only one Meet screen may have microphone and sound, otherwise the room echoes.</p>
    ${devices('Touch', 'Pair a room tablet', 'Room tablet', 'Room tablets control the room: meetings, microphone, volume.')}`;
}

/** Pairing cards for room tablets and door signs. */
function devices(kind, heading, noun, text){
  const list = cfg.panels.filter(p => p.kind === kind);
  return list.map(p => {
    const url = `${location.origin}/${kind === 'Info' ? 'info' : 'touch'}/?token=${p.token}`, last = seen[p.id];
    const on = last && Date.now() - new Date(last) < 90000;
    return `<div class="card dev">${qrSvg(url)}
      <div class="x"><h2>${esc(p.name)}</h2>
        <div>Scan the QR code with the device or open the address in its kiosk browser. Each device has its own token, and you can revoke it here at any time.</div>
        <code>${esc(url.replace(p.token, '••••••••'))}</code>
        <div class="row"><button type="button" class="btn" data-act="copy" data-arg="${esc(url)}">Copy address</button>
          <button type="button" class="btn bad" data-act="delPanel" data-arg="${p.id}">Revoke</button></div></div>
      <span data-seen="${p.id}">${on ? pill('ok', 'Connected') : last ? pill('warn', `Last seen ${new Date(last).toLocaleTimeString()}`) : pill('warn', 'Waiting for device')}</span></div>`;
  }).join('') + `
    <div class="card stack"><h2>${heading}</h2><p class="help">${text}</p>
      <div class="row"><input class="in" style="flex:1 1 220px;width:auto" id="new${kind}" aria-label="Device name" placeholder="Name, e.g. ${noun} 1">
      <button type="button" class="btn pri" data-act="addPanel" data-arg="${kind}">Add device</button></div></div>`;
}

function viewCameras(){
  const targets = cfg.screens.filter(s => isMeet(s.role));
  return title('Connect cameras', 'An IP camera over RTSP, or a USB camera plugged into the room PC. “Test image” shows right away whether the address and credentials are right.') +
    cfg.cameras.map((c, i) => {
      const usb = c.kind === 'Usb', st = CAM_STATE[camState(c)?.state], shot = shots[c.id];
      const preset = Object.keys(PRESETS).find(k => c.rtspUrl === RTSP_BASE + PRESETS[k]) ?? '';
      const devs = uniq([c.device, ...dev.videoDevices.map(d => d.device)]).map(d => [d, d + (dev.videoDevices.find(v => v.device === d)?.name ? ` (${dev.videoDevices.find(v => v.device === d).name})` : '')]);
      const feeds = targets.find(s => s.cameraId === c.id)?.role ?? '';
      return `<div class="card cam">
        <div class="f">
          ${field(c, 'name', 'Name', 'text', null, { cls: 'full' })}
          ${field(c, 'kind', 'Connection', 'select', [['Rtsp', 'IP camera (RTSP)'], ['Usb', 'USB camera']], { cls: usb ? 'full' : '', onchange: () => {} })}
          ${usb ? field(c, 'device', 'USB camera', 'select', devs, { cls: 'full', onchange: v => { c.label = dev.videoDevices.find(d => d.device === v)?.name || c.label; } }) : `
          <label class="lbl">Vendor preset<select class="in" data-change="preset" data-arg="${i}">${['', ...Object.keys(PRESETS)].map(p => `<option value="${p}" ${p === preset ? 'selected' : ''}>${p || 'Custom path'}</option>`).join('')}</select></label>
          ${field(c, 'ip', 'IP address')}${field(c, 'port', 'Port', 'int')}
          ${field(c, 'username', 'User')}${field(c, 'password', 'Password', 'password')}`}
          <label class="lbl full">Feeds<select class="in" data-change="feeds" data-arg="${i}">${[['', 'no screen'], ...targets.map(s => [s.role, ROLE[s.role]])].map(([v, t]) => `<option value="${v}" ${v === feeds ? 'selected' : ''}>${t}</option>`).join('')}</select></label>
          <details class="full"><summary>Advanced</summary><div class="grid">
            ${usb ? '' : field(c, 'rtspUrl', 'RTSP address', 'text', null, { cls: 'full' }) + field(c, 'transport', 'Transport', 'select', ['tcp', 'udp']) + field(c, 'device', 'Virtual camera device', 'select', devs)}
            ${field(c, 'label', 'Camera name in Chrome')}
            ${usb ? '' : field(c, 'width', 'Width', 'int') + field(c, 'height', 'Height', 'int') + field(c, 'fps', 'Frames per second', 'int')}
          </div>${usb ? '' : '<p class="help" style="margin-top:10px">Placeholders: <code>{user}</code> <code>{pass}</code> <code>{ip}</code> <code>{port}</code>. The camera name must match the <code>card_label</code> of the virtual camera.</p>'}</details>
        </div>
        <div class="v">
          <div class="shot ${shot?.error ? 'err' : ''}">${shot?.url ? `<img src="${shot.url}" alt="Test image from ${esc(c.name)}">` : esc(shot?.error ?? (shot?.busy ? 'Fetching image…' : 'Preview after “Test image”'))}</div>
          <div class="row"><button type="button" class="btn pri" data-act="snap" data-arg="${i}" ${shot?.busy ? 'disabled' : ''}>Test image</button>
            <button type="button" class="btn bad" data-act="delCam" data-arg="${i}">Remove</button></div>
          ${field(c, 'enabled', 'Use this camera', 'bool')}
          <div>${!c.enabled ? '' : st ? pill(...st) : ''}</div>
        </div></div>`;
    }).join('') + '<div><button type="button" class="btn" data-act="addCam">+ Camera</button></div>';
}

function viewAudio(){
  const a = cfg.audio;
  return title('Audio', 'Speak in the room: the level shows whether the microphone is coming through.') + `
    <div class="card grid">
      ${field(a, 'outputSink', 'Speakers', 'select', [['', 'System default'], ...dev.audioSinks.map(s => [s.name, s.description])])}
      <div class="row end"><button type="button" class="btn" data-act="tone">Play test tone</button></div>
      <div class="full stack" style="gap:8px"><div class="lbl">Input level</div><div class="meter"><div id="level"></div></div>
        <div class="row"><button type="button" class="btn" data-act="measure">${measuring ? 'Stop' : 'Measure level'}</button><span class="help" id="levelText"></span></div></div>
      ${field(a, 'echoCancel', '<b>Echo cancellation on the PC</b>', 'bool', null, { cls: 'full', help: 'Leave off when the microphone has its own (e.g. Shure Stem Hub).' })}
    </div>` + a.inputs.map((n, i) => `
    <div class="card stack"><div class="head" style="margin:0"><h2>${esc(n.name || 'Microphone')}</h2><button type="button" class="btn bad" data-act="delInput" data-arg="${i}">Remove</button></div>
      <div class="grid">
        ${field(n, 'name', 'Name')}
        ${field(n, 'kind', 'Connection', 'select', [['PulseSource', 'Local device (USB, Dante AVIO)'], ['Aes67Rtp', 'Network: AES67 / RTP']], { onchange: () => {} })}
        ${n.kind === 'PulseSource' ? field(n, 'pulseSource', 'Microphone', 'select', [['', 'Choose…'], ...dev.audioSources.map(s => [s.name, s.description])])
          : field(n, 'multicastGroup', 'Multicast group') + field(n, 'port', 'Port', 'int')}
        ${field(n, 'volumePercent', 'Level in %', 'int')}
        ${field(n, 'enabled', 'Use this microphone', 'bool')}
      </div>
      ${n.kind === 'PulseSource' ? '' : `<details><summary>Advanced</summary><div class="grid">${field(n, 'ip', 'Device IP')}${field(n, 'payloadType', 'Payload type', 'int')}${field(n, 'encoding', 'Encoding', 'select', ['L24', 'L16'])}${field(n, 'sampleRate', 'Sample rate', 'int')}${field(n, 'channels', 'Channels', 'int')}</div></details>`}
    </div>`).join('') + '<div><button type="button" class="btn" data-act="addInput">+ Microphone</button></div>';
}

function viewCalendar(){
  const c = cfg.calendar, meets = cfg.screens.filter(s => isMeet(s.role));
  return title('Calendar & Google accounts', 'The room calendar feeds the controls and the door sign. Each Meet screen needs a signed-in room account.') + `
    <div class="card stack">
      ${field(c, 'enabled', '<b>Show the room calendar</b>', 'bool')}
      <div class="grid">
        ${field(c, 'calendarId', 'Room resource (calendar ID)', 'text', null, { ph: 'c_…@resource.calendar.google.com' })}
        ${field(c, 'impersonateUser', 'Read as user', 'text', null, { ph: 'room account with access to the calendar' })}
        ${field(c, 'serviceAccountJsonPath', 'Service account key (path on the room PC)', 'text', null, { ph: 'service-account.json in the data directory' })}
        <div class="row end"><button type="button" class="btn" data-act="testCal">Test connection</button><span id="calResult">${!status?.calendarEnabled ? '' : status.calendarError ? pill('bad', 'Not reachable') : pill('ok', 'Connected')}</span></div>
      </div>
      <p class="help">Create a service account in Google Cloud, then allow its client ID for the scope <code>https://www.googleapis.com/auth/calendar.readonly</code> in the Admin console under Security › API controls › Domain-wide delegation.</p>
    </div>
    <div class="card flush">${meets.map(s => {
      const b = status?.browsers.find(x => x.role === s.role);
      return `<div class="item"><div class="g"><b>${ROLE[s.role]}</b><div class="help">Sign in once with a keyboard on this screen; the profile is kept.</div></div>
        ${b ? browserPill(b) : pill('warn', 'Not running')}
        <button type="button" class="btn" data-act="login" data-arg="${s.role}">Sign in on screen</button>
        <button type="button" class="btn" data-act="kiosk" data-arg="${s.role}">Back to kiosk</button></div>`;
    }).join('') || '<div class="item">No Meet screen assigned yet.</div>'}</div>
    <p class="help">Two Meet screens work best with two room accounts, for example one for the room and one for its presentation screen.</p>`;
}

function viewDoor(){
  const i = cfg.info;
  return title('Door sign & displays', 'What people see outside the room. Private meetings always show only as “Private meeting”.') + `
    <div class="card grid">
      ${field(i, 'showTitles', 'Show meeting titles', 'bool')}
      ${field(i, 'showOrganizer', 'Show organizer', 'bool')}
      ${field(i, 'daysAhead', 'Days ahead', 'select', [[1, 'Today only'], [2, '2 days'], [3, '3 days'], [5, '5 days'], [7, '7 days'], [14, '14 days']])}
      ${field(i, 'showMeetCode', 'Show the Meet code on the presentation screen', 'bool', null, { help: 'So people in the room can join from a laptop. Never for private meetings.' })}
    </div>
    ${devices('Info', 'Add a door sign', 'Door sign', 'Door signs only show occupancy. They cannot control the room.')}`;
}

function viewTest(){
  return title('Test run', 'Starts a real meeting with every device. Create a meeting in Google Meet and enter its code.') + `
    <div class="card flush" id="checks">${checkRows()}</div>
    <div class="card stack"><div class="row">
      <input class="in" style="flex:1 1 260px;width:auto" id="testCode" aria-label="Meeting code or link" placeholder="abc-defg-hij or Meet link">
      <button type="button" class="btn pri" data-act="testStart">Start test meeting</button>
      <button type="button" class="btn" data-act="testEnd">End meeting</button></div>
      <label class="chk"><input type="checkbox" id="testShort" checked><span>Leave automatically after 60 seconds</span></label>
      <div id="testState">${roomState()}</div></div>`;
}
const checkRows = () => checks().map(k => `<div class="item"><span class="mark ${k.ok === null ? '' : k.ok ? 'ok' : 'warn'}">${k.ok === null ? '…' : k.ok ? '✓' : '!'}</span><span class="g">${k.name}</span><span class="help">${esc(k.note)}</span></div>`).join('');

const STATE = { Idle: ['ok', 'Ready'], Starting: ['warn', 'Joining'], InCall: ['ok', 'In a meeting'], Ending: ['warn', 'Leaving'], Error: ['bad', 'Last meeting failed'] };
const roomState = () => !status ? pill('', 'Loading') : `${pill(...STATE[status.state])} ${status.meeting ? esc(status.meeting.title) : ''} ${status.state === 'Error' ? `<span class="err">${esc(status.error)}</span>` : ''}`;

// ---------- Status & selectors ----------
function viewStatus(){
  return `<main>${title('Status & logs', 'What the room PC is doing right now.')}
    <div id="live">${liveStatus()}</div>
    <div class="card stack"><h2>Restart a single service</h2><div class="row">
      <button type="button" class="btn" data-act="apply" data-arg="audio">Audio</button><button type="button" class="btn" data-act="apply" data-arg="video">Cameras</button><button type="button" class="btn" data-act="apply" data-arg="browsers">Screens</button></div>
      <p class="help">Any of these ends a running meeting.</p></div>
    <div class="card flush"><div class="head" style="padding:16px 24px;margin:0"><h2>Logs</h2><button type="button" class="btn" data-act="logs">Refresh</button></div>
      <div class="logs"><table><tbody id="logs"></tbody></table></div></div></main>`;
}
function liveStatus(){
  const s = status;
  if (!s) return '<div class="card">Loading…</div>';
  const audio = s.audio.startsWith('ok') ? 'ok' : s.audio.startsWith('error') ? 'bad' : 'warn';
  return `<div class="stack" style="gap:20px"><div class="card flush">
      <div class="item"><b class="g">Room</b><span>${roomState()}</span></div>
      <div class="item"><b class="g">Audio</b>${pill(audio, s.audio)}</div>
      <div class="item"><b class="g">Calendar</b>${!s.calendarEnabled ? pill('', 'Turned off') : s.calendarError ? pill('bad', s.calendarError) : pill('ok', 'Connected')}</div></div>
    <div class="card flush"><table><tr><th>Camera</th><th>Device</th><th>Status</th><th>Restarts</th><th>Last message</th></tr>
      ${s.cameras.map(c => `<tr><td>${esc(c.name)}</td><td>${esc(c.device)}</td><td>${pill(...(CAM_STATE[c.state] ?? ['', c.state]))}</td><td>${c.restarts}</td><td class="w help">${esc(c.lastError)}</td></tr>`).join('') || '<tr><td colspan="5">No camera in use</td></tr>'}</table></div>
    <div class="card flush"><table><tr><th>Screen</th><th>Status</th><th>Process</th><th>Restarts</th><th>Last message</th></tr>
      ${s.browsers.map(b => `<tr><td>${ROLE[b.role]}</td><td>${browserPill(b)}</td><td>${b.pid ?? '–'}</td><td>${b.restarts}</td><td class="w help">${esc(b.message)}</td></tr>`).join('') || '<tr><td colspan="5">No screen running</td></tr>'}</table></div></div>`;
}
async function loadLogs(){
  const l = await api('/api/admin/logs');
  if ($('logs')) $('logs').innerHTML = l.map(e => `<tr class="${esc(e.level)}"><td>${new Date(e.time).toLocaleTimeString()}</td><td>${esc(e.level)}</td><td>${esc(e.category)}</td><td>${esc(e.message)}</td></tr>`).join('');
}
function viewSelectors(){
  return `<main>${title('Meet selectors', 'How G-Room finds the buttons in Google Meet.')}
    <div class="card stack"><p>Lists of regular expressions, matched against the label, tooltip and text of Meet’s buttons. When Google changes the interface, look up the new <code>aria-label</code> with the browser’s developer tools and add it here. Changes apply to the next meeting.</p>
    <textarea class="in" id="sel" spellcheck="false" aria-label="Selectors as JSON" disabled></textarea>
    <div><button type="button" class="btn pri" data-act="saveSel">Save selectors</button></div></div></main>`;
}

// ---------- Actions ----------
function defaults(s, role){
  s.role = role;
  s.micEnabled = s.audioOutput = role === 'Participants';
  const cams = enabledCams();
  s.cameraId = role === 'Participants' ? cams[0]?.id ?? null : role === 'Presentation' ? cams[1]?.id ?? null : null;
}
function addScreen(role, m){
  let port = 9301; while (cfg.screens.some(s => s.debugPort === port)) port++;
  const s = { x: m?.x ?? cfg.screens.reduce((v, s) => Math.max(v, s.x + s.width), 0), y: m?.y ?? 0, width: m?.width ?? 1920, height: m?.height ?? 1080, debugPort: port };
  defaults(s, role); cfg.screens.push(s);
}
function addCamera(){
  let n = 0; while (cfg.cameras.some(c => c.device === `/dev/video${10 + n}`)) n++;
  cfg.cameras.push({ id: newId(), name: `Camera ${cfg.cameras.length + 1}`, enabled: true, kind: 'Rtsp', ip: '', port: 554, username: 'admin', password: '',
    rtspUrl: RTSP_BASE + '/stream1', transport: 'tcp', device: `/dev/video${10 + n}`, label: `G-Room Cam ${n + 1}`, width: 1920, height: 1080, fps: 30 });
}
const changed = () => { touch(); render(); };

const ACT = {
  go: a => { location.hash = a; },
  save: () => save(),
  next: async a => { if (!dirty || await save(true)) location.hash = a; },
  profile: k => {
    const p = PROFILES[k];
    const drop = cfg.screens.filter(s => s.role !== 'Info' && !p.roles.includes(s.role));
    if (drop.length && !confirm(`This removes: ${drop.map(s => ROLE[s.role]).join(', ')}. Continue?`)) return;
    cfg.screens = cfg.screens.filter(s => !drop.includes(s));
    while (cfg.cameras.length < p.cams) addCamera();
    cfg.cameras.forEach((c, i) => { c.enabled = i < p.cams; });
    for (const r of p.roles) if (!cfg.screens.some(s => s.role === r)) addScreen(r);
    const pres = cfg.screens.find(s => s.role === 'Presentation');
    if (pres) pres.cameraId = p.cams > 1 ? pres.cameraId ?? cfg.cameras[1].id : null;
    changed();
  },
  identify: () => saved(async () => { toast('Showing numbers on the screens'); await api('/api/admin/screens/identify', 'POST'); }),
  adopt: () => {
    const m = [...dev.monitors].sort((a, b) => a.x - b.x || a.y - b.y);
    if (!m.length) return toast('No monitors detected', true);
    cfg.screens.forEach((s, i) => { const t = m[Math.min(i, m.length - 1)]; Object.assign(s, { x: t.x, y: t.y, width: t.width, height: t.height }); });
    changed(); toast('Positions taken over from left to right');
  },
  addScreen: r => { addScreen(r); changed(); },
  addCam: () => { addCamera(); changed(); },
  delCam: i => { if (!confirm(`Remove ${cfg.cameras[i].name}?`)) return; const [c] = cfg.cameras.splice(i, 1); cfg.screens.forEach(s => { if (s.cameraId === c.id) s.cameraId = null; }); changed(); },
  snap: i => saved(async () => {
    const id = cfg.cameras[i].id;
    if (shots[id]?.url) URL.revokeObjectURL(shots[id].url);
    shots[id] = { busy: true }; render();
    try { shots[id] = { url: URL.createObjectURL(await api(`/api/admin/cameras/${encodeURIComponent(id)}/snapshot`)) }; }
    catch (e) { shots[id] = { error: e.message }; }
    if (!dirty) render();
  }),
  addInput: () => { cfg.audio.inputs.push({ id: newId(), name: `Microphone ${cfg.audio.inputs.length + 1}`, enabled: true, kind: 'PulseSource', pulseSource: '', ip: '', multicastGroup: '239.69.0.1', port: 5004, channels: 1, payloadType: 97, encoding: 'L24', sampleRate: 48000, volumePercent: 100 }); changed(); },
  delInput: i => { cfg.audio.inputs.splice(i, 1); changed(); },
  tone: () => api('/api/admin/audio/test-tone', 'POST').then(() => toast('Test tone played')),
  measure: () => { measuring = !measuring; document.querySelector('[data-act=measure]').textContent = measuring ? 'Stop' : 'Measure level'; if (measuring) measure(); },
  testCal: () => saved(async () => {
    const r = await api('/api/admin/calendar/test', 'POST');
    if ($('calResult')) $('calResult').innerHTML = r.error ? pill('bad', 'Not reachable') : pill('ok', `Connected · ${plural(r.count, 'meeting')} today`);
    if (r.error) toast(r.error, true);
  }),
  login: r => saved(async () => { if (!confirmMeeting()) return; await api(`/api/admin/screens/${r}/login?enable=true`, 'POST'); toast('Sign-in window opened on the screen'); poll(); }),
  kiosk: r => saved(async () => { if (!confirmMeeting()) return; await api(`/api/admin/screens/${r}/login?enable=false`, 'POST'); toast('Kiosk restarted'); poll(); }),
  addPanel: k => { const name = $('new' + k).value; return saved(async () => { await api('/api/admin/panels', 'POST', { name, kind: k }); cfg = await api('/api/admin/config'); render(); toast('Device added'); }); },
  delPanel: id => saved(async () => { if (!confirm('Revoke this device? It loses access immediately.')) return; await api(`/api/admin/panels/${encodeURIComponent(id)}`, 'DELETE'); cfg = await api('/api/admin/config'); render(); }),
  copy: async t => {
    if (navigator.clipboard) await navigator.clipboard.writeText(t);
    else { const a = document.createElement('textarea'); a.value = t; document.body.append(a); a.select(); const ok = document.execCommand('copy'); a.remove(); if (!ok) return prompt('Address', t); } // no clipboard API over plain http
    toast('Address copied');
  },
  testStart: async () => {
    const code = $('testCode').value, short = $('testShort').checked;
    await saved(async () => { await api('/api/meeting/start', 'POST', { code, leaveAfterSeconds: short ? 60 : null }); toast('Joining…'); poll(); });
  },
  testEnd: () => api('/api/meeting/end', 'POST').then(poll),
  apply: part => saved(async () => {
    if (!confirm('This ends a running meeting and restarts the services. Continue?')) return;
    toast('Restarting…');
    await api('/api/admin/apply' + (part ? '?part=' + part : ''), 'POST');
    if (!part) restartNeeded = false;
    shell(); toast('Restarted'); poll();
  }),
  logs: loadLogs,
  saveSel: async () => { await api('/api/admin/selectors', 'PUT', $('sel').value); toast('Selectors saved'); }
};
const confirmMeeting = () => !['InCall', 'Starting'].includes(status?.state) || confirm('This ends the running meeting. Continue?');
const CHANGE = {
  role: (i, v) => {
    const s = cfg.screens[i], other = cfg.screens.find(o => o.role === v);
    if (!v) cfg.screens.splice(i, 1);
    else { if (other) defaults(other, s.role); defaults(s, v); } // swap, so every role stays unique
    changed();
  },
  assign: (name, v) => {
    const m = dev.monitors.find(x => x.name === name), other = cfg.screens.find(s => s.role === v);
    if (other) Object.assign(other, { x: m.x, y: m.y, width: m.width, height: m.height }); else if (v) addScreen(v, m);
    changed();
  },
  preset: (i, v) => { if (v) cfg.cameras[i].rtspUrl = RTSP_BASE + PRESETS[v]; changed(); },
  feeds: (i, v) => { const id = cfg.cameras[i].id; cfg.screens.forEach(s => { if (s.role === v) s.cameraId = id; else if (s.cameraId === id) s.cameraId = null; }); changed(); }
};
document.addEventListener('click', async e => {
  const b = e.target.closest('[data-act]'); if (!b) return;
  try { await ACT[b.dataset.act](b.dataset.arg); } catch (err) { toast(err.message, true); }
});
document.addEventListener('change', e => { const d = e.target.dataset; if (d.change) CHANGE[d.change](d.arg, e.target.value); });

async function measure(){
  while (measuring && $('level')){
    let db = null;
    try { db = (await api('/api/admin/audio/level')).peakDb; } catch {}
    if (!$('level') || !measuring) break;
    $('level').style.width = db === null ? '0' : `${Math.max(0, Math.min(100, (db + 60) / 60 * 100))}%`; // -60 dBFS … 0 dBFS
    $('levelText').textContent = db === null ? 'Nothing recorded. Is the audio service running?' : db < -50 ? `${db} dB: practically silent` : `${db} dB peak`;
    if (db === null) await new Promise(r => setTimeout(r, 1500));
  }
  measuring = false;
}

// ---------- Rendering ----------
const NAV = [['setup', 'Room setup'], ['status', 'Status & logs'], ['selectors', 'Meet selectors']];
const route = () => { const [page, n] = location.hash.slice(1).split('/'); return { page: NAV.some(x => x[0] === page) ? page : 'setup', step: Math.max(0, Math.min(STEPS.length - 1, Number(n) || 0)) }; };

/** Everything outside the form, so polling never disturbs typing. */
function shell(){
  const r = route();
  $('nav').innerHTML = NAV.map(([k, t]) => `<a href="#${k}" ${k === r.page ? 'aria-current="page"' : ''}>${t}</a>`).join('');
  $('conn').className = `pill ${status ? 'ok' : 'bad'}`;
  $('conn').innerHTML = `<i></i>${status ? 'Room PC connected' : 'Room PC not reachable'}`;
  $('apply').classList.toggle('pri', restartNeeded || dirty);
  $('apply').textContent = dirty ? 'Save & restart services' : 'Restart services';
  if ($('steps')) $('steps').innerHTML = STEPS.map((s, i) => {
    const ok = s.ok?.();
    return `<li class="${ok === true ? 'done' : ok === false ? 'warn' : ''}"><button type="button" data-act="go" data-arg="setup/${i}" ${i === r.step ? 'aria-current="step"' : ''}>
      <span class="n">${i !== r.step && ok === true ? '✓' : i !== r.step && ok === false ? '!' : i + 1}</span><span><b>${s.name}</b><small>${esc(s.hint())}</small></span></button></li>`;
  }).join('');
  if ($('dirty')) $('dirty').hidden = !dirty;
}
function render(){
  if (!cfg) return;
  binds = [];
  const r = route(), last = STEPS.length - 1;
  const open = [...document.querySelectorAll('details')].map(d => d.open);
  if (r.page === 'status') $('page').innerHTML = viewStatus();
  else if (r.page === 'selectors') $('page').innerHTML = viewSelectors();
  else $('page').innerHTML = `
    <aside><div><div class="cap" style="font-weight:600">Room</div><div class="room">${esc(cfg.roomName)}</div><div class="cap">${esc(cfg.roomDescription)}</div></div><ol class="steps" id="steps"></ol></aside>
    <main>${STEPS[r.step].view()}
      <div class="foot">${r.step ? `<button type="button" class="btn" data-act="go" data-arg="setup/${r.step - 1}">Back</button>` : '<span></span>'}
        <div class="row"><span class="pill warn" id="dirty" hidden>Unsaved changes</span><button type="button" class="btn" data-act="save">Save</button>
        ${r.step < last ? `<button type="button" class="btn pri" data-act="next" data-arg="setup/${r.step + 1}">Next</button>` : '<button type="button" class="btn pri" data-act="next" data-arg="status">Finish setup</button>'}</div></div>
    </main>`;
  wire(); shell();
  const here = location.hash; // re-rendering the same step keeps expanded sections open
  if (render.key === here) document.querySelectorAll('details').forEach((d, i) => { d.open = !!open[i]; });
  render.key = here;
  loadPage();
}
async function poll(){
  const setup = route().page === 'setup';
  try { status = await api('/api/status'); } catch { status = null; }
  if (!cfg) return;
  if (setup && cfg.panels.length){
    try { seen = Object.fromEntries((await api('/api/admin/panels')).map(p => [p.id, p.lastSeen])); } catch {}
    for (const e of document.querySelectorAll('[data-seen]')){
      const t = seen[e.dataset.seen];
      e.innerHTML = t ? Date.now() - new Date(t) < 90000 ? pill('ok', 'Connected') : pill('warn', `Last seen ${new Date(t).toLocaleTimeString()}`) : pill('warn', 'Waiting for device');
    }
  }
  shell();
  if ($('live')) $('live').innerHTML = liveStatus();
  if ($('checks')) $('checks').innerHTML = checkRows();
  if ($('testState')) $('testState').innerHTML = roomState();
}
/** Fills the parts of a page that come from their own endpoint; every render starts them empty. */
async function loadPage(){
  const p = route().page;
  try {
    if (p === 'status') await loadLogs();
    if (p === 'selectors'){ const t = await api('/api/admin/selectors'); const el = $('sel'); if (el){ el.value = JSON.stringify(t, null, 2); el.disabled = false; } }
  } catch (e) { toast(e.message, true); }
}
function enter(){ measuring = false; render(); scrollTo(0, 0); }
window.addEventListener('hashchange', enter);
window.addEventListener('beforeunload', e => { if (dirty) e.preventDefault(); });

(async () => {
  try {
    [cfg, status] = await Promise.all([api('/api/admin/config'), api('/api/status').catch(() => null)]);
    enter();
    dev = await api('/api/admin/devices');
    if (!dirty && route().page === 'setup') render(); // the other pages do not use device lists
  } catch (e) { toast(e.message, true); }
  const loop = () => poll().finally(() => setTimeout(loop, 4000)); loop();
})();
