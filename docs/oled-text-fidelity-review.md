# OLED text fidelity on Windows 11 — review of WinOledType

Prepared 2026-12-13 for the team building WinOledType (Gemini Neon). This review covers source as of about 13:00 and the Release build from 12:57.

Every claim says how it was checked. The checks used three kinds of evidence:

- **[src]**: primary source code (Chromium, Skia, Firefox, dotnet/wpf, VS Code) or the Windows SDK headers.
- **[doc]**: vendor documentation or press.
- **[lab]**: experiments run on the review PC.

The lab ran Direct2D/DirectWrite, GDI and the app's own `DirectWritePreviewRenderer`. It changed no system settings. The DirectWrite registry mapping was probed through a private, in-process registry hive.

Review PC: an LG 39″ 3440×1440 WOLED (EDID name `LG ULTRAGEAR+`, PNP `GSM`, product `0x780A`; 915×383 mm, so 95.5 PPI). It runs over HDMI in SDR at 100% scaling, as the only active display (`DISPLAY1`).

> Note: another process rewrote `HKCU\…\Avalon.Graphics\DISPLAY1` at 13:01 during testing (the High-PPI preset values: contrast 100, grayscale contrast 125). The probes below account for that.

---

## TL;DR: the ten things that matter most

1. **Most text on screen never reads the per-monitor settings.** Chrome, Edge, Electron, VS Code and WebView2 read only the **primary** display's key; so does Firefox. WinUI/UWP XAML always renders grayscale. Only WPF, and DirectWrite apps that ask for per-monitor params, honour per-display values. The UI should say which apps each knob reaches (§1).
2. **The enhanced-contrast sliders do nothing for light text on dark backgrounds.**
   - In Direct2D, text at or above about `#C0C0C0` gets exactly zero contrast boost.
   - Skia (Chromium) tapers the boost to zero as text approaches white.
   - In the app's own preview, calibration step 3's 0.75 / 1.50 / 2.25 cards change **0 pixels of body text** in the dark half.
   - On OLED dark mode, **gamma is the only stroke-weight control** (§2.1, §2.2).
3. **`PixelStructure = 0` (Flat) does not remove colour fringes in Direct2D ClearType mode.** Its output is identical to RGB; only `ClearTypeLevel = 0` removes colour. Chromium ignores `ClearTypeLevel` entirely. So the "Softened ClearType 45%" preset is full-strength fringing in Chrome, Edge and VS Code. The preview hides all of this because it forces grayscale whenever the structure is Flat (§2.3).
4. **The defaults and the restore path are wrong.**
   - DirectWrite's real default grayscale contrast is **1.00**, not 0.50.
   - `TextContrastLevel` affects WPF only, and its documented default is **1**.
   - DirectWrite falls back to **HKLM** values when HKCU values are missing. This PC's HKLM holds BGR and gamma 2.2.
   - "Restore original" writes explicit values instead of deleting the keys that did not exist (§2.4).
5. **Running WPF apps, Visual Studio included, never pick up per-display changes.** The app broadcasts `WM_SETTINGCHANGE` with `wParam = 0`; WPF re-reads only when `wParam` is a font-smoothing SPI code (§2.5).
6. **GDI "Standard" smoothing (`FontSmoothingType = 1`, used by the grayscale OLED presets) makes Tahoma and Verdana fully aliased at 16 px and below, and Arial at 17 px and below.** Segoe UI stays smooth, so the new native GDI preview (Segoe UI only) can't show this. The GDI gamma value also has no effect in Standard mode (§2.6).
7. **The panel model is out of date for 2026.** LG Display's RGB-stripe WOLED (ASUS ROG Swift PG27UCWM / PG32UCWM) and Samsung Display's V-Stripe QD-OLED put red, green and blue in vertical stripes like an LCD, so ClearType is likely appropriate again on those panels (§3.1).
8. **Detection is fragile.**
   - "LG ULTRAGEAR" also matches LG IPS monitors.
   - "LG TV" matches LG LCD TVs.
   - "≥ 3840×2160 ⇒ high PPI" is wrong for 42–77″ 4K TVs and 45″ 5K2K panels.
   - Better signals exist and were all verified on this PC: EDID product codes, real PPI (`MDT_RAW_DPI`), and an OLED signature in the EDID HDR metadata (§3.3).
9. **Check the signal path first.**
   - YCbCr 4:2:2/4:2:0 output causes chroma fringes that no ClearType setting can fix; Windows reports the encoding.
   - With HDR on, Windows maps SDR content with the piecewise sRGB curve, which lifts faint antialiasing pixels (about 3.8× more light at code 10 than gamma 2.2). Light text therefore renders heavier in HDR than in SDR (§4).
10. **The preview has to match real apps.** Today it hard-codes NaturalSymmetric, the softest rendering mode (80% partial pixels at 11 px versus 54% for GDI Classic). Add "render as" targets: real GDI, Direct2D semantics, **real Chromium via WebView2** in the `--inspect` child process, and WinUI. Also add a subpixel-geometry loupe and a fringe meter that can inspect other apps' windows (§6).

---

## 1. Which apps read which setting

This is the table the UI needs. Each knob should carry an "affects:" badge built from it.

| Renderer / apps | ClearType vs grayscale decided by | Subpixel order from | Gamma from | Contrast from | Per-monitor? | When it refreshes |
|---|---|---|---|---|---|---|
| **GDI**: classic Win32, older dialogs, conhost | Global `FontSmoothingType` | `FontSmoothingOrientation` (RGB/BGR only) | `FontSmoothingGamma`, **ClearType only** | — | No (global) | Live (`SPIF_SENDCHANGE`) |
| **Chromium**: Chrome, Edge, Electron (VS Code, Slack, Discord…), WebView2 | GDI `SPI_GETFONTSMOOTHING` + `TYPE` | **Primary display's** `PixelStructure` (0 → grayscale, 1 RGB, 2 BGR); falls back to GDI orientation if absent | `CreateRenderingParams()` = primary display | `GetEnhancedContrast()` only, the ClearType value, for all text; `GrayscaleEnhancedContrastLevel` is never used | **No**: the primary display's values apply on every monitor | Antialiasing mode resets on any `WM_SETTINGCHANGE`; contrast/gamma are `call_once` per process, so a **restart is required** |
| **Firefox** | GDI type (`CLEARTYPE_QUALITY` vs `ANTIALIASED_QUALITY`) | `CreateRenderingParams()` (primary) | primary display | `EnhancedContrastLevel`, read only if it exists under a hard-coded `HKCU\…\Avalon.Graphics\DISPLAY1`; otherwise 1.0 | No | `gfx.font_rendering.cleartype_params.*` prefs override, but only while Windows ClearType is on |
| **WPF**: Visual Studio, many tools, this app | Per-display `Avalon.Graphics\DISPLAYn` | Per display | Per display | WPF-only `TextContrastLevel` (0–6, default 1) plus DirectWrite values | **Yes** | Only on `WM_SETTINGCHANGE` with a font-smoothing SPI `wParam` (§2.5) |
| **Direct2D/DirectWrite apps** using system params | The app's `TextAntialiasMode` | Params' pixel geometry, but **Flat is treated as RGB** in ClearType mode (§2.3) | Params | Contrast (ClearType mode) or grayscale contrast (grayscale mode), both suppressed for light text | Only if the app calls `CreateMonitorRenderingParams`; `CreateRenderingParams` returns the primary display's values | App-specific |
| **WinUI 3 / UWP XAML**: Settings and other XAML apps | **Always grayscale.** No API to opt in; microsoft-ui-xaml#768 is open in the backlog | — | — | — | — | — |
| **Windows Terminal** | Per-profile `antialiasingMode` (`grayscale` is the default, or `cleartype` / `aliased`) | — | — | — | — | New terminal instance |

Sources: Chromium `ui/gfx/font_util_win.cc`, `font_render_params_win.cc` and `ui/base/ui_base_features.cc` (where `kUseGammaContrastRegistrySettings` is enabled by default) [src]; Firefox `gfx/thebes/gfxDWriteFonts.cpp` and `gfxDWriteCommon.h` [src]; dotnet/wpf `HwndTarget.cs` [src]; microsoft-ui-xaml#768 and #7115 [src]; Windows Terminal docs [doc].

What this means for the app:

- **Primary-display warning.** When more than one display is attached, show a banner: *"Browsers and Electron apps use only DISPLAYn's settings (your primary) on every monitor."* A user with a primary LCD and a secondary OLED gets RGB ClearType in Chrome on the OLED regardless of the OLED's settings. Offer "make the OLED primary", or set the primary's `PixelStructure` to 0 when any OLED is attached.
- **Decouple GDI from browsers.** You don't need GDI Standard to get grayscale browsers. With GDI ClearType **on**, Chromium still renders grayscale when the primary's `PixelStructure = 0` [src], and Firefox follows the DirectWrite params (Flat, level 0). Offer "Legacy GDI apps: ClearType / Standard" as its own choice, with the trade-off from §2.6.
- **Tell users WinUI needs nothing.** Grayscale is already the only mode in WinUI/XAML apps, so users who see fringes in Settings are seeing a signal-path problem (§4), not a ClearType one.

---

## 2. Verified rendering behaviour [lab]

Setup for all measurements: Segoe UI at 14 DIP and 96 DPI, drawn with a Direct2D DC render target (opaque, `AlphaMode.Ignore`) and NaturalSymmetric rendering. "Ink" is summed coverage across the line; higher means heavier strokes.

### 2.1 Enhanced contrast has no effect on light-on-dark text

Grayscale antialiasing, gamma 1.8. Each knob was swept on its own:

| Knob value | White-on-black ink (EC swept) | White-on-black ink (GEC swept) | Black-on-white ink (EC swept) | Black-on-white ink (GEC swept) |
|---|---|---|---|---|
| 0.00 | 1083.6 | 1083.6 | 897.9 | 760.1 |
| 1.00 | 1083.6 | 1083.6 | 897.9 | 897.9 |
| 1.50 | 1083.6 | 1083.6 | 897.9 | 944.2 |
| 4.00 | 1083.6 | 1083.6 | 897.9 | 1087.3 |

EC = `EnhancedContrastLevel`; GEC = `GrayscaleEnhancedContrastLevel`.

- In **grayscale** mode, Direct2D uses only GEC; EC is ignored. In **ClearType** mode EC behaves the same way: white-on-black stays at 1073.8 for every value, while black-on-white goes from 735 to 1080.
- **Where the cutoff falls by text colour.** With GEC raised from 0 to 4, ink on a black background grows by:
  - 1.35× for `#606060`
  - 1.21× for `#A0A0A0`
  - 1.13× for `#B0B0B0`
  - **1.00× for `#C0C0C0` and above**

  So the usual dark-mode text colours (`#D4D4D4` in VS Code, `#E6E6E6`, `#FFFFFF`) are never thickened.
- **Hardware and software agree.** Hardware and software Direct2D targets produced pixel-identical output, so the cutoff is part of Direct2D's blending, not a driver quirk.
- **Chromium behaves the same way.** Skia's `SkMaskGamma.cpp` says "Contrast value tapers off to 0 as the src luminance becomes white" (`adjustedContrast = contrast * linDst`) [src].
- **The app's own renderer shows it too.** In `PureBlack`, `DarkCharcoal` and `VsCodeDark`, grayscale contrast 0 vs 4, and wizard step 3 (0.75 vs 2.25), change pixels only in rows 20–31. That is the muted-colour header. **No body-text pixels change.** In the light themes, 3,669 body pixels change.

Implications:

- **Split calibration step 3.** As written, *"Pick the stroke thickness… without looking overly thin or overly bold"* ([MainViewModel.cs:893](../src/WinOledType/ViewModels/MainViewModel.cs#L893)) cannot affect dark-mode text. Replace it with two steps:
  - **Dark-on-light weight (contrast)**: show only the light half.
  - **Light-on-dark weight (gamma)**: show only the dark half.
- **Fix the preset copy.** The grayscale-contrast values of 150 and 175 do nothing in dark mode. Say so, or don't present them as halation or "thin stroke" fixes.

### 2.2 Gamma is the dark-mode weight control

Grayscale antialiasing, with EC = GEC = 0 to isolate gamma:

| Gamma | White-on-black ink | Black-on-white ink |
|---|---|---|
| 1.0 | 921.2 | 921.2 |
| 1.4 | 1008.0 | 831.5 |
| 1.8 (default) | 1083.6 | 760.1 |
| 2.2 | 1140.9 | 702.1 |

At gamma 1.0 there is no correction and both polarities weigh the same. Each step of +0.4 makes light text about 5–10% heavier and dark text about 8–10% lighter.

- **Anti-halation means lower gamma.** "Dark Mode Anti-Halation" (gamma 1.60) is directionally right: about 3.4% less light-text ink than 1.8. Offer 1.3–1.6, and compensate light mode with EC/GEC, which *does* work there.
- **The WOLED Balanced rationale is backwards.** Its description says gamma 1.90 "counters thin white-subpixel strokes". 1.90 makes light text about 1.5% heavier *and* dark text lighter. Describe that trade-off honestly.

### 2.3 What actually removes colour fringes

White on black, gamma 1.8, ClearType antialiasing unless noted:

| Configuration | Max chroma (0–255) | Pixels with chroma |
|---|---|---|
| Grayscale antialiasing | 0 | 0 |
| ClearType, RGB, level 1.00 | 206 | 1853 |
| ClearType, RGB, level 0.45 | 90 | 1769 |
| ClearType, RGB, level 0.00 | **0** | **0** |
| ClearType, **Flat** geometry, level 1.00 | **206** | **1853** (0 px differ from RGB) |
| ClearType, BGR, level 1.00 | 206 | mirrored (R and B swap) |

Implications:

- **`EffectiveModeSummary` is wrong for one combination.** At [DisplayFontSettings.cs:146](../src/WinOledType/Models/DisplayFontSettings.cs#L146) it reports *"Grayscale AA (No RGB fringing)"* for `PixelStructure 0 + ClearTypeLevel > 0`. Direct2D ClearType-mode apps show full RGB fringes in that state, while Chromium and WPF show grayscale. Make the summary renderer-aware, or block that state.
- **The preview hides that state.** It switches to grayscale antialiasing whenever `PixelStructure == 0` ([DirectWritePreviewRenderer.cs:194](../src/WinOledType/Services/DirectWritePreviewRenderer.cs#L194)). The "Direct2D app" preview should keep ClearType mode in that case.
- **Label the 45% preset.** "WOLED — Softened RGB ClearType (45%)" softens only WPF, Direct2D and Firefox apps (Firefox honours the level, per Bugzilla 1593970). **Chrome, Edge and Electron ignore `ClearTypeLevel` and render full-strength RGB subpixel.** Neither Chromium's font code nor upstream Skia's DirectWrite port reads it; Skia's `onFilterRec` takes only gamma and enhanced contrast [src].
- **Keep both values at zero for grayscale.** Grayscale presets should continue to set both `PixelStructure = 0` and `ClearTypeLevel = 0`, as they do now.

### 2.4 How DirectWrite maps the registry, its defaults, and the HKLM fallback

Synthetic values were fed to DirectWrite through a private registry hive (`RegLoadAppKey` plus `RegOverridePredefKey`, for this process only). The results:

| Registry value | DirectWrite reads | Valid range observed | Out of range |
|---|---|---|---|
| `GammaLevel` | value / 1000 | 1000–2200 | 900 and 2500 → default 1.8 |
| `EnhancedContrastLevel` | value / 100 | 0–400 | 1000 → default 0.5 |
| `GrayscaleEnhancedContrastLevel` | value / 100 | 0–400 | — |
| `ClearTypeLevel` | value / 100 | 0–100 | — |
| `TextContrastLevel` | **no effect on DirectWrite** (WPF-only: 0–6, documented default 1) | — | — |

With no values set, the defaults are gamma 1.8, contrast 0.5, **grayscale contrast 1.0**, ClearType level 1.0, RGB.

**HKLM fallback.** When HKCU lacks a value, DirectWrite falls back to `HKLM\Software\Microsoft\Avalon.Graphics\DISPLAYn` for each value separately. This was observed for `GammaLevel` and `PixelStructure`; HKLM's `GrayscaleEnhancedContrastLevel` was *not* used. This PC has HKLM `DISPLAY1`/`DISPLAY2` = `PixelStructure 2` (BGR), `GammaLevel 2200`.

Changes:

1. **Fix the defaults.** `WindowsDefault()` at [DisplayFontSettings.cs:194](../src/WinOledType/Models/DisplayFontSettings.cs#L194) should use `GrayscaleEnhancedContrastLevel = 100` and `TextContrastLevel = 1`. Fix the same fallbacks in `ReadDisplaySettings` ([FontRegistryService.cs:52](../src/WinOledType/Services/FontRegistryService.cs#L52)).
2. **Show effective values, not assumed ones.** Ask DirectWrite (`IDWriteFactory.CreateMonitorRenderingParams(hmon)`) for the truth, and record where each value came from: HKCU, HKLM or default. Today the app shows RGB / 1.80 for a display whose real state may be BGR / 2.20 from HKLM.
3. **Restore by deleting.** Restore should delete values and keys that did not exist, keyed by per-value presence. `KeyExistedInRegistry` is recorded but never used ([MainViewModel.cs:738](../src/WinOledType/ViewModels/MainViewModel.cs#L738)). "Windows Factory Default" should *delete* the HKCU values. Note in the UI that HKLM values (from an earlier ClearType Tuner run) will then take effect.

### 2.5 Live refresh: WPF ignores the current broadcast

`FontRegistryService.BroadcastSettingChange("Avalon.Graphics")` ([FontRegistryService.cs:127](../src/WinOledType/Services/FontRegistryService.cs#L127)) sends `WM_SETTINGCHANGE` with `wParam = 0`. WPF's `HwndTarget.OnSettingChange` never inspects `lParam`. It re-reads (`MILUpdateSystemParametersInfo`, which schedules a display-set update) only when `wParam` is one of:

- `SPI_SETFONTSMOOTHING`
- `SPI_SETFONTSMOOTHINGTYPE`
- `SPI_SETFONTSMOOTHINGCONTRAST`
- `SPI_SETFONTSMOOTHINGORIENTATION`
- its own `SPI_SETDISPLAY*` constants

Source: dotnet/wpf `PresentationCore/System/Windows/InterOp/HwndTarget.cs` [src].

- **Fix:** after writing per-display values, broadcast `WM_SETTINGCHANGE` with `wParam = SPI_SETFONTSMOOTHING (0x004B)` and `lParam = 0`. The same message also resets Chromium's cached antialiasing parameters (it resets on any `WM_SETTINGCHANGE`) and Firefox's system text variables.
- **Do not** use WPF's `SPI_SETDISPLAYPIXELSTRUCTURE` / `GAMMA` / `CLEARTYPELEVEL` / `TEXTCONTRASTLEVEL` constants (`0x2015`, `0x2017`, `0x2019`, `0x201B`). In Windows SDK 10.0.26100 `WinUser.h` those codes are `SPI_SETMINIMUMHITRADIUS`, `SPI_SETMESSAGEDURATION`, `SPI_SETCONTACTVISUALIZATION` and `SPI_SETGESTUREVISUALIZATION` [src]. Probing the matching `GET` codes on this PC returned 0, 5, 1 and 31: touch and notification settings.
- **One broadcast, not four.** `ApplyGlobalSmoothing` sends four broadcasts; use `SPIF_SENDCHANGE` only on the last call.
- **Make the restart tip precise.** "Restart Chrome/Edge/VS Code" is correct for **contrast and gamma**, which Chromium computes once per process. The ClearType/grayscale switch can apply without a restart.

### 2.6 Side effects of GDI "Standard" smoothing

This table shows GDI `ANTIALIASED_QUALITY`, which is what `FontSmoothingType = 1` produces, black on white. Each cell is the share of ink pixels that are intermediate grays; **0% means fully aliased, bilevel text**.

| Font | 10 px | 12 px | 14 px | 16 px | 17 px | 18 px |
|---|---|---|---|---|---|---|
| Segoe UI | 65% | 65% | 61% | 65% | 63% | 49% |
| Tahoma | **0%** | **0%** | **0%** | **0%** | 41% | 36% |
| Verdana | **0%** | **0%** | **0%** | **0%** | 42% | 36% |
| Arial | **0%** | **0%** | **0%** | **0%** | **0%** | 36% |
| Calibri, Consolas, Cascadia Mono | 48–81% at every size tested | | | | | |

This comes from each font's `gasp` table. `DEFAULT_QUALITY` gave identical results because this PC is currently set to Standard.

- **Tell users about the trade-off.** OLED presets that switch GDI to Standard turn Tahoma, Verdana and Arial UI text jagged in every GDI app.
- **Show it in the GDI preview.** `NativeGdiTextHost` uses only Segoe UI ([NativeGdiTextHost.cs:62](../src/WinOledType/Controls/NativeGdiTextHost.cs#L62)), which hides this. Add Tahoma, Verdana, Arial and Microsoft Sans Serif lines.
- **Disable the GDI gamma slider in Standard mode.** `FontSmoothingGamma` is "used in ClearType smoothing" only, so the GDI gamma values in the grayscale presets (1600/1800) do nothing for GDI apps. Firefox uses it only for fonts it forces to GDI Classic.

### 2.7 Rendering mode and preview realism

Grayscale antialiasing, white on black. The table shows the share of ink pixels that are partial (lower means crisper stems):

| Size | GDI Classic | GDI Natural | Natural | NaturalSymmetric |
|---|---|---|---|---|
| 11 px | 53.9% | 63.7% | 74.7% | **80.3%** |
| 12 px | 54.6% | 57.5% | 65.3% | 75.4% |
| 14 px | 54.9% | 57.9% | 62.6% | 68.7% |

The preview always uses NaturalSymmetric ([DirectWritePreviewRenderer.cs:190](../src/WinOledType/Services/DirectWritePreviewRenderer.cs#L190)), the softest mode. GDI apps look noticeably crisper than the preview suggests. Add a rendering-mode selector and pick per target: GDI → GDI Classic; WPF Display formatting → GDI-compatible; WPF Ideal → Natural.

---

## 3. Panel knowledge to update

### 3.1 New 2026 layouts where ClearType works again

- **LG Display RGB-stripe WOLED** removes the white subpixel and places R, G and B "in a straight line".
  - 27″ 4K 240 Hz panel (26.5″, about 166 PPI) with an FHD 480 Hz dual mode. Mass production was confirmed on 2026-05-28.
  - Monitors: **ASUS ROG Swift PG27UCWM** (26.5″) and **PG32UCWM** (31.5″), announced 2026-07-15.
  - LG also showed a 27″ 5K (220 PPI) RGB-stripe WOLED at K-Display 2026.
  - Sources: TFTCentral, oled.reviews, Tom's Hardware, FlatpanelsHD, UBI Research [doc].
- **Samsung Display V-Stripe QD-OLED** puts RGB in vertical "pillars, side by side in an RGB stripe layout".
  - First panel: 34″ 21:9, 360 Hz. Supplied since December 2025 to seven brands including ASUS, MSI and Gigabyte.
  - A 31.5″ 4K 360 Hz V-Stripe panel is *reported* for the second half of 2026 (oled.reviews; not verified).
- **Subpixel order is not published.** Neither vendor states RGB vs BGR. Let the fringe test decide, and default these panels to ClearType at full level with the measured order.
- **ASUS Clear Pixel Edge.** Some monitors add their own fringe processing, e.g. ASUS's Clear Pixel Edge on the Strix OLED XG32U series [doc]. Show model-specific OSD tips.

### 3.2 Separate layout from density

`OledPanelType` mixes two things. `HighPpiOled` throws away the layout, and a 27″ 4K QD-OLED triangle still fringes under RGB ClearType. Model the panel instead as:

- **`SubpixelLayout`**: `RgbStripe`, `BgrStripe`, `QdOledTriangle` (generations differ), `QdOledVStripe`, `WoledRwbg`, `WoledRgwb`, `WoledRgbStripe`, `PenTileDiamond` (laptops), `Unknown`.
- **Measured PPI**: see §3.3.
- **Viewing distance**, giving **pixels per degree** = PPI × distance (in) × tan 1°.
  - Around 60 PPD or more, subpixel rendering stops paying off and grayscale is the safe pick.
  - This PC at 70 cm works out to about 46 PPD.

Recommendations should come from (layout, PPD), not from a single enum.

### 3.3 Detection

Problems in [OledPanelDatabase.cs](../src/WinOledType/Services/OledPanelDatabase.cs):

- **Token false positives** (line 22):
  - `"LG ULTRAGEAR"`: LG's IPS UltraGear monitors commonly report the same EDID name.
  - `"LG TV"`: LG LCD TVs report it too.
  - `"S90"` / `"S95"` (line 17) match as plain substrings.
- **`is4KOrHigher` ⇒ HighPpi** (line 66) is wrong for 42–77″ 4K OLED TVs (about 57–105 PPI) and for 45″ 5120×2160 (about 125 PPI).
- **Laptop OLEDs are invisible.** Internal panels usually have no "OLED" in their name.
- **On this PC** the monitor was classified WOLED only because of the generic `LG ULTRAGEAR` token: right answer, fragile reason.

Better signals, all verified on this PC [lab]:

| Signal | API | This PC |
|---|---|---|
| EDID IDs | `DISPLAYCONFIG_TARGET_DEVICE_NAME.edidManufactureId` / `edidProductCodeId` (the app's byte-swap decode is correct). Check `flags.edidIdsValid` (bit 2) first | `GSM` / `0x780A` |
| Physical PPI | `GetDpiForMonitor(hmon, MDT_RAW_DPI = 2)`, the API the app already calls with `MDT_EFFECTIVE_DPI` ([MonitorService.cs:222](../src/WinOledType/Services/MonitorService.cs#L222)); or EDID detailed-timing mm; or WinRT `DisplayMonitor` | 95 PPI; 915×383 mm → 95.5 PPI; WinRT: 39.1″, `RawDpiX` 95.5 |
| **OLED signature** | CTA-861 HDR static metadata (EDID at `HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY\<id>\<inst>\Device Parameters\EDID`), or WinRT `DisplayMonitor.Min/MaxLuminanceInNits` and `MaxAverageFullFrameLuminanceInNits` | min **0.00009 nits**, peak 604 vs full-frame 277 nits. Near-zero minimum plus a large ABL gap means OLED, with no model database needed |
| Display technology | DisplayID 2.0 *Display Parameters* block (tag `0x21`) has a technology field (AMLCD/AMOLED) and native gamma. Use it when present | Not present (this monitor has DisplayID 1.2) |
| Laptop panel | `outputTechnology` = `INTERNAL (0x80000000)` / `DISPLAYPORT_EMBEDDED (11)`. Read today, then ignored | HDMI (5) |

- **Key the database by (PNP ID, product code)**, with name regexes as fallback. Ship it as JSON so it can be updated without a rebuild.
- **Always confirm with the fringe test**, and let the user override.
- **Use `DisplayMonitor.FromInterfaceIdAsync(monitorDevicePath)`** if the app moves to a `net10.0-windows10.0.22621.0` target. It gives size, raw DPI, luminance and raw EDID/DisplayID in one call.

---

## 4. Windows 11 signal-path and environment checks to add

- **Chroma subsampling.** `DisplayConfigGetDeviceInfo` with `DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO` (type 9) or `_2` (type 15, 24H2+) returns `colorEncoding` and `bitsPerColorChannel`. If the encoding is YCbCr 4:2:2 or 4:2:0, which is common for TVs over HDMI and some high-refresh modes, warn: coloured text edges are caused by the signal and no ClearType setting can fix them. Add a chroma test pattern. This PC: RGB, 8 bpc ✓.
- **HDR mode.**
  - Read `activeColorMode` (from `_2`) and the SDR white level (`DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL` = type 11; nits = value / 1000 × 80).
  - In HDR, Windows maps SDR content with the **piecewise sRGB** curve (since 22H2, per the community analysis linked below; there is no official gamma option).
  - Faint antialiasing edge pixels get much brighter than with gamma 2.2: **3.8×** the light at code 10, **1.44×** at code 30, **1.09×** at code 60 (computed).
  - Light-on-dark text therefore renders heavier and halos more in HDR than in SDR.
  - **Keep separate SDR and HDR profiles** (mainly gamma) and switch on `WM_DISPLAYCHANGE` / advanced-colour changes. Mention the community ICC workaround (dylanraga/win11hdr-srgb-to-gamma2.2-icm) as the user's choice.
- **The preview must sit on the monitor it describes.** If `MonitorFromWindow(main window)` ≠ the selected display, show *"Move this window to DISPLAYn to judge it"*, or auto-select the display the window is on.
- **Stable identity.** `\\.\DISPLAYn` numbers change after hot-plugs, docking or driver updates. Store profiles by EDID identity (PNP + product + serial, or the device path), and re-map and re-apply on display-topology changes. An optional tray "keep applied" mode would also undo ClearType Tuner overwrites.
- **Monitor OSD guidance.**
  - Sharpness must sit at its neutral value; add a ringing test of 1-px lines and checkerboards.
  - Turn off vendor text filters, or test them (Clear Pixel Edge).
  - TVs need PC mode / 1:1 pixel mapping.

---

## 5. Per-app settings the tool should surface

Many apps ignore the per-display key, so show these as guidance, or as one-click helpers where safe.

| App | Setting | For grayscale on OLED | Verified |
|---|---|---|---|
| Chrome / Edge / Brave | Global GDI ClearType on/off **or** primary `PixelStructure = 0`; flag `--disable-lcd-text` | Either system route works; restart for contrast/gamma | [src] |
| VS Code | `argv.json` (*Configure Runtime Arguments*): `"disable-lcd-text": true`, in `SUPPORTED_ELECTRON_SWITCHES` in `src/mainImpl.ts` | `true` | [src] |
| Firefox | `user.js`: `gfx.font_rendering.cleartype_params.cleartype_level`, `.pixel_structure`, `.gamma`, `.enhanced_contrast`, `.rendering_mode`, `force_gdi_classic_for_families` / `_max_size`. Prefs apply only when Windows ClearType is on | `cleartype_level = 0` | [src] |
| Windows Terminal | `profiles.defaults.antialiasingMode` | `"grayscale"` (the default) | [doc] |
| WinUI / UWP apps | None: always grayscale | — | [src] |
| WPF apps (Visual Studio) | Per-display registry; `TextContrastLevel` (0–6, default 1) | `PixelStructure 0` + `ClearTypeLevel 0` | [src]/[doc] |
| JetBrains IDEs | Settings → Appearance → Antialiasing (IDE / Editor) | Greyscale | product UI (not re-verified) |
| Sublime Text | `"font_options": ["gray_antialias"]` | — | product docs (not re-verified) |

---

## 6. Preview and inspection upgrades

1. **Real Chromium preview.** Host a **WebView2** in the `--inspect` child process that `InspectWindowLauncher` already spawns. WebView2 *is* Chromium, and a fresh process picks up the new contrast/gamma (Chromium caches them per process). That replaces simulation with the real thing for browsers and Electron.
2. **"Render as" selector** for the in-app preview:
   - GDI: real `ExtTextOut`, or the existing native EDIT control.
   - Direct2D ClearType mode, keeping the Flat quirk.
   - Direct2D grayscale.
   - Chromium/Skia, with contrast tapering and the EC-for-everything behaviour.
   - WinUI (grayscale).
   - Plus the rendering-mode selector from §2.7.
3. **Subpixel-geometry loupe.** The current loupe paints each pixel as a flat colour square, which can't show *why* ClearType fringes on OLED. Draw each pixel's channels at the panel's physical subpixel positions and shapes: RWBG, RGWB, QD-OLED triangle, stripe. For WOLED, approximate W ≈ min(R, G, B).
4. **Fringe meter for any window.** Chroma = max(R,G,B) − min(R,G,B) is exactly 0 for grayscale antialiasing and above 0 for subpixel antialiasing; the lab used this to tell the two apart. Capture a region of any app with `Windows.Graphics.Capture` and report per app, e.g. *"Chrome: grayscale ✓ · VS Code: subpixel ✗ (restart needed)"*. This verifies the settings took effect where users read text.
5. **Label which half each wizard step affects.** The wizard's `SplitDarkLight` cards are a good base; say which half a step can change (§2.1).

---

## 7. Preset and wizard changes (concrete)

- **Wizard:** replace step 3 with two steps:
  - "Dark-on-light weight": contrast, light half only.
  - "Light-on-dark weight": gamma, dark half only, explaining that gamma moves the two polarities in opposite directions.
- **Keep `EnhancedContrastLevel == GrayscaleEnhancedContrastLevel`.** Chromium and Firefox use EC for grayscale text, while Direct2D and WPF use GEC. "WOLED — Balanced" currently uses 150 vs 175.
- **"Softened ClearType" preset:** add *"Chrome/Edge/Electron ignore the 45% level and render full-strength RGB."*
- **New presets:**
  - Stripe OLED (LG RGB-stripe, Samsung V-Stripe): ClearType at the measured order.
  - Laptop OLED (high PPI, PenTile): grayscale.
  - SDR and HDR variants of the dark-mode preset (gamma).
- **"Windows Factory Default":** delete values instead of writing them (§2.4).
- **`TextContrastLevel`:** leave WPF's default of 1 unless the user changes it, and label it "WPF apps only".

---

## 8. Smaller correctness items

- **`MonitorService`:** check `edidIdsValid` before decoding IDs; use `outputTechnology` and `MDT_RAW_DPI`.
- **`ApplyGlobalSmoothing`:** one broadcast instead of four (§2.5).
- **Tests.** Encode the verified behaviours so presets and the wizard never rely on knobs that do nothing:
  - Grayscale contrast changes no pixels for `#FFFFFF`-on-black.
  - Flat + ClearType mode equals RGB in Direct2D.
  - Defaults are 1.8 / 0.5 / 1.0.
  - Detection does not flag an `"LG ULTRAGEAR"` IPS or an `"LG TV SSCR2"` LCD as OLED, and does not call a 55″ 4K panel high-PPI.

---

## Appendix A: Reproducing the lab results

The lab program is a .NET 10 console app using Vortice 3.8.3 and a snapshot of the app's DLL. It lives at `C:\Users\kabro\AppData\Local\Temp\claude\s\920232066798\scratchpad\oledlab\` (a temporary folder; copy it if you want to keep it).

| Mode | What it does |
|---|---|
| `render` | §2.1–2.3, §2.7 |
| `app` | The app's own preview renderer |
| `defaults` | Live DirectWrite params; add `hkcu` / `hklm` to hide those hives |
| `regsim <dir> "HKCU:EC=150,..." ["HKLM:..."]` | Private-hive registry mapping |
| `gdi` | §2.6 |
| `monitors` | §3.3, §4 |
| `spi` | SPI GET probes |

None of the modes write to the system registry or change settings.

## Appendix B: Sources

**Chromium, Skia**
- [ui/gfx/font_util_win.cc](https://raw.githubusercontent.com/chromium/chromium/main/ui/gfx/font_util_win.cc)
- [ui/gfx/font_render_params_win.cc](https://raw.githubusercontent.com/chromium/chromium/main/ui/gfx/font_render_params_win.cc)
- [ui/base/ui_base_features.cc](https://raw.githubusercontent.com/chromium/chromium/main/ui/base/ui_base_features.cc)
- [Skia SkMaskGamma.cpp](https://github.com/google/skia/blob/main/src/core/SkMaskGamma.cpp)
- [Better text rendering in Chromium-based browsers on Windows](https://developer.chrome.com/blog/better-text-rendering-in-chromium-based-browsers-on-windows)
- [Better text contrast for all Chromium-based browsers on Windows (Jan 2025)](https://blogs.windows.com/msedgedev/2025/01/30/better-text-contrast-for-all-chromium-based-browsers-on-windows/)
- [blink-dev: Windows ClearType Text Tuner integration](https://groups.google.com/a/chromium.org/g/blink-dev/c/MAordfWXb7E)

**Firefox**
- [gfxDWriteFonts.cpp](https://github.com/mozilla-firefox/firefox/blob/main/gfx/thebes/gfxDWriteFonts.cpp)
- [gfxDWriteCommon.h](https://github.com/mozilla-firefox/firefox/blob/main/gfx/thebes/gfxDWriteCommon.h)
- [Bugzilla 1593970 (cleartype_level with WebRender)](https://bugzilla.mozilla.org/show_bug.cgi?id=1593970)

**WPF and Windows**
- [dotnet/wpf HwndTarget.cs](https://github.com/dotnet/wpf/blob/main/src/Microsoft.DotNet.Wpf/src/PresentationCore/System/Windows/InterOp/HwndTarget.cs)
- [dotnet/wpf NativeMethodsOther.cs](https://github.com/dotnet/wpf/blob/main/src/Microsoft.DotNet.Wpf/src/Shared/MS/Win32/NativeMethodsOther.cs)
- [WPF ClearType Registry Settings](https://learn.microsoft.com/previous-versions/dotnet/netframework-3.0/aa970267(v=vs.85))
- Windows SDK 10.0.26100 `um/WinUser.h` (SPI codes)

**WinUI, VS Code, Windows Terminal**
- [microsoft-ui-xaml#768](https://github.com/microsoft/microsoft-ui-xaml/issues/768)
- [microsoft-ui-xaml#7115](https://github.com/microsoft/microsoft-ui-xaml/issues/7115)
- [VS Code src/mainImpl.ts](https://github.com/microsoft/vscode/blob/main/src/mainImpl.ts)
- [Windows Terminal advanced profile settings](https://learn.microsoft.com/windows/terminal/customize-settings/profile-advanced)

**Panels**
- [TFTCentral: Samsung V-Stripe QD-OLED](https://tftcentral.co.uk/news/samsung-display-announce-mass-production-of-new-34-qd-oled-panel-with-v-stripe-sub-pixel-layout)
- [TFTCentral: LG 27″ 4K RGB-stripe OLED](https://tftcentral.co.uk/news/lg-display-announce-a-new-27-4k-oled-panel-with-rgb-stripe-layout)
- [oled.reviews: RGB-stripe OLED](https://oled.reviews/guides/rgb-stripe-oled/)
- [Tom's Hardware: LG RGB-stripe 4K 240 Hz](https://www.tomshardware.com/monitors/lg-display-reveals-worlds-first-4k-240hz-oled-gaming-monitor-with-a-true-rgb-striped-subpixel-layout-new-panel-succeeds-woled-with-multi-stack-tandem-oled)
- [Tom's Hardware: Samsung V-Stripe](https://www.tomshardware.com/monitors/gaming-monitors/samsung-display-finally-brings-v-stripe-subpixel-layout-to-qd-oled-mass-production-of-new-1-300-nit-34-ultrawide-panel-also-boosts-text-clarity)
- [FlatpanelsHD](https://www.flatpanelshd.com/news.php?subaction=showfull&id=1766459642)
- [UBI Research: LG 27″ 5K WOLED](https://en.ubiresearchnet.com/lg-display-27-inch-5k-woled/)
- [pcmonitors.info: QD-OLED and WOLED fringing](https://pcmonitors.info/articles/qd-oled-and-woled-fringing-issues/)
- [ASUS ROG Strix OLED XG32U (Clear Pixel Edge)](https://rog.asus.com/sg/articles/press-releases/asus-republic-of-gamers-announces-availability-of-strix-oled-xg32u-series)

**HDR**
- [dylanraga/win11hdr-srgb-to-gamma2.2-icm (analysis)](https://deepwiki.com/dylanraga/win11hdr-srgb-to-gamma2.2-icm/1.1-the-problem:-srgb-vs.-gamma-2.2-in-windows-11-hdr)
- [Why SDR content looks washed out in Windows 11 HDR](https://davidtorcivia.com/posts/on-the-betrayal-of-light)

**Third-party**
- [MacType OLED subpixel filter request #932 (not implemented as far as found)](https://github.com/snowie2000/mactype/issues/932)
