# Meet selectors

G-Room joins meetings by finding buttons on the Meet page and clicking them. It recognizes them by their labels. If Google changes a label, you update a text pattern in the admin portal. No new version is needed.

## How matching works

The patterns are lists of regular expressions, ignoring case. Each one is compared with the `aria-label`, the `data-tooltip` and the first line of visible text of every visible button. The order is the priority: the first pattern that matches wins.

Meet is always loaded in the language set under **Room** (`?hl=de` or `?hl=en`), so labels do not depend on the account. The patterns that ship with G-Room cover German and English.

| Key | Finds |
|---|---|
| `join` | Join now, ask to join, join here too |
| `leave` | Leave call. Its presence also tells G-Room that the room is in the call |
| `micTurnOn`, `micTurnOff` | Microphone button in either state |
| `camTurnOn`, `camTurnOff` | Camera button in either state |
| `dismiss` | Information dialogs that can be closed |
| `moreOptions`, `changeLayout`, `closeDialog` | The way to the layout dialog |
| `layouts` | Names of the layouts: `Auto`, `Tiled`, `Spotlight`, `Sidebar` |
| `waitingText` | Page text while waiting to be let in |
| `deniedText` | Page text when joining is refused |
| `endedText` | Page text after the meeting has ended |

The `Text` keys are compared with the text of the whole page, not with buttons.

## Signs that a pattern is out of date

- The log says that the Meet preview page was not recognized. This happens 60 seconds after a start if no known button appears. First check that the account is still signed in.
- The room joins, but returns to idle about 15 seconds later. Then `leave` no longer matches.
- The layout does not change, or the Mute button has no effect.

## Update a pattern

1. Open a test meeting on any computer, with the same language in the address: `https://meet.google.com/abc-defg-hij?hl=en`. Use the room account if you can, because Google may show different versions to different accounts.
2. Open the developer tools (F12), select the button and read its `aria-label`.
3. In the admin portal, open **Meet selectors** and add the new label to the right list. Keep the old one, as Google often rolls changes out in stages:

```json
"leave": ["^(Anruf verlassen|Anruf beenden|Leave call|Leave the meeting)"]
```

4. Save. The next meeting uses the new patterns, no restart needed.
5. Run a test meeting.

Anchor patterns with `^`, and with `$` for short labels, so that they do not match unrelated buttons. The file is JSON, so write a backslash as `\\`.

> **Do not add "Switch here" to `join`.** That button moves the call to the second window and removes the first one from the meeting.

## Updates and your own patterns

Once you save in the portal, your version is stored as `meet-selectors.json` in `/var/lib/g-room/` and used instead of the one in the package. New patterns from later releases then no longer apply automatically. To go back to the shipped version, delete your file:

```bash
sudo rm /var/lib/g-room/meet-selectors.json
```

If you find a new label, please [share it](contributing.md#report-a-changed-meet-label), so that everyone gets it with the next release.
