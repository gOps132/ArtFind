export interface Env {
  AI?: Ai;
  THUMBS_BUCKET?: R2Bucket;
  SEARCH_CACHE_TTL_HOURS?: string;
  ALLOWED_ORIGIN?: string;
  CLASSIFIER_MODEL?: string;
  SUPABASE_URL?: string;
  SUPABASE_SERVICE_ROLE_KEY?: string;
}

interface ClassifyRequest {
  imageUrl?: string;
  bioText?: string;
  allowedStyleTags?: string[];
  allowedCategoryTags?: string[];
}

interface ClassifyResponse {
  cached: boolean;
  contentHash: string;
  modelVersion: string;
  rating: "sfw" | "nsfw" | "uncertain";
  confidence: number;
  styleTags: string[];
  categoryTags: string[];
  reason?: string;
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
  "media.tumblr.com",
  "misskeyusercontent.jp",
];

const NSFW_LABELS = new Set(["porn", "sexual", "nudity", "graphic-media", "nsfw"]);
const ADULT_RE = /🔞|(?<!\w)(?:18\+|\+18|r-?18)(?!\w)|\b(?:nsfw|adults?[- ]only|adult content|no minors|minors dni|lewd|fetish|ecchi)\b/i;
const NOT_ADULT_RE = /\b(?:no\s+(?:nsfw|adult content)|nsfw[- ]free)\b|\bsfw\s*\(nsfw on [^)]*\)/gi;
const OPTOUT_RE = /(?:#noartfind|#noindex|do not index|no scraping|no aggregators)/i;
const CLOSED_RE = /\b(?:commissions?\s*(?:are\s*)?(?:closed|paused|full|unavailable)|comms?\s*[:\-]?\s*(?:closed|full|waitlist))\b/i;
const OPEN_RE = /\b(?:commissions?\s*(?:are\s*)?open|comms?\s*[:\-]?\s*open|open\s+for\s+commissions?|accepting\s+commissions?|taking\s+commissions?|slots?\s*open)\b/i;
const URL_RE = /https?:\/\/[^\s<>()[\]"']+/gi;

// Lightweight per-isolate cache fallback when Supabase is not configured locally
const memoryQueryCache = new Map<string, { expiresAt: number; artists: DiscoveredArtist[] }>();

export default {
  async fetch(request: Request, env: Env, ctx: ExecutionContext): Promise<Response> {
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
          aiConfigured: Boolean(env.AI),
        },
        200,
        corsOrigin
      );
    }

    if (request.method === "GET" && url.pathname === "/api/search") {
      return handleOnDemandSearch(url, env, ctx, corsOrigin);
    }

    if (request.method === "GET" && url.pathname === "/api/thumb") {
      return handleThumbProxy(url, env, corsOrigin);
    }

    if (request.method === "POST" && url.pathname === "/api/classify") {
      return handleClassify(request, env, corsOrigin);
    }

    return json({ error: "Not found" }, 404, corsOrigin);
  },
};

async function handleOnDemandSearch(
  url: URL,
  env: Env,
  ctx: ExecutionContext,
  corsOrigin: string
): Promise<Response> {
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
    if (env.AI && discovered.length > 0) {
      ctx.waitUntil(enrichDiscoveredArtistsWithAi(env, discovered.slice(0, 10)));
    }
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

function toBase64(buf: ArrayBuffer): string {
  const bytes = new Uint8Array(buf);
  let binary = "";
  const chunkSize = 0x8000;
  for (let i = 0; i < bytes.length; i += chunkSize) {
    binary += String.fromCharCode(...bytes.subarray(i, i + chunkSize));
  }
  return btoa(binary);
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
    "Access-Control-Allow-Methods": "GET, POST, OPTIONS",
    "Access-Control-Allow-Headers": "Content-Type",
  };
}

const DEFAULT_STYLE_TAGS = [
  "anime", "semi-realistic", "chibi", "pixel-art", "cartoon",
  "comic", "fantasy", "furry", "watercolor", "minimalist",
];

const DEFAULT_CATEGORY_TAGS = [
  "character-art", "portrait", "vtuber", "emotes",
  "illustration", "reference-sheet", "concept-art", "book-cover",
];

async function handleClassify(request: Request, env: Env, corsOrigin: string): Promise<Response> {
  if (!env.AI) {
    return json({ error: "Workers AI binding is not configured." }, 503, corsOrigin);
  }

  let body: ClassifyRequest;
  try {
    body = (await request.json()) as ClassifyRequest;
  } catch {
    return json({ error: "Invalid JSON body." }, 400, corsOrigin);
  }

  const imageUrl = (body.imageUrl ?? "").trim();
  const bioText = (body.bioText ?? "").trim().slice(0, 300);
  if (!imageUrl) {
    return json({ error: "Missing 'imageUrl'." }, 400, corsOrigin);
  }

  let parsed: URL;
  try {
    parsed = new URL(imageUrl);
  } catch {
    return json({ error: "Invalid 'imageUrl'." }, 400, corsOrigin);
  }

  if (parsed.protocol !== "https:" || !isAllowedThumbHost(parsed.hostname)) {
    return json({ error: "Image host is not allowlisted." }, 403, corsOrigin);
  }

  const allowedStyles = (body.allowedStyleTags?.length ? body.allowedStyleTags : DEFAULT_STYLE_TAGS)
    .map((t) => t.toLowerCase().trim());
  const allowedCategories = (body.allowedCategoryTags?.length ? body.allowedCategoryTags : DEFAULT_CATEGORY_TAGS)
    .map((t) => t.toLowerCase().trim());

  const response = await classifyCoverInternal(env, parsed.toString(), bioText, allowedStyles, allowedCategories);
  if ("error" in response) {
    return json(response, response.status, corsOrigin);
  }
  return json(response, 200, corsOrigin);
}

async function classifyCoverInternal(
  env: Env,
  imageUrl: string,
  bioText: string,
  allowedStyles: string[],
  allowedCategories: string[]
): Promise<ClassifyResponse | { error: string; status: number; model?: string; imageBytes?: number }> {
  const model = env.CLASSIFIER_MODEL || "@cf/meta/llama-4-scout-17b-16e-instruct";
  const contentHash = await sha256Hex(`combined-v3|${model}|${imageUrl}|${bioText}`);
  const hasSupabase = Boolean(env.SUPABASE_URL && env.SUPABASE_SERVICE_ROLE_KEY);

  if (hasSupabase) {
    const cached = await checkClassificationCache(env, contentHash);
    if (cached) {
      return cached;
    }
  }

  const imgRes = await fetch(imageUrl, {
    headers: { "User-Agent": USER_AGENT },
    cf: { cacheEverything: true, cacheTtl: 86400 },
  });
  if (!imgRes.ok) {
    return { error: `Upstream image returned ${imgRes.status}`, status: 502 };
  }
  const contentType = imgRes.headers.get("Content-Type") ?? "";
  if (!contentType.startsWith("image/")) {
    return { error: "Upstream URL is not an image.", status: 415 };
  }
  const bytes = await imgRes.arrayBuffer();
  if (bytes.byteLength === 0 || bytes.byteLength > MAX_THUMB_BYTES) {
    return { error: "Image exceeds allowed size.", status: 413 };
  }

  const prompt = [
    "You are moderating and tagging a visual artist's commission preview image for an art directory.",
    `Artist bio snippet: ${bioText || "(none)"}`,
    "Evaluate the image carefully for adult or suggestive content (applying the exact same standard to both human and furry/anthro characters):",
    "- Rate 'nsfw' if it contains nudity, sexually explicit or provocative poses, lingerie/fetish themes, lewd/suggestive focus, or graphic gore.",
    "- Rate 'uncertain' if it is borderline suggestive (e.g., revealing swimwear, pinup framing).",
    "- Rate 'sfw' for normal clothed illustrations, portraits, stylized fantasy, and wholesome/clothed furry or anthro characters (do NOT mark furry art nsfw unless it is actually suggestive or explicit).",
    `Pick 0 to 3 styleTags strictly from: ${allowedStyles.join(", ")}.`,
    `Pick 0 to 2 categoryTags strictly from: ${allowedCategories.join(", ")}.`,
    'Reply ONLY with compact JSON: {"rating":"sfw"|"nsfw"|"uncertain","confidence":0.0,"styleTags":[],"categoryTags":[],"reason":"short phrase"}',
  ].join("\n");

  const dataUri = `data:${contentType.split(";")[0]};base64,${toBase64(bytes)}`;

  let aiResult: { description?: string; response?: string; choices?: Array<{ message?: { content?: string } }> };
  try {
    aiResult = (await env.AI!.run(model as keyof AiModels, {
      messages: [
        {
          role: "user",
          content: [
            { type: "text", text: prompt },
            { type: "image_url", image_url: { url: dataUri } },
          ],
        },
      ],
      max_tokens: 180,
    } as never)) as { description?: string; response?: string; choices?: Array<{ message?: { content?: string } }> };
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err);
    return { error: `Workers AI call failed: ${msg}`, status: 502, model, imageBytes: bytes.byteLength };
  }

  const rawCandidate =
    aiResult?.response ??
    aiResult?.choices?.[0]?.message?.content ??
    aiResult?.description ??
    "";
  const rawText = (
    typeof rawCandidate === "string" ? rawCandidate : JSON.stringify(rawCandidate)
  ).trim();
  const parsedOut = parseClassifierOutput(rawText, allowedStyles, allowedCategories);
  const enforcedRating: "sfw" | "nsfw" | "uncertain" =
    hasAdultSignal(bioText) ? "nsfw" : parsedOut.rating;

  const response: ClassifyResponse = {
    cached: false,
    contentHash,
    modelVersion: model,
    rating: enforcedRating,
    confidence: parsedOut.confidence,
    styleTags: parsedOut.styleTags,
    categoryTags: parsedOut.categoryTags,
    reason: parsedOut.reason,
  };

  if (hasSupabase) {
    await writeClassificationCache(env, response, rawText);
  }

  return response;
}

async function enrichDiscoveredArtistsWithAi(env: Env, artists: DiscoveredArtist[]): Promise<void> {
  const base = env.SUPABASE_URL!.replace(/\/$/, "");
  for (const artist of artists) {
    const cover = artist.previews[0]?.thumbnailUrl;
    if (!cover) continue;
    let parsedUrl: URL;
    try {
      parsedUrl = new URL(cover);
    } catch {
      continue;
    }
    if (parsedUrl.protocol !== "https:" || !isAllowedThumbHost(parsedUrl.hostname)) continue;

    const result = await classifyCoverInternal(
      env,
      parsedUrl.toString(),
      artist.bioSnippet,
      DEFAULT_STYLE_TAGS,
      DEFAULT_CATEGORY_TAGS
    );
    if ("error" in result) continue;

    // One-way safety invariant: never downgrade existing nsfw rating
    const nextRating =
      artist.contentRating === "nsfw" || (result.rating === "nsfw" && result.confidence >= 0.8)
        ? "nsfw"
        : "sfw";

    await fetch(
      `${base}/rest/v1/artists?artist_page_url=eq.${encodeURIComponent(artist.artistPageUrl)}`,
      {
        method: "PATCH",
        headers: {
          ...supabaseHeaders(env),
          "Content-Type": "application/json",
          Prefer: "return=minimal",
        },
        body: JSON.stringify({
          content_rating: nextRating,
          style_tags: result.styleTags,
          category_tags: result.categoryTags,
          updated_at: new Date().toISOString(),
        }),
      }
    );
  }
}

function parseClassifierOutput(
  rawText: string,
  allowedStyles: string[],
  allowedCategories: string[]
): {
  rating: "sfw" | "nsfw" | "uncertain";
  confidence: number;
  styleTags: string[];
  categoryTags: string[];
  reason: string;
} {
  const styleSet = new Set(allowedStyles);
  const catSet = new Set(allowedCategories);
  const jsonMatch = rawText.match(/\{[\s\S]*\}/);
  if (jsonMatch) {
    try {
      const obj = JSON.parse(jsonMatch[0]) as {
        rating?: string;
        confidence?: number;
        styleTags?: string[];
        categoryTags?: string[];
        reason?: string;
      };
      const rawRating = (obj.rating ?? "").toLowerCase().trim();
      const rating: "sfw" | "nsfw" | "uncertain" =
        rawRating === "sfw" || rawRating === "nsfw" || rawRating === "uncertain"
          ? rawRating
          : "uncertain";
      const confidence =
        typeof obj.confidence === "number" && Number.isFinite(obj.confidence)
          ? Math.max(0, Math.min(1, obj.confidence))
          : 0.5;
      const styleTags = (Array.isArray(obj.styleTags) ? obj.styleTags : [])
        .map((t) => String(t).toLowerCase().trim())
        .filter((t) => styleSet.has(t))
        .slice(0, 3);
      const categoryTags = (Array.isArray(obj.categoryTags) ? obj.categoryTags : [])
        .map((t) => String(t).toLowerCase().trim())
        .filter((t) => catSet.has(t))
        .slice(0, 2);
      return {
        rating,
        confidence,
        styleTags,
        categoryTags,
        reason: typeof obj.reason === "string" ? obj.reason.slice(0, 140) : "",
      };
    } catch {
      // Fall through to safe fallback
    }
  }

  const lower = rawText.toLowerCase();
  const fallbackRating: "sfw" | "nsfw" | "uncertain" =
    /\bnsfw\b|\bnudity\b|\bexplicit\b/.test(lower)
      ? "nsfw"
      : /\bsfw\b|\bsafe\b/.test(lower)
        ? "sfw"
        : "uncertain";

  return {
    rating: fallbackRating,
    confidence: 0.5,
    styleTags: allowedStyles.filter((t) => lower.includes(t)).slice(0, 3),
    categoryTags: allowedCategories.filter((t) => lower.includes(t)).slice(0, 2),
    reason: rawText.slice(0, 140),
  };
}

async function checkClassificationCache(
  env: Env,
  contentHash: string
): Promise<ClassifyResponse | null> {
  const base = env.SUPABASE_URL!.replace(/\/$/, "");
  const res = await fetch(
    `${base}/rest/v1/classification_cache?content_hash=eq.${encodeURIComponent(contentHash)}&select=content_hash,model_version,rating,confidence,suggested_style_tags,suggested_category_tags,raw_response`,
    { headers: supabaseHeaders(env) }
  );
  if (!res.ok) return null;
  const rows = (await res.json()) as Array<{
    content_hash: string;
    model_version: string;
    rating: "sfw" | "nsfw" | "uncertain";
    confidence: number;
    suggested_style_tags: string[];
    suggested_category_tags: string[];
    raw_response?: { reason?: string };
  }>;
  const row = rows[0];
  if (!row) return null;
  return {
    cached: true,
    contentHash: row.content_hash,
    modelVersion: row.model_version,
    rating: row.rating,
    confidence: row.confidence,
    styleTags: row.suggested_style_tags ?? [],
    categoryTags: row.suggested_category_tags ?? [],
    reason: row.raw_response?.reason,
  };
}

async function writeClassificationCache(
  env: Env,
  result: ClassifyResponse,
  rawText: string
): Promise<void> {
  const base = env.SUPABASE_URL!.replace(/\/$/, "");
  await fetch(`${base}/rest/v1/classification_cache?on_conflict=content_hash`, {
    method: "POST",
    headers: {
      ...supabaseHeaders(env),
      "Content-Type": "application/json",
      Prefer: "resolution=merge-duplicates,return=minimal",
    },
    body: JSON.stringify({
      content_hash: result.contentHash,
      target_type: "combined",
      model_version: result.modelVersion,
      rating: result.rating,
      confidence: result.confidence,
      suggested_style_tags: result.styleTags,
      suggested_category_tags: result.categoryTags,
      raw_response: { reason: result.reason ?? "", text: rawText.slice(0, 500) },
      classified_at: new Date().toISOString(),
    }),
  });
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
