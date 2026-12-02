using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArtFind.Core.Domain;

namespace ArtFind.Core.Adapters;

/// <summary>
/// Discovers open-for-commission Artists from public Misskey instances
/// using unauthenticated <c>/api/notes/search-by-tag</c> and <c>/api/users/show</c> endpoints.
/// </summary>
public sealed partial class MisskeySourceAdapter(
    HttpClient http,
    IReadOnlyList<string>? instances = null,
    IReadOnlyList<string>? tags = null)
    : SourceAdapterBase(http)
{
    public static readonly string[] DefaultInstances = ["https://misskey.io"];
    public static readonly string[] DefaultTags = ["commissionsopen", "artcommissions", "commissions", "skeb"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly IReadOnlyList<string> _instances = instances ?? DefaultInstances;
    private readonly IReadOnlyList<string> _tags = tags ?? DefaultTags;

    public override string PlatformName => "misskey";

    public override async Task<IReadOnlyList<Artist>> FetchOpenArtistsAsync(
        SourceSyncOptions options,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-30);
        var notesByCandidate = new Dictionary<(string Origin, string UserId), List<Note>>();
        var anyInstanceSucceeded = false;
        Exception? lastError = null;

        foreach (var rawInstance in _instances)
        {
            var origin = NormalizeOrigin(rawInstance);
            foreach (var tag in _tags)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Note[]? notes;
                try
                {
                    using var response = await Http.PostAsJsonAsync(
                        $"{origin}/api/notes/search-by-tag",
                        new { tag, limit = 30, withFiles = true, localOnly = true },
                        JsonOptions,
                        cancellationToken);
                    response.EnsureSuccessStatusCode();
                    notes = await response.Content.ReadFromJsonAsync<Note[]>(JsonOptions, cancellationToken);
                    anyInstanceSucceeded = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    continue;
                }

                if (notes is null) continue;

                foreach (var note in notes)
                {
                    if (note.Visibility != "public" || note.ReplyId is not null || note.RenoteId is not null)
                        continue;
                    if (note.CreatedAt > now || note.CreatedAt < cutoff)
                        continue;
                    if (note.User is not { Id.Length: > 0, Username.Length: > 0 } user || user.IsBot || user.Host is not null)
                        continue;

                    var key = (origin, user.Id);
                    if (!notesByCandidate.TryGetValue(key, out var list))
                    {
                        list = [];
                        notesByCandidate[key] = list;
                    }
                    if (!list.Any(existing => existing.Id == note.Id))
                        list.Add(note);
                }
            }
        }

        if (!anyInstanceSucceeded && lastError is not null)
            throw lastError;

        var results = new List<Artist>();
        foreach (var ((origin, userId), candidateNotes) in notesByCandidate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.Count >= options.MaxArtists) break;

            var orderedNotes = candidateNotes
                .OrderByDescending(n => n.CreatedAt)
                .ToArray();

            var summaryUser = orderedNotes[0].User!;
            var authority = new Uri(origin).Authority;
            var externalId = $"{authority}/{userId}";
            var deterministicId = BuildDeterministicId(PlatformName, externalId);
            var handle = $"{summaryUser.Username}@{authority}";
            var profileUrl = $"{origin}/@{summaryUser.Username}";

            if (IsOptedOut(externalId, handle, options) ||
                orderedNotes.Any(n => ArtistNormalizer.HasOptOutSignal(n.Text, n.Cw)))
            {
                options.EvictedIds?.Add(deterministicId);
                continue;
            }

            UserProfile? profile;
            try
            {
                using var userResponse = await Http.PostAsJsonAsync(
                    $"{origin}/api/users/show",
                    new { userId },
                    JsonOptions,
                    cancellationToken);
                if (!userResponse.IsSuccessStatusCode) continue;
                profile = await userResponse.Content.ReadFromJsonAsync<UserProfile>(JsonOptions, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                continue;
            }

            if (profile is null || profile.IsBot || profile.IsLocked || profile.IsSuspended || profile.IsSilenced || profile.MovedTo is not null)
            {
                options.EvictedIds?.Add(deterministicId);
                continue;
            }

            var bio = profile.Description ?? string.Empty;
            var fields = profile.Fields ?? [];
            if (ArtistNormalizer.HasOptOutSignal(bio) ||
                fields.Any(f => ArtistNormalizer.HasOptOutSignal(f.Name, f.Value)))
            {
                options.EvictedIds?.Add(deterministicId);
                continue;
            }

            var signalNote = orderedNotes.FirstOrDefault(n =>
            {
                var combined = $"{n.Cw} {n.Text}";
                var status = ArtistNormalizer.DetectCommissionStatus(null, null, combined, n.CreatedAt, now);
                return status is CommissionStatus.Closed or CommissionStatus.Waitlist ||
                    ArtistNormalizer.DetectCommissionStatus(null, null, HashtagRegex().Replace(combined, ""),
                        n.CreatedAt, now) == CommissionStatus.Open;
            });

            var referenceNote = signalNote ?? orderedNotes[0];
            var bioStatus = ArtistNormalizer.DetectCommissionStatus(bio, null, null, referenceNote.CreatedAt, now);
            var signalText = signalNote is not null ? $"{signalNote.Cw} {signalNote.Text}" : null;
            var effectiveStatus = ArtistNormalizer.DetectCommissionStatus(
                HashtagRegex().Replace(bio, ""),
                null,
                signalText is null ? null : HashtagRegex().Replace(signalText, ""),
                referenceNote.CreatedAt,
                now);

            if (bioStatus is CommissionStatus.Closed or CommissionStatus.Waitlist ||
                effectiveStatus != CommissionStatus.Open)
            {
                if (bioStatus is CommissionStatus.Closed or CommissionStatus.Waitlist ||
                    effectiveStatus is CommissionStatus.Closed or CommissionStatus.Waitlist)
                    options.EvictedIds?.Add(deterministicId);
                continue;
            }

            var previews = orderedNotes
                .SelectMany(n => ExtractPreviews(origin, n))
                .DistinctBy(p => p.ThumbnailUrl, StringComparer.Ordinal)
                .Take(4)
                .ToArray();
            if (previews.Length == 0) continue;

            var urlSources = new List<string?> { bio };
            urlSources.AddRange(fields.Select(f => f.Value));
            urlSources.Add(signalText ?? referenceNote.Text);

            var externalLinks = ArtistNormalizer.ExtractUrlsFromText(urlSources.ToArray())
                .Where(link => IsExternalArtistLink(link, authority));

            var (pageUrl, pageType) = ArtistNormalizer.SelectCanonicalArtistPage(externalLinks, profileUrl, ArtistPageType.Other);
            var displayName = CleanMisskeyEmoji(string.IsNullOrWhiteSpace(profile.Name) ? handle : profile.Name);
            if (string.IsNullOrWhiteSpace(displayName)) displayName = handle;

            var cleanBio = CleanMisskeyEmoji(bio);
            var cleanSignal = CleanMisskeyEmoji(signalText ?? referenceNote.Text ?? string.Empty);
            var (styles, categories) = ArtistNormalizer.ExtractTags(displayName, cleanBio, cleanSignal);

            var isNsfw = orderedNotes.Any(n =>
                    !string.IsNullOrWhiteSpace(n.Cw) ||
                    (n.Files ?? []).Any(f => f.IsSensitive)) ||
                ArtistNormalizer.HasAdultContentSignal(displayName, cleanBio, cleanSignal) ||
                fields.Any(f => ArtistNormalizer.HasAdultContentSignal(f.Name, f.Value));

            var postUrl = BuildNoteUrl(origin, referenceNote);
            results.Add(new Artist
            {
                Id = deterministicId,
                DisplayName = displayName,
                BioSnippet = ArtistNormalizer.BuildBioSnippet(cleanBio, cleanSignal),
                AvatarUrl = WebUrl(profile.AvatarUrl),
                ArtistPageUrl = pageUrl,
                ArtistPageType = pageType,
                CommissionStatus = CommissionStatus.Open,
                ContentRating = isNsfw ? ContentRating.Nsfw : ContentRating.Sfw,
                StyleTags = styles,
                CategoryTags = categories,
                PriceRange = ArtistNormalizer.ExtractPriceRange(cleanSignal, cleanBio),
                Previews = previews,
                SourceProfiles = [new SourceProfile(PlatformName, externalId, handle, profileUrl, postUrl)],
                LastVerifiedAt = referenceNote.CreatedAt
            });
        }

        return results;
    }

    private static IEnumerable<ArtworkPreview> ExtractPreviews(string origin, Note note)
    {
        var postUrl = BuildNoteUrl(origin, note);
        foreach (var file in note.Files ?? [])
        {
            if (file.Type is null || !file.Type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                continue;

            var thumb = WebUrl(file.ThumbnailUrl) ?? WebUrl(file.Url);
            if (thumb is null) continue;

            var width = file.Properties?.Width is > 0 ? file.Properties.Width.Value : 4;
            var height = file.Properties?.Height is > 0 ? file.Properties.Height.Value : 3;
            yield return new ArtworkPreview(thumb, file.Comment ?? string.Empty, width, height, postUrl);
        }
    }

    private static string BuildNoteUrl(string origin, Note note) =>
        WebUrl(note.Url) ?? $"{origin}/notes/{Uri.EscapeDataString(note.Id)}";

    private static string NormalizeOrigin(string raw)
    {
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https")
            throw new ArgumentException($"Misskey instance must be an https origin: {raw}", nameof(raw));
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static bool IsExternalArtistLink(string url, string instanceAuthority)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (string.Equals(uri.Authority, instanceAuthority, StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.Authority.EndsWith("misskeyusercontent.jp", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static string? WebUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0
            ? uri.AbsoluteUri
            : null;

    private static string CleanMisskeyEmoji(string text) =>
        MultiSpaceRegex().Replace(CustomEmojiRegex().Replace(text, " "), " ").Trim();

    [GeneratedRegex(@"#[\p{L}\p{N}_]+")]
    private static partial Regex HashtagRegex();

    [GeneratedRegex(@":[a-zA-Z0-9_@.-]+:")]
    private static partial Regex CustomEmojiRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    private sealed record Note(
        string Id,
        DateTimeOffset CreatedAt,
        string? Text,
        string? Cw,
        string? Visibility,
        string? ReplyId,
        string? RenoteId,
        string? Url,
        NoteUser? User,
        DriveFile[]? Files);

    private sealed record NoteUser(
        string Id,
        string Username,
        string? Host,
        string? Name,
        string? AvatarUrl,
        bool IsBot);

    private sealed record UserProfile(
        string Id,
        string Username,
        string? Name,
        string? AvatarUrl,
        string? Description,
        bool IsBot,
        bool IsLocked,
        bool IsSuspended,
        bool IsSilenced,
        string? MovedTo,
        UserField[]? Fields);

    private sealed record UserField(string? Name, string? Value);

    private sealed record DriveFile(
        string? Type,
        bool IsSensitive,
        string? Url,
        string? ThumbnailUrl,
        string? Comment,
        FileProperties? Properties);

    private sealed record FileProperties(int? Width, int? Height);
}
