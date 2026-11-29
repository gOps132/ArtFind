namespace ArtFind.Core.Domain;

/// <summary>
/// Merges a fresh catalog sync with an existing snapshot, retaining unseen artists
/// within the staleness TTL while immediately evicting artists known to be closed or opted out.
/// </summary>
public static class CatalogMerger
{
    public static readonly TimeSpan DefaultStalenessTtl = TimeSpan.FromDays(14);

    public static ArtistCatalogSnapshot Merge(
        ArtistCatalogSnapshot? existing,
        ArtistCatalogSnapshot incoming,
        DateTimeOffset now,
        TimeSpan? stalenessTtl = null,
        IReadOnlySet<string>? evictedIds = null)
    {
        var ttl = stalenessTtl ?? DefaultStalenessTtl;
        var cutoff = now - ttl;
        var mergedByPageUrl = new Dictionary<string, Artist>(StringComparer.OrdinalIgnoreCase);

        if (existing is not null)
        {
            foreach (var artist in existing.Artists)
            {
                if (artist.LastVerifiedAt < cutoff)
                    continue;
                if (IsEvicted(artist, evictedIds))
                    continue;

                var key = ArtistNormalizer.NormalizeUrl(artist.ArtistPageUrl);
                mergedByPageUrl[key] = artist;
            }
        }

        foreach (var artist in incoming.Artists)
        {
            var key = ArtistNormalizer.NormalizeUrl(artist.ArtistPageUrl);
            if (!mergedByPageUrl.TryGetValue(key, out var prior))
            {
                mergedByPageUrl[key] = artist;
            }
            else
            {
                mergedByPageUrl[key] = MergeArtist(prior, artist);
            }
        }

        var ordered = mergedByPageUrl.Values
            .OrderByDescending(a => a.Previews.Count)
            .ThenByDescending(a => a.LastVerifiedAt)
            .ToList();

        var platforms = incoming.ActivePlatforms
            .Concat(ordered.SelectMany(a => a.SourceProfiles.Select(p => p.Platform)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ArtistCatalogSnapshot(
            GeneratedAt: now,
            ActivePlatforms: platforms,
            Artists: ordered);
    }

    private static bool IsEvicted(Artist artist, IReadOnlySet<string>? evictedIds)
    {
        if (evictedIds is null || evictedIds.Count == 0)
            return false;

        if (evictedIds.Contains(artist.Id))
            return true;

        foreach (var profile in artist.SourceProfiles)
        {
            var deterministicId = $"{profile.Platform.ToLowerInvariant()}:{profile.ExternalId}";
            if (evictedIds.Contains(deterministicId))
                return true;
        }

        return false;
    }

    private static Artist MergeArtist(Artist prior, Artist incoming)
    {
        var useIncomingPrimary = incoming.LastVerifiedAt >= prior.LastVerifiedAt;
        var primary = useIncomingPrimary ? incoming : prior;

        var combinedProfiles = incoming.SourceProfiles
            .Concat(prior.SourceProfiles)
            .DistinctBy(p => (p.Platform.ToLowerInvariant(), p.ExternalId))
            .ToList();

        var combinedStyles = incoming.StyleTags
            .Concat(prior.StyleTags)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var combinedCategories = incoming.CategoryTags
            .Concat(prior.CategoryTags)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var combinedPreviews = incoming.Previews
            .Concat(prior.Previews)
            .DistinctBy(p => p.ThumbnailUrl, StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();

        return primary with
        {
            StyleTags = combinedStyles,
            CategoryTags = combinedCategories,
            Previews = combinedPreviews,
            SourceProfiles = combinedProfiles,
            PriceRange = incoming.PriceRange ?? prior.PriceRange,
            ContentRating = prior.ContentRating == ContentRating.Nsfw || incoming.ContentRating == ContentRating.Nsfw
                ? ContentRating.Nsfw
                : ContentRating.Sfw,
            LastVerifiedAt = incoming.LastVerifiedAt >= prior.LastVerifiedAt
                ? incoming.LastVerifiedAt
                : prior.LastVerifiedAt
        };
    }
}
