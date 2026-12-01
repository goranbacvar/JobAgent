namespace Hermes.Core.Entities;

/// <summary>
/// Represents a single job found/processed by the agent for a user.
/// </summary>
public class Job
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    /// <summary>
    /// One of: found, applied, interview, offer
    /// </summary>
    public string Status { get; set; } = "found";

    public string Title { get; set; } = string.Empty;
    public string Company { get; set; } = string.Empty;
    public string? Location { get; set; }
    /// <summary>
    /// One of: "remote", "onsite", "hybrid", or null if unknown.
    /// </summary>
    public string? WorkspaceType { get; set; }
    public string? Url { get; set; }

    public string? Notes { get; set; }

    public DateTime FoundAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // Navigation
    public UserSettings? User { get; set; }
}