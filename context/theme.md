# Design System

> Visual identity and design rules for the Hostlight web UI. All frontend code
> uses these tokens. Do not introduce colors, sizes, spacing or radii that are not
> defined here; add them here first, with a reason.

Last updated: 2026-12-06 · Status: in use since M2 (`src/web/src/styles/tokens.css` mirrors these tokens)

## 1. Brand identity

* **Personality:** calm, precise, trustworthy. The UI should feel like an
  instrument panel, not a marketing site.
* **Principles:**
  1. Data first. Chrome recedes; charts and numbers carry the color.
  2. Dense but breathable. Engineers scan a lot of information quickly.
  3. Color means something. Status colors are reserved for status.
  4. Every state is designed: loading, empty, error, partial data.
* **Inspiration, not imitation:** information density of Datadog and Grafana,
  restraint of Linear and Vercel. We copy no branding, layouts or assets.
* **Logo (to design):** a simple mark suggesting a flash of light or a signal
  pulse. Monochrome first; works at 16 px.

## 2. Color

Dark theme is the default. Light theme follows the same token names (M2+).
Contrast ratios below were computed with the WCAG 2.x relative luminance
formula on 2026-12-05.

### 2.1 Neutrals (dark)

| Token | Hex | Use |
|---|---|---|
| `--color-bg-canvas` | `#0B0D10` | App background |
| `--color-bg-surface` | `#12151A` | Panels, cards, sidebar |
| `--color-bg-raised` | `#181C22` | Popovers, menus, modals, table header |
| `--color-bg-hover` | `#1F242C` | Hover and selected rows |
| `--color-border` | `#262C36` | Default separators (decorative) |
| `--color-border-strong` | `#363E4B` | Inputs, focused containers |
| `--color-text-primary` | `#E6E9EE` | Body text, values (16.0:1 on canvas) |
| `--color-text-secondary` | `#A2AAB6` | Labels, metadata (8.3:1 on canvas) |
| `--color-text-tertiary` | `#858E9C` | Hints, axis labels (5.9:1 canvas, 4.7:1 hover) |

Input borders are decorative separators; the focus ring (below) provides the
required 3:1 indicator.

### 2.2 Accent and status

| Token | Hex | Contrast on canvas | Use |
|---|---|---|---|
| `--color-accent` | `#7C8CFF` | 6.5:1 | Primary actions, links, focus ring, selection |
| `--color-accent-fg` | `#0B0D10` | 6.5:1 on accent | Text on accent buttons |
| `--color-ok` | `#3FB950` | 7.7:1 | Healthy, resolved |
| `--color-warn` | `#D29922` | 7.7:1 | Warning, pending |
| `--color-error` | `#F85149` | 5.8:1 | Error, firing, down |
| `--color-info` | `#4EA8DE` | 7.4:1 | Informational |
| `--color-muted` | `#858E9C` | 5.9:1 | Unknown, no data, disabled |

Status is never conveyed by color alone: always pair with an icon or text label.
Status backgrounds use the status color at 12% opacity over the surface.

### 2.3 Chart palette (categorical)

Used in fixed order for series, assigned by entity and never by rank (CPU mode
"user" is always slot 1, "system" slot 2, and so on), so a series that drops out
does not repaint the others.

| # | Token | Hex | Hue |
|---|---|---|---|
| 1 | `--chart-1` | `#338CED` | blue |
| 2 | `--chart-2` | `#E76624` | orange |
| 3 | `--chart-3` | `#00A888` | aqua |
| 4 | `--chart-4` | `#D28E05` | yellow |
| 5 | `--chart-5` | `#E24D8B` | magenta |
| 6 | `--chart-6` | `#0AAC23` | green |
| 7 | `--chart-7` | `#9887EF` | violet |

**Changed in M2 (2026-12-05).** The draft palette was checked with a palette
validator (OKLCH lightness band, chroma floor, color-vision-deficiency
separation, normal-vision separation, contrast) against `--color-bg-surface`
and failed: all eight colors were too light for a dark surface (OKLCH L 0.70 to
0.79, band 0.48 to 0.70) and `#D4B26A` read as gray (chroma 0.099). The palette
above is a validated dark-mode set; results on `#12151A`: all inside the
lightness band, chroma ≥ 0.1, worst adjacent pair ΔE 10.1 under deuteranopia
(target ≥ 8) and 21.1 for normal vision (floor 15), all ≥ 3:1 contrast. The
first three slots also pass all-pairs (for charts where every series can
touch). An eighth red slot was dropped because red is reserved for
`--color-error`; slot 6 green sits next to `--color-ok`, which is acceptable in
dark mode because status is never color alone. Beyond 7 series, colors repeat
as dashed lines; prefer "top N + other".

Thresholds on charts use `--color-warn` and `--color-error` as dashed lines, never
as series colors.

## 3. Typography

* **UI font:** Inter (SIL OFL 1.1), self-hosted (no external font CDNs, which
  matters for air-gapped and privacy-sensitive installs).
* **Monospace:** JetBrains Mono (SIL OFL 1.1) for logs, code, IDs, queries.
* Numbers in tables and charts use `font-variant-numeric: tabular-nums`.

| Token | Size / line height | Weight | Use |
|---|---|---|---|
| `--text-xs` | 11 / 16 px | 500 | Axis labels, badges |
| `--text-sm` | 12 / 16 px | 400 | Table cells, metadata |
| `--text-base` | 13 / 20 px | 400 | Default body (dense UI) |
| `--text-md` | 14 / 20 px | 500 | Inputs, buttons, nav |
| `--text-lg` | 16 / 24 px | 600 | Panel titles |
| `--text-xl` | 20 / 28 px | 600 | Page titles |
| `--text-2xl` | 24 / 32 px | 600 | Stat values |
| `--text-3xl` | 30 / 36 px | 600 | Hero stat values (sparingly) |

Weights: 400 regular, 500 medium, 600 semibold. No 700+ in the UI.

## 4. Spacing, radius, elevation

* **Spacing scale (4 px base):** `--space-0` 0, `--space-0_5` 2, `--space-1` 4,
  `--space-2` 8, `--space-3` 12, `--space-4` 16, `--space-5` 20, `--space-6` 24,
  `--space-8` 32, `--space-10` 40, `--space-12` 48, `--space-16` 64 (px).
* **Radius:** `--radius-sm` 4 px (badges, inputs), `--radius-md` 6 px (buttons,
  cards), `--radius-lg` 8 px (modals, popovers), `--radius-full` (pills, avatars).
* **Shadows:** dark UIs rely on borders, not shadows.
  `--shadow-popover: 0 8px 24px rgba(0,0,0,0.45)` for floating layers only;
  `--shadow-modal: 0 16px 48px rgba(0,0,0,0.55)`.
* **Motion:** 120 ms for hover/focus, 180 ms for overlays, `ease-out`. Respect
  `prefers-reduced-motion`. No animated charts on refresh.

## 5. Iconography

Lucide (ISC license), 16 px in dense UI and 20 px in navigation, 1.5 px stroke,
`currentColor`. Never use icons alone for unlabeled actions without a tooltip
and `aria-label`.

## 6. Layout and navigation

* **Shell:** left sidebar (240 px, collapsible to 56 px icon rail), top bar
  (48 px) with environment selector, global time range, refresh control, search,
  user menu. Content area max width: none (dashboards use full width).
* **Sidebar:** grouped sections (Infrastructure, Logs, Alerts, Dashboards,
  Settings). Active item: `--color-bg-hover` background plus 2 px accent bar.
* **Dashboard grid:** 12 columns, `--space-4` gutters, panel heights in multiples
  of 80 px. Panels: `--color-bg-surface`, 1 px `--color-border`, `--radius-md`,
  title row 36 px.
* **Global time range** applies to every panel on the page and is reflected in the
  URL so views are shareable.

## 7. Components

* **Charts (uPlot):** 1.5 px lines, no fill by default (10% fill for single-series
  area charts), gridlines `--color-border` horizontal only, axis text
  `--text-xs` `--color-text-tertiary`, crosshair synced across panels on the same
  page, tooltip lists series sorted by value with color swatch. Gaps in data are
  drawn as gaps, never interpolated. Units are always shown and auto-scaled
  (bytes in IEC units, durations, percentages).
* **Tables:** 32 px rows (dense) or 40 px (comfortable), header on
  `--color-bg-raised`, sortable columns marked with an icon, numeric columns
  right-aligned, sticky header, row hover `--color-bg-hover`, pagination or virtual
  scrolling for more than 100 rows.
* **Buttons:** heights 28 px (sm) and 32 px (md). Variants: primary (accent),
  secondary (surface + border), ghost (transparent), danger (error). One primary
  button per view.
* **Forms:** 32 px inputs, label above, help text below in `--color-text-tertiary`,
  error text in `--color-error` with icon, validation on blur and submit.
* **Focus:** 2 px `--color-accent` outline with 2 px offset on every interactive
  element. Never remove focus outlines.
* **Modals:** max width 560 px (forms) or 880 px (details), `--color-bg-raised`,
  `--radius-lg`, focus trapped, Esc closes, destructive confirmations name the
  object being destroyed.
* **Notifications (toasts):** bottom-right, max 3 visible, auto-dismiss 5 s for
  success, persistent for errors.
* **Badges:** status badge = icon + text on 12% status background.

## 8. States

* **Loading:** skeletons shaped like the final content for panels and tables;
  spinners only for actions under 1 s. Charts keep the previous data while
  refreshing and show a subtle progress bar at the panel top.
* **Empty:** explain why it's empty and the next action ("No hosts yet. Install
  the agent:" plus the copyable command).
* **Error:** say what failed, whether data is partial, and offer retry. Never show
  raw stack traces; show a correlation ID.
* **No data vs zero:** "No data" is rendered distinctly from a value of 0.

## 9. Responsive behavior

Primary target is desktop (≥ 1280 px). At 768 to 1279 px the sidebar collapses
to the icon rail and the dashboard grid drops to 6 columns. Below 768 px panels
stack in one column; editing dashboards is desktop-only. Alert and host status
pages must be usable on a phone for on-call.

## 10. Accessibility

WCAG 2.2 AA target: text contrast ≥ 4.5:1, UI and graphics ≥ 3:1, full keyboard
navigation, visible focus, screen-reader labels for charts (summary text and a
data table alternative), no information by color alone.

## Change log

* 2026-12-05: Initial draft.
* 2026-12-05 (M2): chart palette replaced after validation (section 2.3); tokens
  implemented in the web app. Shell, controls, stat tiles, badges, panels,
  charts and tables follow sections 6 to 9. Not built yet: light theme, toasts,
  modals, collapsible sidebar toggle (the sidebar collapses by width only).
* 2026-12-06 (M2.1): sign-in and setup pages (a centered 420 px card on the
  canvas), form fields (label above, hint or error below, `aria-invalid` and
  `aria-describedby` wired), primary button (accent background, `accent-fg`
  text, 6.5:1 contrast), danger button (error-colored text and border, 5.5:1, used only
  in a two-step inline confirmation instead of a modal), success callout, user
  menu at the right of the top bar (display name, role badge, sign-out), and an
  "Administration" sidebar group shown to admins only. No new tokens.
* 2026-12-06 (M4 alerting): "Alerting" sidebar group (Alerts, Rules, Silences,
  and Channels for admins) with a firing count in an error-colored pill next to
  "Alerts"; severity badges (critical = error, warning = warn, info = muted) and
  alert state badges (firing, pending, no data, OK), always icon + text; an
  error-tinted callout listing the alerts of a host above its charts; inline
  forms inside a table row (silence an alert) and checkbox lists for hosts and
  channels. Viewers see the rule editor read-only (disabled fieldset). No new
  tokens.
* 2026-12-06 (M3 logs): "Logs" sidebar group with "Log search". Log records in
  JetBrains Mono, one line each with time, level label (fatal and error = error,
  fatal also bold; warn = warn, info = info, debug and trace = tertiary text;
  always as text), host,
  service and body; a click expands attributes in a key/value grid with
  "filter by" buttons. Volume chart is a stacked bar chart using the level
  colors. Live tail shows a pulsing "Live" dot with its label (static under reduced
  motion)
  with pause/resume and a dropped-lines note. No new tokens.
