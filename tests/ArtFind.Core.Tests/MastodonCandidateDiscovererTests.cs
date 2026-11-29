using System.Net;
using System.Text;
using ArtFind.Core.Adapters;
using Xunit;

namespace ArtFind.Core.Tests;

public sealed class MastodonCandidateDiscovererTests
{
    [Fact]
    public async Task DiscoversEligibleNewCandidatesAndSkipsSeededBoostsAndClosedAccounts()
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""
            [
              {
                "url": "https://mastodon.art/@seeded/1",
                "visibility": "public",
                "created_at": "{{now}}",
                "content": "<p>Commissions open!</p>",
                "sensitive": false,
                "account": { "id": "1", "acct": "seeded@mastodon.art", "url": "https://mastodon.art/@seeded", "display_name": "Already Seeded", "note": "<p>Commissions OPEN</p>", "bot": false },
                "media_attachments": [{ "type": "image", "preview_url": "https://cdn.example/1.png" }]
              },
              {
                "url": "https://mastodon.art/@closed/2",
                "visibility": "public",
                "created_at": "{{now}}",
                "content": "<p>Commissions closed for now</p>",
                "sensitive": false,
                "account": { "id": "2", "acct": "closed@mastodon.art", "url": "https://mastodon.art/@closed", "display_name": "Closed Artist", "note": "<p>Comms: Closed</p>", "bot": false },
                "media_attachments": [{ "type": "image", "preview_url": "https://cdn.example/2.png" }]
              },
              {
                "url": "https://mastodon.art/@newartist/3",
                "visibility": "public",
                "created_at": "{{now}}",
                "content": "<p>Commissions open! Fantasy portraits</p>",
                "sensitive": false,
                "account": {
                  "id": "3",
                  "acct": "newartist@mastodon.art",
                  "url": "https://mastodon.art/@newartist",
                  "display_name": "New Artist",
                  "note": "<p>Illustrator | Commissions open</p>",
                  "bot": false,
                  "fields": [{ "name": "Portfolio", "value": "<a href=\"https://vgen.co/newartist\">VGen</a>" }]
                },
                "media_attachments": [{ "type": "image", "preview_url": "https://cdn.example/3.png" }]
              },
              {
                "url": "https://mastodon.art/@tagonly/4",
                "visibility": "public",
                "created_at": "{{now}}",
                "content": "<p>Cool art #commissionsopen</p>",
                "sensitive": false,
                "account": { "id": "4", "acct": "tagonly@mastodon.art", "url": "https://mastodon.art/@tagonly", "display_name": "Tag Only", "note": "<p>Just sharing</p>", "bot": false },
                "media_attachments": [{ "type": "image", "preview_url": "https://cdn.example/4.png" }]
              }
            ]
            """, Encoding.UTF8, "application/json")
        });

        using var http = new HttpClient(handler);
        var discoverer = new MastodonCandidateDiscoverer(http, instances: ["https://mastodon.social"], tags: ["commissionsopen"]);
        var existingSeeds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "https://mastodon.art/@seeded" };

        var candidates = await discoverer.DiscoverAsync(existingSeeds);

        var candidate = Assert.Single(candidates);
        Assert.Equal("https://mastodon.art/@newartist", candidate.ProfileUrl);
        Assert.Equal("New Artist", candidate.DisplayName);
        Assert.Equal("https://vgen.co/newartist", candidate.ArtistPageUrl);
        Assert.False(candidate.HasAdultSignal);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
