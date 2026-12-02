using System.Net;
using System.Text;
using ArtFind.Core.Adapters;
using ArtFind.Core.Domain;
using Xunit;

namespace ArtFind.Core.Tests;

public sealed class TumblrSourceAdapterTests
{
    [Fact]
    public async Task IndexesOriginalOpenPostsAndSkipsReblogsClosedOptOutsAndTagOnlyPosts()
    {
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""
            {
              "meta": { "status": 200, "msg": "OK" },
              "response": [
                {
                  "id_string": "101",
                  "timestamp": {{nowUnix}},
                  "state": "published",
                  "post_url": "https://www.tumblr.com/blog/view/miraart/101",
                  "tags": ["commissions open", "anime"],
                  "blog": {
                    "name": "miraart",
                    "title": "Mira Art",
                    "description": "Character illustrator | Commissions open",
                    "url": "https://miraart.tumblr.com",
                    "uuid": "t:mira-uuid",
                    "avatar": [
                      { "width": 512, "height": 512, "url": "https://64.media.tumblr.com/avatar512.png" },
                      { "width": 128, "height": 128, "url": "https://64.media.tumblr.com/avatar128.png" }
                    ]
                  },
                  "content": [
                    {
                      "type": "image",
                      "alt_text": "Portrait sample",
                      "media": [
                        { "width": 2000, "height": 2000, "type": "image/png", "url": "https://64.media.tumblr.com/full2000.png" },
                        { "width": 540, "height": 540, "type": "image/png", "url": "https://64.media.tumblr.com/med540.png" }
                      ]
                    },
                    {
                      "type": "text",
                      "text": "Commissions open! Busts starting at $35. Order on Ko-fi!",
                      "formatting": [
                        { "type": "link", "url": "https://ko-fi.com/miraart" }
                      ]
                    }
                  ],
                  "trail": []
                },
                {
                  "id_string": "102",
                  "timestamp": {{nowUnix}},
                  "state": "published",
                  "post_url": "https://www.tumblr.com/blog/view/reblogger/102",
                  "blog": { "name": "reblogger", "uuid": "t:reblog-uuid", "url": "https://reblogger.tumblr.com" },
                  "content": [
                    { "type": "image", "media": [{ "width": 500, "height": 500, "type": "image/png", "url": "https://64.media.tumblr.com/reblog.png" }] },
                    { "type": "text", "text": "Commissions open!" }
                  ],
                  "trail": [{ "blog": { "name": "miraart" } }]
                },
                {
                  "id_string": "103",
                  "timestamp": {{nowUnix}},
                  "state": "published",
                  "blog": { "name": "closedblog", "uuid": "t:closed-uuid", "description": "Commissions CLOSED" },
                  "content": [
                    { "type": "image", "media": [{ "width": 500, "height": 500, "type": "image/png", "url": "https://64.media.tumblr.com/c.png" }] },
                    { "type": "text", "text": "Commissions open!" }
                  ],
                  "trail": []
                },
                {
                  "id_string": "104",
                  "timestamp": {{nowUnix}},
                  "state": "published",
                  "tags": ["noartfind"],
                  "blog": { "name": "optoutblog", "uuid": "t:optout-uuid", "description": "Commissions open" },
                  "content": [
                    { "type": "image", "media": [{ "width": 500, "height": 500, "type": "image/png", "url": "https://64.media.tumblr.com/o.png" }] },
                    { "type": "text", "text": "Commissions open!" }
                  ],
                  "trail": []
                },
                {
                  "id_string": "105",
                  "timestamp": {{nowUnix}},
                  "state": "published",
                  "is_nsfw": true,
                  "blog": { "name": "spicyart", "uuid": "t:nsfw-uuid", "url": "https://spicyart.tumblr.com", "description": "Commissions open!" },
                  "content": [
                    { "type": "image", "media": [{ "width": 640, "height": 480, "type": "image/jpeg", "url": "https://64.media.tumblr.com/n.jpg" }] },
                    { "type": "text", "text": "Commissions open! DM or see https://vgen.co/spicyart" }
                  ],
                  "trail": []
                }
              ]
            }
            """, Encoding.UTF8, "application/json")
        });

        using var http = new HttpClient(handler);
        var adapter = new TumblrSourceAdapter(http, "test-consumer-key", tags: ["commissions open"]);
        var evicted = new HashSet<string>(StringComparer.Ordinal);

        var artists = await adapter.FetchOpenArtistsAsync(new SourceSyncOptions(MaxArtists: 10, EvictedIds: evicted));

        Assert.Equal(2, artists.Count);

        var mira = Assert.Single(artists, a => a.DisplayName == "Mira Art");
        Assert.Equal("tumblr:t:mira-uuid", mira.Id);
        Assert.Equal("https://ko-fi.com/miraart", mira.ArtistPageUrl);
        Assert.Equal(ArtistPageType.Kofi, mira.ArtistPageType);
        Assert.Equal(ContentRating.Sfw, mira.ContentRating);
        Assert.Equal(35, mira.PriceRange?.MinUsd);
        Assert.Equal("https://64.media.tumblr.com/avatar128.png", mira.AvatarUrl);
        var preview = Assert.Single(mira.Previews);
        Assert.Equal("https://64.media.tumblr.com/med540.png", preview.ThumbnailUrl);

        var spicy = Assert.Single(artists, a => a.Id == "tumblr:t:nsfw-uuid");
        Assert.Equal(ContentRating.Nsfw, spicy.ContentRating);
        Assert.Equal("https://vgen.co/spicyart", spicy.ArtistPageUrl);

        Assert.Contains("tumblr:t:closed-uuid", evicted);
        Assert.Contains("tumblr:t:optout-uuid", evicted);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
