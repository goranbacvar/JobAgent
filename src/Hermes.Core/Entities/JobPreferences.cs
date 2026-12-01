namespace Hermes.Core.Entities;

/// <summary>
/// Stores the user's job search preferences for the AI agent.
/// </summary>
public class JobPreferences
{
    public Guid UserId { get; set; }

    public string JobTitle { get; set; } = string.Empty;

    /// <summary>
    /// One of: "onsite", "remote", "hybrid"
    /// </summary>
    public string WorkspaceType { get; set; } = "remote";

    /// <summary>
    /// Comma-separated list of country codes (e.g., "US,GB,DE")
    /// </summary>
    public string Countries { get; set; } = string.Empty;

    /// <summary>
    /// Comma-separated list: "full_time","part_time","contractor","internship"
    /// </summary>
    public string JobTypes { get; set; } = string.Empty;

    /// <summary>
    /// Comma-separated list: "keywords","favorites","applied"
    /// </summary>
    public string SearchMethods { get; set; } = "keywords";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // Navigation property
    public UserSettings? UserSettings { get; set; }
}