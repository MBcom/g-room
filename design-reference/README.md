# Design reference (UI prototype)

Extracted markup of the original UI prototype. These files are **reference only**:
they were exported from a design tool and depend on its runtime (React + a canvas
runtime) that is not included, so they do not render standalone. The implemented UI
lives in `src/GRoom/wwwroot/`.

| File | Screen | Implemented at |
|---|---|---|
| `admin.html` | Admin portal · room setup (1440×820) | `/admin/` |
| `touch.html` | Room controls · tablet / touchscreen (1280×800) | `/touch/` |
| `doorsign.html` | Door sign · room info, portrait (720×1280) | `/info/` |
| `idle-participants.html` | Participants display · idle (1920×1080) | `/idle/?role=participants` |
| `idle-presentation.html` | Presentation display · idle (1920×1080) | `/idle/?role=presentation` |

All names and e-mail addresses in the sample data are fictitious.
