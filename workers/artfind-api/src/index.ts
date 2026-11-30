export interface Env {
  THUMBS_BUCKET?: R2Bucket;
  SEARCH_CACHE_TTL_HOURS?: string;
  ALLOWED_ORIGIN?: string;
  SUPABASE_URL?: string;
  SUPABASE_SERVICE_ROLE_KEY?: string;
}

interface DiscoveredArtist {
  id: string;
  displayName: string;
  bioSnippet: string;
  avatarUrl: string | null;
  artistPageUrl: string;
  artistPageType: string;
  contentRating: "sfw" | "nsfw";
  previews: Array<{
    thumbnailUrl: string;
    altText: string;
    aspectWidth: number;
    aspectHeight: number;
    sourcePostUrl: string | null;
  }>;
  sourceHandle: string;
  sourceExternalId: string;
  sourceProfileUrl: string;
  sourcePostUrl: string | null;
  lastVerifiedAt: string;
}

const BSKY_API = "https://public.api.bsky.app/xrpc";
const USER_AGENT = "ArtFind-API/0.1 (+https://github.com/gOps132/ArtFind)";
const MAX_THUMB_BYTES = 5 * 1024 * 1024;

const ALLOWED_THUMB_HOST_SUFFIXES = [
  "cdn.bsky.app",
  "files.mastodon.social",
  "media.mastodon.art",
  "cdn.masto.host",
];

const NSFW_LABELS = new Set(["porn", "sexual", "nudity", "graphic-media", "nsfw"]);
const ADULT_RE = /🔞|(?<!\w)(?:18\+|\+18)(?!\w)|\b(?:nsfw|adults?[- ]only|adult content|no minors|minors dni)\b/i;
const NOT_ADULT_RE = /\b(?:no\s+(?:nsfw|adult content)|nsfw[- ]free)\b|\bsfw\s*\(nsfw on [^)]*\)/gi;
const OPTOUT_RE = /(?:#noartfind|#noindex|do not index|no scraping|no aggregators)/i;
const CLOSED_RE = /\b(?:commissions?\s*(?:are\s*)?(?:closed|paused|full|unavailable)|comms?\s*[:\-]?\s*(?:closed|full|waitlist))\b/i;
const OPEN_RE = /\b(?:commissions?\s*(?:are\s*)?open|comms?\s*[:\-]?\s*open|open\s+for\s+commissions?|accepting\s+commissions?|taking\s+commissions?|slots?\s*open)\b/i;
const URL_RE = /https?:\/\/[^\s<>()[\]"']+/gi;

// Lightweight per-isolate cache fallback when Supabase is not configured locally
const memoryQueryCache = new Map<string, { expiresAt: number; artists: DiscoveredArtist[] }>();

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const corsOrigin = env.ALLOWED_ORIGIN || "*";
    if (request.method === "OPTIONS") {
      return new Response(null, { status: 204, headers: corsHeaders(corsOrigin) });
    }

    const url = new URL(request.url);

    if (request.method === "GET" && url.pathname === "/health") {
      return json(
        {
          ok: true,
          supabaseConfigured: Boolean(env.SUPABASE_URL && env.SUPABASE_SERVICE_ROLE_KEY),
          r2Configured: Boolean(env.THUMBS_BUCKET),
        },
        200,
        corsOrigin
      );
    }

    if (request.method === "GET" && url.pathname === "/api/search") {
      return handleOnDemandSearch(url, env, corsOrigin);
    }

    if (request.method === "GET" && url.pathname === "/api/thumb") {
      return handleThumbProxy(url, env, corsOrigin);
    }

    return json({ error: "Not found" }, 404, corsOrigin);
  },
};

async function handleOnDemandSearch(url: URL, env: Env, corsOrigin: string): Promise<Response> {
  const rawQuery = (url.searchParams.get("q") ?? "").trim();
  if (rawQuery.length < 2 || rawQuery.length > 80) {
    return json({ error: "Query 'q' must be between 2 and 80 characters." }, 400, corsOrigin);
  }

  const queryKey = rawQuery.toLowerCase().replace(/\s+/g, " ");
  const ttlHours = Math.max(1, Number(env.SEARCH_CACHE_TTL_HOURS ?? "12") || 12);
  const ttlMs = ttlHours * 60 * 60 * 1000;
  const now = Date.now();
  const hasSupabase = Boolean(env.SUPABASE_URL && env.SUPABASE_SERVICE_ROLE_KEY);

  if (hasSupabase) {
    const cached = await checkSupabaseSearchCache(env, queryKey);
    if (cached) {
      return json(
        { cached: true, query: queryKey, resultCount: cached.result_count, artists: [] },
        200,
        corsOrigin
      );
    }
  } else {
    const mem = memoryQueryCache.get(queryKey);
    if (mem && mem.expiresAt > now) {
      return json(
        { cached: true, query: queryKey, resultCount: mem.artists.length, artists: mem.artists },
        200,
        corsOrigin
      );
    }
  }

  const searchQuery = /\bcommissions?\b|\bvgen\b/i.test(queryKey)
    ? queryKey
    : `${queryKey} commissions`;

  const discovered = await searchBlueskyArtists(searchQuery, 20);

  if (hasSupabase) {
    const upserted = await upsertArtistsToSupabase(env, discovered);
    await writeSupabaseSearchCache(env, queryKey, upserted, new Date(now + ttlMs).toISOString());
    return json(
      { cached: false, query: queryKey, resultCount: upserted, artists: discovered },
      200,
      corsOrigin
    );
  }

  memoryQueryCache.set(queryKey, { expiresAt: now + ttlMs, artists: discovered });
  return json(
    { cached: false, query: queryKey, resultCount: discovered.length, artists: discovered },
    200,
    corsOrigin
  );
}

async function handleThumbProxy(url: URL, env: Env, corsOrigin: string): Promise<Response> {
  const target = url.searchParams.get("url");
  if (!target) {
    return json({ error: "Missing 'url' query parameter." }, 400, corsOrigin);
  }

  let parsed: URL;
  try {
    parsed = new URL(target);
  } catch {
    return json({ error: "Invalid URL." }, 400, corsOrigin);
  }

  if (parsed.protocol !== "https:" || !isAllowedThumbHost(parsed.hostname)) {
    return json({ error: "Thumbnail host is not allowlisted." }, 403, corsOrigin);
  }

  const key = `thumbs/${await sha256Hex(parsed.toString())}`;
  if (env.THUMBS_BUCKET) {
    const cached = await env.THUMBS_BUCKET.get(key);
    if (cached) {
      return new Response(cached.body, {
        status: 200,
        headers: {
          ...corsHeaders(corsOrigin),
          "Content-Type": cached.httpMetadata?.contentType ?? "image/jpeg",
          "Cache-Control": "public, max-age=604800, immutable",
          "X-Cache": "HIT",
        },
      });
    }
  }

  const upstream = await fetch(parsed.toString(), {
    headers: { "User-Agent": USER_AGENT },
    cf: { cacheEverything: true, cacheTtl: 604800 },
  });
  if (!upstream.ok) {
    return json({ error: `Upstream returned ${upstream.status}` }, 502, corsOrigin);
  }

  const contentType = upstream.headers.get("Content-Type") ?? "";
  if (!contentType.startsWith("image/")) {
    return json({ error: "Upstream response is not an image." }, 415, corsOrigin);
  }

  const bytes = await upstream.arrayBuffer();
  if (bytes.byteLength === 0 || bytes.byteLength > MAX_THUMB_BYTES) {
    return json({ error: "Image exceeds allowed size." }, 413, corsOrigin);
  }

  if (env.THUMBS_BUCKET) {
    await env.THUMBS_BUCKET.put(key, bytes, {
      httpMetadata: { contentType },
    });
  }

  return new Response(bytes, {
    status: 200,
    headers: {
      ...corsHeaders(corsOrigin),
      "Content-Type": contentType,
      "Cache-Control": "public, max-age=604800, immutable",
      "X-Cache": env.THUMBS_BUCKET ? "MISS" : "EDGE",
    },
  });
}

async function searchBlueskyArtists(query: string, limit: number): Promise<DiscoveredArtist[]> {
  const searchRes = await fetch(
    `${BSKY_API}/app.bsky.actor.searchActors?q=${encodeURIComponent(query)}&limit=${limit}`,
    { headers: { "User-Agent": USER_AGENT } }
  );
  if (!searchRes.ok) return [];

  const searchJson = (await searchRes.json()) as {
    actors?: Array<{
      did: string;
      handle: string;
      displayName?: string;
      description?: string;
      avatar?: string;
      labels?: Array<{ val?: string }>;
    }>;
  };

  const actors = searchJson.actors ?? [];
  const results: DiscoveredArtist[] = [];
  const nowIso = new Date().toISOString();

  for (const actor of actors) {
    const bio = actor.description ?? "";
    const name = actor.displayName?.trim() || actor.handle;
    if (OPTOUT_RE.test(bio) || CLOSED_RE.test(bio) || !OPEN_RE.test(bio)) continue;

    // Fetch recent media posts authored by this artist (skip reposts)
    const feedRes = await fetch(
      `${BSKY_API}/app.bsky.feed.getAuthorFeed?actor=${encodeURIComponent(actor.did)}&filter=posts_with_media&limit=4`,
      { headers: { "User-Agent": USER_AGENT } }
    );
    if (!feedRes.ok) continue;

    const feedJson = (await feedRes.json()) as {
      feed?: Array<{
        reason?: unknown;
        post?: {
          uri?: string;
          author?: { did?: string; handle?: string };
          record?: { text?: string; createdAt?: string };
          labels?: Array<{ val?: string }>;
          embed?: {
            images?: Array<{ thumb?: string; alt?: string; aspectRatio?: { width?: number; height?: number } }>;
            media?: {
              images?: Array<{ thumb?: string; alt?: string; aspectRatio?: { width?: number; height?: number } }>;
            };
          };
        };
      }>;
    };

    const previews: DiscoveredArtist["previews"] = [];
    let isNsfw = hasNsfwLabels(actor.labels) || hasAdultSignal(name, bio);
    let latestPostUrl: string | null = null;
    let lastVerifiedAt = nowIso;

    for (const item of feedJson.feed ?? []) {
      if (item.reason || !item.post || item.post.author?.did !== actor.did) continue;
      const postText = item.post.record?.text ?? "";
      if (OPTOUT_RE.test(postText)) {
        previews.length = 0;
        break;
      }

      isNsfw ||= hasNsfwLabels(item.post.labels) || hasAdultSignal(postText);
      const rkey = item.post.uri?.split("/").pop();
      const postUrl = rkey ? `https://bsky.app/profile/${actor.handle}/post/${rkey}` : null;
      latestPostUrl ??= postUrl;
      if (item.post.record?.createdAt) lastVerifiedAt = item.post.record.createdAt;

      const imgs = item.post.embed?.images ?? item.post.embed?.media?.images ?? [];
      for (const img of imgs) {
        if (!img.thumb || previews.length >= 4) continue;
        previews.push({
          thumbnailUrl: img.thumb,
          altText: img.alt ?? "",
          aspectWidth: img.aspectRatio?.width || 4,
          aspectHeight: img.aspectRatio?.height || 3,
          sourcePostUrl: postUrl,
        });
      }
    }

    if (previews.length === 0) continue;

    const profileUrl = `https://bsky.app/profile/${actor.handle}`;
    const { url: artistPageUrl, pageType } = selectArtistPage(bio, profileUrl);

    results.push({
      id: `bluesky:${actor.did}`,
      displayName: name,
      bioSnippet: bio.replace(/\s+/g, " ").trim().slice(0, 220),
      avatarUrl: actor.avatar ?? null,
      artistPageUrl,
      artistPageType: pageType,
      contentRating: isNsfw ? "nsfw" : "sfw",
      previews,
      sourceHandle: actor.handle,
      sourceExternalId: actor.did,
      sourceProfileUrl: profileUrl,
      sourcePostUrl: latestPostUrl,
      lastVerifiedAt,
    });
  }

  return results;
}

async function checkSupabaseSearchCache(
  env: Env,
  queryKey: string
): Promise<{ result_count: number } | null> {
  const base = env.SUPABASE_URL!.replace(/\/$/, "");
  const nowIso = new Date().toISOString();
  const res = await fetch(
    `${base}/rest/v1/search_cache?query_key=eq.${encodeURIComponent(queryKey)}&expires_at=gt.${encodeURIComponent(nowIso)}&select=result_count`,
    { headers: supabaseHeaders(env) }
  );
  if (!res.ok) return null;
  const rows = (await res.json()) as Array<{ result_count: number }>;
  return rows[0] ?? null;
}

async function writeSupabaseSearchCache(
  env: Env,
  queryKey: string,
  resultCount: number,
  expiresAtIso: string
): Promise<void> {
  const base = env.SUPABASE_URL!.replace(/\/$/, "");
  await fetch(`${base}/rest/v1/search_cache?on_conflict=query_key`, {
    method: "POST",
    headers: {
      ...supabaseHeaders(env),
      "Content-Type": "application/json",
      Prefer: "resolution=merge-duplicates,return=minimal",
    },
    body: JSON.stringify({
      query_key: queryKey,
      platform: "bluesky",
      result_count: resultCount,
      searched_at: new Date().toISOString(),
      expires_at: expiresAtIso,
    }),
  });
}

async function upsertArtistsToSupabase(env: Env, artists: DiscoveredArtist[]): Promise<number> {
  const base = env.SUPABASE_URL!.replace(/\/$/, "");
  let upserted = 0;

  for (const a of artists) {
    const res = await fetch(`${base}/rest/v1/artists?on_conflict=artist_page_url&select=id`, {
      method: "POST",
      headers: {
        ...supabaseHeaders(env),
        "Content-Type": "application/json",
        Prefer: "resolution=merge-duplicates,return=representation",
      },
      body: JSON.stringify({
        display_name: a.displayName,
        bio_snippet: a.bioSnippet,
        avatar_url: a.avatarUrl,
        artist_page_url: a.artistPageUrl,
        artist_page_type: a.artistPageType,
        commission_status: "open",
        content_rating: a.contentRating,
        source_platform: "bluesky",
        source_handle: a.sourceHandle,
        source_profile_url: a.sourceProfileUrl,
        source_post_url: a.sourcePostUrl,
        last_verified_at: a.lastVerifiedAt,
        updated_at: new Date().toISOString(),
      }),
    });
    if (!res.ok) continue;

    const rows = (await res.json()) as Array<{ id: string }>;
    const artistId = rows[0]?.id;
    if (!artistId) continue;

    await fetch(`${base}/rest/v1/source_profiles?on_conflict=platform,external_id`, {
      method: "POST",
      headers: {
        ...supabaseHeaders(env),
        "Content-Type": "application/json",
        Prefer: "resolution=merge-duplicates,return=minimal",
      },
      body: JSON.stringify({
        artist_id: artistId,
        platform: "bluesky",
        external_id: a.sourceExternalId,
        handle: a.sourceHandle,
        profile_url: a.sourceProfileUrl,
        updated_at: new Date().toISOString(),
      }),
    });

    await fetch(`${base}/rest/v1/artwork_previews?artist_id=eq.${encodeURIComponent(artistId)}`, {
      method: "DELETE",
      headers: supabaseHeaders(env),
    });

    if (a.previews.length > 0) {
      await fetch(`${base}/rest/v1/artwork_previews`, {
        method: "POST",
        headers: {
          ...supabaseHeaders(env),
          "Content-Type": "application/json",
          Prefer: "return=minimal",
        },
        body: JSON.stringify(
          a.previews.map((p, idx) => ({
            artist_id: artistId,
            thumbnail_url: p.thumbnailUrl,
            alt_text: p.altText,
            aspect_width: p.aspectWidth,
            aspect_height: p.aspectHeight,
            source_post_url: p.sourcePostUrl,
            sort_order: idx,
          }))
        ),
      });
    }

    upserted++;
  }

  return upserted;
}

function selectArtistPage(bio: string, fallbackProfileUrl: string): { url: string; pageType: string } {
  const matches = bio.match(URL_RE) ?? [];
  for (const raw of matches) {
    const clean = raw.replace(/[.,);!]+$/, "");
    const lower = clean.toLowerCase();
    if (lower.includes("vgen.co")) return { url: clean, pageType: "vgen" };
    if (lower.includes("carrd.co")) return { url: clean, pageType: "carrd" };
    if (lower.includes("ko-fi.com")) return { url: clean, pageType: "kofi" };
    if (lower.includes("artistree.io")) return { url: clean, pageType: "artistree" };
  }
  return { url: fallbackProfileUrl, pageType: "bluesky" };
}

function hasNsfwLabels(labels?: Array<{ val?: string }>): boolean {
  return (labels ?? []).some((l) => Boolean(l.val && NSFW_LABELS.has(l.val.toLowerCase())));
}

function hasAdultSignal(...texts: Array<string | undefined>): boolean {
  return texts.some((t) => Boolean(t && ADULT_RE.test(t.replace(NOT_ADULT_RE, " "))));
}

function isAllowedThumbHost(hostname: string): boolean {
  const lower = hostname.toLowerCase();
  return ALLOWED_THUMB_HOST_SUFFIXES.some(
    (allowed) => lower === allowed || lower.endsWith(`.${allowed}`)
  );
}

async function sha256Hex(input: string): Promise<string> {
  const buf = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(input));
  return [...new Uint8Array(buf)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

function supabaseHeaders(env: Env): Record<string, string> {
  return {
    apikey: env.SUPABASE_SERVICE_ROLE_KEY!,
    Authorization: `Bearer ${env.SUPABASE_SERVICE_ROLE_KEY!}`,
  };
}

function corsHeaders(origin: string): Record<string, string> {
  return {
    "Access-Control-Allow-Origin": origin,
    "Access-Control-Allow-Methods": "GET, OPTIONS",
    "Access-Control-Allow-Headers": "Content-Type",
  };
}

function json(body: unknown, status: number, corsOrigin: string): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      ...corsHeaders(corsOrigin),
      "Content-Type": "application/json",
    },
  });
}
