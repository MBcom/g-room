# Development

G-Room is a .NET 8 application without NuGet dependencies. The pages are plain HTML, CSS and JavaScript. You can work on most of it without a camera, a microphone or a second monitor.

## What you need

- The .NET 8 SDK
- Google Chrome or Chromium
- For the parts that touch hardware: `ffmpeg`, `v4l2loopback`, PipeWire and `pactl`
- For virtual monitors: Xvfb (package `xvfb`) and a small window manager such as `openbox`

## Run it

```bash
git clone https://github.com/MBcom/g-room.git
cd g-room
GROOM_DATA="$PWD/data" GROOM_ADMIN_PASSWORD=dev dotnet run --project src/GRoom
```

Open `http://localhost:5080/admin/` and sign in as `admin` with the password `dev`. `GROOM_DATA` is where configuration and browser profiles go. Do not commit that folder: it can contain passwords and signed-in profiles.

Missing hardware is not fatal. Cameras and audio show an error in the status, and the rest keeps working.

## Three virtual monitors

One wide virtual screen stands in for three Full HD monitors side by side. The default screen positions 0, 1920 and 3840 fit it:

```bash
Xvfb :99 -screen 0 5760x1080x24 &
DISPLAY=:99 openbox &
```

Then set the X display to `:99` in the admin portal under **Room**, save and apply. To see the result:

```bash
ffmpeg -f x11grab -video_size 5760x1080 -i :99 -frames:v 1 screens.png
```

Enter the positions by hand if you change them, since the virtual screen counts as a single monitor.

## A camera without a camera

Create a virtual device and feed it a test pattern to try out Chrome:

```bash
sudo modprobe v4l2loopback video_nr=10 card_label="G-Room Cam 1" exclusive_caps=1
ffmpeg -re -f lavfi -i testsrc2=size=1920x1080:rate=30 \
  -vf format=yuv420p -f v4l2 /dev/video10
```

To test the whole camera path instead, publish a test stream to a local RTSP server and enter its address in the portal. G-Room writes to the device itself then, so stop the command above.

## Test the Meet agent with a mock page

`meet-agent.js` holds the logic that finds and clicks buttons. You do not need a real meeting to test it. A page with the right labels is enough.

Save this as `mock.html`:

```html
<!doctype html>
<title>Mock Meet</title>
<button aria-label="Turn off microphone"
  onclick="this.setAttribute('aria-label', 'Turn on microphone')">Mic</button>
<button aria-label="Turn off camera">Camera</button>
<button onclick="document.body.innerHTML =
  '<button aria-label=\'Leave call\'>Leave</button>'">Join now</button>
```

Save this as `mock-test.mjs`. It connects over CDP, as the controller does, and repeats the join step until the page is in the call. It needs Node.js 22 or later:

```js
import { readFileSync } from 'node:fs';

const assets = 'src/GRoom/Assets';
const agent = readFileSync(`${assets}/meet-agent.js`, 'utf8');
const selectors = readFileSync(`${assets}/meet-selectors.json`, 'utf8');
const want = JSON.stringify({ mic: false, cam: true });

const tabs = await (await fetch('http://127.0.0.1:9399/json')).json();
const ws = new WebSocket(tabs.find((t) => t.type === 'page').webSocketDebuggerUrl);
await new Promise((resolve) => ws.addEventListener('open', resolve));

let id = 0;
const evaluate = (expression) => new Promise((resolve) => {
  const call = ++id;
  ws.addEventListener('message', function listen(event) {
    const message = JSON.parse(event.data);
    if (message.id !== call) return;
    ws.removeEventListener('message', listen);
    resolve(message.result.result.value);
  });
  ws.send(JSON.stringify({ id: call, method: 'Runtime.evaluate',
    params: { expression, returnByValue: true, awaitPromise: true } }));
});

let state = '';
for (let i = 0; i < 10 && state !== 'in-call'; i++) {
  state = (await evaluate(`${agent}\n__mr.step(${selectors}, ${want})`)).s;
  console.log(state);
}
ws.close();
process.exitCode = state === 'in-call' ? 0 : 1;
```

Run both:

```bash
google-chrome --headless --remote-debugging-port=9399 \
  --user-data-dir=/tmp/mock-profile "file://$PWD/mock.html" &
sleep 2
node mock-test.mjs
```

The output is `mic-off`, `clicked-join`, `in-call`. Change the labels in the mock page to reproduce a change in Meet, or extend it with a waiting room or a dialog.

## Project layout

| Path | Content |
|---|---|
| `src/GRoom/` | The application: services, configuration, API and pages |
| `src/GRoom/Assets/` | Scripts injected into Meet, and the default selectors |
| `tests/` | Automated tests |
| `packaging/` | Debian package |
| `design-reference/` | Designs for the screens |
| `docs/` | Installation guide and screenshots |
| `site/` | This website |

To build the Debian package, see [Installation](../../docs/install.md). For the website, see its [README](../README.md).
