# Hardware

G-Room has no list of certified devices. This page explains what each part has to do, so you can choose or reuse what you have.

## Room sizes

| Room | Displays | Cameras | Control | Audio |
|---|---|---|---|---|
| Small | One, role Participants | One | Tablet | USB speakerphone |
| Medium | Two: Participants and Presentation | One or two | Touch monitor or tablet | USB speakerphone or ceiling microphone |
| Large or lecture room | Two, for example display and projector | Two: audience and speaker | Touch monitor, plus tablets if needed | Ceiling microphones and room speakers |

In a small room with one display, people and presentation share the screen.

## Room PC

- x86-64 or ARM64. Google Chrome for Linux is an x86-64 build; on ARM64, use Chromium on Debian.
- One video output for each screen, including a touch monitor.
- As a starting point, a recent quad-core CPU and 16 GB of memory. The PC decodes two camera streams while two Chrome windows encode and decode video, so test under load before you mount it.
- Wired network.
- A dedicated machine. The kiosk session takes over the first console, and the browser profiles are signed in to your room accounts.

## Displays

Any monitor, TV or projector works. Full HD at positions 0, 1920 and 3840 is the default. Other sizes and orders can be set in the [screen settings](configuration.md#screens-and-monitors). Turn off sleep timers and automatic input switching on TVs.

## Cameras

You need an IP camera with an RTSP stream. H.264 at 1920 × 1080 and 30 fps is a good choice. USB webcams are not supported at the moment.

PTZ cameras work, but G-Room cannot move them yet. Set a fixed position in the camera's own interface. Presets are on the [roadmap](roadmap.md).

## Microphones and speakers

Every microphone that Linux lists as an audio device can be used, and several can be mixed. Use exactly one place for echo cancellation:

- **All room sound goes through a device with its own echo cancellation**, such as a Shure Stem Hub or a USB speakerphone: turn it off in G-Room.
- **Several microphones are mixed**, or speakers and microphone are separate devices: leave it on.

### Shure Stem

The Stem Hub delivers one room signal, already mixed and with echo cancellation. There are several ways to get it to the PC:

| Connection | Setup in G-Room | When to use it |
|---|---|---|
| USB from the hub to the PC | Local device, source "Stem Hub" | The simplest and most stable way, and the first choice. |
| Dante port of the hub, with a Dante AVIO USB adapter at the PC | Local device, source "Dante AVIO" | The PC cannot stand next to the hub. |
| Dante in AES67 mode, received as RTP multicast | Network: AES67 / RTP | No adapter wanted. The device must support AES67 and the network needs PTP. Check both in Dante Controller first. |
| Unofficial Dante receiver ([Inferno](https://github.com/teodly/inferno)) | Local device | Experiments only. |

You do not need the proprietary Stem control protocol. The [audio settings](configuration.md#audio) describe each option.

## Touch panel and door sign

There are two ways to control the room:

- A **touch monitor on the room PC**, with the role Touch controls.
- A **tablet** with a kiosk browser. It opens a personal address with a token and needs no app.

A door sign works the same way as a tablet, but only displays information.

## Network

| From | To | Port | Purpose |
|---|---|---|---|
| Room PC | Cameras | 554 TCP by default | RTSP |
| Room PC | Internet | 443 TCP, plus the ports Google lists for Meet | Meet and Calendar |
| Admin computers, tablets, door signs | Room PC | 5080 TCP | Admin portal and panels |
| Dante or AES67 device | Room PC | Multicast, 5004 UDP by default | Only for AES67 audio |

Keep cameras and room PCs in a network that guests cannot reach. See [Operations and security](operations.md).
