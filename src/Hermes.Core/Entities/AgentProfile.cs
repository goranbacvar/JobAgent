namespace Hermes.Core.Entities;

public class AgentProfile
{
    public Guid UserId { get; set; }
    public string SoulContent { get; set; } = string.Empty;
    public byte[]? MemoryBlob { get; set; }
    public byte[]? StateDb { get; set; }
    public string CronSchedule { get; set; } = "0 */4 * * *";
    public string SearchParameters { get; set; } = string.Empty;
    public string OpenRouterApiKey { get; set; } = string.Empty;
    public string? OpenRouterModel { get; set; } = "openai/gpt-4o";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int? CurrentPort { get; set; }
    public string? LastError { get; set; }
    public DateTime? LastTavilySearchUtc { get; set; }

    public ICollection<AgentInsight> Insights { get; set; } = new List<AgentInsight>();

    // Navigation property
    public UserSettings? UserSettings { get; set; }
}
