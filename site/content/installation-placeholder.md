# Installation

The full installation guide is written together with the Debian package and will appear here as soon as it is part of the main branch. Until then, look for it on the [releases page](https://github.com/MBcom/g-room/releases).

In short, on Debian 12, Debian 13 or Ubuntu 24.04:

1. Install the headers for your kernel (`linux-headers-$(uname -r)`) and Google Chrome.
2. Download the package from the [latest release](https://github.com/MBcom/g-room/releases/latest).
3. Install it:

```bash
sudo apt install ./g-room_<version>_amd64.deb
```

Then open `http://<room-pc>:5080/admin/` and continue with [Configuration](configuration.md).
