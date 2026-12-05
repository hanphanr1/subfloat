# SubFloat — Design Contract

Mode: **Operate** — precision and restraint. The overlay is the product and must disappear into the content.

The category default is a grey settings dialog plus white text in a stark black box; its predictable opposite is neon gamer glass. SubFloat is neither: one classic subtitle amber accent used once per view, captions seated on a quiet plate that guarantees contrast, and flat dark neutral chrome that stays light on CPU and RAM.

---

## 1. Colour tokens

Dark theme is the default. Light theme and Windows high-contrast mode are supported.

| Token | Dark | Light | Use |
|---|---|---|---|
| `background` | `#121214` | `#FAFAFA` | window base |
| `surface` | `#18181B` | `#FFFFFF` | cards, nav |
| `elevated` | `#1F1F23` | `#FFFFFF` | menus' parent panels, headers |
| `popover` | `#27272A` | `#FFFFFF` | menus, dialogs, tray menu |
| `foreground` | `#ECECEF` | `#18181B` | primary text (15.0:1 on surface) |
| `muted-foreground` | `#A1A1AA` | `#5B5B64` | secondary text (6.9:1 / 6.4:1) |
| `border` | white 8 % | `#E4E4E7` | hairlines, only where needed |
| `input` | white 12 % | `#D4D4D8` | field borders |
| `accent` | `#F2B84B` | `#8A5A00` | the one accent: primary action, focus ring, active nav, live indicator (9.9:1 / 5.7:1) |
| `accent-foreground` | `#1A1303` | `#FFFFFF` | text on accent |
| `success` | `#5CC79A` | `#0F7B53` | status, always with icon + label |
| `warning` | `#E8956A` | `#B4530F` | status (orange, so it cannot be confused with the amber accent) |
| `destructive` | `#EF8A80` | `#C0362C` | errors, delete |

### Token rules

- **No raw values outside token dictionaries:** zero raw hex colours, font sizes, radii, or durations in feature XAML (enforced by automated XAML scan).
- **One accent hue:** classic subtitle amber (`#F2B84B` dark / `#8A5A00` light) is the only accent hue per view. Warning intentionally uses orange (`#E8956A` / `#B4530F`) so it cannot be confused with the accent.
- **Flat dark elevation:** elevation in dark mode is communicated by lighter neutral surfaces (`#121214` → `#18181B` → `#1F1F23` → `#27272A`), never heavy shadows.
- **Never colour alone:** every status indicator pairs colour with an icon and text label; tray icons differ by geometry/shape, not colour alone.

---

## 2. Typography

### Chrome typography

- **Font stack:** `Segoe UI Variable Text` → `Segoe UI` (system fonts, Windows 11 → Windows 10).
- **Tabular figures:** mandatory for file sizes, percentages, latency read-outs, and timestamps so live numbers never jitter horizontally.

| Role | Size / line height | Weight |
|---|---|---|
| Micro / helper / timestamp | `12/18` | Regular |
| Body | `14/21` | Regular |
| Body emphasis / label | `14/21` | Medium |
| Section heading | `16/24` | Medium |
| Page title | `20/28` | SemiBold |
| Display / primary figure | `28/34` | SemiBold |

### Caption typography

- **Default caption font:** bundled **Be Vietnam Pro** (SIL OFL 1.1; Medium + SemiBold).
- **Fallback stack:** `Segoe UI`, `Yu Gothic UI`, `Malgun Gothic`, `Microsoft YaHei UI`.
- **User customisation:** the user may choose any installed font.
- **Diacritic and script coverage:** an automated test verifies that the default caption font (`Be Vietnam Pro`) and `Segoe UI` cover every Vietnamese letter with every tone mark (upper and lower case, 134 precomposed letters) and that the fallback stack resolves Japanese (`ja`), Korean (`ko`), and Chinese (`zh`) samples.
- **High-DPI safety:** Vietnamese strings with long words and stacked tone marks must never clip at 100 %, 150 %, or 200 % Windows scaling.

---

## 3. Space, layout, and radii

### Spacing scale (4 px base)

`4, 8, 12, 16, 20, 24, 32, 40, 48, 64` px.

### Corner radii

| Radius | Use |
|---|---|
| 6 px | chips |
| 8 px | buttons, inputs |
| 10 px | cards, caption plate |
| 16 px | dialogs |

### Layout proportions and accessibility

- **Rows:** 40 px standard row height (lists, settings rows, history rows).
- **Navigation rail / sidebar:** 240 px wide, visually dimmer than the content surface.
- **Grouping rhythm:** gap between distinct groups must be ≥ 2× the gap inside a group.
- **Keyboard focus:** every interactive control is reachable by keyboard and shows a visible 2 px focus ring in `accent`.
- **Pointer targets:** minimum 24 px hit target on every interactive control.
- **Non-drag alternatives:** every drag interaction (such as moving the unlocked overlay) has a non-drag settings equivalent (position presets).

---

## 4. Motion (WPF)

Motion serves orientation and restraint while keeping CPU and rendering overhead minimal.

### Core rules

- **Compositor-only properties:** animate `Opacity` and `RenderTransform` only. Never animate `Width`, `Height`, or `Margin` (0 animated layout properties).
- **Easing curves (WPF `KeySpline`):**
  - Enter: `0.23,1,0.32,1`
  - On-screen move: `0.77,0,0.175,1`
  - No bounce.
- **Interruptibility:** specify no `From` values on animations so every transition retargets smoothly from its current value.
- **Hard duration ceiling:** 0 animations over 300 ms.

### Chrome durations

| Interaction | Duration | Rule |
|---|---|---|
| Press feedback | 120 ms | subtle scale/opacity response |
| Popover / menu | 160 ms | exit slightly faster than enter |
| Page / dialog transition | ≤ 280 ms | exit slightly faster than enter |
| Loading spinner | 200 ms delay, 400 ms minimum visible | avoids flash on fast model loads |

### Caption motion

- **In-line text updates:** text inside a line changes **instantly**. Partial hypotheses update many times per second and must never animate. Final segment revisions also swap text without motion.
- **Line-level transitions only:**
  - New line enters: fade in with 6 px rise over 150 ms.
  - Line 2 promotes to line 1: slide over 150 ms.
  - Line expires: fade out over 120 ms.
  - Unstable tail settles: sits at 60 % opacity and settles to 100 % over 120 ms.
- **Geometry caching:** caption outline/text geometry is cached per line so updates do not rebuild unchanged lines on every frame.

### Hotkey actions and reduced motion

- **Hotkey-triggered actions:** show/hide (`Ctrl+Alt+C`), lock/unlock (`Ctrl+Alt+L`), mode cycle (`Ctrl+Alt+M`), and pause/resume (`Ctrl+Alt+P`) are **instant** — keyboard actions do not animate. The status pill may fade.
- **Reduced motion:** when Windows "Show animations" is off or SubFloat's reduced-motion setting is enabled, all durations become 0 ms except opacity fades ≤ 80 ms.

---

## 5. Overlay readability and window behaviour

### Line hierarchy and layout stability

| Line | Colour | Weight | Size | Placement |
|---|---|---|---|---|
| Translation line (primary) | `#FAFAFA` | SemiBold | `S` (default 28 px at 1080p; range 16–64 px) | below |
| Source line (secondary) | `#D4D4D8` | Medium | `0.8 × S` | above |

- **Line cap:** at most 2 lines per language.
- **Reserved slots (0 layout shift):** slots are reserved strictly by mode — **Source** (2 lines), **Translation** (2 lines), **Dual** (2 + 2 lines). Overlay height depends only on mode and font size, never on text content.
- **Line stability:** width is measured in cells (East Asian wide = 2). Greedy fill with hysteresis ensures a word placed on line 1 never moves back to line 2; when line 2 fills, line 2 promotes to line 1 (the only caption motion).
- **Display timing:** minimum display 1.2 s; expires after `clamp(2.5 s, chars × 60 ms, 7 s)` without new text. Same source and target language renders source-only with no translation call.

### Plate, outline, and measured contrast

- **Plate fill:** `#121214`
- **Plate radius:** 10 px
- **Plate padding:** 12/16 px (12 px vertical, 16 px horizontal)
- **Default plate opacity:** 72 % (`0.72`)
- **Measured worst-case contrast** (pure white `#FFFFFF` behind the plate at 72 % opacity):
  - Translation line (`#FAFAFA`): **7.2:1**
  - Source line (`#D4D4D8`): **5.1:1**
- **Text outline and shadow:** 2 px outline at 1080p (scales with font size), near-black, plus a soft shadow.
- **Forced-outline safety rule:** **whenever plate opacity is below 70 % (`< 0.70`), the outline is forced on**, keeping both lines ≥ 4.5:1 on any background.
- **Backdrop verification:** an automated screenshot contrast probe verifies readability across 3 backdrops — dark, white, and busy.

### Locked vs unlocked overlay

| State | Visual chrome | Interaction |
|---|---|---|
| **Locked** (default) | No border, no chrome | Fully click-through (`WS_EX_TRANSPARENT`) so video and game controls underneath remain clickable |
| **Unlocked** | 1 px dashed amber (`accent`) frame, corner grips, compact bar with `"Kéo để di chuyển"` / `"Drag to move"` and a lock button (`"Khóa vị trí"` / `"Lock position"`) | Drag anywhere; snaps to screen edges and centre within 8 px. Position presets in Settings provide the non-drag alternative |

### Win32 window contract

- **Extended styles (always):** `WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`
- **Extended styles (when locked):** `+ WS_EX_TRANSPARENT`
- **Focus:** never takes focus and never becomes the foreground window.
- **Bounds:** sized strictly to the caption block, never the full screen.
- **DPI and multi-monitor:** Per-Monitor-V2 DPI aware; remembers placement per monitor and falls back to bottom-centre of the primary monitor when a saved monitor is disconnected.

---

## 6. Application states and tray contract

Every state ships with copy in both Vietnamese (`vi`) and English (`en`), a distinct icon (differing by shape, not colour alone), and a clear way forward.

| State | Overlay | Tray / main window |
|---|---|---|
| **No model yet** | hidden | Setup window: choose language → choose models (size, licence, download) → hear test → done |
| **Downloading** | hidden, or captions if ASR is ready | progress bar, bytes, speed, ETA, pause/resume, "verifying" step, licence link |
| **Loading model** | pill `"Đang nạp mô hình…"` (`"Loading model…"`) | spinner delayed 200 ms, min visible 400 ms |
| **Listening** | captions | amber live dot + `"Đang nghe"` (`"Listening"`) |
| **Silence** | empty (pill `"Đang nghe…"` / `"Listening…"` for the first 3 s only) | idle icon |
| **Paused** | pill `"Đã tạm dừng"` (`"Paused"`) (persistent) | paused icon (two bars), resume action |
| **Slow** | captions continue | hint: switch to a smaller model, one click |
| **Translation unavailable** | source line + small badge | reason + fix (download model / check endpoint / test connection) |
| **Error** (no device, model corrupt, endpoint refused, hotkey taken, disk full) | pill with the short reason | what happened, why, one primary fix action, "copy details" (no transcript) |

### Tray behaviour

- **Icon encoding:** tray icon states differ by **shape**, not only colour.
- **Left-click:** opens the main window.
- **Right-click:** opens the tray menu with:
  1. Start / Pause
  2. Show overlay
  3. Lock position
  4. Mode (`Source` / `Translation` / `Dual`)
  5. Audio source
  6. Source language
  7. Target language
  8. History
  9. Settings
  10. Quit
- **Remote endpoint notice:** whenever an optional non-loopback OpenAI-compatible API endpoint is active, both the main window and the tray tooltip show a persistent indicator that text leaves this device.

### Bilingual copy examples (`vi` + `en`)

Vietnamese copy is plain everyday Vietnamese (no slang, no machine-translated phrasing); English copy is short sentence case; buttons are always verb phrases, never `"OK"` or `"Submit"`.

| Context | Vietnamese (`vi`) | English (`en`) |
|---|---|---|
| Download button | `Tải mô hình` | `Download model` |
| Resume button | `Tiếp tục nghe` | `Resume listening` |
| Lock overlay button | `Khóa vị trí` | `Lock position` |
| Unlocked drag hint | `Kéo để di chuyển` | `Drag to move` |
| Slow-decode one-click fix | `Chuyển sang mô hình nhẹ hơn` | `Switch to a smaller model` |
| Endpoint check button | `Kiểm tra kết nối` | `Test connection` |
| Hotkey conflict fix | `Đổi phím tắt` | `Change hotkey` |
| Error diagnostic button | `Sao chép chi tiết` | `Copy details` |
| Verification step | `Đang kiểm tra toàn vẹn tệp…` | `Verifying file integrity…` |
| Remote endpoint indicator | `Văn bản được gửi ra ngoài thiết bị này` | `Text leaves this device` |
| Error example (no audio device) | `Không tìm thấy thiết bị âm thanh. Hãy kiểm tra loa hoặc tai nghe mặc định rồi thử lại.` | `No audio device found. Check your default playback device and try again.` |
| Error example (hotkey taken) | `Phím tắt Ctrl+Alt+C đang được ứng dụng khác dùng.` | `Shortcut Ctrl+Alt+C is already in use by another app.` |

---

## 7. UI ship gate

Every check below is countable. A failed count is a required fix, not a judgement call.

1. Exactly 1 accent hue in every screenshot.
2. 0 raw colours, font sizes, radii, or durations outside token dictionaries (automated).
3. Every radius ∈ {6, 8, 10, 16}; every spacing value on the 4 px scale (automated).
4. 0 emoji in chrome and strings (automated over `.resx` + XAML).
5. 0 missing or empty localisation keys in `vi` or `en`; 0 untranslated English left in `vi` (automated parity test + copy review).
6. Every state in Section 6 has a screenshot; 0 inert controls; 0 duplicate labels for one intent.
7. Overlay window size is identical before and after 200 simulated caption updates per mode (automated): 0 layout shift.
8. Contrast ≥ 4.5:1 text, ≥ 3:1 UI parts, in dark and light; overlay probe passes on 3 backdrops (automated where pixels allow).
9. Every interactive control reachable by keyboard with a visible 2 px focus ring; pointer targets ≥ 24 px; every drag has a non-drag alternative.
10. 0 animations over 300 ms; 0 animated layout properties; reduced motion honoured (automated scan of storyboards + a VM test).
11. Vietnamese strings with long words and all tone marks do not clip at 100 %, 150 %, and 200 % scaling (screenshots).
12. Independent screenshot review against this contract; 1 highest-impact fix per round; at most 3 rounds; keep the best candidate.
