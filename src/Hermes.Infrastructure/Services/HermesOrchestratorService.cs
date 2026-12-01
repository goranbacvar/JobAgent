namespace Hermes.Infrastructure.Services;

using Hermes.Core.Constants;
using Hermes.Core.Entities;
using Hermes.Core.Interfaces;
using Hermes.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;

public class HermesOrchestratorService : IAgentOrchestrator
{
    private readonly AppDbContext _dbContext;
    private readonly FileSystemManager _fileSystem;
    private readonly ProcessRunner _processRunner;
    private readonly OpenRouterClient _openRouter;
    private readonly ITavilySearchService _tavilySearch;
    private readonly IAlertService _alertService;
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly ILogger<HermesOrchestratorService> _logger;

    public HermesOrchestratorService(
        AppDbContext dbContext,
        FileSystemManager fileSystem,
                ProcessRunner processRunner,
        OpenRouterClient openRouter,
        ITavilySearchService tavilySearch,
        IAlertService alertService,
        IConfiguration configuration,
        IHostEnvironment hostEnvironment,
        ILogger<HermesOrchestratorService> logger)
    {
        _dbContext = dbContext;
        _fileSystem = fileSystem;
        _processRunner = processRunner;
        _openRouter = openRouter;
                _tavilySearch = tavilySearch;
                _alertService = alertService;
                _configuration = configuration;
        _hostEnvironment = hostEnvironment;
        _logger = logger;
    }

    public async Task<Guid> RegisterAgentAsync(AgentProfile profile, CancellationToken ct = default)
        {
            var existing = await _dbContext.AgentProfiles
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.UserId == profile.UserId, ct);

            if (existing is not null)
            {
                profile.CreatedAt = existing.CreatedAt;
                profile.UpdatedAt = DateTime.UtcNow;
                _dbContext.AgentProfiles.Update(profile);
            }
            else
            {
                profile.CreatedAt = DateTime.UtcNow;
                profile.UpdatedAt = DateTime.UtcNow;
                _dbContext.AgentProfiles.Add(profile);
            }

            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Agent registered/updated for user {UserId}", profile.UserId);
            return profile.UserId;
        }

    public async Task HydrateWorkspaceAsync(Guid userId, CancellationToken ct = default)
    {
        var profile = await _dbContext.AgentProfiles
            .FirstOrDefaultAsync(p => p.UserId == userId, ct)
            ?? throw new InvalidOperationException($"Agent profile not found: {userId}");

        if (!profile.IsActive)
            throw new InvalidOperationException($"Agent {userId} is deactivated.");

        await _fileSystem.PrepareWorkspaceAsync(profile, ct);

        // Ensure hermes CLI profile directory exists (may be missing for migrated/legacy profiles)
        var profileName = userId.ToString().Replace("-", "");
        var profileDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".hermes", "profiles", profileName);
        Directory.CreateDirectory(profileDir);
        _logger.LogDebug("Ensured Hermes profile directory exists at {ProfileDir}", profileDir);
        var projectHermesPath = HermesPaths.GetProjectHermesPath();

        var projectConfigPath = Path.Combine(projectHermesPath, "config.yaml");
        var profileConfigPath = Path.Combine(profileDir, "config.yaml");
        if (File.Exists(projectConfigPath))
        {
            await CopyFileAsync(projectConfigPath, profileConfigPath, ct);
            _logger.LogDebug("Copied config.yaml to Hermes profile {ProfileName}", profileName);
        }

        var projectSoulPath = Path.Combine(projectHermesPath, "SOUL.md");
        var profileSoulPath = Path.Combine(profileDir, "SOUL.md");
        if (File.Exists(projectSoulPath))
        {
            await CopyFileAsync(projectSoulPath, profileSoulPath, ct);
            _logger.LogDebug("Copied SOUL.md to Hermes profile {ProfileName}", profileName);
        }

        // Ensure the profile's .env has the API key
        var profileEnvPath = Path.Combine(profileDir, ".env");
        var orchestratorEnvPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".hermes", "profiles", "orchestrator", ".env");

        var apiKey = await ResolveOpenRouterApiKeyAsync(profile.OpenRouterApiKey, orchestratorEnvPath, ct);

        if (!string.IsNullOrEmpty(apiKey))
        {
            var envContent = $"OPENROUTER_API_KEY={apiKey}\n";
            await File.WriteAllTextAsync(profileEnvPath, envContent, ct);
            _logger.LogDebug("Written API key to profile .env for {ProfileName}", profileName);
        }
        else
        {
            _logger.LogWarning("No OpenRouter API key found for profile {ProfileName}", profileName);
        }

        _logger.LogInformation("Workspace hydrated for user {UserId}", userId);
    }

    public async Task<AgentInsight> ExecuteSearchTaskAsync(Guid userId, CancellationToken ct = default)
        {
            var profile = await _dbContext.AgentProfiles
                .FirstOrDefaultAsync(p => p.UserId == userId, ct)
                ?? throw new InvalidOperationException($"Agent profile not found: {userId}");

            await WriteAgentLogAsync(userId, "info", "🤖 Starting job search...", ct);

            // Load JobPreferences
            var jobPrefs = await _dbContext.JobPreferences
                .FirstOrDefaultAsync(j => j.UserId == userId, ct);

            // Check if Tavily API key is configured
            var tavilyApiKey = ResolveTavilyApiKey();
            var isTavilyConfigured = !string.IsNullOrWhiteSpace(tavilyApiKey)
                                    && jobPrefs is not null
                                    && !string.IsNullOrWhiteSpace(jobPrefs.JobTitle);

            // Enforce daily limit: only allow Tavily once per 24 hours per profile.
            // This is reset when the user saves their search preferences.
            var canUseTavily = isTavilyConfigured
                              && (profile.LastTavilySearchUtc is null
                                  || DateTime.UtcNow - profile.LastTavilySearchUtc.Value >= TimeSpan.FromHours(24));

            string rawData;
            bool usedTavily = false;

            // Learn from previously Applied jobs to refine search
            var appliedJobs = await _dbContext.Jobs
                .Where(j => j.UserId == userId && j.Status == "applied")
                .ToListAsync(ct);

            var searchTitle = jobPrefs?.JobTitle ?? "";
            if (appliedJobs.Count > 0)
            {
                searchTitle = BuildSmartSearchTitle(searchTitle, appliedJobs);
                await WriteAgentLogAsync(userId, "info",
                    $"🧠 Learning from {appliedJobs.Count} previously applied jobs — focusing on similar companies and roles...", ct);
            }

            if (canUseTavily)
            {
                await WriteAgentLogAsync(userId, "action", "🔍 Searching via Job Service...", ct);

                var tavilyResult = await _tavilySearch.SearchJobsAsync(
                    searchTitle,
                    jobPrefs!.Countries,
                    jobPrefs.WorkspaceType,
                    jobPrefs.JobTypes,
                    jobPrefs.SearchMethods,
                    ct);

                // Log the actual query sent to the search service
                if (!string.IsNullOrWhiteSpace(tavilyResult.Query))
                {
                    await WriteAgentLogAsync(userId, "info", $"📝 Query: {tavilyResult.Query}", ct);
                }

                if (tavilyResult.Results.Count > 0)
                {
                    rawData = BuildJobsJsonFromTavily(tavilyResult);
                    usedTavily = true;

                    // Record this Tavily search so daily limit applies to future searches
                    profile.LastTavilySearchUtc = DateTime.UtcNow;
                    profile.UpdatedAt = DateTime.UtcNow;
                    await _dbContext.SaveChangesAsync(ct);

                    await WriteAgentLogAsync(userId, "result",
                        $"📄 Found {tavilyResult.Results.Count} raw results from job boards, parsing jobs...", ct);
                }
                else
                {
                    await WriteAgentLogAsync(userId, "result", "⚠️ Job Service returned no results, falling back to Hermes CLI...", ct);
                    rawData = await ExecuteHermesCliSearchAsync(userId, profile, ct);
                }
            }
            else
            {
                if (isTavilyConfigured && profile.LastTavilySearchUtc is not null)
                {
                    var nextTavilyAt = profile.LastTavilySearchUtc.Value.AddHours(24);
                    await _alertService.SendAlertAsync(
                        "Tavily daily limit hit",
                        $"User {userId} reached Tavily daily search limit.\n" +
                        $"Last Tavily search: {profile.LastTavilySearchUtc.Value:u}\n" +
                        $"Next refresh available: {nextTavilyAt:u}\n" +
                        $"Falling back to Hermes CLI search.",
                        ct);
                }

                await WriteAgentLogAsync(userId, "action", "📂 Workspace prepared, loading agent profile", ct);
                rawData = await ExecuteHermesCliSearchAsync(userId, profile, ct);
            }

            // Parse results into Job records for the Kanban board
            await WriteAgentLogAsync(userId, "result", "📄 Processing search results...", ct);
            int addedCount = 0;
            try
            {
                addedCount = await ParseResultsIntoJobsAsync(userId, rawData, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse search results into jobs for user {UserId}", userId);
            }

            await WriteAgentLogAsync(userId, "result",
                addedCount > 0
                    ? $"✅ Found {addedCount} job listings"
                    : "⚠️ No new jobs found in this search.", ct);

            // Summarize via OpenRouter
            string summary;
            try
            {
                var orchestratorEnvPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".hermes", "profiles", "orchestrator", ".env");
                var apiKey = await ResolveOpenRouterApiKeyAsync(profile.OpenRouterApiKey, orchestratorEnvPath, ct);

                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    throw new InvalidOperationException(
                        "Provider resolver returned an empty API key. Set OPENROUTER_API_KEY or run: hermes setup");
                }

                summary = await _openRouter.SummarizeResultsAsync(
                    rawData, apiKey, profile.OpenRouterModel, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "OpenRouter summarization failed, using raw excerpt");
                summary = rawData.Length > 500 ? rawData[..500] + "..." : rawData;
            }

            await WriteAgentLogAsync(userId, "result", "🧠 Summarizing results via AI...", ct);

            // Create insight
            var insight = new AgentInsight
            {
                UserId = userId,
                CapturedAt = DateTime.UtcNow,
                Summary = summary,
                DataJson = rawData,
                SearchQuery = profile.SearchParameters
            };

            _dbContext.AgentInsights.Add(insight);

            // Only dehydrate if we used the Hermes CLI path (Tavily doesn't create a workspace)
            if (!usedTavily)
            {
                await DehydrateWorkspaceAsync(userId, ct);
            }
            else
            {
                // Ensure no stale workspace remains
                try { _fileSystem.CleanupWorkspace(userId); } catch { /* best effort */ }
            }

            profile.LastError = null;
            profile.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync(ct);

            await WriteAgentLogAsync(userId, "result", $"✅ Search complete! Created insight #{insight.Id}", ct);

            _logger.LogInformation("Search task completed for user {UserId}, insight #{InsightId}", userId, insight.Id);
            return insight;
        }

        /// <summary>
        /// Executes a job search via the Hermes CLI (original fallback method).
        /// Hydrates the workspace, runs the CLI, reads results, and returns raw JSON.
        /// </summary>
        private async Task<string> ExecuteHermesCliSearchAsync(Guid userId, AgentProfile profile, CancellationToken ct)
        {
            await HydrateWorkspaceAsync(userId, ct);

            var workspacePath = HermesPaths.GetWorkspacePath(userId);
            var profileName = userId.ToString().Replace("-", "");
            var taskArgs = $"-p \"{profileName}\" chat -q \"Search for: {profile.SearchParameters}. Save results to {HermesPaths.ResultsFileName}\" --yolo -Q";

            var result = await _processRunner.RunHermesCommandAsync(
                workspacePath, taskArgs, timeoutSeconds: 300, ct);

            // Hermes CLI exits with code 1 even on success in quiet mode (-Q).
            if (result.ExitCode != 0 && string.IsNullOrWhiteSpace(result.StdOut))
            {
                profile.LastError = $"Hermes CLI exited with code {result.ExitCode}: {result.StdErr[..Math.Min(result.StdErr.Length, 1000)]}";
                await _dbContext.SaveChangesAsync(ct);
                throw new InvalidOperationException($"Hermes task failed: {result.StdErr}");
            }

            var resultsJson = await _fileSystem.ReadResultsJsonAsync(userId, ct);
            return resultsJson ?? "{}";
        }

        /// <summary>
        /// Converts Tavily search results into JSON format for parsing into Job entities.
        /// Output shape: { "jobs": [{ "title": ..., "company": ..., "url": ..., "description": ..., "notes": ... }] }
        /// </summary>
        private static string BuildJobsJsonFromTavily(TavilyResponse response)
        {
            var jobs = new List<object>();

            foreach (var item in response.Results.Where(r => !string.IsNullOrWhiteSpace(r.Title)))
            {
                // Skip results with non-Latin characters (Chinese, Arabic, Japanese, Korean, etc.)
                if (ContainsNonLatinScript(item.Title!))
                    continue;

                var company = ExtractCompanyFromUrl(item.Url) ?? "";
                var description = item.Content ?? "";
                var titleAndContent = (item.Title + " " + description).ToLowerInvariant();
                var workspaceType = InferWorkspaceType(titleAndContent);

                jobs.Add(new
                {
                    title = item.Title!,
                    company,
                    url = item.Url ?? "",
                    location = (string?)null,
                    workspace_type = workspaceType,
                    description,
                    snippet = description.Length > 200 ? description[..200] + "..." : description,
                    notes = $"Relevance score: {item.Score:F2}"
                });
            }

            return System.Text.Json.JsonSerializer.Serialize(new { jobs });
        }

        /// <summary>
        /// Checks if a string contains characters outside the Latin script range,
        /// such as Chinese, Arabic, Japanese, Korean, Thai, etc.
        /// </summary>
        private static bool ContainsNonLatinScript(string text)
        {
            foreach (char c in text)
            {
                // Check for CJK Unified Ideographs (Chinese, Japanese, Korean)
                if (c >= 0x4E00 && c <= 0x9FFF) return true;
                // CJK Unified Ideographs Extension A
                if (c >= 0x3400 && c <= 0x4DBF) return true;
                // CJK Compatibility Ideographs
                if (c >= 0xF900 && c <= 0xFAFF) return true;
                // Arabic (0x0600 - 0x06FF)
                if (c >= 0x0600 && c <= 0x06FF) return true;
                // Arabic Supplement (0x0750 - 0x077F)
                if (c >= 0x0750 && c <= 0x077F) return true;
                // Arabic Extended-A (0x08A0 - 0x08FF)
                if (c >= 0x08A0 && c <= 0x08FF) return true;
                // Hebrew (0x0590 - 0x05FF)
                if (c >= 0x0590 && c <= 0x05FF) return true;
                // Thai (0x0E00 - 0x0E7F)
                if (c >= 0x0E00 && c <= 0x0E7F) return true;
                // Devanagari (Hindi, 0x0900 - 0x097F)
                if (c >= 0x0900 && c <= 0x097F) return true;
                // Cyrillic (Russian, etc. — some job sites use this)
                if (c >= 0x0400 && c <= 0x04FF) return true;
                // Hiragana (Japanese)
                if (c >= 0x3040 && c <= 0x309F) return true;
                // Katakana (Japanese)
                if (c >= 0x30A0 && c <= 0x30FF) return true;
                // Hangul (Korean)
                if (c >= 0xAC00 && c <= 0xD7AF) return true;
            }
            return false;
        }

        /// <summary>
        /// Builds an enhanced search title by learning from previously Applied jobs.
        /// Extracts company names and keywords from applied jobs and appends them
        /// as targeted search terms so the agent gets smarter on every search.
        /// </summary>
        private static string BuildSmartSearchTitle(string baseTitle, List<Job> appliedJobs)
        {
            if (string.IsNullOrWhiteSpace(baseTitle))
                return baseTitle;

            // Extract unique company names (most important signal)
            var companies = appliedJobs
                .Where(j => !string.IsNullOrWhiteSpace(j.Company))
                .Select(j => j.Company.Trim())
                .Where(c => c.Length > 1)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(5)
                .ToList();

            // Extract unique keywords from job titles (remove base title words)
            var baseWords = baseTitle.ToLowerInvariant()
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(w => w.Trim('.', ',', '#', '+'))
                .Where(w => w.Length > 2)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var titleKeywords = appliedJobs
                .Where(j => !string.IsNullOrWhiteSpace(j.Title))
                .SelectMany(j => j.Title.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Select(w => w.Trim('.', ',', '#', '+', '(', ')', '-'))
                .Where(w => w.Length > 2)
                .Where(w => !baseWords.Contains(w))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(5)
                .ToList();

            if (companies.Count == 0 && titleKeywords.Count == 0)
                return baseTitle;

            var parts = new List<string> { baseTitle };

            if (companies.Count > 0)
            {
                // Add companies as optional matches: "Google" OR "Microsoft" OR ...
                parts.Add($"({string.Join(" OR ", companies.Select(c => $"\"{c}\""))})");
            }

            if (titleKeywords.Count > 0)
            {
                // Add extra keywords
                parts.Add(string.Join(" ", titleKeywords));
            }

            return string.Join(" ", parts);
        }

        /// <summary>
        /// Infers workspace type (remote/onsite/hybrid) from job title and description text.
        /// </summary>
        private static string? InferWorkspaceType(string text)
        {
            // Check for explicit "hybrid" mentions first (most specific)
            if (text.Contains("hybrid"))
                return "hybrid";
            // Then check for remote
            if (text.Contains("remote") || text.Contains("work from home") || text.Contains("wfh") || text.Contains("telecommute"))
                return "remote";
            return null; // unknown — no badge shown
        }

        /// <summary>
        /// Attempts to extract a company name from a URL's hostname.
        /// Example: "https://www.linkedin.com/jobs/view/..." => "LinkedIn"
        /// </summary>
        private static string? ExtractCompanyFromUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return null;

            try
            {
                var uri = new Uri(url);
                var host = uri.Host.Replace("www.", "").Replace("ww2.", "").Replace("jobs.", "");
                var parts = host.Split('.');
                if (parts.Length >= 2)
                {
                    var name = parts[^2];
                    // Capitalize first letter
                    return char.ToUpper(name[0]) + name[1..];
                }
                return parts[0];
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Resolves the Tavily API key from environment variable or configuration.
        /// </summary>
        private string ResolveTavilyApiKey()
        {
            var envKey = Environment.GetEnvironmentVariable("TAVILY_API_KEY");
            if (!string.IsNullOrWhiteSpace(envKey))
                return envKey.Trim();

            var configKey = _configuration["Tavily:ApiKey"];
            if (!string.IsNullOrWhiteSpace(configKey))
                return configKey.Trim();

            return string.Empty;
        }

    public async Task DehydrateWorkspaceAsync(Guid userId, CancellationToken ct = default)
    {
        var profile = await _dbContext.AgentProfiles
            .FirstOrDefaultAsync(p => p.UserId == userId, ct);

        if (profile is null) return;

        // Package updated memory files
        profile.MemoryBlob = await _fileSystem.PackageMemoryArchiveAsync(userId, ct);

        // Read updated state.db
        profile.StateDb = await _fileSystem.ReadStateDbAsync(userId, ct);

        profile.UpdatedAt = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync(ct);

        // Clean up workspace
        _fileSystem.CleanupWorkspace(userId);

        _logger.LogInformation("Workspace dehydrated for user {UserId}", userId);
    }

    public async Task<string> ProxyChatAsync(Guid userId, string message, CancellationToken ct = default)
    {
        var profile = await _dbContext.AgentProfiles
            .FirstOrDefaultAsync(p => p.UserId == userId, ct)
            ?? throw new InvalidOperationException($"Agent profile not found: {userId}");

        // Hydrate, chat, dehydrate
        await HydrateWorkspaceAsync(userId, ct);

        try
        {
            var workspacePath = HermesPaths.GetWorkspacePath(userId);
            var profileName = userId.ToString().Replace("-", "");
            var chatArgs = $"-p \"{profileName}\" chat -q \"{message.Replace("\"", "\\\"")}\" --yolo -Q";

            var result = await _processRunner.RunHermesCommandAsync(
                workspacePath, chatArgs, timeoutSeconds: 120, ct);

            await DehydrateWorkspaceAsync(userId, ct);

            // Hermes CLI exits with code 1 even on success in quiet mode (-Q).
            // Parse the response: extract text between the box-drawing lines.
            var response = ParseHermesResponse(result.StdOut);
            return response ?? $"Error: {result.StdErr.Trim()}";
        }
        catch
        {
            try { _fileSystem.CleanupWorkspace(userId); }
            catch { /* best effort */ }
            throw;
        }
    }

    public async Task StopAgentAsync(Guid userId, CancellationToken ct = default)
    {
        var profile = await _dbContext.AgentProfiles
            .FirstOrDefaultAsync(p => p.UserId == userId, ct);

        if (profile is not null)
        {
            profile.IsActive = false;
            profile.CurrentPort = null;
            profile.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync(ct);
        }

        _fileSystem.CleanupWorkspace(userId);
        _logger.LogInformation("Agent stopped for user {UserId}", userId);
    }

    public async Task CleanupStaleWorkspacesAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        await _fileSystem.CleanupStaleWorkspacesAsync(maxAge, ct);
    }

        private async Task WriteAgentLogAsync(Guid userId, string level, string message, CancellationToken ct)
    {
        try
        {
            _dbContext.AgentLogs.Add(new AgentLog
            {
                UserId = userId,
                Message = message,
                Level = level,
                Timestamp = DateTime.UtcNow
            });
            await _dbContext.SaveChangesAsync(ct);
        }
        catch
        {
            // Best-effort logging
        }
    }

    /// <summary>
    /// Parses the Hermes CLI response to extract just the agent's reply text,
    /// stripping the session_id trailer line.
    /// In -Q (quiet) mode, output is: response text, blank line, session_id line.
    /// </summary>
    private static string? ParseHermesResponse(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var responseLines = new List<string>();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();

            // Skip the session_id line
            if (trimmed.StartsWith("session_id:"))
                continue;

            responseLines.Add(trimmed);
        }

        return responseLines.Count > 0 ? string.Join("\n", responseLines).Trim() : null;
    }

    /// <summary>
    /// Parses the agent's results.json into Job records for the Kanban board.
    /// Expects JSON with a "jobs" array, or an array of job objects directly.
    /// Each job object can have: title, company, location, url, notes
    /// </summary>
    private async Task<int> ParseResultsIntoJobsAsync(Guid userId, string rawJson, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawJson) || rawJson == "{}")
            return 0;

        var addedCount = 0;

        try
        {
            // Try to parse as { "jobs": [...] }
            List<JsonElement>? jobElements = null;

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                // Direct array of jobs
                jobElements = root.EnumerateArray().ToList();
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                // Try "jobs" or "results" property
                if (root.TryGetProperty("jobs", out var jobsProp) && jobsProp.ValueKind == JsonValueKind.Array)
                    jobElements = jobsProp.EnumerateArray().ToList();
                else if (root.TryGetProperty("results", out var resultsProp) && resultsProp.ValueKind == JsonValueKind.Array)
                    jobElements = resultsProp.EnumerateArray().ToList();
                else if (root.TryGetProperty("items", out var itemsProp) && itemsProp.ValueKind == JsonValueKind.Array)
                    jobElements = itemsProp.EnumerateArray().ToList();
                else if (root.TryGetProperty("listings", out var listingsProp) && listingsProp.ValueKind == JsonValueKind.Array)
                    jobElements = listingsProp.EnumerateArray().ToList();
            }

            if (jobElements is null || jobElements.Count == 0)
                return 0;

            // Get existing URLs to avoid duplicates
            var existingUrls = await _dbContext.Jobs
                .Where(j => j.UserId == userId && j.Url != null)
                .Select(j => j.Url)
                .ToListAsync(ct);
            var existingUrlSet = new HashSet<string>(existingUrls.Where(u => !string.IsNullOrEmpty(u))!, StringComparer.OrdinalIgnoreCase);

            foreach (var el in jobElements)
            {
                string title = GetStringProp(el, "title") ?? GetStringProp(el, "name") ?? GetStringProp(el, "job_title") ?? "";
                string company = GetStringProp(el, "company") ?? GetStringProp(el, "employer") ?? GetStringProp(el, "organization") ?? "";
                string? url = GetStringProp(el, "url") ?? GetStringProp(el, "link") ?? GetStringProp(el, "apply_url");

                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(company))
                    continue;

                // Skip duplicates
                if (!string.IsNullOrWhiteSpace(url) && existingUrlSet.Contains(url))
                    continue;

                var job = new Job
                {
                    UserId = userId,
                    Status = "found",
                    Title = title.Trim(),
                    Company = company.Trim(),
                    Location = GetStringProp(el, "location") ?? GetStringProp(el, "city"),
                    WorkspaceType = GetStringProp(el, "workspace_type") ?? GetStringProp(el, "workplace_type"),
                    Url = url,
                    Notes = GetStringProp(el, "notes") ?? GetStringProp(el, "description") ?? GetStringProp(el, "snippet"),
                    FoundAt = DateTime.UtcNow
                };

                _dbContext.Jobs.Add(job);
                if (!string.IsNullOrWhiteSpace(url))
                    existingUrlSet.Add(url);

                addedCount++;
            }

            if (addedCount > 0)
            {
                await _dbContext.SaveChangesAsync(ct);
                _logger.LogInformation("Added {Count} new jobs from search results for user {UserId}", addedCount, userId);
            }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse results JSON for user {UserId}", userId);
            return 0;
        }

        return addedCount;
    }

    private static string? GetStringProp(JsonElement el, string propName)
    {
        if (el.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        return null;
    }

    private static async Task CopyFileAsync(string sourcePath, string destPath, CancellationToken ct)
    {
        await using var sourceStream = File.OpenRead(sourcePath);
        await using var destStream = File.Create(destPath);
        await sourceStream.CopyToAsync(destStream, ct);
    }

    private async Task<string> ResolveOpenRouterApiKeyAsync(
        string? profileApiKey,
        string orchestratorEnvPath,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(profileApiKey))
        {
            return profileApiKey.Trim();
        }

        var envApiKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
        if (!string.IsNullOrWhiteSpace(envApiKey))
        {
            return envApiKey.Trim();
        }

        var configuredApiKey = _configuration["OpenRouter:ApiKey"];
        if (!string.IsNullOrWhiteSpace(configuredApiKey))
        {
            return configuredApiKey.Trim();
        }

        var appsettingsJsonPath = Path.Combine(_hostEnvironment.ContentRootPath, "appsettings.json");
        if (File.Exists(appsettingsJsonPath))
        {
            try
            {
                var appsettingsContent = await File.ReadAllTextAsync(appsettingsJsonPath, ct);
                using var doc = JsonDocument.Parse(appsettingsContent);
                if (doc.RootElement.TryGetProperty("OpenRouter", out var openRouterSection)
                    && openRouterSection.TryGetProperty("ApiKey", out var apiKeyElement))
                {
                    var appsettingsApiKey = apiKeyElement.GetString();
                    if (!string.IsNullOrWhiteSpace(appsettingsApiKey))
                    {
                        return appsettingsApiKey.Trim();
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse appsettings.json for OpenRouter API key fallback");
            }
        }

        if (File.Exists(orchestratorEnvPath))
        {
            var orchestratorEnv = await File.ReadAllTextAsync(orchestratorEnvPath, ct);
            foreach (var line in orchestratorEnv.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("OPENROUTER_API_KEY="))
                {
                    var key = trimmed["OPENROUTER_API_KEY=".Length..].Trim();
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        return key;
                    }
                }
            }
        }

        return string.Empty;
    }
}
