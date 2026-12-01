namespace Hermes.Core.Entities;

/// <summary>
/// Stores real-time terminal output from the agent's web search process.
/// The Dashboard polls this to show a live terminal panel.
/// </summary>
public class AgentLog
{
    public int Id { get; set; }
    public Guid UserId { get; set; }
    public string Message { get; set; } = string.Empty;
    public string Level { get; set; } = "info"; // info, action, result, error
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    // Navigation
    public AgentProfile? Profile { get; set; }
}