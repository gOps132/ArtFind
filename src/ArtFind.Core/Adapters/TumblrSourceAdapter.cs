using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ArtFind.Core.Domain;

namespace ArtFind.Core.Adapters;

/// <summary>
/// Discovers open-for-commission Artists from Tumblr using official API v2
/// (<c>/v2/tagged?npf=true</c>) with an OAuth Consumer Key (<c>TUMBLR_API_KEY</c>).
/// </summary>
public sealed partial class TumblrSourceAdapter : SourceAdapterBase
{
    public static readonly string[] DefaultTags =
    [
        "commissions open",
        "art commissions",
        "commission info",
        "comms open",
        "character commissions",
        "illustration commissions"
    ];

    public const int DefaultMaxPagesPerTag = 5;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _apiKey;
    private readonly IReadOnlyList<string> _tags;
    private readonly int _maxPagesPerTag;

    public TumblrSourceAdapter(
        HttpClient http,
        string apiKey,
        IReadOnlyList<string>? tags = null,
        int maxPagesPerTag = DefaultMaxPagesPerTag)
        : base(http)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("Tumblr API key (OAuth Consumer Key) is required.", nameof(apiKey));

        _apiKey = apiKey.Trim();
        _tags = tags ?? DefaultTags;
        _maxPagesPerTag = Math.Max(1, maxPagesPerTag);
    }

    public override string PlatformName => "tumblr";

    public override async Task<IReadOnlyList<Artist>> FetchOpenArtistsAsync(
        SourceSyncOptions options,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-30);
        var postsByBlog = new Dictionary<string, List<TaggedPost>>(StringComparer.OrdinalIgnoreCase);
        var anyTagSucceeded = false;
        Exception? lastError = null;

        foreach (var tag in _tags)
        {
            long? before = null;
            for (var page = 0; page < _maxPagesPerTag; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TaggedEnvelope? envelope;
                try
                {
                    var beforeQuery = before is { } ts ? $"&before={ts}" : string.Empty;
                    var url = $"https://api.tumblr.com/v2/tagged?tag={Uri.EscapeDataString(tag)}&limit=20&npf=true{beforeQuery}&api_key={Uri.EscapeDataString(_apiKey)}";
                    envelope = await Http.GetFromJsonAsync<TaggedEnvelope>(url, JsonOptions, cancellationToken);
                    anyTagSucceeded = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    break;
                }

                if (envelope?.Response is not { Length: > 0 } pagePosts)
                    break;

                long? oldestTimestamp = null;
                foreach (var post in pagePosts)
                {
                    if (post.Timestamp > 0 && (oldestTimestamp is null || post.Timestamp < oldestTimestamp.Value))
                        oldestTimestamp = post.Timestamp;

                    // Skip reblogs so we only index the original Artist's post
                    if (post.Trail is { Length: > 0 })
                        continue;
                    if (post.State is not null && !string.Equals(post.State, "published", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (post.Blog is not { Name.Length: > 0 } blog)
                        continue;

                    var postedAt = DateTimeOffset.FromUnixTimeSeconds(post.Timestamp);
                    if (postedAt > now || postedAt < cutoff)
                        continue;

                    var blogKey = !string.IsNullOrWhiteSpace(blog.Uuid) ? blog.Uuid : blog.Name;
                    if (!postsByBlog.TryGetValue(blogKey, out var list))
                    {
                        list = [];
                        postsByBlog[blogKey] = list;
                    }
                    if (!list.Any(existing => existing.IdString == post.IdString))
                        list.Add(post);
                }

                if (oldestTimestamp is null || oldestTimestamp >= before ||
                    DateTimeOffset.FromUnixTimeSeconds(oldestTimestamp.Value) < cutoff)
                    break;

                before = oldestTimestamp - 1;
            }
        }

        if (!anyTagSucceeded && lastError is not null)
            throw lastError;

        var results = new List<Artist>();
        foreach (var (blogKey, posts) in postsByBlog)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.Count >= options.MaxArtists) break;

            var ordered = posts
                .OrderByDescending(p => p.Timestamp)
                .ToArray();

            var blog = ordered[0].Blog!;
            var externalId = !string.IsNullOrWhiteSpace(blog.Uuid) ? blog.Uuid : blog.Name;
            var deterministicId = BuildDeterministicId(PlatformName, externalId);
            var handle = blog.Name.Trim();
            var profileUrl = WebUrl(blog.Url) ?? $"https://{Uri.EscapeDataString(handle)}.tumblr.com";
            var bio = PlainText(blog.Description);
            var displayName = string.IsNullOrWhiteSpace(blog.Title) ? handle : PlainText(blog.Title);
            if (string.IsNullOrWhiteSpace(displayName)) displayName = handle;

            var postTexts = ordered.Select(p => (Post: p, Text: ExtractPostText(p))).ToArray();

            if (IsOptedOut(externalId, handle, options) ||
                ArtistNormalizer.HasOptOutSignal(bio, displayName) ||
                postTexts.Any(p => ArtistNormalizer.HasOptOutSignal(p.Text) ||
                    (p.Post.Tags ?? []).Any(t => ArtistNormalizer.HasOptOutSignal($"#{t.Trim().TrimStart('#')}"))))
            {
                options.EvictedIds?.Add(deterministicId);
                continue;
            }

            var signal = postTexts.FirstOrDefault(p =>
            {
                var postedAt = DateTimeOffset.FromUnixTimeSeconds(p.Post.Timestamp);
                var status = ArtistNormalizer.DetectCommissionStatus(null, null, p.Text, postedAt, now);
                return status is CommissionStatus.Closed or CommissionStatus.Waitlist ||
                    ArtistNormalizer.DetectCommissionStatus(null, null, HashtagRegex().Replace(p.Text, ""), postedAt, now) == CommissionStatus.Open;
            });

            var reference = signal.Post is not null ? signal : postTexts[0];
            var verifiedAt = DateTimeOffset.FromUnixTimeSeconds(reference.Post.Timestamp);
            var bioStatus = ArtistNormalizer.DetectCommissionStatus(bio, null, null, verifiedAt, now);
            var effectiveStatus = ArtistNormalizer.DetectCommissionStatus(
                HashtagRegex().Replace(bio, ""),
                null,
                signal.Post is null ? null : HashtagRegex().Replace(signal.Text, ""),
                verifiedAt,
                now);

            if (bioStatus is CommissionStatus.Closed or CommissionStatus.Waitlist ||
                effectiveStatus != CommissionStatus.Open)
            {
                if (bioStatus is CommissionStatus.Closed or CommissionStatus.Waitlist ||
                    effectiveStatus is CommissionStatus.Closed or CommissionStatus.Waitlist)
                    options.EvictedIds?.Add(deterministicId);
                continue;
            }

            var previews = ordered
                .SelectMany(ExtractPreviews)
                .DistinctBy(p => p.ThumbnailUrl, StringComparer.Ordinal)
                .Take(4)
                .ToArray();
            if (previews.Length == 0) continue;

            var candidateUrls = new List<string>();
            foreach (var post in ordered)
            {
                candidateUrls.AddRange(ExtractBlockLinks(post));
            }
            candidateUrls.AddRange(ArtistNormalizer.ExtractUrlsFromText(bio, reference.Text));

            var externalLinks = candidateUrls
                .Select(WebUrl)
                .OfType<string>()
                .Where(IsExternalArtistLink)
                .Distinct(StringComparer.OrdinalIgnoreCase);

            var (pageUrl, pageType) = ArtistNormalizer.SelectCanonicalArtistPage(externalLinks, profileUrl, ArtistPageType.Other);
            var allTagsText = string.Join(" ", ordered.SelectMany(p => p.Tags ?? []));
            var (styles, categories) = ArtistNormalizer.ExtractTags(displayName, bio, reference.Text, allTagsText);

            var isNsfw = blog.IsNsfw == true ||
                blog.IsAdult == true ||
                ordered.Any(p => p.IsNsfw == true) ||
                ArtistNormalizer.HasAdultContentSignal(displayName, bio, reference.Text, allTagsText);

            var avatarUrl = SelectAvatarUrl(blog.Avatar);
            var postUrl = WebUrl(reference.Post.PostUrl) ?? WebUrl(reference.Post.ShortUrl);

            results.Add(new Artist
            {
                Id = deterministicId,
                DisplayName = displayName,
                BioSnippet = ArtistNormalizer.BuildBioSnippet(bio, reference.Text),
                AvatarUrl = avatarUrl,
                ArtistPageUrl = pageUrl,
                ArtistPageType = pageType,
                CommissionStatus = CommissionStatus.Open,
                ContentRating = isNsfw ? ContentRating.Nsfw : ContentRating.Sfw,
                StyleTags = styles,
                CategoryTags = categories,
                PriceRange = ArtistNormalizer.ExtractPriceRange(reference.Text, bio),
                Previews = previews,
                SourceProfiles = [new SourceProfile(PlatformName, externalId, handle, profileUrl, postUrl)],
                LastVerifiedAt = verifiedAt
            });
        }

        return results;
    }

    private static string ExtractPostText(TaggedPost post)
    {
        var parts = new List<string>();
        foreach (var block in post.Content ?? [])
        {
            if (string.Equals(block.Type, "text", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(block.Text))
                parts.Add(block.Text);
            else if (string.Equals(block.Type, "link", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(block.Title)) parts.Add(block.Title);
                if (!string.IsNullOrWhiteSpace(block.Description)) parts.Add(block.Description);
            }
        }
        if (parts.Count == 0 && !string.IsNullOrWhiteSpace(post.Summary))
            parts.Add(post.Summary);
        return string.Join("\n", parts);
    }

    private static IEnumerable<string> ExtractBlockLinks(TaggedPost post)
    {
        foreach (var block in post.Content ?? [])
        {
            if (string.Equals(block.Type, "link", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(block.Url))
                yield return block.Url;

            foreach (var fmt in block.Formatting ?? [])
            {
                if (string.Equals(fmt.Type, "link", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(fmt.Url))
                    yield return fmt.Url;
            }
        }
    }

    private static IEnumerable<ArtworkPreview> ExtractPreviews(TaggedPost post)
    {
        var postUrl = WebUrl(post.PostUrl) ?? WebUrl(post.ShortUrl);
        foreach (var block in post.Content ?? [])
        {
            if (!string.Equals(block.Type, "image", StringComparison.OrdinalIgnoreCase) || block.Media is not { Length: > 0 })
                continue;

            var validMedia = block.Media
                .Where(m => WebUrl(m.Url) is not null &&
                    (m.Type is null || m.Type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (validMedia.Length == 0) continue;

            // Prefer a medium-sized thumbnail (~400-640px) rather than full-res 2048px originals
            var chosen = validMedia
                .Where(m => m.Width is >= 400 and <= 640)
                .OrderByDescending(m => m.Width)
                .FirstOrDefault()
                ?? validMedia
                    .Where(m => m.Width is > 0 and <= 1280)
                    .OrderByDescending(m => m.Width)
                    .FirstOrDefault()
                ?? validMedia[^1];

            var width = chosen.Width is > 0 ? chosen.Width.Value : 4;
            var height = chosen.Height is > 0 ? chosen.Height.Value : 3;
            yield return new ArtworkPreview(WebUrl(chosen.Url)!, block.AltText ?? string.Empty, width, height, postUrl);
        }
    }

    private static string? SelectAvatarUrl(AvatarMedia[]? avatars)
    {
        if (avatars is not { Length: > 0 }) return null;
        var preferred = avatars
            .Where(a => WebUrl(a.Url) is not null && a.Width is > 0 and <= 200)
            .OrderByDescending(a => a.Width)
            .FirstOrDefault()
            ?? avatars.FirstOrDefault(a => WebUrl(a.Url) is not null);
        return WebUrl(preferred?.Url);
    }

    private static bool IsExternalArtistLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Authority;
        if (host.EndsWith("tumblr.com", StringComparison.OrdinalIgnoreCase)) return false;
        if (host.Equals("tmblr.co", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static string? WebUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0
            ? uri.AbsoluteUri
            : null;

    private static string PlainText(string? html) =>
        WebUtility.HtmlDecode(TagRegex().Replace(BreakRegex().Replace(html ?? string.Empty, " "), string.Empty)).Trim();

    [GeneratedRegex(@"#[\p{L}\p{N}_]+")]
    private static partial Regex HashtagRegex();

    [GeneratedRegex(@"</p>|<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakRegex();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex TagRegex();

    private sealed record TaggedEnvelope(TaggedPost[]? Response);

    private sealed record TaggedPost(
        string? IdString,
        long Timestamp,
        string? State,
        string? PostUrl,
        string? ShortUrl,
        string? Summary,
        bool? IsNsfw,
        string[]? Tags,
        BlogInfo? Blog,
        NpfBlock[]? Content,
        JsonElement[]? Trail);

    private sealed record BlogInfo(
        string Name,
        string? Title,
        string? Description,
        string? Url,
        string? Uuid,
        bool? IsNsfw,
        bool? IsAdult,
        AvatarMedia[]? Avatar);

    private sealed record AvatarMedia(int? Width, int? Height, string? Url);

    private sealed record NpfBlock(
        string? Type,
        string? Text,
        string? Url,
        string? Title,
        string? Description,
        string? AltText,
        NpfMedia[]? Media,
        NpfFormatting[]? Formatting);

    private sealed record NpfMedia(string? Url, string? Type, int? Width, int? Height);

    private sealed record NpfFormatting(string? Type, string? Url);
}
