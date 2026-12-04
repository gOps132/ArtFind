using System.Text.Json;
using ArtFind.Core.Adapters;
using ArtFind.Core.Domain;
using ArtFind.Sync;

var jsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true
};

var defaultSeedsPath = Path.Combine(AppContext.BaseDirectory, "mastodon-seeds.json");

static string[] LoadSeedUrls(string path)
{
    if (!File.Exists(path)) return [];
    var parsed = JsonSerializer.Deserialize<string[]>(File.ReadAllText(path));
    return parsed?.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; try { cts.Cancel(); } catch (ObjectDisposedException) { } };
AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { cts.Cancel(); } catch (ObjectDisposedException) { } };

using var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
{
    Timeout = TimeSpan.FromSeconds(25)
};

// Mode 1: Mastodon candidate discovery for human review
if (args.FirstOrDefault() == "--discover-mastodon")
{
    if (args.Length > 2)
    {
        Console.Error.WriteLine("Usage: ArtFind.Sync --discover-mastodon [candidates.json]");
        return 2;
    }

    var candidatesOut = Path.GetFullPath(args.Length == 2 ? args[1] : "mastodon-candidates.json");
    var existingSeeds = new HashSet<string>(LoadSeedUrls(defaultSeedsPath), StringComparer.OrdinalIgnoreCase);
    var discoverer = new MastodonCandidateDiscoverer(http);

    Console.WriteLine($"[ArtFind.Sync] Discovering Mastodon candidates (excluding {existingSeeds.Count} curated seeds)...");
    var candidates = await discoverer.DiscoverAsync(existingSeeds, cancellationToken: cts.Token);

    Directory.CreateDirectory(Path.GetDirectoryName(candidatesOut)!);
    await File.WriteAllTextAsync(candidatesOut, JsonSerializer.Serialize(candidates, jsonOptions), cts.Token);

    Console.WriteLine($"[ArtFind.Sync] Found {candidates.Count} candidate(s) -> {candidatesOut}");
    foreach (var c in candidates)
    {
        var adultTag = c.HasAdultSignal ? " [18+]" : "";
        var portfolio = c.ArtistPageUrl is not null ? $" | Page: {c.ArtistPageUrl}" : "";
        Console.WriteLine($"  - {c.DisplayName}{adultTag}: {c.ProfileUrl}{portfolio}");
        Console.WriteLine($"    Post: {c.SamplePostUrl}");
    }
    return 0;
}

// Mode 1b: Report-only cover-thumbnail classification pilot via Cloudflare Workers AI
if (args.FirstOrDefault() == "--classify-report")
{
    var reportOut = Path.GetFullPath(args.Length > 1 ? args[1] : "classification-report.json");
    var pilotLimit = args.Length > 2 && int.TryParse(args[2], out var parsedLimit) && parsedLimit > 0 ? parsedLimit : 15;
    var catalogPath = Path.GetFullPath(
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OUTPUT_PATH"))
            ? Environment.GetEnvironmentVariable("OUTPUT_PATH")!
            : Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ArtFind.Web", "wwwroot", "data", "artists.json"));

    if (!File.Exists(catalogPath))
    {
        Console.Error.WriteLine($"[ArtFind.Sync] Catalog not found at {catalogPath}");
        return 1;
    }

    var snapshot = JsonSerializer.Deserialize<ArtistCatalogSnapshot>(await File.ReadAllTextAsync(catalogPath, cts.Token), jsonOptions);
    if (snapshot is null)
    {
        Console.Error.WriteLine("[ArtFind.Sync] Could not parse catalog snapshot.");
        return 1;
    }

    var endpoint = Environment.GetEnvironmentVariable("CLASSIFIER_API_URL") ?? WorkerCatalogClassifier.DefaultEndpointUrl;
    var classifier = new WorkerCatalogClassifier(http, endpoint);

    // Prioritize SFW-rated listings with cover thumbnails to check for unlabeled 18+ art
    var batch = snapshot.Artists
        .Where(a => a.Previews.Count > 0)
        .OrderBy(a => a.ContentRating == ContentRating.Sfw ? 0 : 1)
        .Take(pilotLimit)
        .ToList();

    Console.WriteLine($"[ArtFind.Sync] Running report-only Workers AI pilot on {batch.Count} cover thumbnails -> {endpoint}");
    var entries = new List<ClassificationReportEntry>();
    foreach (var artist in batch)
    {
        cts.Token.ThrowIfCancellationRequested();
        var result = await classifier.ClassifyCoverAsync(artist, cts.Token);
        if (result is null) continue;

        var current = artist.ContentRating.ToString().ToLowerInvariant();
        var disagrees = !string.Equals(current, result.Rating, StringComparison.OrdinalIgnoreCase);
        entries.Add(new ClassificationReportEntry(
            ArtistId: artist.Id,
            DisplayName: artist.DisplayName,
            CoverThumbnailUrl: artist.Previews[0].ThumbnailUrl,
            CurrentRating: current,
            ProposedRating: result.Rating,
            Confidence: result.Confidence,
            RatingDisagrees: disagrees,
            SuggestedStyleTags: result.StyleTags ?? [],
            SuggestedCategoryTags: result.CategoryTags ?? [],
            Reason: result.Reason,
            Cached: result.Cached));
    }

    Directory.CreateDirectory(Path.GetDirectoryName(reportOut)!);
    await File.WriteAllTextAsync(reportOut, JsonSerializer.Serialize(entries, jsonOptions), cts.Token);

    var flaggedUpgrades = entries.Count(e => e.CurrentRating == "sfw" && e.ProposedRating is "nsfw" or "uncertain");
    var cacheHits = entries.Count(e => e.Cached);
    Console.WriteLine($"[ArtFind.Sync] Classified {entries.Count}/{batch.Count} covers ({cacheHits} cache hits, {flaggedUpgrades} sfw -> nsfw/uncertain flags) -> {reportOut}");
    return 0;
}

// Mode 1c: Reclassify all existing open artists in hosted Supabase via Workers AI
if (args.FirstOrDefault() == "--reclassify-supabase")
{
    var sbUrl = Environment.GetEnvironmentVariable("SUPABASE_URL");
    var sbKey = Environment.GetEnvironmentVariable("SUPABASE_SERVICE_ROLE_KEY");
    if (string.IsNullOrWhiteSpace(sbUrl) || string.IsNullOrWhiteSpace(sbKey))
    {
        Console.Error.WriteLine("[ArtFind.Sync] Set SUPABASE_URL and SUPABASE_SERVICE_ROLE_KEY to run --reclassify-supabase.");
        return 2;
    }

    var writer = new SupabaseCatalogWriter(http, sbUrl, sbKey);
    var endpoint = Environment.GetEnvironmentVariable("CLASSIFIER_API_URL") ?? WorkerCatalogClassifier.DefaultEndpointUrl;
    var classifier = new WorkerCatalogClassifier(http, endpoint);

    var rows = await writer.FetchOpenArtistsForClassificationAsync(cts.Token);
    Console.WriteLine($"[ArtFind.Sync] Reclassifying {rows.Count} open artists in Supabase via {endpoint}...");

    var processed = 0;
    var cacheHits = 0;
    var upgradedToNsfw = new System.Collections.Concurrent.ConcurrentBag<string>();
    var uncertainFlags = new System.Collections.Concurrent.ConcurrentBag<string>();
    using var gate = new SemaphoreSlim(4);

    await Task.WhenAll(rows.Select(async row =>
    {
        var cover = row.ArtworkPreviews?.OrderBy(p => p.SortOrder).FirstOrDefault()?.ThumbnailUrl;
        if (string.IsNullOrWhiteSpace(cover)) return;

        await gate.WaitAsync(cts.Token);
        try
        {
            var stub = new Artist
            {
                Id = row.Id,
                DisplayName = row.DisplayName,
                BioSnippet = row.BioSnippet ?? string.Empty,
                ArtistPageUrl = "https://placeholder.invalid",
                ContentRating = string.Equals(row.ContentRating, "nsfw", StringComparison.OrdinalIgnoreCase)
                    ? ContentRating.Nsfw : ContentRating.Sfw,
                StyleTags = row.StyleTags ?? [],
                CategoryTags = row.CategoryTags ?? [],
                Previews = [new ArtworkPreview(cover, "", 4, 3)]
            };

            var result = await classifier.ClassifyCoverAsync(stub, cts.Token);
            if (result is null) return;
            if (result.Cached) Interlocked.Increment(ref cacheHits);

            var hasBioAdult = ArtistNormalizer.HasAdultContentSignal(stub.DisplayName, stub.BioSnippet);
            var updated = WorkerCatalogClassifier.ApplyEnforced(
                hasBioAdult ? stub with { ContentRating = ContentRating.Nsfw } : stub,
                result);

            if (stub.ContentRating == ContentRating.Sfw && updated.ContentRating == ContentRating.Nsfw)
                upgradedToNsfw.Add($"{row.DisplayName} ({result.Reason ?? "adult signal"})");
            else if (stub.ContentRating == ContentRating.Sfw &&
                     string.Equals(result.Rating, "uncertain", StringComparison.OrdinalIgnoreCase))
                uncertainFlags.Add($"{row.DisplayName} ({result.Reason ?? "borderline"})");

            await writer.PatchClassificationAsync(
                row.Id,
                updated.ContentRating.ToString().ToLowerInvariant(),
                updated.StyleTags,
                updated.CategoryTags,
                cts.Token);

            var done = Interlocked.Increment(ref processed);
            if (done % 25 == 0 || done == rows.Count)
                Console.WriteLine($"[ArtFind.Sync] Progress: {done}/{rows.Count} classified ({cacheHits} cache hits)...");
        }
        finally
        {
            gate.Release();
        }
    }));

    Console.WriteLine($"[ArtFind.Sync] Reclassification complete: {processed}/{rows.Count} updated ({cacheHits} cache hits, {upgradedToNsfw.Count} upgraded sfw->nsfw, {uncertainFlags.Count} uncertain).");
    if (!upgradedToNsfw.IsEmpty)
    {
        Console.WriteLine("  Upgraded to 18+:");
        foreach (var item in upgradedToNsfw.Order()) Console.WriteLine($"    - {item}");
    }
    if (!uncertainFlags.IsEmpty)
    {
        Console.WriteLine("  Borderline / uncertain (kept sfw):");
        foreach (var item in uncertainFlags.Order()) Console.WriteLine($"    - {item}");
    }
    return 0;
}

// Mode 2: Standard sync (one-shot or --loop worker) or --mastodon-pilot
var mastodonPilot = args.FirstOrDefault() == "--mastodon-pilot";
var replaceSnapshot = args.Contains("--replace", StringComparer.Ordinal);
var loopMode = args.Contains("--loop", StringComparer.Ordinal) ||
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SYNC_INTERVAL_MINUTES"));
var filteredArgs = args.Where(a => a is not "--replace" and not "--loop" and not "--classify").ToArray();
var mastodonFlag = Array.IndexOf(filteredArgs, "--mastodon");
var positional = mastodonFlag < 0 ? filteredArgs : filteredArgs[..mastodonFlag];
var cliProfiles = mastodonPilot ? filteredArgs.Skip(2).ToArray() :
    mastodonFlag < 0 ? [] : filteredArgs[(mastodonFlag + 1)..];

if (mastodonPilot ? mastodonFlag >= 0 || cliProfiles.Length == 0 || string.IsNullOrWhiteSpace(filteredArgs[1]) :
    positional.Length > 2 || positional.Any(arg => arg.StartsWith("--", StringComparison.Ordinal)) ||
    (mastodonFlag >= 0 && cliProfiles.Length == 0))
{
    Console.Error.WriteLine("Usage: ArtFind.Sync [output.json [max-artists-per-source]] [--replace] [--loop] [--mastodon <profile-url> ...]");
    Console.Error.WriteLine("       ArtFind.Sync --discover-mastodon [candidates.json]");
    Console.Error.WriteLine("       ArtFind.Sync --mastodon-pilot <output.json> <profile-url> ...");
    return 2;
}

var envOutput = Environment.GetEnvironmentVariable("OUTPUT_PATH");
var outputPath = Path.GetFullPath(mastodonPilot ? filteredArgs[1] :
    positional.Length > 0 ? positional[0] :
    !string.IsNullOrWhiteSpace(envOutput) ? envOutput :
    Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ArtFind.Web", "wwwroot", "data", "artists.json"));

var envMax = Environment.GetEnvironmentVariable("MAX_ARTISTS_PER_SOURCE");
var maxArtists = !mastodonPilot && positional.Length > 1 && int.TryParse(positional[1], out var parsedMax) ? parsedMax :
    int.TryParse(envMax, out var envParsedMax) ? envParsedMax : 120;

var intervalMinutes = int.TryParse(Environment.GetEnvironmentVariable("SYNC_INTERVAL_MINUTES"), out var parsedInterval) && parsedInterval > 0
    ? parsedInterval : 360;

var supabaseUrl = Environment.GetEnvironmentVariable("SUPABASE_URL");
var supabaseKey = Environment.GetEnvironmentVariable("SUPABASE_SERVICE_ROLE_KEY");
var supabaseWriter = !string.IsNullOrWhiteSpace(supabaseUrl) && !string.IsNullOrWhiteSpace(supabaseKey)
    ? new SupabaseCatalogWriter(http, supabaseUrl, supabaseKey)
    : null;

var classifierMode = (Environment.GetEnvironmentVariable("CLASSIFIER_MODE") ?? "").Trim().ToLowerInvariant();
var enforceClassifier = classifierMode == "enforce" || args.Contains("--classify", StringComparer.Ordinal);
var classifierEndpoint = Environment.GetEnvironmentVariable("CLASSIFIER_API_URL") ?? WorkerCatalogClassifier.DefaultEndpointUrl;
var catalogClassifier = enforceClassifier ? new WorkerCatalogClassifier(http, classifierEndpoint) : null;

async Task<int> RunSyncOnceAsync(CancellationToken ct)
{
    var bskyMaxPages = int.TryParse(Environment.GetEnvironmentVariable("BSKY_MAX_FEED_PAGES"), out var parsedBskyPages) && parsedBskyPages > 0
        ? parsedBskyPages : 4;
    var tumblrMaxPages = int.TryParse(Environment.GetEnvironmentVariable("TUMBLR_MAX_PAGES"), out var parsedTumblrPages) && parsedTumblrPages > 0
        ? parsedTumblrPages : TumblrSourceAdapter.DefaultMaxPagesPerTag;

    var profiles = cliProfiles.Length > 0 ? cliProfiles : (mastodonPilot ? [] : LoadSeedUrls(defaultSeedsPath));
    var registry = new SourceAdapterRegistry();
    if (!mastodonPilot) registry.Register(new BlueskySourceAdapter(http, maxFeedPages: bskyMaxPages));
    if (profiles.Length > 0) registry.Register(new MastodonSourceAdapter(http, profiles));
    if (!mastodonPilot && !string.Equals(Environment.GetEnvironmentVariable("DISABLE_MISSKEY"), "1", StringComparison.Ordinal))
    {
        var rawMisskey = Environment.GetEnvironmentVariable("MISSKEY_INSTANCES");
        var misskeyInstances = string.IsNullOrWhiteSpace(rawMisskey)
            ? null
            : rawMisskey.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        registry.Register(new MisskeySourceAdapter(http, misskeyInstances));
    }
    var tumblrApiKey = Environment.GetEnvironmentVariable("TUMBLR_API_KEY");
    if (!mastodonPilot && !string.IsNullOrWhiteSpace(tumblrApiKey))
    {
        registry.Register(new TumblrSourceAdapter(http, tumblrApiKey, maxPagesPerTag: tumblrMaxPages));
    }

    HashSet<string>? optOutExternalIds = null;
    HashSet<string>? optOutHandles = null;
    if (supabaseWriter is not null)
    {
        (optOutExternalIds, optOutHandles) = await supabaseWriter.FetchOptOutsAsync(ct);
    }

    Console.WriteLine($"[ArtFind.Sync] Syncing open artists from: {string.Join(", ", registry.RegisteredPlatforms)} (cap: {maxArtists}/source)...");
    var evictedIds = new HashSet<string>(StringComparer.Ordinal);
    ArtistCatalogSnapshot freshSnapshot;
    try
    {
        Action<string, Exception>? onAdapterError = mastodonPilot
            ? null
            : (platform, ex) => Console.Error.WriteLine($"[ArtFind.Sync] Warning: '{platform}' adapter failed and was skipped: {ex.Message}");

        freshSnapshot = await registry.SyncAllAsync(
            new SourceSyncOptions(
                MaxArtists: maxArtists,
                OptOutExternalIds: optOutExternalIds,
                OptOutHandles: optOutHandles,
                EvictedIds: evictedIds),
            ct,
            onAdapterError);
    }
    catch (Exception error) when (profiles.Length > 0 && error is (ArgumentException or HttpRequestException
        or OperationCanceledException or JsonException or InvalidDataException))
    {
        Console.Error.WriteLine($"[ArtFind.Sync] Sync failed: {error.Message}");
        return 1;
    }

    if (freshSnapshot.ActivePlatforms.Count == 0)
    {
        Console.Error.WriteLine("[ArtFind.Sync] Sync failed: all registered source adapters failed.");
        return 1;
    }

    if (catalogClassifier is not null && freshSnapshot.Artists.Count > 0)
    {
        Console.WriteLine($"[ArtFind.Sync] Enriching {freshSnapshot.Artists.Count} artists with Workers AI ({classifierEndpoint})...");
        var enriched = new Artist[freshSnapshot.Artists.Count];
        var classifiedCount = 0;
        var upgradedCount = 0;
        var cacheHits = 0;
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(freshSnapshot.Artists.Select(async (artist, idx) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var result = await catalogClassifier.ClassifyCoverAsync(artist, ct);
                if (result is null)
                {
                    enriched[idx] = artist;
                    return;
                }
                Interlocked.Increment(ref classifiedCount);
                if (result.Cached) Interlocked.Increment(ref cacheHits);
                var updated = WorkerCatalogClassifier.ApplyEnforced(artist, result);
                if (artist.ContentRating == ContentRating.Sfw && updated.ContentRating == ContentRating.Nsfw)
                    Interlocked.Increment(ref upgradedCount);
                enriched[idx] = updated;
            }
            finally
            {
                gate.Release();
            }
        }));
        freshSnapshot = freshSnapshot with { Artists = enriched };
        Console.WriteLine($"[ArtFind.Sync] Workers AI enrichment complete ({classifiedCount}/{freshSnapshot.Artists.Count} classified, {cacheHits} cache hits, {upgradedCount} upgraded to 18+).");
        if (catalogClassifier.IsQuotaExhausted)
            Console.WriteLine($"[ArtFind.Sync] Workers AI daily neuron quota exhausted: {catalogClassifier.QuotaMessage}");
    }

    if (supabaseWriter is not null)
    {
        var upserted = await supabaseWriter.UpsertSnapshotAsync(freshSnapshot, ct);
        var closed = await supabaseWriter.MarkEvictedClosedAsync(evictedIds, ct);
        Console.WriteLine($"[ArtFind.Sync] Supabase updated: {upserted} upserted, {closed} marked closed.");
    }

    ArtistCatalogSnapshot finalSnapshot;
    if (!replaceSnapshot && !mastodonPilot && File.Exists(outputPath))
    {
        ArtistCatalogSnapshot? existing = null;
        try
        {
            existing = JsonSerializer.Deserialize<ArtistCatalogSnapshot>(await File.ReadAllTextAsync(outputPath, ct), jsonOptions);
        }
        catch
        {
            // If existing file cannot be parsed, fall back to fresh snapshot
        }

        finalSnapshot = CatalogMerger.Merge(existing, freshSnapshot, DateTimeOffset.UtcNow, CatalogMerger.DefaultStalenessTtl, evictedIds);
        Console.WriteLine($"[ArtFind.Sync] Merged {freshSnapshot.Artists.Count} fresh with {existing?.Artists.Count ?? 0} cached (evicted {evictedIds.Count}, 14d TTL) -> {finalSnapshot.Artists.Count} total.");
    }
    else
    {
        finalSnapshot = freshSnapshot;
    }

    Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
    await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(finalSnapshot, jsonOptions), ct);

    var byPlatform = finalSnapshot.Artists
        .SelectMany(a => a.SourceProfiles.Select(p => p.Platform))
        .GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
        .Select(g => $"{g.Key}: {g.Count()}");
    Console.WriteLine($"[ArtFind.Sync] Indexed {finalSnapshot.Artists.Count} open artists ({string.Join(", ", byPlatform)}) -> {outputPath}");
    return 0;
}

if (!loopMode)
    return await RunSyncOnceAsync(cts.Token);

Console.WriteLine($"[ArtFind.Sync] Worker loop enabled (every {intervalMinutes} min). Press Ctrl+C to stop.");
while (!cts.IsCancellationRequested)
{
    try
    {
        await RunSyncOnceAsync(cts.Token);
    }
    catch (OperationCanceledException)
    {
        break;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[ArtFind.Sync] Iteration error: {ex.Message}");
    }

    try
    {
        Console.WriteLine($"[ArtFind.Sync] Sleeping {intervalMinutes} min until next sync...");
        await Task.Delay(TimeSpan.FromMinutes(intervalMinutes), cts.Token);
    }
    catch (OperationCanceledException)
    {
        break;
    }
}

return 0;
