# Source Platforms Feasibility Ranking

Planning reference evaluating candidate **Source Platforms** for ArtFind Artist discovery, ranked from most feasible to least feasible, with notes on whether creating an account or registering API credentials is worth the effort.

## Current Baseline

- **Bluesky** — Implemented (`BlueskySourceAdapter`). Public AT Protocol API; no account or credentials required.
- **Mastodon** — Local pilot implemented (`MastodonSourceAdapter`). Public Mastodon REST API; no account required for public instance lookups.

---

## Tier 1: High Feasibility — Official Free APIs (Best ROI)

| Rank | Source Platform | Access Method | Account Needed? | Worth Making an Account? | Signal Quality & Notes |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **1** | **Tumblr** | Official API v2 (`/v2/tagged`, blog posts) | Yes (free account + Developer Consumer Key) | **Yes — highest self-service ROI** | Free official social API with a large indie/character/fandom illustrator base posting `#commissions open` with Carrd/Ko-fi/VGen links. Hourly rate limits apply; requires open-commission heuristics similar to Bluesky. |
| **2** | **Misskey & Pixelfed** (Fediverse: `misskey.io`, `pixelfed.art`, etc.) | Public JSON APIs (`/api/notes/search-by-tag`, Mastodon-compatible endpoints) | No (optional for higher limits on some instances) | **Not needed** | Implemented (`MisskeySourceAdapter`). `misskey.io` has a large Japanese/anime illustrator community (often linking Skeb/Pixiv); Pixelfed is art/photo-focused. |
| **3** | **Mastodon (Expanded Multi-Instance)** | Public REST API | No | **Not needed** | Expanded `MastodonCandidateDiscoverer` across art instances (`mastodon.art`, `mastodon.social`, `artalley.social`, `icosahedron.website`, `peoplemaking.games`) with zero credentials. |
| **4** | **Reddit** (`r/HungryArtists`, `r/artcommissions`, `r/commissions`, `r/starvingartists`) | Official OAuth API (100 QPM free tier — **manual approval required**) | Yes (free account + manual Responsible Builder Policy approval; self-service `prefs/apps` now defaults to `0` max clients; unauthenticated `.json`/`.rss` throttles to 429) | **Only if approved** | Still the cleanest `[FOR HIRE]` signal on the web, but Reddit closed self-service OAuth app creation ("max clients have been reached" on `prefs/apps`). Requires submitting a developer approval request and waiting for manual review. |

---

## Tier 2: Medium Feasibility — Extra Friction or Niche Scope

| Rank | Source Platform | Access Method | Account Needed? | Worth Making an Account? | Signal Quality & Caveats |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **5** | **DeviantArt** | Official REST API (OAuth2) | Yes (free account + Dev app) | **Maybe** | Large artist base and built-in commission widgets, but clunky pagination/throttling, mature-content gating, and Cloudflare-blocked HTML. |
| **6** | **Newgrounds** | Public HTML / RSS (no official discovery API) | No | **Not needed** | Indie illustration/animation hub with an explicit "Commissions" profile flag. Smaller volume and strict anti-bot rate limits. |
| **7** | **Itch.io** | Public browse / RSS pages | No | **Not needed** | Niche: useful mainly for game-art, pixel-art, sprites, and UI illustrators; less commission-first than Reddit or Tumblr. |
| **8** | **FurAffinity / Toyhouse** | HTML only (no public API) | Yes (Toyhouse is invite-only; FA gates mature content) | **Only for furry/OC niche** | Very high commission density, but strict anti-scraping rules and tight community norms. |

---

## Tier 3: Low Feasibility — Great Artist Pages, Poor Scraping Targets

Making an account on these platforms does **not** grant API access, and direct scraping risks Cloudflare blocks, ToS violations, or artist community backlash. Prefer discovering these URLs as **Artist Pages** linked from Tier 1 platforms.

| Rank | Source Platform | Access Method | Worth Making an Account? | Why |
| :--- | :--- | :--- | :--- | :--- |
| **9** | **VGen / Artistree / Ko-fi / Skeb** | No public discovery API; Cloudflare-protected | **No** | Highest commission intent, but no open API and ToS prohibit automated scraping. Keep linking to them as **Artist Pages** extracted from Bluesky/Reddit/Tumblr. |
| **10** | **ArtStation / Behance / Dribbble** | No free public search API; aggressive Cloudflare/bot walls | **No** | Requires paid headless-browser/proxy infrastructure (e.g., Apify/Firecrawl), which does not fit ArtFind's lightweight model. |
| **11** | **Cara.app** | No public API; explicit anti-scraping `robots.txt` | **Hard No** | Cara's identity centers on anti-scraping protection. Scraping it risks severe artist backlash; only consider if an official opt-in API is ever offered. |

---

## Tier 4: Practically Unfeasible

| Rank | Source Platform | Why It Is Not Worth Pursuing |
| :--- | :--- | :--- |
| **12** | **Pixiv** | No official third-party API; search requires login; unofficial mobile-API tokens violate ToS and trigger CAPTCHAs/bans. |
| **13** | **X (Twitter)** | Free API tier cannot search/read; Basic tier is $200+/month; scraping leads to rapid account bans. |
| **14** | **Instagram / Threads** | Meta Graph API does not allow general public artist/hashtag discovery; automated scraping triggers immediate account locks. |
| **15** | **Pinterest / Fiverr** | Pinterest is mostly reposts with poor attribution and no reliable **Commission Status**; Fiverr has aggressive anti-bot defenses and conflicts with ArtFind's direct-to-Artist-Page model. |

---

## Recommended Next Steps

1. **Reddit adapter** — Create one free Reddit account + OAuth script app and ingest `[FOR HIRE]` posts from `r/HungryArtists`, `r/artcommissions`, and `r/commissions`.
2. **Tumblr adapter** — Create one free Tumblr account + API v2 Consumer Key and poll commission tags.
3. **Fediverse expansion** — Graduate Mastodon to scheduled multi-instance discovery and add Misskey (`misskey.io`) / Pixelfed without requiring credentials.
4. **Opt-in Artist self-submission** — Add a submission flow so Artists on locked-down platforms (VGen, Cara, Ko-fi, X, Instagram) can list their **Artist Page** voluntarily without scraping.
