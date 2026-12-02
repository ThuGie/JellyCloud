---
name: JellyCloud Catalog
description: A professional screening library that inherits JellyNet themes with slate and amber stock fallbacks.
colors:
  bg: "var(--jn-bg, #171c24)"
  panel: "var(--jn-panel, #242d3a)"
  raised: "var(--jn-color-header, var(--jn-panel, #303c4c))"
  edge: "var(--jn-edge, #465363)"
  ink: "var(--jn-copy, #f1eee8)"
  muted: "var(--jn-muted, #b9c3cf)"
  accent: "var(--jn-accent, #efb979)"
  accent-ink: "var(--jn-accent-ink, #261e14)"
  danger: "#ffb6b2"
typography:
  headline:
    fontFamily: "system-ui, sans-serif"
    fontSize: "clamp(28px, 3vw, 40px)"
    fontWeight: 720
    lineHeight: 1.16
    letterSpacing: "-0.03em"
  title:
    fontFamily: "system-ui, sans-serif"
    fontSize: "15px"
    fontWeight: 650
    lineHeight: 1.4
  body:
    fontFamily: "system-ui, sans-serif"
    fontSize: "16px"
    lineHeight: 1.5
  label:
    fontFamily: "system-ui, sans-serif"
    fontSize: "13px"
    fontWeight: 550
rounded:
  chip: "6px"
  control: "8px"
  poster: "12px"
spacing:
  action-gap: "8px"
  field-gap: "6px"
  section-gap: "24px"
  grid-column: "20px"
  grid-row: "28px"
components:
  button-primary:
    backgroundColor: "{colors.accent}"
    textColor: "{colors.accent-ink}"
    rounded: "{rounded.control}"
    padding: "10px 18px"
  button-primary-hover:
    backgroundColor: "color-mix(in srgb, var(--accent) 86%, var(--ink))"
  button-secondary:
    backgroundColor: "{colors.panel}"
    textColor: "{colors.ink}"
    rounded: "{rounded.control}"
    padding: "10px 18px"
  button-secondary-hover:
    backgroundColor: "{colors.raised}"
  select:
    backgroundColor: "{colors.panel}"
    textColor: "{colors.ink}"
    rounded: "{rounded.control}"
    padding: "8px 10px"
  chip:
    backgroundColor: "{colors.raised}"
    textColor: "{colors.ink}"
    rounded: "{rounded.chip}"
    padding: "5px 10px"
---

# Design System: JellyCloud Catalog

## Overview

**Creative North Star: "Screening Library"**

The approved screening-library direction uses poster art, restrained tonal surfaces and familiar system typography. JellyNet inherits its active theme; stock Jellyfin uses slate and warm amber fallbacks. Its professional character comes from clear hierarchy, compact controls and readable source and episode lists.

This document covers the catalog surface implemented in `Web/catalog.css` and `Web/catalog-client.js`. The root `DESIGN.md` covers settings and remains a separate system. The frontmatter records normative tokens from the implementation; the adjacent sidecar carries motion, breakpoints and previews.

**Key Characteristics:**

- Poster-led browsing with quiet metadata.
- Tonal depth and restrained corners.
- Episode version choices and language controls grounded in reported track labels.

## Colors

### Primary

The active theme accent identifies primary actions, selected tabs, focus and selected text; accent ink supplies action labels. Hover mixes accent with primary copy. Warm amber is the stock fallback only.

### Neutral

In JellyNet, inherit `--jn-bg`, `--jn-panel`, `--jn-copy`, `--jn-muted`, `--jn-edge`, `--jn-accent` and `--jn-accent-ink`. Raised surfaces prefer `--jn-color-header`, then `--jn-panel`. The frontmatter preserves these CSS expressions and their stock fallback values. Ground anchors the page; panel supports controls; raised distinguishes chips and hover states; edge draws separators; ink and muted establish copy hierarchy.

The soft red `danger` token identifies request errors.

## Typography

Use the system font throughout, matching the surrounding Jellyfin interface. Headings are compact and slightly tightened; poster titles use the frontmatter title role and clamp to two lines. Supporting metadata uses smaller muted copy (13px); section headings use a larger step (23px). Paragraphs cap at 72 characters, with synopsis text given a more relaxed line height (1.75). Counts use tabular numerals.

## Layout

The centered content container has a maximum width (1392px) and desktop padding (36px 48px 56px). Search precedes media tabs and a labelled filter tray. The poster grid starts at six columns, then uses five at 1100px, four at 800px and two at 600px. The main filter tray contains Genre, Provider and Sort by in three columns, reducing to two on phones. Search and All titles/Movies/Series tabs remain above it. The filter tray defaults open at widths of at least 760px and also opens when filters are active.

Title detail pairs a sticky poster (240px wide) with information and source rows. Smaller layouts narrow the poster; phones use an inline poster and stacked actions. Episode filters move from three columns to stacked label/control rows on phones. Main phone padding is 24px 18px 40px. Keep actions able to wrap when space is constrained.

## Elevation & Depth

Depth comes from tonal layers and borders. There are no box shadows. Source and episode rows use separators rather than raised cards. Poster hover provides a small scale change (1.035); detail entry moves upward from a small offset (6px). Reduced motion disables animation and transitions.

## Shapes

Controls have gently curved corners; chips and metadata tags are tighter. Poster art uses the larger corner token and a portrait ratio (2:3), with clipping around hover expansion. Reuse these shapes across catalog views.

## Components

**Buttons:** Theme-accent primary actions, panel-tone secondary actions and transparent muted quiet actions. Standard buttons have a minimum height (44px); disabled controls reduce opacity (0.5). Keyboard focus uses a theme-accent outline (2px) with offset (4px).

**Search and fields:** The search field sits in a single slate container with a primary submit action. Native selects retain visible labels, panel fills and edge-colored borders. Global version, audio and subtitle filters are absent because unverified catalog coverage would imply unsupported availability. Episode lists retain Dubbed, Subbed and Original / raw choices. Audio and subtitle selectors appear only when real track labels are available from an explicit Check languages action.

**Tabs and chips:** Active media tabs pair accent text with an underline (3px). Removable active-filter chips use the raised tone; their compact minimum height is 34px.

**Poster cards:** Artwork leads; source count sits at the lower right of the poster. Titles and muted metadata sit below. Hover accents the title and subtly scales the artwork inside its clip.

**Source and episode rows:** Provider or episode identity leads, with reported episode version and track metadata kept local to the episode list. Watch/open actions use the primary style and Download uses secondary. Episode rows also expose a quiet language-check action. Keep status text within the corresponding row so pending work and errors remain attributable. Title entry does not automatically inspect availability across all sources.

**Feedback:** Initial catalog loading uses static poster placeholders; pending requests use a compact spinner. Empty results show explanatory text and a filter-reset action. Request errors use the danger color and retry actions where implemented.

## Do's and Don'ts

- **Do** inherit active JellyNet theme variables; use slate and amber only as stock fallbacks.
- **Do** preserve visible labels, keyboard focus, wrapping actions and reduced-motion behavior.
- **Do** keep episode language controls dependent on real reported track labels.
- **Don't** introduce shadows, decorative display typography or unverified global language/version filters.
- **Don't** treat this surface-specific specification as a replacement for the settings design system.
