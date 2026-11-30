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

public interface IArtistCatalogService
{
    bool IsUsingSupabase { get; }
    bool IsLiveSearchConfigured { get; }
    Task<ArtistCatalogSnapshot> LoadCatalogAsync(CancellationToken cancellationToken = default);
    Task<LiveSearchResult> SearchLiveAsync(string query, CancellationToken cancellationToken = default);
    Task<bool> SubmitOptOutAsync(string handle, string? reason, CancellationToken cancellationToken = default);
}
