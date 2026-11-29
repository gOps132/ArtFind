using ArtFind.Core.Domain;
using Xunit;

namespace ArtFind.Core.Tests;

public sealed class CatalogMergerTests
{
    private static Artist MakeArtist(
        string id,
        string pageUrl,
        DateTimeOffset verifiedAt,
        string platform = "bluesky",
        ContentRating rating = ContentRating.Sfw,
        string[]? styles = null) =>
        new()
        {
            Id = id,
            DisplayName = id,
            ArtistPageUrl = pageUrl,
            ArtistPageType = ArtistPageType.VGen,
            ContentRating = rating,
            StyleTags = styles ?? ["anime"],
            Previews = [new ArtworkPreview($"https://cdn.example/{id}.jpg", "art", 4, 3)],
            SourceProfiles = [new SourceProfile(platform, id.Split(':', 2)[1], id, $"https://example.com/{id}")],
            LastVerifiedAt = verifiedAt
        };

    [Fact]
    public void KeepsRecentUnseenArtistsAndDropsStaleOnesPastTtl()
    {
        var now = DateTimeOffset.UtcNow;
        var existing = new ArtistCatalogSnapshot(now.AddDays(-1), ["bluesky"], [
            MakeArtist("bluesky:fresh-cached", "https://vgen.co/cached", now.AddDays(-5)),
            MakeArtist("bluesky:stale", "https://vgen.co/stale", now.AddDays(-15))
        ]);
        var incoming = new ArtistCatalogSnapshot(now, ["bluesky"], [
            MakeArtist("bluesky:new", "https://vgen.co/new", now)
        ]);

        var merged = CatalogMerger.Merge(existing, incoming, now, TimeSpan.FromDays(14));

        Assert.Equal(2, merged.Artists.Count);
        Assert.Contains(merged.Artists, a => a.Id == "bluesky:fresh-cached");
        Assert.Contains(merged.Artists, a => a.Id == "bluesky:new");
        Assert.DoesNotContain(merged.Artists, a => a.Id == "bluesky:stale");
    }

    [Fact]
    public void ImmediatelyEvictsClosedOrOptedOutArtistsEvenWithinTtl()
    {
        var now = DateTimeOffset.UtcNow;
        var existing = new ArtistCatalogSnapshot(now.AddDays(-1), ["bluesky", "mastodon"], [
            MakeArtist("bluesky:closed", "https://vgen.co/closed", now.AddDays(-2)),
            MakeArtist("mastodon:mastodon.art/99", "https://vgen.co/optedout", now.AddDays(-1), platform: "mastodon")
        ]);
        var incoming = new ArtistCatalogSnapshot(now, ["bluesky"], []);
        var evicted = new HashSet<string>(StringComparer.Ordinal)
        {
            "bluesky:closed",
            "mastodon:mastodon.art/99"
        };

        var merged = CatalogMerger.Merge(existing, incoming, now, TimeSpan.FromDays(14), evicted);

        Assert.Empty(merged.Artists);
    }

    [Fact]
    public void MergesMatchingArtistPageUrlAndPreservesStrictestContentRating()
    {
        var now = DateTimeOffset.UtcNow;
        var existing = new ArtistCatalogSnapshot(now.AddDays(-2), ["bluesky"], [
            MakeArtist("bluesky:did1", "https://vgen.co/shared/", now.AddDays(-2), rating: ContentRating.Nsfw, styles: ["anime"])
        ]);
        var incoming = new ArtistCatalogSnapshot(now, ["mastodon"], [
            MakeArtist("mastodon:mastodon.art/42", "https://vgen.co/shared", now, platform: "mastodon", rating: ContentRating.Sfw, styles: ["pixel-art"])
        ]);

        var merged = CatalogMerger.Merge(existing, incoming, now, TimeSpan.FromDays(14));

        var artist = Assert.Single(merged.Artists);
        Assert.Equal(ContentRating.Nsfw, artist.ContentRating);
        Assert.Equal(2, artist.SourceProfiles.Count);
        Assert.Contains("anime", artist.StyleTags);
        Assert.Contains("pixel-art", artist.StyleTags);
        Assert.Equal(now, artist.LastVerifiedAt);
    }
}
