// Theme switch
const root = document.documentElement;
const themeButton = document.querySelector('.theme');
themeButton.hidden = false;
themeButton.addEventListener('click', () => {
  const dark = root.dataset.theme ? root.dataset.theme === 'dark' : matchMedia('(prefers-color-scheme: dark)').matches;
  root.dataset.theme = dark ? 'light' : 'dark';
  try { localStorage.setItem('theme', root.dataset.theme); } catch {}
});

// Copy buttons in the docs
if (navigator.clipboard) {
  for (const block of document.querySelectorAll('.code')) {
    const b = document.createElement('button');
    b.type = 'button';
    b.textContent = 'Copy';
    b.addEventListener('click', async () => {
      try { await navigator.clipboard.writeText(block.querySelector('code').textContent.trimEnd()); b.textContent = 'Copied'; }
      catch { b.textContent = 'Copy failed'; }
      setTimeout(() => { b.textContent = 'Copy'; }, 1600);
    });
    block.append(b);
  }
}

// Room demo on the landing page: idle, joining, live
const room = document.querySelector('.room');
if (room) {
  const $ = (s) => room.querySelector(s);
  const say = $('[data-say]');
  let timer, seconds;
  const set = (state, text) => { room.dataset.state = state; say.textContent = text; };
  const clock = () => { $('[data-timer]').textContent = `${String(Math.floor(seconds / 60)).padStart(2, '0')}:${String(seconds % 60).padStart(2, '0')}`; };
  const mute = (on) => { room.dataset.muted = on; $('[data-mute]').textContent = on ? 'Unmute' : 'Mute'; };

  $('[data-start]').addEventListener('click', () => {
    clearTimeout(timer);
    set('joining', 'Joining the meeting on both displays');
    timer = setTimeout(() => {
      seconds = 0; clock(); mute(false);
      set('live', 'In the meeting. Participants on the left display, presentation on the right.');
      $('[data-end]').focus({ preventScroll: true });
      timer = setInterval(() => { seconds++; clock(); }, 1000);
    }, 1300);
  });
  $('[data-mute]').addEventListener('click', () => mute(room.dataset.muted !== 'true'));
  $('[data-end]').addEventListener('click', () => {
    clearInterval(timer);
    set('idle', 'Meeting ended. The displays are idle again.');
    $('[data-start]').focus({ preventScroll: true });
  });
  $('[data-start]').disabled = false;
}
