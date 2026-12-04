using System.Net.Http.Json;
using System.Text.Json;
using ArtFind.Core.Domain;
using Microsoft.JSInterop;

namespace ArtFind.Web.Services;

/// <summary>
/// Uses Supabase PostgREST automatically when Supabase:Url and Supabase:AnonKey are configured.
/// Falls back cleanly to the live-scraped Bluesky snapshot (wwwroot/data/artists.json) + localStorage opt-out
/// so the MVP works immediately with zero external setup.
/// </summary>
public sealed class HybridArtistCatalogService : IArtistCatalogService
{
    private const string LocalOptOutKey = "artfind.optout.handles";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions SupabaseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly SupabaseOptions _supabase;
    private readonly WorkerApiOptions _workerApi;
    private readonly IJSRuntime _js;
    private readonly ILogger<HybridArtistCatalogService> _logger;
    private ArtistCatalogSnapshot? _localFallbackCache;

    public HybridArtistCatalogService(HttpClient http, SupabaseOptions supabase, WorkerApiOptions workerApi, IJSRuntime js, ILogger<HybridArtistCatalogService> logger)
    {
        _http = http;
        _supabase = supabase;
        _workerApi = workerApi;
        _js = js;
        _logger = logger;
    }

    public bool IsUsingSupabase => _supabase.IsConfigured;
    public bool IsLiveSearchConfigured => _workerApi.IsConfigured;

    public async Task<ArtistCatalogSnapshot> LoadCatalogAsync(CancellationToken cancellationToken = default)
    {
        var localOptOuts = await GetLocalOptOutsAsync();

        if (_supabase.IsConfigured)
        {
            var fromSupabase = await TryLoadFromSupabaseAsync(cancellationToken);
            if (fromSupabase is not null)
                return ApplyCatalogRules(fromSupabase, localOptOuts);
        }

        var snapshot = await _http.GetFromJsonAsync<ArtistCatalogSnapshot>(
            "data/artists.json",
            JsonOptions,
            cancellationToken);

        snapshot ??= new ArtistCatalogSnapshot(DateTimeOffset.UtcNow, ["bluesky"], []);
        return ApplyCatalogRules(snapshot, localOptOuts);
    }

    public async Task<CatalogPageResult> LoadPageAsync(CatalogPageRequest request, CancellationToken cancellationToken = default)
    {
        var localOptOuts = await GetLocalOptOutsAsync();

        if (_supabase.IsConfigured)
        {
            var fromSupabase = await TryLoadPageFromSupabaseAsync(request, localOptOuts, cancellationToken);
            if (fromSupabase is not null)
                return fromSupabase;
        }

        // Local snapshot fallback when Supabase is not configured or unreachable
        var localSnapshot = await GetLocalFallbackSnapshotAsync(localOptOuts, cancellationToken);
        return PageLocalSnapshot(localSnapshot, request);
    }

    public async Task<CatalogFacets> LoadFacetsAsync(bool includeNsfw, CancellationToken cancellationToken = default)
    {
        if (_supabase.IsConfigured)
        {
            var fromSupabase = await TryLoadFacetsFromSupabaseAsync(includeNsfw, cancellationToken);
            if (fromSupabase is not null)
                return fromSupabase;
        }

        var localOptOuts = await GetLocalOptOutsAsync();
        var localSnapshot = await GetLocalFallbackSnapshotAsync(localOptOuts, cancellationToken);
        var visible = localSnapshot.Artists
            .Where(a => includeNsfw || a.ContentRating == ContentRating.Sfw)
            .ToList();

        var styles = visible
            .SelectMany(a => a.StyleTags)
            .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
            .Select(g => new TagFacet(g.Key.ToLowerInvariant(), g.Count()))
            .OrderByDescending(f => f.Count)
            .ThenBy(f => f.Tag)
            .ToList();

        var categories = visible
            .SelectMany(a => a.CategoryTags)
            .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
            .Select(g => new TagFacet(g.Key.ToLowerInvariant(), g.Count()))
            .OrderByDescending(f => f.Count)
            .ThenBy(f => f.Tag)
            .ToList();

        var platforms = visible
            .SelectMany(a => a.SourceProfiles.Select(p => p.Platform).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Select(g => new PlatformFacet(g.Key.ToLowerInvariant(), g.Count()))
            .OrderByDescending(f => f.Count)
            .ThenBy(f => f.Platform)
            .ToList();

        return new CatalogFacets(visible.Count, styles, categories, platforms);
    }

    private async Task<ArtistCatalogSnapshot> GetLocalFallbackSnapshotAsync(HashSet<string> localOptOuts, CancellationToken ct)
    {
        if (_localFallbackCache is null)
        {
            _localFallbackCache = await _http.GetFromJsonAsync<ArtistCatalogSnapshot>(
                "data/artists.json",
                JsonOptions,
                ct) ?? new ArtistCatalogSnapshot(DateTimeOffset.UtcNow, ["bluesky"], []);
        }
        return ApplyCatalogRules(_localFallbackCache, localOptOuts);
    }

    private static CatalogPageResult PageLocalSnapshot(ArtistCatalogSnapshot snapshot, CatalogPageRequest request)
    {
        var matcher = new CommissionMatcher();
        var brief = new CommissionBrief
        {
            Query = request.Query ?? string.Empty,
            StyleTags = request.StyleTags?.ToList() ?? [],
            CategoryTags = !string.IsNullOrWhiteSpace(request.Category) ? [request.Category] : [],
            MaxBudgetUsd = request.MaxBudgetUsd,
            PreferredPageType = request.PreferredPageType,
            IncludeNsfw = request.IncludeNsfw,
            OpenOnly = true
        };

        var candidates = snapshot.Artists.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(request.SourcePlatform))
        {
            candidates = candidates.Where(a => a.SourceProfiles.Any(s =>
                string.Equals(s.Platform, request.SourcePlatform, StringComparison.OrdinalIgnoreCase)));
        }

        var matched = matcher.Match(candidates, brief)
            .Select(m => m.Artist)
            .OrderByDescending(a => a.LastVerifiedAt)
            .ThenByDescending(a => a.Id, StringComparer.Ordinal)
            .ToList();

        var total = matched.Count;
        var afterCursor = request.CursorVerifiedAt is { } cursorAt
            ? matched.Where(a =>
                a.LastVerifiedAt < cursorAt ||
                (a.LastVerifiedAt == cursorAt && string.Compare(a.Id, request.CursorId ?? string.Empty, StringComparison.Ordinal) < 0))
            : matched;

        var limit = Math.Clamp(request.Limit, 1, 60);
        var slice = afterCursor.Take(limit + 1).ToList();
        var hasMore = slice.Count > limit;
        if (hasMore) slice.RemoveAt(slice.Count - 1);
        var last = slice.LastOrDefault();

        return new CatalogPageResult(
            TotalCount: total,
            HasMore: hasMore,
            NextCursorVerifiedAt: hasMore ? last?.LastVerifiedAt : null,
            NextCursorId: hasMore ? last?.Id : null,
            Items: slice);
    }

    private async Task<CatalogPageResult?> TryLoadPageFromSupabaseAsync(
        CatalogPageRequest request,
        HashSet<string> localOptOuts,
        CancellationToken ct)
    {
        try
        {
            var url = $"{_supabase.Url.TrimEnd('/')}/rest/v1/rpc/search_artists_page";
            var payload = new
            {
                p_query = string.IsNullOrWhiteSpace(request.Query) ? null : request.Query.Trim(),
                p_style_tags = request.StyleTags is { Count: > 0 } ? request.StyleTags.Select(t => t.ToLowerInvariant()).ToArray() : null,
                p_category = string.IsNullOrWhiteSpace(request.Category) ? null : request.Category.Trim().ToLowerInvariant(),
                p_max_budget = request.MaxBudgetUsd,
                p_source_platform = string.IsNullOrWhiteSpace(request.SourcePlatform) ? null : request.SourcePlatform.Trim().ToLowerInvariant(),
                p_page_type = request.PreferredPageType?.ToString().ToLowerInvariant(),
                p_include_nsfw = request.IncludeNsfw,
                p_cursor_verified_at = request.CursorVerifiedAt,
                p_cursor_id = Guid.TryParse(request.CursorId, out var cursorGuid) ? (Guid?)cursorGuid : null,
                p_limit = Math.Clamp(request.Limit, 1, 60)
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(payload)
            };
            req.Headers.Add("apikey", _supabase.AnonKey);
            req.Headers.Add("Authorization", $"Bearer {_supabase.AnonKey}");

            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;

            var dto = await res.Content.ReadFromJsonAsync<SupabasePageResponse>(SupabaseJsonOptions, ct);
            if (dto is null) return null;

            var items = (dto.Items ?? [])
                .Select(MapSupabaseRow)
                .Where(a => !a.SourceProfiles.Any(sp => localOptOuts.Contains(sp.Handle.TrimStart('@'))))
                .Select(a => a.ContentRating == ContentRating.Sfw &&
                    ArtistNormalizer.HasAdultContentSignal(a.DisplayName, a.BioSnippet)
                    ? a with { ContentRating = ContentRating.Nsfw } : a)
                .Where(a => request.IncludeNsfw || a.ContentRating == ContentRating.Sfw)
                .ToList();

            return new CatalogPageResult(
                TotalCount: dto.TotalCount,
                HasMore: dto.HasMore,
                NextCursorVerifiedAt: dto.NextCursorVerifiedAt,
                NextCursorId: dto.NextCursorId,
                Items: items);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Supabase paged RPC failed; falling back to local snapshot.");
            return null;
        }
    }

    private async Task<CatalogFacets?> TryLoadFacetsFromSupabaseAsync(bool includeNsfw, CancellationToken ct)
    {
        try
        {
            var url = $"{_supabase.Url.TrimEnd('/')}/rest/v1/rpc/get_catalog_facets";
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(new { p_include_nsfw = includeNsfw })
            };
            req.Headers.Add("apikey", _supabase.AnonKey);
            req.Headers.Add("Authorization", $"Bearer {_supabase.AnonKey}");

            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;

            var dto = await res.Content.ReadFromJsonAsync<SupabaseFacetsResponse>(SupabaseJsonOptions, ct);
            if (dto is null) return null;

            return new CatalogFacets(
                TotalOpen: dto.TotalOpen,
                Styles: (dto.Styles ?? []).Select(s => new TagFacet(s.Tag, s.Count)).ToList(),
                Categories: (dto.Categories ?? []).Select(c => new TagFacet(c.Tag, c.Count)).ToList(),
                Platforms: (dto.Platforms ?? []).Select(p => new PlatformFacet(p.Platform, p.Count)).ToList());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Supabase facets RPC failed; falling back to local snapshot.");
            return null;
        }
    }

    public async Task<LiveSearchResult> SearchLiveAsync(string query, CancellationToken cancellationToken = default)
    {
        var trimmed = query.Trim();
        if (!_workerApi.IsConfigured || trimmed.Length < 2)
            return new LiveSearchResult(false, trimmed, 0, [], "Live search is not configured.");

        try
        {
            var url = $"{_workerApi.Url.TrimEnd('/')}/api/search?q={Uri.EscapeDataString(trimmed)}";
            using var res = await _http.GetAsync(url, cancellationToken);
            if (!res.IsSuccessStatusCode)
                return new LiveSearchResult(false, trimmed, 0, [], $"Live search returned {(int)res.StatusCode}.");

            var payload = await res.Content.ReadFromJsonAsync<WorkerSearchResponse>(JsonOptions, cancellationToken);
            if (payload is null)
                return new LiveSearchResult(false, trimmed, 0, [], "Empty response from live search.");

            var localOptOuts = await GetLocalOptOutsAsync();
            var mapped = (payload.Artists ?? [])
                .Select(MapWorkerArtist)
                .Where(a => !a.SourceProfiles.Any(sp => localOptOuts.Contains(sp.Handle.TrimStart('@'))))
                .ToList();

            if (payload.Cached)
                _logger.LogDebug("Live search cache hit: {IndexedCount} previously indexed, {ReturnedCount} returned.",
                    payload.ResultCount, mapped.Count);

            return new LiveSearchResult(payload.Cached, payload.Query ?? trimmed, payload.ResultCount, mapped);
        }
        catch (Exception ex)
        {
            return new LiveSearchResult(false, trimmed, 0, [], ex.Message);
        }
    }

    public async Task<bool> SubmitOptOutAsync(
        string handle,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        var normalized = handle.Trim().TrimStart('@').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized)) return false;

        // Always persist locally for instant UI removal
        var local = await GetLocalOptOutsAsync();
        local.Add(normalized);
        await _js.InvokeVoidAsync("localStorage.setItem", LocalOptOutKey, JsonSerializer.Serialize(local));

        if (_supabase.IsConfigured)
        {
            try
            {
                using var req = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"{_supabase.Url.TrimEnd('/')}/rest/v1/opt_out_registry");
                req.Headers.Add("apikey", _supabase.AnonKey);
                req.Headers.Add("Authorization", $"Bearer {_supabase.AnonKey}");
                req.Headers.Add("Prefer", "return=minimal");
                req.Content = JsonContent.Create(new
                {
                    platform = "bluesky",
                    handle = normalized,
                    reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()
                });

                using var res = await _http.SendAsync(req, cancellationToken);
                return res.IsSuccessStatusCode;
            }
            catch
            {
                return true;
            }
        }

        return true;
    }

    private async Task<ArtistCatalogSnapshot?> TryLoadFromSupabaseAsync(CancellationToken ct)
    {
        try
        {
            var url = $"{_supabase.Url.TrimEnd('/')}/rest/v1/artists" +
                      "?select=*,source_profiles(*),artwork_previews(*)" +
                      "&commission_status=eq.open&order=last_verified_at.desc&limit=300";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("apikey", _supabase.AnonKey);
            req.Headers.Add("Authorization", $"Bearer {_supabase.AnonKey}");

            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;

            var rows = await res.Content.ReadFromJsonAsync<List<SupabaseArtistRow>>(SupabaseJsonOptions, ct);
            if (rows is null) return null;

            var artists = rows.Select(MapSupabaseRow).ToList();
            var platforms = artists
                .SelectMany(a => a.SourceProfiles.Select(p => p.Platform))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .DefaultIfEmpty("bluesky")
                .ToList();
            return new ArtistCatalogSnapshot(DateTimeOffset.UtcNow, platforms, artists);
        }
        catch
        {
            return null;
        }
    }

    private async Task<HashSet<string>> GetLocalOptOutsAsync()
    {
        try
        {
            var raw = await _js.InvokeAsync<string?>("localStorage.getItem", LocalOptOutKey);
            if (string.IsNullOrWhiteSpace(raw))
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var list = JsonSerializer.Deserialize<List<string>>(raw) ?? [];
            return new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static ArtistCatalogSnapshot ApplyCatalogRules(ArtistCatalogSnapshot snapshot, HashSet<string> optOuts)
    {
        var filtered = snapshot.Artists
            .Where(a => !a.SourceProfiles.Any(sp => optOuts.Contains(sp.Handle.TrimStart('@'))))
            .Select(a => a.ContentRating == ContentRating.Sfw &&
                ArtistNormalizer.HasAdultContentSignal(a.DisplayName, a.BioSnippet)
                ? a with { ContentRating = ContentRating.Nsfw } : a)
            .ToList();

        return snapshot with { Artists = filtered };
    }

    private static Artist MapSupabaseRow(SupabaseArtistRow row) => new()
    {
        Id = row.Id,
        DisplayName = row.DisplayName,
        BioSnippet = row.BioSnippet ?? string.Empty,
        AvatarUrl = row.AvatarUrl,
        ArtistPageUrl = row.ArtistPageUrl,
        ArtistPageType = Enum.TryParse<ArtistPageType>(row.ArtistPageType, true, out var pt) ? pt : ArtistPageType.Bluesky,
        CommissionStatus = Enum.TryParse<CommissionStatus>(row.CommissionStatus, true, out var cs) ? cs : CommissionStatus.Open,
        ContentRating = Enum.TryParse<ContentRating>(row.ContentRating, true, out var cr) ? cr : ContentRating.Sfw,
        StyleTags = row.StyleTags ?? [],
        CategoryTags = row.CategoryTags ?? [],
        PriceRange = row.PriceMinUsd.HasValue || !string.IsNullOrWhiteSpace(row.PriceRawText)
            ? new PriceRange(row.PriceMinUsd, row.PriceMaxUsd, row.PriceRawText ?? $"From ${row.PriceMinUsd}")
            : null,
        Previews = (row.ArtworkPreviews ?? [])
            .OrderBy(p => p.SortOrder)
            .Select(p => new ArtworkPreview(p.ThumbnailUrl, p.AltText ?? string.Empty, p.AspectWidth, p.AspectHeight, p.SourcePostUrl))
            .ToList(),
        SourceProfiles = (row.SourceProfiles ?? [])
            .Select(sp => new SourceProfile(sp.Platform, sp.ExternalId, sp.Handle, sp.ProfileUrl, row.SourcePostUrl))
            .ToList(),
        LastVerifiedAt = row.LastVerifiedAt
    };

    private static Artist MapWorkerArtist(WorkerArtistDto dto)
    {
        var (styles, categories) = ArtistNormalizer.ExtractTags(dto.DisplayName, dto.BioSnippet);
        var rating = Enum.TryParse<ContentRating>(dto.ContentRating, true, out var parsed)
            ? parsed
            : ContentRating.Sfw;
        if (rating == ContentRating.Sfw && ArtistNormalizer.HasAdultContentSignal(dto.DisplayName, dto.BioSnippet))
            rating = ContentRating.Nsfw;

        return new Artist
        {
            Id = dto.Id,
            DisplayName = dto.DisplayName,
            BioSnippet = dto.BioSnippet ?? string.Empty,
            AvatarUrl = dto.AvatarUrl,
            ArtistPageUrl = dto.ArtistPageUrl,
            ArtistPageType = Enum.TryParse<ArtistPageType>(dto.ArtistPageType, true, out var pt) ? pt : ArtistPageType.Bluesky,
            CommissionStatus = CommissionStatus.Open,
            ContentRating = rating,
            StyleTags = styles,
            CategoryTags = categories,
            PriceRange = ArtistNormalizer.ExtractPriceRange(dto.BioSnippet),
            Previews = (dto.Previews ?? [])
                .Select(p => new ArtworkPreview(p.ThumbnailUrl, p.AltText ?? string.Empty, p.AspectWidth, p.AspectHeight, p.SourcePostUrl))
                .ToList(),
            SourceProfiles =
            [
                new SourceProfile("bluesky", dto.SourceExternalId, dto.SourceHandle, dto.SourceProfileUrl, dto.SourcePostUrl)
            ],
            LastVerifiedAt = dto.LastVerifiedAt == default ? DateTimeOffset.UtcNow : dto.LastVerifiedAt
        };
    }

    private sealed class WorkerSearchResponse
    {
        public bool Cached { get; set; }
        public string? Query { get; set; }
        public int ResultCount { get; set; }
        public List<WorkerArtistDto>? Artists { get; set; }
    }

    private sealed class WorkerArtistDto
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string? BioSnippet { get; set; }
        public string? AvatarUrl { get; set; }
        public string ArtistPageUrl { get; set; } = string.Empty;
        public string ArtistPageType { get; set; } = "bluesky";
        public string ContentRating { get; set; } = "sfw";
        public List<SupabasePreviewRow>? Previews { get; set; }
        public string SourceHandle { get; set; } = string.Empty;
        public string SourceExternalId { get; set; } = string.Empty;
        public string SourceProfileUrl { get; set; } = string.Empty;
        public string? SourcePostUrl { get; set; }
        public DateTimeOffset LastVerifiedAt { get; set; }
    }

    private sealed class SupabaseArtistRow
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string? BioSnippet { get; set; }
        public string? AvatarUrl { get; set; }
        public string ArtistPageUrl { get; set; } = string.Empty;
        public string ArtistPageType { get; set; } = "bluesky";
        public string CommissionStatus { get; set; } = "open";
        public string ContentRating { get; set; } = "sfw";
        public List<string>? StyleTags { get; set; }
        public List<string>? CategoryTags { get; set; }
        public int? PriceMinUsd { get; set; }
        public int? PriceMaxUsd { get; set; }
        public string? PriceRawText { get; set; }
        public string? SourcePostUrl { get; set; }
        public DateTimeOffset LastVerifiedAt { get; set; }
        public List<SupabaseSourceProfileRow>? SourceProfiles { get; set; }
        public List<SupabasePreviewRow>? ArtworkPreviews { get; set; }
    }

    private sealed class SupabaseSourceProfileRow
    {
        public string Platform { get; set; } = string.Empty;
        public string ExternalId { get; set; } = string.Empty;
        public string Handle { get; set; } = string.Empty;
        public string ProfileUrl { get; set; } = string.Empty;
    }

    private sealed class SupabasePreviewRow
    {
        public string ThumbnailUrl { get; set; } = string.Empty;
        public string? AltText { get; set; }
        public int AspectWidth { get; set; } = 4;
        public int AspectHeight { get; set; } = 3;
        public string? SourcePostUrl { get; set; }
        public int SortOrder { get; set; }
    }

    private sealed class SupabasePageResponse
    {
        public int TotalCount { get; set; }
        public bool HasMore { get; set; }
        public DateTimeOffset? NextCursorVerifiedAt { get; set; }
        public string? NextCursorId { get; set; }
        public List<SupabaseArtistRow>? Items { get; set; }
    }

    private sealed class SupabaseFacetsResponse
    {
        public int TotalOpen { get; set; }
        public List<SupabaseTagFacetRow>? Styles { get; set; }
        public List<SupabaseTagFacetRow>? Categories { get; set; }
        public List<SupabasePlatformFacetRow>? Platforms { get; set; }
    }

    private sealed class SupabaseTagFacetRow
    {
        public string Tag { get; set; } = string.Empty;
        public int Count { get; set; }
    }

    private sealed class SupabasePlatformFacetRow
    {
        public string Platform { get; set; } = string.Empty;
        public int Count { get; set; }
    }
}
