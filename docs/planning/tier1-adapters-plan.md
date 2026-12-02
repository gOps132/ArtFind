# Tier 1 Source Adapters — Implementation Plan

Implementation plan for expanding ArtFind's ingestion pipeline with the Tier 1 **Source Platforms** identified in [source-platforms.md](./source-platforms.md): **Reddit**, **Tumblr**, **Misskey / Pixelfed**, and **expanded Mastodon**.

## Architecture Fit

ArtFind's existing pipeline already supports pluggable adapters cleanly:
- **Contract**: `ISourceAdapter` / `SourceAdapterBase` in `src/ArtFind.Core/Adapters/ISourceAdapter.cs`
- **Orchestration & Deduplication**: `SourceAdapterRegistry.SyncAllAsync` merges Artists across Source Platforms by normalized `ArtistPageUrl`
- **Normalization**: `ArtistNormalizer` handles URL normalization, `#noartfind` opt-out detection, `CommissionStatus` heuristics, price extraction, and content rating signals
- **Sync Worker**: `src/ArtFind.Sync/Program.cs` runs one-shot or `--loop`, applies optional Workers AI classification, upserts to Supabase, and writes `artists.json`

---

## Phase 0: Shared Foundations (Pre-Adapter Prep)

Before adding more live adapters, make the registry and sync worker resilient to multi-platform failure modes:

1. **Per-adapter fault isolation in `SourceAdapterRegistry`**
   - Today, an unhandled HTTP/rate-limit failure in one adapter aborts the entire `SyncAllAsync` run.
   - Add per-adapter error capture (logging the failed platform while still publishing healthy platforms' results, with an option to fail fast in single-source pilot modes).
2. **Credential-gated registration in `ArtFind.Sync`**
   - Register credentialed adapters (Reddit, Tumblr) automatically **only** when their environment variables are present, keeping `dotnet run --project src/ArtFind.Sync` zero-config out of the box.
   - Document new optional env vars in `.env.example` and pass them through in `docker-compose.yml`.
3. **Platform-agnostic UI & Supabase verification**
   - Confirm `SupabaseCatalogWriter`, `opt_out_registry`, and `ArtFind.Web` badges/filters render arbitrary `PlatformName` values (`reddit`, `tumblr`, `misskey`, `pixelfed`) cleanly without hardcoded platform checks.

---

## Phase 1: Reddit (`RedditSourceAdapter`) — Highest ROI

### Prerequisites (Manual Setup)
1. Create a free Reddit account (or use an existing one).
2. Register a **script** OAuth application at `https://www.reddit.com/prefs/apps`.
3. Set environment variables:
   - `REDDIT_CLIENT_ID`
   - `REDDIT_CLIENT_SECRET`
   - `REDDIT_USER_AGENT` (required by Reddit API rules, e.g. `dotnet:ArtFind:0.1 (by /u/<your-username>)`)

> Uses OAuth2 `grant_type=client_credentials` (read-only app token, 100 QPM free tier — no account password required). Free tier is non-commercial / personal / open-source only.

### Ingestion Design
- **Target subreddits** (configurable): `HungryArtists`, `artcommissions`, `commissions`, `starvingartists`.
- **Endpoints**: `https://oauth.reddit.com/r/{sub}/new.json?limit=50` (and/or flair-filtered search).
- **Filtering rules**:
  - Require `[FOR HIRE]` / `For Hire` flair or title prefix; **strictly exclude** `[HIRING]` posts (those are Commissioners, not Artists).
  - Skip `[deleted]` / `[removed]` authors, `AutoModerator`, and `#noartfind` opt-outs.
  - Respect `X-Ratelimit-Remaining`, `X-Ratelimit-Reset`, and `429 Retry-After`.
- **Field mapping**:
  - `PlatformName`: `"reddit"`
  - `SourceProfile.ExternalId`: `author_fullname` (e.g. `t2_...`), falling back to lowercase username; URL `https://www.reddit.com/user/{author}`.
  - `ArtistPageUrl`: First recognized portfolio/commission URL (`vgen.co`, `carrd.co`, `ko-fi.com`, `artistree.io`, `artstation.com`, etc.) from post link or selftext, falling back to Reddit user profile.
  - `Previews`: Thumbnail/preview URLs from Reddit galleries (`media_metadata`), `preview.images`, or `i.redd.it` (never re-hosting full-res artwork).
  - `PriceRange` & tags: Extract from post title + selftext via `ArtistNormalizer` (Reddit `[FOR HIRE]` titles commonly include explicit starting prices and style keywords).
  - `ContentRating`: Honor `over_18` flag plus `ArtistNormalizer` adult signals.
- **Tests**: `tests/ArtFind.Core.Tests/RedditSourceAdapterTests.cs` covering OAuth token exchange, `[HIRING]` exclusion, gallery previews, `over_18`, `#noartfind`, and `429` handling.

---

## Phase 2: Tumblr (`TumblrSourceAdapter`)

### Prerequisites (Manual Setup)
1. Create a free Tumblr account.
2. Register an application at `https://www.tumblr.com/oauth/apps` to obtain the **OAuth Consumer Key**.
3. Set environment variable:
   - `TUMBLR_API_KEY` (passed as `api_key` for public v2 reads)

### Ingestion Design
- **Endpoints**:
  - `GET https://api.tumblr.com/v2/tagged?tag={tag}&api_key={key}` for tags: `commissions open`, `art commissions`, `commission info`.
  - `GET https://api.tumblr.com/v2/blog/{blog-identifier}/info?api_key={key}` (called only for candidates passing post-level filters to conserve hourly quota).
- **Filtering rules**:
  - Ignore reblogs without original artist authorship (prefer root posts where `trail` is empty or author matches root blog).
  - Require at least one public image block (NPF `content` image blocks or legacy `photos`) and an explicit open-commission signal outside hashtags via `ArtistNormalizer.DetectCommissionStatus`.
  - Respect `#noartfind` in blog description, title, or post tags.
- **Field mapping**:
  - `PlatformName`: `"tumblr"`
  - `SourceProfile.ExternalId`: `blog.uuid`; handle = `blog.name`; URL = `blog.url`.
  - `ArtistPageUrl`: Portfolio/commission link extracted from blog description or post body, falling back to `blog.url`.
  - `ContentRating`: Honor `blog.is_nsfw` / `is_adult` plus `ArtistNormalizer`.
- **Tests**: `tests/ArtFind.Core.Tests/TumblrSourceAdapterTests.cs` covering NPF + legacy photo posts, reblog filtering, NSFW flagging, and opt-outs.

---

## Phase 3: Fediverse Expansion (Zero Credentials Required)

### 3a. Mastodon Multi-Instance Discovery
- Expand `MastodonCandidateDiscoverer.DefaultInstances` beyond `mastodon.social` to art-focused instances:
  - `https://mastodon.art`
  - `https://artalley.social`
  - `https://icosahedron.website`
  - `https://peoplemaking.games`
- Keep `mastodon-seeds.json` for curated high-trust accounts, and optionally add a CLI flag (e.g. `--mastodon-auto`) to feed newly discovered candidates directly into `MastodonSourceAdapter` with strict quality gates.

### 3b. Misskey (`MisskeySourceAdapter`)
- Target public Misskey instances (starting with `https://misskey.io`, configurable list).
- **Endpoint**: `POST {instance}/api/notes/search-by-hashtag` with tags such as `commissionsopen`, `artcommissions`, `skeb`, `コミッション`.
- **Filtering & mapping**:
  - Skip replies, renotes, bots (`user.isBot`), non-public visibility, and `#noartfind`.
  - Extract `ArtistPageUrl` from `user.fields` and `user.description` (frequently links Skeb, VGen, Pixiv, or Carrd).
  - Map `files[].thumbnailUrl` for previews and honor `files[].isSensitive` for `ContentRating`.
- **Tests**: `tests/ArtFind.Core.Tests/MisskeySourceAdapterTests.cs`.

### 3c. Pixelfed Evaluation
- Pixelfed instances (`pixelfed.social`, `pixelfed.art`) expose Mastodon-compatible public tag timelines (`/api/v1/timelines/tag/{tag}`).
- Verify payload compatibility against `MastodonSourceAdapter` / `MastodonCandidateDiscoverer` so we can reuse existing Fediverse code instead of maintaining a duplicate adapter.

---

## Suggested Implementation Order

1. **Phase 0** (Shared foundations: fault isolation + env gating + UI/DB check)
2. **Phase 3a/3b** (Fediverse: Mastodon multi-instance + Misskey) — *zero accounts needed, can start immediately*
3. **Phase 1** (Reddit) — *as soon as `REDDIT_CLIENT_ID` / `REDDIT_CLIENT_SECRET` are ready*
4. **Phase 2** (Tumblr) — *as soon as `TUMBLR_API_KEY` is ready*

*(Phases 1 and 3 are independent and can be swapped if you want Reddit live first.)*
