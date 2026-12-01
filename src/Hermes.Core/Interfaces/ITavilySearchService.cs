namespace Hermes.Core.Interfaces;

/// <summary>
/// Result item from Tavily API.
/// </summary>
public class TavilyResultItem
{
    public string? Title { get; set; }
    public string? Url { get; set; }
    public string? Content { get; set; }
    public double Score { get; set; }
}

/// <summary>
/// The full response from Tavily.
/// </summary>
public class TavilyResponse
{
    public string? Answer { get; set; }
    public string? Query { get; set; }
    public List<TavilyResultItem> Results { get; set; } = new();
    public double ResponseTime { get; set; }
}

/// <summary>
/// Builds a job-search query from user preferences and calls the Tavily API.
/// Returns structured results that can be parsed into Job entities.
/// </summary>
public interface ITavilySearchService
{
    /// <summary>
    /// Searches for jobs based on the user's JobPreferences.
    /// </summary>
    Task<TavilyResponse> SearchJobsAsync(
        string preferredJobTitle,
        string countries,
        string workspaceType,
        string jobTypes,
        string searchMethods,
        CancellationToken ct = default);
}