using System.Net.Http.Json;
using System.Text.Json;
using ArtFind.Core.Domain;

namespace ArtFind.Sync;

/// <summary>
/// Reads opt-outs and upserts synced Artist records into Supabase via PostgREST
/// using the service_role key.
/// </summary>
public sealed class SupabaseCatalogWriter(HttpClient http, string supabaseUrl, string serviceRoleKey)
{
    private readonly string _baseUrl = supabaseUrl.TrimEnd('/');

    private static readonly JsonSerializerOptions SnakeJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    public async Task<(HashSet<string> ExternalIds, HashSet<string> Handles)> FetchOptOutsAsync(CancellationToken ct)
    {
        var externalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var handles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var req = CreateRequest(HttpMethod.Get, "/rest/v1/opt_out_registry?select=external_id,handle");
        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return (externalIds, handles);

        var rows = await res.Content.ReadFromJsonAsync<List<OptOutRow>>(SnakeJson, ct);
        if (rows is null) return (externalIds, handles);

        foreach (var row in rows)
        {
            if (!string.IsNullOrWhiteSpace(row.ExternalId))
                externalIds.Add(row.ExternalId.Trim());
            if (!string.IsNullOrWhiteSpace(row.Handle))
                handles.Add(row.Handle.Trim().TrimStart('@').ToLowerInvariant());
        }

        return (externalIds, handles);
    }

    public async Task<int> UpsertSnapshotAsync(ArtistCatalogSnapshot snapshot, CancellationToken ct)
    {
        var upserted = 0;
        foreach (var artist in snapshot.Artists)
        {
            ct.ThrowIfCancellationRequested();
            var primary = artist.PrimarySource;
            if (primary is null) continue;

            var payload = new
            {
                display_name = artist.DisplayName,
                bio_snippet = artist.BioSnippet,
                avatar_url = artist.AvatarUrl,
                artist_page_url = artist.ArtistPageUrl,
                artist_page_type = artist.ArtistPageType.ToString().ToLowerInvariant(),
                commission_status = artist.CommissionStatus.ToString().ToLowerInvariant(),
                style_tags = artist.StyleTags,
                category_tags = artist.CategoryTags,
                price_min_usd = artist.PriceRange?.MinUsd,
                price_max_usd = artist.PriceRange?.MaxUsd,
                price_raw_text = artist.PriceRange?.RawText,
                content_rating = artist.ContentRating.ToString().ToLowerInvariant(),
                source_platform = primary.Platform.ToLowerInvariant(),
                source_handle = primary.Handle,
                source_profile_url = primary.ProfileUrl,
                source_post_url = primary.SourcePostUrl,
                last_verified_at = artist.LastVerifiedAt,
                updated_at = DateTimeOffset.UtcNow
            };

            using var upsertRes = await SendWithRetryAsync(
                () =>
                {
                    var req = CreateRequest(HttpMethod.Post, "/rest/v1/artists?on_conflict=artist_page_url&select=id");
                    req.Headers.Add("Prefer", "resolution=merge-duplicates,return=representation");
                    req.Content = JsonContent.Create(payload);
                    return req;
                }, ct);
            if (upsertRes is null || !upsertRes.IsSuccessStatusCode) continue;

            var returned = await upsertRes.Content.ReadFromJsonAsync<List<IdRow>>(SnakeJson, ct);
            var artistUuid = returned?.FirstOrDefault()?.Id;
            if (string.IsNullOrWhiteSpace(artistUuid)) continue;

            // Upsert source profiles
            foreach (var sp in artist.SourceProfiles)
            {
                using var _ = await SendWithRetryAsync(
                    () =>
                    {
                        var spReq = CreateRequest(HttpMethod.Post, "/rest/v1/source_profiles?on_conflict=platform,external_id");
                        spReq.Headers.Add("Prefer", "resolution=merge-duplicates,return=minimal");
                        spReq.Content = JsonContent.Create(new
                        {
                            artist_id = artistUuid,
                            platform = sp.Platform.ToLowerInvariant(),
                            external_id = sp.ExternalId,
                            handle = sp.Handle,
                            profile_url = sp.ProfileUrl,
                            updated_at = DateTimeOffset.UtcNow
                        });
                        return spReq;
                    }, ct);
            }

            // Replace artwork previews for this artist
            using (var _ = await SendWithRetryAsync(
                () => CreateRequest(HttpMethod.Delete, $"/rest/v1/artwork_previews?artist_id=eq.{Uri.EscapeDataString(artistUuid)}"), ct)) { }

            if (artist.Previews.Count > 0)
            {
                var previewRows = artist.Previews.Select((p, idx) => new
                {
                    artist_id = artistUuid,
                    thumbnail_url = p.ThumbnailUrl,
                    alt_text = p.AltText,
                    aspect_width = p.AspectWidth,
                    aspect_height = p.AspectHeight,
                    source_post_url = p.SourcePostUrl,
                    sort_order = idx
                }).ToArray();

                using var _ = await SendWithRetryAsync(
                    () =>
                    {
                        var prevReq = CreateRequest(HttpMethod.Post, "/rest/v1/artwork_previews");
                        prevReq.Headers.Add("Prefer", "return=minimal");
                        prevReq.Content = JsonContent.Create(previewRows);
                        return prevReq;
                    }, ct);
            }

            upserted++;
        }

        return upserted;
    }

    public async Task<List<StoredArtistRow>> FetchOpenArtistsForClassificationAsync(CancellationToken ct)
    {
        using var res = await SendWithRetryAsync(
            () => CreateRequest(
                HttpMethod.Get,
                "/rest/v1/artists?select=id,display_name,bio_snippet,content_rating,style_tags,category_tags,artwork_previews(thumbnail_url,sort_order)&commission_status=eq.open&limit=500"),
            ct);
        if (res is null || !res.IsSuccessStatusCode) return [];
        return await res.Content.ReadFromJsonAsync<List<StoredArtistRow>>(SnakeJson, ct) ?? [];
    }

    public async Task<bool> PatchClassificationAsync(
        string artistUuid,
        string contentRating,
        IReadOnlyList<string> styleTags,
        IReadOnlyList<string> categoryTags,
        CancellationToken ct)
    {
        using var res = await SendWithRetryAsync(
            () =>
            {
                var req = CreateRequest(HttpMethod.Patch, $"/rest/v1/artists?id=eq.{Uri.EscapeDataString(artistUuid)}");
                req.Headers.Add("Prefer", "return=minimal");
                req.Content = JsonContent.Create(new
                {
                    content_rating = contentRating,
                    style_tags = styleTags,
                    category_tags = categoryTags,
                    updated_at = DateTimeOffset.UtcNow
                });
                return req;
            }, ct);
        return res is not null && res.IsSuccessStatusCode;
    }

    public async Task<int> MarkEvictedClosedAsync(IReadOnlySet<string> evictedIds, CancellationToken ct)
    {
        var closedCount = 0;
        foreach (var deterministicId in evictedIds)
        {
            var split = deterministicId.Split(':', 2);
            if (split.Length != 2) continue;
            var (platform, externalId) = (split[0], split[1]);

            using var lookupReq = CreateRequest(
                HttpMethod.Get,
                $"/rest/v1/source_profiles?platform=eq.{Uri.EscapeDataString(platform)}&external_id=eq.{Uri.EscapeDataString(externalId)}&select=artist_id");
            using var lookupRes = await http.SendAsync(lookupReq, ct);
            if (!lookupRes.IsSuccessStatusCode) continue;

            var rows = await lookupRes.Content.ReadFromJsonAsync<List<ArtistIdRow>>(SnakeJson, ct);
            var artistId = rows?.FirstOrDefault()?.ArtistId;
            if (string.IsNullOrWhiteSpace(artistId)) continue;

            using var patchReq = CreateRequest(
                HttpMethod.Patch,
                $"/rest/v1/artists?id=eq.{Uri.EscapeDataString(artistId)}");
            patchReq.Headers.Add("Prefer", "return=minimal");
            patchReq.Content = JsonContent.Create(new
            {
                commission_status = "closed",
                updated_at = DateTimeOffset.UtcNow
            });
            using var patchRes = await http.SendAsync(patchReq, ct);
            if (patchRes.IsSuccessStatusCode) closedCount++;
        }

        return closedCount;
    }

    private async Task<HttpResponseMessage?> SendWithRetryAsync(Func<HttpRequestMessage> buildRequest, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var req = buildRequest();
                return await http.SendAsync(req, ct);
            }
            catch (HttpRequestException) when (attempt == 0)
            {
                await Task.Delay(250, ct);
            }
            catch (HttpRequestException)
            {
                return null;
            }
        }
        return null;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string pathAndQuery)
    {
        var req = new HttpRequestMessage(method, $"{_baseUrl}{pathAndQuery}");
        req.Headers.Add("apikey", serviceRoleKey);
        req.Headers.Add("Authorization", $"Bearer {serviceRoleKey}");
        return req;
    }

    private sealed record OptOutRow(string? ExternalId, string? Handle);
    private sealed record IdRow(string Id);
    private sealed record ArtistIdRow(string ArtistId);

    public sealed record StoredPreviewRow(string ThumbnailUrl, int SortOrder);
    public sealed record StoredArtistRow(
        string Id,
        string DisplayName,
        string? BioSnippet,
        string ContentRating,
        List<string>? StyleTags,
        List<string>? CategoryTags,
        List<StoredPreviewRow>? ArtworkPreviews);
}
