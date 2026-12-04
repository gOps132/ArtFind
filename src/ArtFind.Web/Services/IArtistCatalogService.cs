using ArtFind.Core.Domain;

namespace ArtFind.Web.Services;

public sealed class SupabaseOptions
{
    public string Url { get; set; } = string.Empty;
    public string AnonKey { get; set; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Url) &&
        !string.IsNullOrWhiteSpace(AnonKey);
}

public sealed class WorkerApiOptions
{
    public string Url { get; set; } = string.Empty;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Url);
}

public sealed record LiveSearchResult(
    bool Cached,
    string Query,
    int ResultCount,
    IReadOnlyList<Artist> Artists,
    string? Error = null
);

public sealed record CatalogPageRequest(
    string? Query = null,
    IReadOnlyList<string>? StyleTags = null,
    string? Category = null,
    int? MaxBudgetUsd = null,
    string? SourcePlatform = null,
    ArtistPageType? PreferredPageType = null,
    bool IncludeNsfw = false,
    DateTimeOffset? CursorVerifiedAt = null,
    string? CursorId = null,
    int Limit = 24
);

public sealed record CatalogPageResult(
    int TotalCount,
    bool HasMore,
    DateTimeOffset? NextCursorVerifiedAt,
    string? NextCursorId,
    IReadOnlyList<Artist> Items
);

public sealed record TagFacet(string Tag, int Count);
public sealed record PlatformFacet(string Platform, int Count);

public sealed record CatalogFacets(
    int TotalOpen,
    IReadOnlyList<TagFacet> Styles,
    IReadOnlyList<TagFacet> Categories,
    IReadOnlyList<PlatformFacet> Platforms
);

public interface IArtistCatalogService
{
    bool IsUsingSupabase { get; }
    bool IsLiveSearchConfigured { get; }
    Task<ArtistCatalogSnapshot> LoadCatalogAsync(CancellationToken cancellationToken = default);
    Task<CatalogPageResult> LoadPageAsync(CatalogPageRequest request, CancellationToken cancellationToken = default);
    Task<CatalogFacets> LoadFacetsAsync(bool includeNsfw, CancellationToken cancellationToken = default);
    Task<LiveSearchResult> SearchLiveAsync(string query, CancellationToken cancellationToken = default);
    Task<bool> SubmitOptOutAsync(string handle, string? reason, CancellationToken cancellationToken = default);
}
