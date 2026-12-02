using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArtFind.Core.Domain;

namespace ArtFind.Core.Adapters;

public sealed record MastodonCandidate(
    string ProfileUrl,
    string DisplayName,
    string BioSnippet,
    string? ArtistPageUrl,
    string SamplePostUrl,
    DateTimeOffset PostedAt,
    bool HasAdultSignal
);

/// <summary>
/// Discovers candidate Mastodon artist accounts from public hashtag timelines
/// for human review before adding them to the curated Mastodon seed list.
/// </summary>
public sealed partial class MastodonCandidateDiscoverer(
    HttpClient http,
    IReadOnlyList<string>? instances = null,
    IReadOnlyList<string>? tags = null)
{
    public static readonly string[] DefaultInstances =
    [
        "https://mastodon.art",
        "https://mastodon.social",
        "https://artalley.social",
        "https://icosahedron.website",
        "https://peoplemaking.games"
    ];
    public static readonly string[] DefaultTags = ["commissionsopen", "artcommissions", "mastoart"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly IReadOnlyList<string> _instances = instances ?? DefaultInstances;
    private readonly IReadOnlyList<string> _tags = tags ?? DefaultTags;

    public async Task<IReadOnlyList<MastodonCandidate>> DiscoverAsync(
        ISet<string>? existingSeedUrls = null,
        int limitPerTag = 40,
        CancellationToken cancellationToken = default)
    {
        var existing = new HashSet<string>(
            (existingSeedUrls ?? new HashSet<string>()).Select(NormalizeProfileUrl),
            StringComparer.OrdinalIgnoreCase);

        var candidatesByProfile = new Dictionary<string, MastodonCandidate>(StringComparer.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow;

        foreach (var rawInstance in _instances)
        {
            var origin = rawInstance.TrimEnd('/');
            foreach (var tag in _tags)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var url = $"{origin}/api/v1/timelines/tag/{Uri.EscapeDataString(tag)}?limit={Math.Clamp(limitPerTag, 1, 40)}";

                Status[]? statuses;
                try
                {
                    statuses = await http.GetFromJsonAsync<Status[]>(url, JsonOptions, cancellationToken);
                }
                catch
                {
                    continue;
                }

                if (statuses is null) continue;

                foreach (var status in statuses)
                {
                    if (status.Visibility != "public" || status.Reblog is not null || status.InReplyToId is not null)
                        continue;
                    if (status.Account is not { } account || account.Bot || account.Moved is not null)
                        continue;
                    if (WebUrl(account.Url) is not { } profileUrl || !IsProfileUrl(profileUrl))
                        continue;

                    var normalizedProfile = NormalizeProfileUrl(profileUrl);
                    if (existing.Contains(normalizedProfile) || candidatesByProfile.ContainsKey(normalizedProfile))
                        continue;

                    var bio = PlainText(account.Note);
                    var postText = $"{status.SpoilerText} {PlainText(status.Content)}";
                    var fields = account.Fields ?? [];

                    if (ArtistNormalizer.HasOptOutSignal(bio, postText) ||
                        fields.Any(f => ArtistNormalizer.HasOptOutSignal(f.Name, PlainText(f.Value))))
                        continue;

                    // Require an explicit open-commission signal outside hashtags
                    var bioNoTags = HashtagRegex().Replace(bio, "");
                    var postNoTags = HashtagRegex().Replace(postText, "");
                    var bioStatus = ArtistNormalizer.DetectCommissionStatus(bio, null, null, status.CreatedAt, now);
                    if (bioStatus is CommissionStatus.Closed or CommissionStatus.Waitlist)
                        continue;

                    var combinedStatus = ArtistNormalizer.DetectCommissionStatus(bioNoTags, postNoTags, null, status.CreatedAt, now);
                    if (combinedStatus != CommissionStatus.Open)
                        continue;

                    var hasImage = (status.MediaAttachments ?? []).Any(m =>
                        m.Type == "image" && WebUrl(m.PreviewUrl) is not null);
                    if (!hasImage)
                        continue;

                    if (WebUrl(status.Url) is not { } postUrl)
                        continue;

                    var profileOrigin = new Uri(profileUrl).Authority;
                    var portfolioLinks = fields
                        .SelectMany(f => HrefRegex().Matches(f.Value ?? "").Cast<Match>())
                        .Select(m => WebUrl(WebUtility.HtmlDecode(m.Groups[1].Value)))
                        .OfType<string>()
                        .Where(link => !string.Equals(new Uri(link).Authority, profileOrigin, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    var (artistPageUrl, _) = ArtistNormalizer.SelectCanonicalArtistPage(portfolioLinks, profileUrl, ArtistPageType.Other);
                    var displayName = string.IsNullOrWhiteSpace(account.DisplayName) ? account.Acct ?? profileUrl : account.DisplayName;
                    var hasAdult = status.Sensitive == true ||
                        ArtistNormalizer.HasAdultContentSignal(displayName, bio, postText) ||
                        fields.Any(f => ArtistNormalizer.HasAdultContentSignal(f.Name, PlainText(f.Value)));

                    candidatesByProfile[normalizedProfile] = new MastodonCandidate(
                        ProfileUrl: normalizedProfile,
                        DisplayName: displayName,
                        BioSnippet: ArtistNormalizer.BuildBioSnippet(bio, postText),
                        ArtistPageUrl: string.Equals(artistPageUrl, profileUrl, StringComparison.OrdinalIgnoreCase) ? null : artistPageUrl,
                        SamplePostUrl: postUrl,
                        PostedAt: status.CreatedAt,
                        HasAdultSignal: hasAdult);
                }
            }
        }

        return candidatesByProfile.Values
            .OrderByDescending(c => c.PostedAt)
            .ToList();
    }

    private static string NormalizeProfileUrl(string url) => url.Trim().TrimEnd('/');

    private static bool IsProfileUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" &&
        uri.UserInfo.Length == 0 &&
        uri.IsDefaultPort &&
        uri.Query.Length == 0 &&
        uri.Fragment.Length == 0 &&
        ProfilePathRegex().IsMatch(uri.AbsolutePath);

    private static string? WebUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0
            ? uri.AbsoluteUri : null;

    private static string PlainText(string? html) => WebUtility.HtmlDecode(TagRegex().Replace(
        BreakRegex().Replace(html ?? "", " "), ""));

    [GeneratedRegex(@"^/@[a-zA-Z0-9_]+/?$")]
    private static partial Regex ProfilePathRegex();
    [GeneratedRegex(@"\bhref=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex HrefRegex();
    [GeneratedRegex(@"#[\p{L}\p{N}_]+")]
    private static partial Regex HashtagRegex();
    [GeneratedRegex(@"</p>|<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakRegex();
    [GeneratedRegex("<[^>]*>")]
    private static partial Regex TagRegex();

    private sealed record Account(string? Id, string? Acct, string? Url, string? DisplayName,
        string? Note, bool Bot, Account? Moved, Field[]? Fields);
    private sealed record Field(string? Name, string? Value);
    private sealed record Status(string? Url, string? Visibility, DateTimeOffset CreatedAt, string? Content,
        string? SpoilerText, bool? Sensitive, Status? Reblog, string? InReplyToId, Account? Account,
        Media[]? MediaAttachments);
    private sealed record Media(string? Type, string? PreviewUrl);
}
