# Muonroi.Pdf CSS support matrix

> **Status:** staging draft, audited against `origin/develop` at `ab60eb52`
> (2026-12-29, PR #45 merged); silently-ignored fix pass on
> `muse/pdf-css-silently-ignored` (box-sizing, visibility, diagnostics). Generated from engine source, policy code and
> tests — see [How this page is generated](#how-this-page-is-generated).
> Accuracy over completeness: anything not verified in source is marked
> **Partial** or **Not supported**, never assumed.

Muonroi.Pdf renders a deliberate print-oriented subset of CSS with its own
parser, cascade and layout engines (no browser, no JavaScript). Two things
decide whether a declaration affects your PDF:

1. **The engine consumes it.** The parser preserves *every* declaration, so
   "it parsed" means nothing — a property only works if layout/writer code
   reads it. ~113 properties are read by name in engine source; the rest
   are ignored unless a policy rejects them (see below). Set
   `PdfRenderOptions.EnablePrintDiagnostics = true` to get a
   `css.unsupported-property` warning per unsupported property instead of a
   silent ignore.
2. **The active policy allows it.** Policies are a security/compatibility
   gate that runs before layout and can reject features the engine fully
   supports. This is the most common source of "flex doesn't work" reports.

## Status legend

| Status | Meaning |
|---|---|
| ✅ Supported | Consumed by the engine with the values listed |
| 🟡 Partial | Consumed, but only some values/forms; the rest degrade or are ignored |
| 🔒 Policy-restricted | Engine supports it, but at least one shipped policy rejects it |
| ❌ Not supported | Not consumed; ignored (warned as `css.unsupported-property` when `EnablePrintDiagnostics` is on) unless noted as policy-rejected |

## Policies: read this first

| Policy | Id | Used when | Rejects (in addition to the common set below) |
|---|---|---|---|
| `LegacyPrintPolicy` | `legacy-print-v1` | **Default** for `MPdf.Create(...)` and DI registration | `display:flex/grid` (+ inline variants) unless `PdfConfigs.Policy.AllowModernLayout = true`; `position:sticky`; non-affine `transform`; conic/repeating gradients |
| `DesignerPrintPolicy` | `designer-print-v1` | Default for enterprise designer template renders | Same as Legacy with modern layout **on**: flex/grid, float, absolute and `border-collapse:collapse` allowed; `position:sticky` still rejected |
| `DefaultStrictPolicy` | `default-strict-v1` | Opt-in strict profile | Everything Legacy rejects, **plus** flex/grid unconditionally (ignores `AllowModernLayout`), `float:left/right`, `position:absolute/fixed/sticky`, `border-collapse:collapse`, and `filter` / `clip-path` / `-webkit-clip-path` / `backdrop-filter` / `mix-blend-mode` (fail-loud instead of silently dropping them) |

Common to all three: external `@import` (http/https/protocol-relative),
`@keyframes`, `transition`, `<script>` elements, and `<a href>` schemes other
than http/https/mailto/relative are rejected; structural limits
(`PdfPolicyLimits.Strict`: element count, DOM depth, HTML bytes) apply.

Legacy also has an opt-in soft-degrade mode
(`PdfConfigs.Policy.SoftDegradeUnknownDisplay`): flex/grid become warnings
and render as `display:block` instead of aborting. Default is fail-loud.

> ⚠️ Known documentation drift at `ab60eb52`: some XML docs say
> `DefaultStrictPolicy` is "the default policy". The code path
> (`MPdf.Create`, DI `TryAddSingleton<IPdfCssPolicy, LegacyPrintPolicy>`)
> uses **LegacyPrintPolicy** with `AllowModernLayout = false`. Trust the
> table above.

Evidence: `src/Muonroi.Pdf.Governance/Policies/{LegacyPrintPolicy,DesignerPrintPolicy,DefaultStrictPolicy}.cs`,
`src/Muonroi.Pdf/MPdf.cs`, `src/Muonroi.Pdf/Extensions/PdfServiceCollectionExtensions.cs`,
`src/Muonroi.Pdf.Abstractions/PdfConfigs.cs`;
tests `tests/Muonroi.Pdf.Tests/Policy/`, `tests/Muonroi.Pdf.Governance.Tests/Policies/`.

## Cascade, selectors, at-rules, values

| Feature | Status | Notes / evidence |
|---|---|---|
| Specificity, source order, inline `style`, `!important` | ✅ | Author normal → inline normal → author `!important` → inline `!important` (`Cascade/CascadeResolver.cs`) |
| Inheritance | 🟡 | Fixed inherited set only: color, font-*, line-height, letter/word-spacing, text-align/transform/indent, white-space, word-break, overflow-wrap, visibility, list-style-*, cursor, direction. Some are inherited but never consumed (text-indent, letter/word-spacing, cursor — see Text); visibility and list-style-type are consumed |
| Selectors: `*`, tag, `.class`, `#id`, `[a]`, `[a=v]`, `[a~=v]`, `[a\|=v]`, `[a^=v]`, `[a$=v]`, `[a*=v]`, descendant/`>`/`+`/`~`, selector lists | ✅ | `Dom/OwnedSelectorMatcher.cs` |
| Pseudo-classes `:root :link :empty :first-child :last-child :only-child :first-of-type :last-of-type :nth-child :nth-last-child :nth-of-type :not(...)` | ✅ | `:not` takes a selector list; `odd`/`even`/`an+b` supported |
| Other pseudo-classes (`:hover`, `:focus`, `:checked`, `:has`, `:is`, `:where`, `:lang`, …) | ❌ | Never match (no interaction state in print) |
| Pseudo-elements `::before ::after ::first-line ::first-letter ::marker` | ❌ | Parsed and dropped; no generated content. `content` only works inside `@page` margin boxes |
| CSS nesting (`&`, nested rules) | ❌ | Not in the parser |
| `@media` | 🟡 | `print`/`all`/empty/unknown preludes are included, `screen` is skipped. Media *features* (`(min-width: …)`) are **not evaluated** — a print block with features is included unconditionally (`Dom/OwnedCssParser.cs`) |
| `@page` | 🟡 | First `@page` rule only; `size` and `margin` (+ longhands) consumed. Named pages, `:first`/`:left`/`:right` page selectors, `bleed`/`marks` not supported |
| `@page` margin boxes | 🟡 | Only `@top-left/center/right`, `@bottom-left/center/right`; only their `content` declaration, and only string literals + `counter(page)` / `counter(pages)` inside it (`Cascade/AngleSharpPageRule.cs`) |
| `@font-face` | 🟡 | `font-family`, `font-weight`, `font-style`, `src`, `unicode-range` parsed. No `font-display`, `font-variation-settings`, `ascent-override` etc. |
| `@import` | 🔒 | External imports rejected by every policy; inline your CSS. (A relative import is not fetched either — there is no stylesheet loader) |
| `@keyframes`, `transition`, `animation` | ❌🔒 | Rejected by policy (print is static) |
| `@supports`, `@layer`, `@container`, `@property`, `@charset`, `@namespace` | ❌ | Unknown at-rules are skipped, including their blocks — content inside `@supports { … }` does **not** apply |
| Custom properties `--x` + `var()` | ✅ | Inherited, case-sensitive names, fallbacks incl. nested `var()`, cycle → guaranteed-invalid → fallback/unset; works inside shorthands (tests: `tests/Muonroi.Pdf.Tests/Service/CssVarCalcTests.cs`) |
| `calc()`, `min()`, `max()`, `clamp()` | ✅ | Folded at cascade; `%`-containing forms resolve at layout against the containing block. Units inside math: px pt pc in cm mm q em rem % (`Cascade/CssMathEvaluator.cs`) |
| Other math functions (`round`, `mod`, `sin`, `pow`, `sqrt`, `abs`, `sign`, …), `env()`, `attr()` | ❌ | Not evaluated |
| Length units (outside math) | 🟡 | `px pt mm cm in em rem %` + unitless-as-px. **No** `vw/vh/vmin/vmax/svw/dvw`, `ch`, `ex`, `lh`, `pc`, `q` outside `calc()` — such values parse as 0 |
| Colors | 🟡 | `#rgb`, `#rrggbb`, `rgb()`/`rgba()` (comma syntax), `transparent`, and 17 named colors (black white red green blue gray/grey yellow teal navy maroon purple olive silver lime aqua/cyan fuchsia/magenta orange). **No** `hsl()/hsla()`, `#rgba`/`#rrggbbaa`, space/slash syntax, `oklch/lab/lch/color()`, `color-mix()`, `currentColor`, or the other ~130 named colors — unrecognized colors fall back to black (`Internal/Writer/OwnedPdfWriter.cs` `TryParseColor`) |
| Global keywords `inherit initial unset revert` | 🟡 | Only honoured where individual code checks them (e.g. `flex: initial`, unsupported-visual scan). Not a general cascade mechanism — do not rely on them |
| Shorthands expanded by cascade | ✅ | `border`, `border-{side}`, `border-width/style/color`, `margin`, `padding`, `background` (color/image/gradient only — see below), `font` (style/weight/size/line-height/family; `small-caps` token dropped) |
| Shorthands **not** expanded | ❌ | `flex-flow`/`flex`/`gap` are expanded in layout code instead (✅ there); `grid`, `grid-template`, `place-*`, `margin-inline/block`, `padding-inline/block`, `border-inline/block`, `text-decoration` longhands, `outline`, `columns`, `background` position/size/repeat parts. (`inset`, `overflow-x/y` fallback and the `list-style` type token are read in layout code) |

## Layout & box model

Evidence for this section unless noted: `src/Muonroi.Pdf/Internal/Layout/BoxTreeBuilder.cs`
(style → box resolution), `BlockLayoutEngine.cs`, `FlexLayoutEngine.cs`,
`GridLayoutEngine.cs`, `TableLayoutEngine.cs`, `PaginationEngine.cs`;
golden tests in `tests/Muonroi.Pdf.Tests/Golden/`.

| Property | Status | Values / notes |
|---|---|---|
| `display` | 🟡🔒 | `block inline inline-block list-item flow-root none` ✅ (`none` removes the subtree); table values ✅ (below); `flex inline-flex grid inline-grid` ✅ engine / 🔒 policy (need `AllowModernLayout` or Designer policy); `contents` and `inline-table`/`table-column(-group)` degrade to block; unknown/vendor values ignored (UA default kept) |
| `width height min-/max-width min-/max-height` | ✅ | Lengths, `%`, `auto`/`none` where applicable, `calc()` family. No `fit-content/min-content/max-content` sizing keywords |
| `margin(-*)`, `padding(-*)` | ✅ | 1–4 value shorthands, `%`, `auto` left/right margins (centering). Logical properties ❌ |
| `box-sizing` | ✅ | `content-box` (initial) and `border-box` for width/height/min/max across block, flex, grid, table cells, inline-block, float and absolute boxes. `* { box-sizing: border-box }` works |
| `border`, `border-{side}`, `border-width/style/color`, per-side longhands | 🟡 | Width/style/color tokens in any order. Styles parsed: none hidden dotted dashed solid double groove ridge inset outset (painting of the 3D styles is approximate). `thin/medium/thick` resolve to 1/3/5px |
| `border-radius` | 🟡 | Single uniform radius (first token); `border-top-left-radius` read as fallback. Per-corner radii and elliptical `/` syntax ❌ |
| `box-shadow` | ✅ | Multiple layers, `inset`, offsets/blur/spread/color (`Internal/Layout/BoxShadowValue.cs`) |
| `outline(-*)`, `border-image` | ❌ | Ignored |
| `position` | 🟡🔒 | `static` (default), `relative` ✅ (containing block + `top/right/bottom/left` paint offsets; flow position unchanged), `absolute` ✅, `fixed` ✅ (repeated on every page, wkhtmltopdf-style) but 🔒 rejected by DefaultStrict; `sticky` ❌🔒 rejected by all policies |
| `top right bottom left`, `inset` | ✅ | For absolute/fixed/relative; lengths/`%`/`calc()`. `inset` expands 1–4 values, longhands win |
| `float`, `clear` | ✅🔒 | `left/right`, `clear: left/right/both`. 🔒 DefaultStrict rejects float. No `shape-outside` |
| `overflow`, `overflow-x/y` | 🟡 | `hidden/scroll/auto` stored for containing-block/clipping behaviour; no scrollbars (print). `overflow-x` then `overflow-y` are fallbacks when `overflow` is unset; per-axis clipping distinctions ❌ |
| `z-index` | ✅ | Integer stacking |
| `opacity` | ✅ | 0–1, incl. group transparency via ExtGState |
| `transform` | 🟡🔒 | 2D affine only: `translate(X/Y) scale(X/Y) rotate skew(X/Y) matrix`. 🔒 Legacy/Designer reject anything else (incl. all 3D: `translateZ`, `rotateX`, `perspective`); DefaultStrict does not check transform. `transform-origin` ❌ (pivot is box center), `transform-box` ❌ |
| `visibility` | ✅ | `hidden`/`collapse` keep layout space but do not paint, extract or tag; a descendant with `visibility:visible` paints again. `collapse` on table rows/row-groups removes the row space (cell/column collapse is paint-suppression only) |
| `aspect-ratio` | 🟡 | `W/H` or a number derives auto height from width (and auto width from explicit height) for block boxes, honoring box-sizing. `auto && ratio` intrinsic form ❌ |
| `object-fit`, `object-position` | ❌ | Images size from width/height/intrinsic size only |

### Flexbox (🔒 requires `AllowModernLayout` or Designer policy)

| Property | Status | Values / notes |
|---|---|---|
| `flex-direction`, `flex-wrap`, `flex-flow` | ✅ | row/row-reverse/column/column-reverse; nowrap/wrap/wrap-reverse |
| `justify-content` | 🟡 | flex-start/flex-end/center/space-between/space-around/space-evenly. `start/end/left/right/stretch` ❌ (fall back to default) |
| `align-items`, `align-self` | 🟡 | flex-start/flex-end/center/stretch/baseline (+`auto` for self). `start/end/self-*` ❌ |
| `align-content` | 🟡 | flex-start/flex-end/center/space-between/space-around/stretch (no space-evenly in flex) |
| `flex`, `flex-grow`, `flex-shrink`, `flex-basis` | ✅ | Full `flex` shorthand forms incl. `none/auto/initial`/single-number |
| `order` | ✅ | |
| `gap`, `row-gap`, `column-gap` | ✅ | One/two lengths, `%`/`calc()` via symbolic lengths |

### Grid (🔒 requires `AllowModernLayout` or Designer policy)

| Property | Status | Values / notes |
|---|---|---|
| `grid-template-columns/rows` | ✅ | Lengths, `%`, `fr`, `auto`, `minmax()`, `repeat(N, …)`, `repeat(auto-fill/auto-fit, …)` (repeat count clamped). Named lines `[name]` ❌, `fit-content()` ❌, `subgrid` ❌ |
| `grid-template-areas`, `grid-area` | ✅ | Quoted row strings; ragged rows rejected to empty |
| `grid-column`, `grid-row` | 🟡 | Line placement: `N`, `A / B`, `span K`, `N / span K`, negative lines. Named lines ❌. The `grid-column-start/end`, `grid-row-start/end` longhands are combined into the shorthands when the shorthand is absent |
| `grid-auto-columns/rows`, `grid-auto-flow` | 🟡 | Single track template; `row`/`column` only — `dense` token is stripped (sparse packing only) |
| `justify-items`, `justify-self` | 🟡 | start/end/center/stretch only |
| `align-items`, `justify-content`, `align-content` (grid) | 🟡 | start/end/center/stretch + space-between/around/evenly for content. Flex keywords (`flex-start`…) ❌ here |
| `grid`, `grid-template` shorthands | ❌ | Use the longhands |

### Tables

| Property | Status | Values / notes |
|---|---|---|
| `display: table / table-row-group / table-header-group / table-footer-group / table-row / table-cell / table-caption` | ✅ | Header/footer groups repeat across pages |
| `border-collapse` | ✅🔒 | `collapse`/`separate`; 🔒 DefaultStrict rejects `collapse` |
| `border-spacing` | 🟡 | Single length (two-value horizontal/vertical form not split) |
| `table-layout` | ✅ | `auto`/`fixed` |
| `vertical-align` (cell) | ✅ | top/middle/bottom (+ baseline-ish defaults) |
| `caption-side`, `empty-cells` | ❌ | Ignored |

### Paged media

| Property | Status | Values / notes |
|---|---|---|
| `break-before`, `break-after` (+ legacy `page-break-before/after`) | 🟡 | `page/always/left/right` → page break (left/right recto-verso distinction not honoured), `avoid`. `column/region` ❌ |
| `break-inside` (+ `page-break-inside`) | 🟡 | `avoid`/`avoid-page` |
| `orphans`, `widows` | ✅ | Positive integers (clamped to 100) |
| Running headers/footers | 🟡 | Via `@page` margin boxes (above) and API options, not `position: running()` / `string-set` / `target-counter` ❌ |

## Text & fonts

| Property | Status | Values / notes |
|---|---|---|
| `font-family` | ✅ | Ordered stack with fallback itemization; generic families mapped; bundled Liberation + optional Noto packages |
| `font-size` | ✅ | Lengths/`%`/`em`/`rem`; UA heading sizes. Keyword sizes (`small`, `large`, …) ❌ |
| `font-weight` | 🟡 | Binary: `bold/bolder` or numeric ≥700 → bold, everything else normal. No variable-font weights, `font-variation-settings` ❌ |
| `font-style` | 🟡 | `italic`/`oblique` → italic (synthetic oblique where needed) |
| `font` shorthand | 🟡 | See shorthands; `font-variant` token dropped |
| `font-variant`, `font-stretch`, `font-kerning`, `font-feature-settings`, `font-optical-sizing` | ❌ | `font-variant` is inherited but never consumed — no small-caps via CSS |
| `line-height` | ✅ | Unitless factor, `px`, `%`, `normal` |
| `color` | 🟡 | Color syntax limits above |
| `text-align` | ✅ | left/right/center/justify + `start/end` resolved against direction |
| `text-transform` | ✅ | `uppercase`, `lowercase`, `capitalize` (first letter of each word) |
| `text-decoration` | 🟡 | `underline`, `line-through` painted. `overline`, multiple lines, and the `-line/-style/-color/-thickness` longhands ❌ |
| `text-indent`, `letter-spacing`, `word-spacing` | ❌ | Inherited (and unit-resolved) but never consumed by layout — silently no effect |
| `white-space` | 🟡 | `nowrap`, `pre-wrap`, `pre-line` acted on in inline layout; `pre` and `break-spaces` are not accepted as computed values and degrade to normal wrapping |
| `word-break`, `overflow-wrap`, `word-wrap` | 🟡 | `break-all`, `break-word`, `anywhere` (→ break-word). `keep-all` ❌ |
| `text-overflow` | 🟡 | `ellipsis` only |
| `vertical-align` (inline) | 🟡 | baseline/sub/super/top/middle/bottom family for inline/inline-block alignment; length/`%` offsets ❌ |
| `direction`, `unicode-bidi` | 🟡 | `ltr/rtl`; `isolate/isolate-override/embed/bidi-override/plaintext` stored and used in bidi reordering. Complex-script shaping (Arabic/Indic/Thai) is limited; `writing-mode`, `text-orientation` ❌ |
| `list-style-type`, `list-style` (type token) | 🟡 | `none` hides markers; `disc/circle/square`, `decimal`, `decimal-leading-zero`, `lower/upper-alpha` (latin), `lower/upper-roman`. `list-style-position/image` ❌ |
| `hyphens`, `tab-size`, `text-shadow`, `text-rendering`, `quotes`, `counter-reset/increment` | ❌ | No hyphenation, no CSS counters outside `@page` margin boxes |
| `cursor`, `user-select`, `pointer-events`, `resize`, `appearance`, `accent-color`, `caret-color`, `scroll-behavior`, `touch-action`, `will-change`, `contain`, `container-type`, `isolation` | ❌ | Interaction/compositing properties; ignored in print |

## Backgrounds & images

| Property | Status | Values / notes |
|---|---|---|
| `background-color` | ✅ | Color syntax limits above; `transparent` honoured |
| `background-image` | 🟡 | `url(data:…)` images and gradients. External `http(s)` background URLs are not fetched by default resource policy — embed as data URI or resolve via `IResourceResolver` |
| `background` shorthand | 🟡 | Only the color **or** image **or** gradient part is extracted; position/size/repeat tokens in the shorthand are dropped — use longhands |
| `background-size` | ✅ | Lengths/`%`/`auto`/`cover`/`contain` |
| `background-position` | ✅ | Keywords, lengths/`%`, edge-offset form (`right 8px center`) |
| `background-repeat` | ✅ | repeat/repeat-x/repeat-y/no-repeat (+ two-value forms) |
| `background-clip/origin/attachment`, multiple background layers | ❌ | Single layer only |
| `linear-gradient()`, `radial-gradient()` | ✅ | In `background`/`background-image` |
| `conic-gradient()`, `repeating-*-gradient()` | ❌🔒 | Rejected by Legacy/Designer policy |
| `filter`, `backdrop-filter`, `clip-path`, `mix-blend-mode` | ❌🔒 | Not rendered. DefaultStrict rejects them fail-loud; under Legacy/Designer they are ignored (warned with `EnablePrintDiagnostics`) — pre-rasterize the element |
| `mask(-*)`, `shape-outside`, `image-rendering` | ❌ | Ignored |
| SVG presentation: `fill`, `stroke`, `stroke-width`, `opacity` | 🟡 | Read for inline `<svg>` children (attribute or CSS); full SVG CSS cascade ❌ |

## How this page is generated

`gen-css-matrix.py` (staged alongside this file) inventories the evidence
from a repo checkout so the matrix can be re-audited per release:

```bash
python3 gen-css-matrix.py --root /path/to/muonroi-building-block \
    --json css-evidence.json --md css-evidence.md
```

It extracts, from `src/Muonroi.Pdf*` and the Pdf test projects:

- properties read by name (`GetValue("…")`, style-map indexers,
  cascade shorthand `case "…":`) — 116 names at `ab60eb52`, of which
  `calc/min/clamp` are functions, leaving **~113 consumed properties**;
- dynamic name patterns (`$"border-{side}-style"` etc.) that must be
  expanded manually — this is how the per-side border longhands are
  accounted for;
- property literals in policy files (the 🔒 set);
- properties appearing in tests but never read by the engine — the
  silently-ignored candidates (e.g. `hyphens` at this commit;
  `box-sizing`/`visibility`/`aspect-ratio` were consumed in the
  silently-ignored fix pass and now warn-or-work instead of vanishing).

The script proves *consumption*, not *value coverage*: every 🟡 above comes
from reading the value handling in `BoxTreeBuilder.cs` / `CascadeResolver.cs`
/ the policies, and should be re-checked when those files change. If a
property you need is ❌, the fastest check is to search the engine for its
name — if nothing reads it, it does nothing, whatever the parser accepted.
