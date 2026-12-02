using System.Net;
using System.Text;
using System.Text.Json;
using ArtFind.Core.Adapters;
using ArtFind.Core.Domain;
using Xunit;

namespace ArtFind.Core.Tests;

public sealed class MisskeySourceAdapterTests
{
    [Fact]
    public async Task IndexesOpenNativeArtistsAndFiltersClosedOptOutRemoteAndTagOnlyNotes()
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        using var handler = new StubHandler(req =>
        {
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            if (req.RequestUri!.AbsolutePath == "/api/notes/search-by-tag")
            {
                return JsonResponse($$"""
                [
                  {
                    "id": "n-open",
                    "createdAt": "{{now}}",
                    "text": "Commissions open! Anime portraits starting at $45. https://vgen.co/hanaart #commissionsopen",
                    "cw": null,
                    "visibility": "public",
                    "replyId": null,
                    "renoteId": null,
                    "user": { "id": "u-open", "username": "hana", "host": null, "name": "Hana :sparkle:", "avatarUrl": "https://cdn.example/hana.png", "isBot": false },
                    "files": [{ "type": "image/png", "isSensitive": false, "thumbnailUrl": "https://cdn.example/thumb1.png", "comment": "Anime sample", "properties": { "width": 800, "height": 600 } }]
                  },
                  {
                    "id": "n-nsfw",
                    "createdAt": "{{now}}",
                    "text": "Commissions OPEN! Character sheets #commissionsopen",
                    "cw": "mild spice",
                    "visibility": "public",
                    "replyId": null,
                    "renoteId": null,
                    "user": { "id": "u-nsfw", "username": "kuro", "host": null, "name": "Kuro", "avatarUrl": "https://cdn.example/kuro.png", "isBot": false },
                    "files": [{ "type": "image/jpeg", "isSensitive": true, "thumbnailUrl": "https://cdn.example/thumb2.jpg", "properties": { "width": 1000, "height": 1000 } }]
                  },
                  {
                    "id": "n-closed",
                    "createdAt": "{{now}}",
                    "text": "Commissions open! #commissionsopen",
                    "cw": null,
                    "visibility": "public",
                    "user": { "id": "u-closed", "username": "closeduser", "host": null, "name": "Closed", "isBot": false },
                    "files": [{ "type": "image/png", "isSensitive": false, "thumbnailUrl": "https://cdn.example/thumb3.png" }]
                  },
                  {
                    "id": "n-optout",
                    "createdAt": "{{now}}",
                    "text": "Commissions open! #noartfind #commissionsopen",
                    "cw": null,
                    "visibility": "public",
                    "user": { "id": "u-optout", "username": "optout", "host": null, "name": "OptOut", "isBot": false },
                    "files": [{ "type": "image/png", "isSensitive": false, "thumbnailUrl": "https://cdn.example/thumb4.png" }]
                  },
                  {
                    "id": "n-remote",
                    "createdAt": "{{now}}",
                    "text": "Commissions open! #commissionsopen",
                    "cw": null,
                    "visibility": "public",
                    "user": { "id": "u-remote", "username": "remote", "host": "mastodon.social", "name": "Remote", "isBot": false },
                    "files": [{ "type": "image/png", "isSensitive": false, "thumbnailUrl": "https://cdn.example/thumb5.png" }]
                  },
                  {
                    "id": "n-tagonly",
                    "createdAt": "{{now}}",
                    "text": "New sketch! #commissionsopen",
                    "cw": null,
                    "visibility": "public",
                    "user": { "id": "u-tagonly", "username": "tagonly", "host": null, "name": "TagOnly", "isBot": false },
                    "files": [{ "type": "image/png", "isSensitive": false, "thumbnailUrl": "https://cdn.example/thumb6.png" }]
                  }
                ]
                """);
            }

            if (req.RequestUri.AbsolutePath == "/api/users/show")
            {
                using var doc = JsonDocument.Parse(body);
                var userId = doc.RootElement.GetProperty("userId").GetString();
                return userId switch
                {
                    "u-open" => JsonResponse("""
                    {
                      "id": "u-open",
                      "username": "hana",
                      "name": "Hana :sparkle:",
                      "avatarUrl": "https://cdn.example/hana.png",
                      "description": "Digital illustrator | Commissions OPEN",
                      "isBot": false,
                      "fields": [{ "name": "Portfolio", "value": "https://vgen.co/hanaart" }]
                    }
                    """),
                    "u-nsfw" => JsonResponse("""
                    {
                      "id": "u-nsfw",
                      "username": "kuro",
                      "name": "Kuro",
                      "description": "Illustrator | Commissions open",
                      "isBot": false,
                      "fields": [{ "name": "Skeb", "value": "https://skeb.jp/@kuro" }]
                    }
                    """),
                    "u-closed" => JsonResponse("""
                    {
                      "id": "u-closed",
                      "username": "closeduser",
                      "name": "Closed",
                      "description": "Commissions CLOSED",
                      "isBot": false
                    }
                    """),
                    "u-tagonly" => JsonResponse("""
                    {
                      "id": "u-tagonly",
                      "username": "tagonly",
                      "name": "TagOnly",
                      "description": "Just drawing for fun",
                      "isBot": false
                    }
                    """),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var adapter = new MisskeySourceAdapter(http, instances: ["https://misskey.io"], tags: ["commissionsopen"]);
        var evicted = new HashSet<string>(StringComparer.Ordinal);

        var artists = await adapter.FetchOpenArtistsAsync(new SourceSyncOptions(MaxArtists: 10, EvictedIds: evicted));

        Assert.Equal(2, artists.Count);

        var hana = Assert.Single(artists, a => a.DisplayName == "Hana");
        Assert.Equal("misskey:misskey.io/u-open", hana.Id);
        Assert.Equal("https://vgen.co/hanaart", hana.ArtistPageUrl);
        Assert.Equal(ArtistPageType.VGen, hana.ArtistPageType);
        Assert.Equal(ContentRating.Sfw, hana.ContentRating);
        Assert.Equal(45, hana.PriceRange?.MinUsd);
        Assert.Single(hana.Previews);
        Assert.Equal("https://misskey.io/notes/n-open", hana.PrimarySource?.SourcePostUrl);

        var kuro = Assert.Single(artists, a => a.DisplayName == "Kuro");
        Assert.Equal(ContentRating.Nsfw, kuro.ContentRating);
        Assert.Equal("https://skeb.jp/@kuro", kuro.ArtistPageUrl);

        Assert.Contains("misskey:misskey.io/u-closed", evicted);
        Assert.Contains("misskey:misskey.io/u-optout", evicted);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
