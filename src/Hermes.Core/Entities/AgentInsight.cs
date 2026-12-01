namespace Hermes.Core.Entities;

public class AgentInsight
{
    public int Id { get; set; }
    public Guid UserId { get; set; }
    public DateTime CapturedAt { get; set; } = DateTime.UtcNow;
    public string Summary { get; set; } = string.Empty;
    public string DataJson { get; set; } = string.Empty;
    public string? SearchQuery { get; set; }
    public bool IsRead { get; set; }

    public AgentProfile? Profile { get; set; }
}
