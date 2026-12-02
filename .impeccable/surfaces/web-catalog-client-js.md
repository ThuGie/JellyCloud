---
version: 1
slug: "web-catalog-client-js"
primary_target: "Web/catalog-client.js"
related_targets: []
---

# Cloud catalog

Mode: Operate. Jellyfin members browse enabled providers, choose a source and reach playable movies or episodes. The plugin owns both stock and JellyNet catalog routes without modifying JellyNet. Account authorization, native playback, navigation and downloading permissions remain intact.

## Direction contract

THESIS: A screening library makes poster art the primary browsing surface, with source and episode decisions in clear lists.

OWN-WORLD: Inherit active JellyNet colors when enabled. Stock fallback: slate ground #171c24, blue-slate controls #242d3a, warm-white copy #f1eee8 and amber #efb979 selection. System typography matches Jellyfin; restrained radii and tonal layers.

STORY: Search, narrow by movie/series, genre and provider; inspect a title; choose one source; open or download an episode. Dubbed/Subbed/Raw filtering is episode-local. Language controls appear only after real track labels are available.

FIRST VIEWPORT: Native Jellyfin header retained, compact 38px catalog heading and search, Movies/Series tabs, clearly labelled filter tray and six-column poster grid. Title detail pairs cover art with synopsis and provider rows. Signature interaction: source selection expands into an episode list with independent dubbed/subbed filters and downloads. Motion: a short detail reveal, reduced-motion respected.

FORM: Grounded candidate 5, screening notes translated into a media library. seed:05c4330d3972b757. User chose the first screening-library layout explicitly. The approved sketch is .impeccable/mocks/decision/screening.html.

FINISH: unreviewed and undocumented is unfinished; this build ends with the finish review, the verdict, DESIGN.md, and every shipping raster carrying its provenance
