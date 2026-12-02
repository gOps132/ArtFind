using System.Net.Http.Json;
using System.Text.Json;
using ArtFind.Core.Domain;

namespace ArtFind.Sync;

public sealed record ClassificationResponse(
    bool Cached,
    string ContentHash,
    string ModelVersion,
    string Rating,
    double Confidence,
    IReadOnlyList<string> StyleTags,
    IReadOnlyList<string> CategoryTags,
    string? Reason
);

public sealed record ClassificationReportEntry(
    string ArtistId,
    string DisplayName,
    string CoverThumbnailUrl,
    string CurrentRating,
    string ProposedRating,
    double Confidence,
    bool RatingDisagrees,
    IReadOnlyList<string> SuggestedStyleTags,
    IReadOnlyList<string> SuggestedCategoryTags,
    string? Reason,
    bool Cached
);

/// <summary>
/// Calls the Cloudflare Workers AI /api/classify endpoint for cover-thumbnail
/// 18+ screening and discovery tagging, respecting the one-way safety invariant.
/// </summary>
public sealed class WorkerCatalogClassifier(HttpClient http, string classifyEndpointUrl)
{
    public const string DefaultEndpointUrl = "https://artfind-api.artfind-api.workers.dev/api/classify";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private int _quotaExhausted;
    public bool IsQuotaExhausted => Volatile.Read(ref _quotaExhausted) == 1;
    public string? QuotaMessage { get; private set; }

    public async Task<ClassificationResponse?> ClassifyCoverAsync(Artist artist, CancellationToken ct)
    {
        if (IsQuotaExhausted) return null;

        var cover = artist.Previews.FirstOrDefault()?.ThumbnailUrl;
        if (string.IsNullOrWhiteSpace(cover)) return null;

        try
        {
            using var res = await http.PostAsJsonAsync(
                classifyEndpointUrl,
                new
                {
                    imageUrl = cover,
                    bioText = artist.BioSnippet
                },
                ct);

            if (!res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync(ct);
                if ((int)res.StatusCode == 429 ||
                    body.Contains("neuron", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("free allocation", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("daily limit", StringComparison.OrdinalIgnoreCase))
                {
                    if (Interlocked.Exchange(ref _quotaExhausted, 1) == 0)
                        QuotaMessage = $"HTTP {(int)res.StatusCode}: {body[..Math.Min(body.Length, 200)]}";
                }
                return null;
            }
            return await res.Content.ReadFromJsonAsync<ClassificationResponse>(JsonOptions, ct);
        }
        catch
        {
            return null;
        }
    }

    public static Artist ApplyEnforced(Artist artist, ClassificationResponse result, double nsfwThreshold = 0.80)
    {
        // One-way safety invariant: never downgrade an existing 18+ rating
        var updatedRating = artist.ContentRating == ContentRating.Nsfw ||
            (string.Equals(result.Rating, "nsfw", StringComparison.OrdinalIgnoreCase) && result.Confidence >= nsfwThreshold)
            ? ContentRating.Nsfw
            : ContentRating.Sfw;

        var mergedStyles = artist.StyleTags
            .Concat(result.StyleTags ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var mergedCategories = artist.CategoryTags
            .Concat(result.CategoryTags ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return artist with
        {
            ContentRating = updatedRating,
            StyleTags = mergedStyles,
            CategoryTags = mergedCategories
        };
    }
}
