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

// Mode 2: Standard sync (one-shot or --loop worker) or --mastodon-pilot
var mastodonPilot = args.FirstOrDefault() == "--mastodon-pilot";
var replaceSnapshot = args.Contains("--replace", StringComparer.Ordinal);
var loopMode = args.Contains("--loop", StringComparer.Ordinal) ||
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SYNC_INTERVAL_MINUTES"));
var filteredArgs = args.Where(a => a is not "--replace" and not "--loop").ToArray();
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

async Task<int> RunSyncOnceAsync(CancellationToken ct)
{
    var profiles = cliProfiles.Length > 0 ? cliProfiles : (mastodonPilot ? [] : LoadSeedUrls(defaultSeedsPath));
    var registry = new SourceAdapterRegistry();
    if (!mastodonPilot) registry.Register(new BlueskySourceAdapter(http));
    if (profiles.Length > 0) registry.Register(new MastodonSourceAdapter(http, profiles));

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
        freshSnapshot = await registry.SyncAllAsync(
            new SourceSyncOptions(
                MaxArtists: maxArtists,
                OptOutExternalIds: optOutExternalIds,
                OptOutHandles: optOutHandles,
                EvictedIds: evictedIds),
            ct);
    }
    catch (Exception error) when (profiles.Length > 0 && error is (ArgumentException or HttpRequestException
        or OperationCanceledException or JsonException or InvalidDataException))
    {
        Console.Error.WriteLine($"[ArtFind.Sync] Sync failed: {error.Message}");
        return 1;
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
