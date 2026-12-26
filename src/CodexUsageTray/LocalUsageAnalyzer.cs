using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexUsageTray;

public readonly record struct TokenUsageCounters(
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens)
{
    public long TotalTokens => Math.Max(0, InputTokens) + Math.Max(0, OutputTokens);

    public TokenUsageCounters DeltaFrom(TokenUsageCounters previous) => new(
        Math.Max(0, InputTokens - previous.InputTokens),
        Math.Max(0, CachedInputTokens - previous.CachedInputTokens),
        Math.Max(0, CacheWriteInputTokens - previous.CacheWriteInputTokens),
        Math.Max(0, OutputTokens - previous.OutputTokens));
}

public readonly record struct ApiCostCalculation(
    long TotalTokens,
    long PricedTokens,
    long UnpricedTokens,
    decimal EstimatedUsd,
    bool UsesProxyPricing);

public static class ApiCostEstimator
{
    public const string PricingReferenceDate = "2026-12-26";
    private const decimal TokensPerMillion = 1_000_000m;
    private const long LongContextThreshold = 272_000;

    public static ApiCostCalculation Calculate(string? model, TokenUsageCounters usage)
    {
        var totalTokens = usage.TotalTokens;
        if (totalTokens == 0)
        {
            return new(0, 0, 0, 0, false);
        }

        if (!TryResolvePricing(model, out var pricing))
        {
            return new(totalTokens, 0, totalTokens, 0, false);
        }

        var inputTokens = Math.Max(0, usage.InputTokens);
        var cachedTokens = Math.Min(inputTokens, Math.Max(0, usage.CachedInputTokens));
        var cacheWriteTokens = Math.Min(inputTokens - cachedTokens, Math.Max(0, usage.CacheWriteInputTokens));
        var uncachedTokens = inputTokens - cachedTokens - cacheWriteTokens;
        var outputTokens = Math.Max(0, usage.OutputTokens);
        var isLongContext = pricing.HasLongContextMultiplier && inputTokens > LongContextThreshold;
        var inputMultiplier = isLongContext ? 2m : 1m;
        var outputMultiplier = isLongContext ? 1.5m : 1m;

        var estimatedUsd =
            (uncachedTokens * pricing.InputPerMillion * inputMultiplier / TokensPerMillion) +
            (cachedTokens * pricing.CachedInputPerMillion * inputMultiplier / TokensPerMillion) +
            (cacheWriteTokens * pricing.InputPerMillion * pricing.CacheWriteMultiplier * inputMultiplier / TokensPerMillion) +
            (outputTokens * pricing.OutputPerMillion * outputMultiplier / TokensPerMillion);

        return new(totalTokens, totalTokens, 0, estimatedUsd, pricing.IsProxy);
    }

    private static bool TryResolvePricing(string? model, out ModelPricing pricing)
    {
        pricing = default;
        if (string.IsNullOrWhiteSpace(model))
        {
            return false;
        }

        // Standard rates: https://developers.openai.com/api/docs/pricing
        // Session counters do not identify the cache retention period, so writes use 30-minute rates.
        // Match documented names exactly: a future variant must remain unpriced until reviewed.
        var resolved = model.Trim().ToLowerInvariant() switch
        {
            "gpt-6.3-astra" or "gpt-6.2-astra" => new ModelPricing(8m, 0.40m, 40m, 1.25m, true, false),
            "gpt-6.2-sol" or "gpt-6.1-sol" => new ModelPricing(2m, 0.10m, 10m, 1.25m, true, false),
            "gpt-6.1-terra" => new ModelPricing(1m, 0.05m, 5m, 1.25m, true, false),
            "gpt-6-sol" => new ModelPricing(2m, 0.20m, 10m, 1.25m, true, false),
            "gpt-6-astra" => new ModelPricing(10m, 1m, 50m, 1.25m, true, false),
            "gpt-6-luna" => new ModelPricing(0.10m, 0.01m, 0.50m, 1.25m, true, false),
            "gpt-5.6-terra" => new ModelPricing(2m, 0.20m, 12m, 1.25m, true, false),
            "gpt-5.6-luna" => new ModelPricing(0.20m, 0.02m, 1.20m, 1.25m, true, false),
            "gpt-5.6-sol" => new ModelPricing(5m, 0.50m, 30m, 1.25m, true, false),
            "gpt-5.5" or "gpt-5.5-2026-04-23" => new ModelPricing(5m, 0.50m, 30m, 1m, true, false),
            "gpt-5.3-codex-spark" => new ModelPricing(1.75m, 0.175m, 14m, 1m, false, true),
            "gpt-5.3-codex" => new ModelPricing(1.75m, 0.175m, 14m, 1m, false, false),
            _ => (ModelPricing?)null
        };
        if (resolved is not { } knownPricing) return false;
        pricing = knownPricing;
        return true;
    }

    private readonly record struct ModelPricing(
        decimal InputPerMillion,
        decimal CachedInputPerMillion,
        decimal OutputPerMillion,
        decimal CacheWriteMultiplier,
        bool HasLongContextMultiplier,
        bool IsProxy);
}

public sealed class LocalUsageAnalyzer
{
    private const int IndexVersion = 1;
    // Rebuild precomputed session contributions after parser or pricing changes.
    private const string CalculationVersion = "3:" + ApiCostEstimator.PricingReferenceDate;
    private readonly Dictionary<string, ProjectIdentity> _projectCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LocalUsageIndexEntry> _sessionCache = new(StringComparer.Ordinal);
    private readonly string? _indexPath;
    private readonly JsonStore _store;
    private bool _indexLoaded;

    public LocalUsageAnalyzer(string? indexPath = null, JsonStore? store = null)
    {
        _indexPath = indexPath;
        _store = store ?? new JsonStore();
    }

    internal LocalUsageAnalysisStats LastAnalysisStats { get; private set; } = new(0, 0, 0, 0);

    public ApiEquivalentEstimate Analyze(CancellationToken cancellationToken = default) => Analyze(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "sessions"),
        cancellationToken);

    public ApiEquivalentEstimate Analyze(string sessionsRoot, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureIndexLoaded();
        var sessionFiles = GetSessionFiles(sessionsRoot);
        var root = Path.TrimEndingDirectorySeparator(sessionsRoot);
        if (string.Equals(Path.GetFileName(root), "sessions", StringComparison.OrdinalIgnoreCase))
        {
            var archive = Path.Combine(Path.GetDirectoryName(root) ?? "", "archived_sessions");
            sessionFiles = [.. sessionFiles, .. GetSessionFiles(archive)];
        }

        var aggregate = new UsageAggregate();
        var countedSessions = new HashSet<Guid>();
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        var filesRead = 0;
        var filesFromCache = 0;
        var indexDirty = false;
        foreach (var sessionFile in sessionFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sessionId = SessionIdFromFileName(sessionFile);
            if (sessionId is { } id && countedSessions.Contains(id)) continue;

            var sessionKey = HashPath(sessionFile);
            activeKeys.Add(sessionKey);
            _sessionCache.TryGetValue(sessionKey, out var cached);
            LocalSessionContribution? contribution;
            try
            {
                var file = new FileInfo(sessionFile);
                if (cached is not null && cached.Length == file.Length && cached.LastWriteTimeUtc == file.LastWriteTimeUtc)
                {
                    contribution = cached.Contribution;
                    filesFromCache++;
                }
                else
                {
                    filesRead++;
                    contribution = AnalyzeSession(sessionFile, cancellationToken);
                    if (contribution is not null)
                    {
                        _sessionCache[sessionKey] = new LocalUsageIndexEntry(
                            sessionKey,
                            file.Length,
                            file.LastWriteTimeUtc,
                            contribution);
                        indexDirty = true;
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (contribution is { TotalTokens: > 0 })
            {
                // Active files come first. An empty or unreadable copy leaves the archive eligible.
                if (sessionId is { } countedId) countedSessions.Add(countedId);
                aggregate.Merge(contribution);
            }
        }

        foreach (var staleKey in _sessionCache.Keys.Where(key => !activeKeys.Contains(key)).ToArray())
        {
            _sessionCache.Remove(staleKey);
            indexDirty = true;
        }

        if (indexDirty)
        {
            SaveIndex();
        }

        var duplicateNames = aggregate.Projects.Values
            .GroupBy(project => project.Identity.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var projectEstimates = aggregate.Projects.Values
            .OrderByDescending(project => project.EstimatedUsd)
            .ThenByDescending(project => project.TotalTokens)
            .Select(project => new ProjectUsageEstimate(
                duplicateNames.Contains(project.Identity.Name)
                    ? $"{project.Identity.Name} ({project.Identity.ParentName})"
                    : project.Identity.Name,
                project.TotalTokens,
                project.EstimatedUsd,
                project.UnpricedTokens)
            {
                DailyUsage = project.DailyUsage
                    .OrderBy(item => item.Date)
                    .Select(item => item.ToEstimate())
                    .ToList()
            })
            .ToList();

        LastAnalysisStats = new(sessionFiles.Length, filesRead, filesFromCache, _sessionCache.Count);
        return new ApiEquivalentEstimate
        {
            IsAvailable = aggregate.TotalTokens > 0,
            TotalTokens = aggregate.TotalTokens,
            PricedTokens = aggregate.PricedTokens,
            UnpricedTokens = aggregate.UnpricedTokens,
            EstimatedUsd = aggregate.EstimatedUsd,
            ProjectCount = aggregate.Projects.Count,
            Projects = projectEstimates,
            DailyUsage = aggregate.DailyUsage
                .OrderBy(item => item.Date)
                .Select(item => item.ToEstimate())
                .ToList(),
            UndatedTokens = aggregate.UndatedTokens,
            UsesProxyPricing = aggregate.UsesProxyPricing
        };
    }

    private static string[] GetSessionFiles(string root)
    {
        if (!Directory.Exists(root)) return [];
        try
        {
            return Directory.GetFiles(root, "*.jsonl",
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // One unavailable directory must not hide usage from the other.
            return [];
        }
    }

    private static Guid? SessionIdFromFileName(string path)
    {
        // Child rollouts can share a parent UUID. The final UUID identifies the session.
        var name = Path.GetFileNameWithoutExtension(path.AsSpan());
        const int uuidLength = 36;
        var start = name.Length - uuidLength;
        if (start < 0 || (start > 0 && name[start - 1] is not ('-' or '_'))) return null;
        return Guid.TryParseExact(name[start..], "D", out var id) ? id : null;
    }

    private LocalSessionContribution? AnalyzeSession(string sessionFile, CancellationToken cancellationToken)
    {
        try
        {
            var aggregate = new UsageAggregate();
            using var stream = new FileStream(sessionFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string? currentWorkingDirectory = null;
            string? currentModel = null;
            TokenUsageCounters? previousTotal = null;
            var lineNumber = 0;

            while (reader.ReadLine() is { } line)
            {
                if (++lineNumber % 256 == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (!line.Contains("\"session_meta\"", StringComparison.Ordinal) &&
                    !line.Contains("\"turn_context\"", StringComparison.Ordinal) &&
                    !line.Contains("\"token_count\"", StringComparison.Ordinal))
                {
                    continue;
                }

                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }
                using (document)
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    var recordType = ReadString(root, "type");
                    var localDate = ReadLocalDate(root);
                    if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (recordType == "session_meta")
                    {
                        currentWorkingDirectory = ReadString(payload, "cwd") ?? currentWorkingDirectory;
                        continue;
                    }
                    if (recordType == "turn_context")
                    {
                        currentWorkingDirectory = ReadString(payload, "cwd") ?? currentWorkingDirectory;
                        currentModel = ReadString(payload, "model") ?? currentModel;
                        continue;
                    }
                    if (ReadString(payload, "type") != "token_count" ||
                        !payload.TryGetProperty("info", out var info) ||
                        info.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var cumulativeUsage = ReadUsage(info, "total_token_usage");
                    if (cumulativeUsage is null && info.TryGetProperty("total_token_usage", out var total) &&
                        total.ValueKind != JsonValueKind.Null)
                    {
                        // The next valid cumulative delta will include this event.
                        continue;
                    }
                    var lastUsage = ReadUsage(info, "last_token_usage");
                    TokenUsageCounters? usage = null;
                    if (cumulativeUsage is { } cumulative)
                    {
                        usage = previousTotal is not { } previous
                            ? cumulative
                            : cumulative.TotalTokens >= previous.TotalTokens
                                ? cumulative.DeltaFrom(previous)
                                : lastUsage ?? cumulative;
                        previousTotal = cumulative;
                    }
                    else if (lastUsage is not null)
                    {
                        usage = lastUsage;
                    }

                    if (usage is not { TotalTokens: > 0 } tokenUsage)
                    {
                        continue;
                    }

                    var cost = ApiCostEstimator.Calculate(currentModel, tokenUsage);
                    var identity = ResolveProject(currentWorkingDirectory);
                    aggregate.Add(identity, cost, localDate);
                }
            }

            return aggregate.ToContribution();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A live session can rotate while it is being scanned. The next refresh will retry it.
            return null;
        }
    }

    private void EnsureIndexLoaded()
    {
        if (_indexLoaded)
        {
            return;
        }

        _indexLoaded = true;
        if (string.IsNullOrWhiteSpace(_indexPath))
        {
            return;
        }

        var index = _store.ReadValue<LocalUsageIndex>(_indexPath);
        if (index is null || index.Version != IndexVersion || index.CalculationVersion != CalculationVersion)
        {
            return;
        }

        foreach (var entry in index.Sessions)
        {
            if (entry.Key.Length == 64 && entry.Contribution is not null)
            {
                _sessionCache[entry.Key] = entry;
            }
        }
    }

    private void SaveIndex()
    {
        if (string.IsNullOrWhiteSpace(_indexPath))
        {
            return;
        }

        try
        {
            _store.Write(_indexPath, new LocalUsageIndex
            {
                Version = IndexVersion,
                CalculationVersion = CalculationVersion,
                Sessions = _sessionCache.Values.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToList()
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The aggregate remains usable in memory. A later refresh can retry the index write.
        }
    }

    private ProjectIdentity ResolveProject(string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return new("unknown", "Unknown", "local history");
        }

        if (_projectCache.TryGetValue(workingDirectory, out var cached))
        {
            return cached;
        }

        string normalized;
        try { normalized = Path.GetFullPath(workingDirectory); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            var fallbackName = workingDirectory
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault();
            return new(HashText(workingDirectory), string.IsNullOrWhiteSpace(fallbackName) ? "Unknown" : fallbackName, "unknown path");
        }

        var projectRoot = normalized;
        try
        {
            var current = new DirectoryInfo(normalized);
            while (current is not null)
            {
                if (Directory.Exists(Path.Combine(current.FullName, ".git")) || File.Exists(Path.Combine(current.FullName, ".git")))
                {
                    projectRoot = current.FullName;
                    break;
                }
                current = current.Parent;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            projectRoot = normalized;
        }

        var root = new DirectoryInfo(projectRoot);
        var name = string.IsNullOrWhiteSpace(root.Name) ? "Drive root" : root.Name;
        var parentName = root.Parent?.Name ?? root.Root.Name.TrimEnd(Path.DirectorySeparatorChar);
        var identity = new ProjectIdentity(HashPath(projectRoot), name, parentName);
        _projectCache[workingDirectory] = identity;
        return identity;
    }

    private static DateOnly? ReadLocalDate(JsonElement root)
    {
        var timestamp = ReadString(root, "timestamp");
        if (string.IsNullOrWhiteSpace(timestamp) ||
            !DateTimeOffset.TryParse(
                timestamp,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal,
                out var parsed))
        {
            return null;
        }

        return DateOnly.FromDateTime(parsed.ToLocalTime().DateTime);
    }

    private static string HashPath(string path)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            normalized = path.ToUpperInvariant();
        }

        return HashText(normalized);
    }

    private static string HashText(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static TokenUsageCounters? ReadUsage(JsonElement info, string propertyName)
    {
        if (!info.TryGetProperty(propertyName, out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if ((!usage.TryGetProperty("input_tokens", out _) && !usage.TryGetProperty("output_tokens", out _)) ||
            !TryReadCounter(usage, "input_tokens", out var input) ||
            !TryReadCounter(usage, "cached_input_tokens", out var cached) ||
            !TryReadCounter(usage, "cache_write_input_tokens", out var writes) ||
            !TryReadCounter(usage, "output_tokens", out var output))
        {
            return null;
        }

        return new TokenUsageCounters(input, cached, writes, output);
    }

    private static bool TryReadCounter(JsonElement usage, string name, out long count)
    {
        count = 0;
        if (!usage.TryGetProperty(name, out var value)) return true;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number)) return false;
        count = Math.Max(0, number);
        return true;
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed class ProjectAccumulator(ProjectIdentity identity)
    {
        public ProjectIdentity Identity { get; } = identity;
        public List<DailyAccumulator> DailyUsage => _dailyUsage.Values.ToList();
        public long TotalTokens { get; private set; }
        public long UnpricedTokens { get; private set; }
        public decimal EstimatedUsd { get; private set; }
        private readonly Dictionary<DateOnly, DailyAccumulator> _dailyUsage = [];

        public void Add(ApiCostCalculation calculation, DateOnly? date)
        {
            TotalTokens += calculation.TotalTokens;
            UnpricedTokens += calculation.UnpricedTokens;
            EstimatedUsd += calculation.EstimatedUsd;
            if (date is { } localDate)
            {
                GetDaily(localDate).Add(calculation);
            }
        }

        public void Merge(LocalProjectContribution contribution)
        {
            TotalTokens += contribution.TotalTokens;
            UnpricedTokens += contribution.UnpricedTokens;
            EstimatedUsd += contribution.EstimatedUsd;
            foreach (var daily in contribution.DailyUsage)
            {
                GetDaily(daily.Date).Merge(daily);
            }
        }

        public LocalProjectContribution ToContribution() => new(
            Identity,
            TotalTokens,
            UnpricedTokens,
            EstimatedUsd,
            _dailyUsage.Values.OrderBy(item => item.Date).Select(item => item.ToEstimate()).ToList());

        private DailyAccumulator GetDaily(DateOnly date)
        {
            if (!_dailyUsage.TryGetValue(date, out var daily))
            {
                daily = new DailyAccumulator(date);
                _dailyUsage.Add(date, daily);
            }
            return daily;
        }
    }

    private sealed class UsageAggregate
    {
        public Dictionary<string, ProjectAccumulator> Projects { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<DailyAccumulator> DailyUsage => _dailyUsage.Values.ToList();
        public long TotalTokens { get; private set; }
        public long PricedTokens { get; private set; }
        public long UnpricedTokens { get; private set; }
        public decimal EstimatedUsd { get; private set; }
        public long UndatedTokens { get; private set; }
        public bool UsesProxyPricing { get; private set; }
        private readonly Dictionary<DateOnly, DailyAccumulator> _dailyUsage = [];

        public void Add(ProjectIdentity identity, ApiCostCalculation calculation, DateOnly? date)
        {
            if (!Projects.TryGetValue(identity.Key, out var project))
            {
                project = new ProjectAccumulator(identity);
                Projects.Add(identity.Key, project);
            }
            project.Add(calculation, date);
            TotalTokens += calculation.TotalTokens;
            PricedTokens += calculation.PricedTokens;
            UnpricedTokens += calculation.UnpricedTokens;
            EstimatedUsd += calculation.EstimatedUsd;
            UsesProxyPricing |= calculation.UsesProxyPricing;
            if (date is { } localDate)
            {
                GetDaily(localDate).Add(calculation);
            }
            else
            {
                UndatedTokens += calculation.TotalTokens;
            }
        }

        public void Merge(LocalSessionContribution contribution)
        {
            foreach (var projectContribution in contribution.Projects)
            {
                if (!Projects.TryGetValue(projectContribution.Identity.Key, out var project))
                {
                    project = new ProjectAccumulator(projectContribution.Identity);
                    Projects.Add(projectContribution.Identity.Key, project);
                }
                project.Merge(projectContribution);
            }
            TotalTokens += contribution.TotalTokens;
            PricedTokens += contribution.PricedTokens;
            UnpricedTokens += contribution.UnpricedTokens;
            EstimatedUsd += contribution.EstimatedUsd;
            UndatedTokens += contribution.UndatedTokens;
            UsesProxyPricing |= contribution.UsesProxyPricing;
            foreach (var daily in contribution.DailyUsage)
            {
                GetDaily(daily.Date).Merge(daily);
            }
        }

        public LocalSessionContribution ToContribution() => new(
            Projects.Values.Select(project => project.ToContribution()).ToList(),
            _dailyUsage.Values.OrderBy(item => item.Date).Select(item => item.ToEstimate()).ToList(),
            TotalTokens,
            PricedTokens,
            UnpricedTokens,
            EstimatedUsd,
            UndatedTokens,
            UsesProxyPricing);

        private DailyAccumulator GetDaily(DateOnly date)
        {
            if (!_dailyUsage.TryGetValue(date, out var daily))
            {
                daily = new DailyAccumulator(date);
                _dailyUsage.Add(date, daily);
            }
            return daily;
        }
    }

    private sealed class DailyAccumulator(DateOnly date)
    {
        public DateOnly Date { get; } = date;
        private long TotalTokens { get; set; }
        private long PricedTokens { get; set; }
        private long UnpricedTokens { get; set; }
        private decimal EstimatedUsd { get; set; }

        public void Add(ApiCostCalculation calculation)
        {
            TotalTokens += calculation.TotalTokens;
            PricedTokens += calculation.PricedTokens;
            UnpricedTokens += calculation.UnpricedTokens;
            EstimatedUsd += calculation.EstimatedUsd;
        }

        public void Merge(DailyUsageEstimate estimate)
        {
            TotalTokens += estimate.TotalTokens;
            PricedTokens += estimate.PricedTokens;
            UnpricedTokens += estimate.UnpricedTokens;
            EstimatedUsd += estimate.EstimatedUsd;
        }

        public DailyUsageEstimate ToEstimate() => new(Date, TotalTokens, PricedTokens, UnpricedTokens, EstimatedUsd);
    }

    internal sealed record ProjectIdentity(string Key, string Name, string ParentName);
}

internal sealed record LocalUsageAnalysisStats(
    int SessionFiles,
    int FilesRead,
    int FilesFromCache,
    int IndexEntries);

internal sealed record LocalProjectContribution(
    LocalUsageAnalyzer.ProjectIdentity Identity,
    long TotalTokens,
    long UnpricedTokens,
    decimal EstimatedUsd,
    List<DailyUsageEstimate> DailyUsage);

internal sealed record LocalSessionContribution(
    List<LocalProjectContribution> Projects,
    List<DailyUsageEstimate> DailyUsage,
    long TotalTokens,
    long PricedTokens,
    long UnpricedTokens,
    decimal EstimatedUsd,
    long UndatedTokens,
    bool UsesProxyPricing);

internal sealed record LocalUsageIndexEntry(
    string Key,
    long Length,
    DateTime LastWriteTimeUtc,
    LocalSessionContribution Contribution);

internal sealed record LocalUsageIndex
{
    public int Version { get; init; }
    public string? CalculationVersion { get; init; }
    public List<LocalUsageIndexEntry> Sessions { get; init; } = [];
}
