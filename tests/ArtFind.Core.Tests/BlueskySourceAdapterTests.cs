using System.Net;
using System.Text;
using ArtFind.Core.Adapters;
using ArtFind.Core.Domain;
using Xunit;

namespace ArtFind.Core.Tests;

public sealed class BlueskySourceAdapterTests
{
    private const string FeedUri = "at://did:plc:feed/app.bsky.feed.generator/comms";

    [Fact]
    public async Task PaginatesFeedWithCursorAndDeduplicatesAcrossPages()
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        using var handler = new StubHandler(req =>
        {
            var uri = req.RequestUri!.PathAndQuery;
            if (uri.StartsWith("/xrpc/app.bsky.feed.getFeed", StringComparison.Ordinal))
            {
                if (!uri.Contains("cursor=", StringComparison.Ordinal))
                {
                    return Json($$"""
                    {
                      "cursor": "page2",
                      "feed": [
                        {
                          "post": {
                            "uri": "at://did:plc:a1/app.bsky.feed.post/p1",
                            "author": { "did": "did:plc:a1", "handle": "a1.bsky.social", "displayName": "Artist One" },
                            "record": { "text": "Commissions OPEN! #art", "createdAt": "{{now}}" },
                            "embed": { "images": [{ "thumb": "https://cdn.bsky.app/img/a1.jpg", "alt": "art 1" }] }
                          }
                        }
                      ]
                    }
                    """);
                }

                return Json($$"""
                {
                  "feed": [
                    {
                      "post": {
                        "uri": "at://did:plc:a2/app.bsky.feed.post/p2",
                        "author": { "did": "did:plc:a2", "handle": "a2.bsky.social", "displayName": "Artist Two" },
                        "record": { "text": "Commissions open DM me!", "createdAt": "{{now}}" },
                        "embed": { "images": [{ "thumb": "https://cdn.bsky.app/img/a2.jpg", "alt": "art 2" }] }
                      }
                    }
                  ]
                }
                """);
            }

            if (uri.StartsWith("/xrpc/app.bsky.actor.getProfiles", StringComparison.Ordinal))
            {
                return Json("""
                {
                  "profiles": [
                    { "did": "did:plc:a1", "handle": "a1.bsky.social", "displayName": "Artist One", "description": "Commissions open | https://a1.carrd.co" },
                    { "did": "did:plc:a2", "handle": "a2.bsky.social", "displayName": "Artist Two", "description": "Commissions open | https://vgen.co/a2" }
                  ]
                }
                """);
            }

            return Json("{}");
        });

        using var http = new HttpClient(handler);
        var adapter = new BlueskySourceAdapter(http, feeds: [FeedUri], actorSearchQueries: [], maxFeedPages: 3);

        var artists = await adapter.FetchOpenArtistsAsync(new SourceSyncOptions(MaxArtists: 10));

        Assert.Equal(2, artists.Count);
        Assert.Contains(artists, a => a.Id == "bluesky:did:plc:a1" && a.ArtistPageType == ArtistPageType.Carrd);
        Assert.Contains(artists, a => a.Id == "bluesky:did:plc:a2" && a.ArtistPageType == ArtistPageType.VGen);
    }

    [Fact]
    public async Task UsesAuthorMediaFeedFallbackForActorSearchHitsAndSkipsReposts()
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        using var handler = new StubHandler(req =>
        {
            var uri = req.RequestUri!.PathAndQuery;
            if (uri.StartsWith("/xrpc/app.bsky.actor.searchActors", StringComparison.Ordinal))
            {
                return Json("""
                {
                  "actors": [
                    { "did": "did:plc:search1", "handle": "pixel.bsky.social", "displayName": "Pixel Maker", "description": "Pixel art commissions OPEN!" }
                  ]
                }
                """);
            }

            if (uri.StartsWith("/xrpc/app.bsky.actor.getProfiles", StringComparison.Ordinal))
            {
                return Json("""
                {
                  "profiles": [
                    { "did": "did:plc:search1", "handle": "pixel.bsky.social", "displayName": "Pixel Maker", "description": "Pixel art commissions OPEN! https://vgen.co/pixel" }
                  ]
                }
                """);
            }

            if (uri.StartsWith("/xrpc/app.bsky.feed.getAuthorFeed", StringComparison.Ordinal))
            {
                return Json($$"""
                {
                  "feed": [
                    {
                      "reason": { "$type": "app.bsky.feed.defs#reasonRepost" },
                      "post": {
                        "uri": "at://did:plc:other/app.bsky.feed.post/repost1",
                        "author": { "did": "did:plc:other", "handle": "other.bsky.social" },
                        "record": { "text": "Someone else's art", "createdAt": "{{now}}" },
                        "embed": { "images": [{ "thumb": "https://cdn.bsky.app/img/repost.jpg", "alt": "repost" }] }
                      }
                    },
                    {
                      "post": {
                        "uri": "at://did:plc:search1/app.bsky.feed.post/own1",
                        "author": { "did": "did:plc:search1", "handle": "pixel.bsky.social" },
                        "record": { "text": "My latest pixel portrait", "createdAt": "{{now}}" },
                        "embed": { "images": [{ "thumb": "https://cdn.bsky.app/img/own.jpg", "alt": "pixel art" }] }
                      }
                    }
                  ]
                }
                """);
            }

            return Json("{}");
        });

        using var http = new HttpClient(handler);
        var adapter = new BlueskySourceAdapter(http, feeds: [], actorSearchQueries: ["pixel art commissions"]);

        var artists = await adapter.FetchOpenArtistsAsync(new SourceSyncOptions(MaxArtists: 10));

        var artist = Assert.Single(artists);
        Assert.Equal("bluesky:did:plc:search1", artist.Id);
        var preview = Assert.Single(artist.Previews);
        Assert.Equal("https://cdn.bsky.app/img/own.jpg", preview.ThumbnailUrl);
    }

    [Fact]
    public async Task RecordsClosedAndOptedOutArtistsInEvictedIds()
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        using var handler = new StubHandler(req =>
        {
            var uri = req.RequestUri!.PathAndQuery;
            if (uri.StartsWith("/xrpc/app.bsky.actor.searchActors", StringComparison.Ordinal))
            {
                return Json("""
                {
                  "actors": [
                    { "did": "did:plc:closed1", "handle": "closed.bsky.social", "description": "Comms closed" },
                    { "did": "did:plc:optout1", "handle": "optout.bsky.social", "description": "Commissions open #noartfind" }
                  ]
                }
                """);
            }

            if (uri.StartsWith("/xrpc/app.bsky.actor.getProfiles", StringComparison.Ordinal))
            {
                return Json("""
                {
                  "profiles": [
                    { "did": "did:plc:closed1", "handle": "closed.bsky.social", "description": "Comms closed" },
                    { "did": "did:plc:optout1", "handle": "optout.bsky.social", "description": "Commissions open #noartfind" }
                  ]
                }
                """);
            }

            return Json($$"""{"createdAt":"{{now}}"}""");
        });

        using var http = new HttpClient(handler);
        var adapter = new BlueskySourceAdapter(http, feeds: [], actorSearchQueries: ["commissions open"]);
        var evicted = new HashSet<string>(StringComparer.Ordinal);

        var artists = await adapter.FetchOpenArtistsAsync(new SourceSyncOptions(MaxArtists: 10, EvictedIds: evicted));

        Assert.Empty(artists);
        Assert.Contains("bluesky:did:plc:closed1", evicted);
        Assert.Contains("bluesky:did:plc:optout1", evicted);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
