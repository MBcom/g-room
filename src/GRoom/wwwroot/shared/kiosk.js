// Shared by the touch, door sign and idle pages: API access, dates and translations.
const $ = id => document.getElementById(id);
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));

const TEXT = {
  en: {
    busy: 'Busy', free: 'Free', soon: 'Busy soon', until: t => `until ${t}`, restOfDay: 'for the rest of the day', from: t => `from ${t}`,
    now: 'Now', nowTitle: t => `Now: ${t}`, next: 'Next', nextTitle: t => `Next: ${t}`, today: 'Today', tomorrow: 'Tomorrow',
    privateMeeting: 'Private meeting', noBookings: 'No bookings', videoCall: 'Video call in progress',
    todaysMeetings: 'Today’s meetings', bookings: n => n === 1 ? '1 booking' : `${n} bookings`, noMeetings: 'No meetings today', noLink: 'no Meet link',
    start: 'Start', enterCode: 'Enter code', live: 'Live', mute: 'Mute microphone', unmute: 'Unmute microphone', endMeeting: 'End meeting',
    quieter: 'Quieter', louder: 'Louder', volume: 'Volume', connecting: t => `Connecting to “${t}”…`, connectingHint: 'Cameras and screens are joining the meeting.', ending: 'Ending meeting…',
    cancel: 'Cancel', ok: 'OK', join: 'Join', meetingCode: 'Meeting code', codeLength: 'A Meet code has 10 letters.', clear: 'Clear', backspace: 'Delete last letter',
    failed: 'That did not work', noAccess: 'No access. Check this device’s token in the admin portal.', offline: 'No connection to the room PC', calendarDown: 'Calendar unreachable, showing the last known state',
    startHint: 'Tap Start on the room controls to join the meeting.',
    presentTitle: 'Presentations show up here', presentText: 'As soon as someone in the meeting shares their screen, this display switches to the shared content automatically.',
    fromLaptop: 'Present from your laptop', step1code: 'Join the meeting with the code below. Keep your laptop muted.', step1: 'Join the meeting from your calendar. Keep your laptop muted.',
    step2: 'Click <b>Present now</b> and pick a window or tab.'
  },
  de: {
    busy: 'Belegt', free: 'Frei', soon: 'Gleich belegt', until: t => `bis ${t}`, restOfDay: 'für den Rest des Tages', from: t => `ab ${t}`,
    now: 'Aktuell', nowTitle: t => `Aktuell: ${t}`, next: 'Als Nächstes', nextTitle: t => `Danach: ${t}`, today: 'Heute', tomorrow: 'Morgen',
    privateMeeting: 'Privater Termin', noBookings: 'Keine Buchungen', videoCall: 'Videokonferenz läuft',
    todaysMeetings: 'Termine heute', bookings: n => n === 1 ? '1 Buchung' : `${n} Buchungen`, noMeetings: 'Keine Termine für heute', noLink: 'kein Meet-Link',
    start: 'Starten', enterCode: 'Code eingeben', live: 'Läuft', mute: 'Mikrofon stumm', unmute: 'Mikrofon an', endMeeting: 'Meeting beenden',
    quieter: 'Leiser', louder: 'Lauter', volume: 'Lautstärke', connecting: t => `Verbinde mit „${t}“…`, connectingHint: 'Kameras und Bildschirme werden dem Meeting hinzugefügt.', ending: 'Beende Meeting…',
    cancel: 'Abbrechen', ok: 'OK', join: 'Beitreten', meetingCode: 'Meeting-Code', codeLength: 'Ein Meet-Code hat 10 Buchstaben.', clear: 'Leeren', backspace: 'Letzten Buchstaben löschen',
    failed: 'Das hat nicht geklappt', noAccess: 'Kein Zugriff. Geräte-Token im Admin-Portal prüfen.', offline: 'Keine Verbindung zum Raum-PC', calendarDown: 'Kalender nicht erreichbar, letzter Stand wird angezeigt',
    startHint: 'Meeting an der Raumsteuerung starten.',
    presentTitle: 'Hier erscheinen Präsentationen', presentText: 'Sobald jemand im Meeting den Bildschirm teilt, zeigt dieses Display automatisch den geteilten Inhalt.',
    fromLaptop: 'Vom Laptop präsentieren', step1code: 'Mit dem Code unten beitreten. Laptop stumm lassen.', step1: 'Über den eigenen Kalender beitreten. Laptop stumm lassen.',
    step2: 'Auf <b>Jetzt präsentieren</b> klicken und Fenster oder Tab wählen.'
  }
};
let lang = 'en', T = TEXT.en;

/** Switches the language if needed and fills all [data-t] elements. */
function setLang(l){
  l = TEXT[l] ? l : 'en';
  if (l === lang && document.documentElement.dataset.ready) return false;
  lang = l; T = TEXT[l];
  document.documentElement.lang = l;
  document.documentElement.dataset.ready = '1';
  for (const e of document.querySelectorAll('[data-t]')) e.innerHTML = T[e.dataset.t]; // our own strings only
  return true;
}

const pad = n => String(n).padStart(2, '0');
const hm = d => { d = new Date(d); return `${pad(d.getHours())}:${pad(d.getMinutes())}`; };
const longDate = d => new Date(d).toLocaleDateString(lang === 'de' ? 'de-DE' : 'en-US', { weekday: 'long', day: 'numeric', month: 'long' });
const eventTitle = e => e.private ? T.privateMeeting : e.title ?? T.busy;

// Room tablets send their token from ?token=…; the kiosk on the room PC does not need one
const TOKEN = new URLSearchParams(location.search).get('token');
async function api(path, body){
  const headers = {};
  if (TOKEN) headers['X-Room-Token'] = TOKEN;
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const r = await fetch(path, { method: body === undefined ? 'GET' : 'POST', headers, body: body === undefined ? undefined : JSON.stringify(body), signal: AbortSignal.timeout(30000) });
  const j = r.headers.get('content-type')?.includes('json') ? await r.json() : null;
  if (!r.ok) throw Object.assign(new Error(j?.error || j?.detail || r.statusText), { status: r.status });
  return j;
}
const problemText = e => e.status === 401 ? T.noAccess : T.offline;

document.addEventListener('contextmenu', e => e.preventDefault());
