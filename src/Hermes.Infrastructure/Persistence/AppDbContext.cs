namespace Hermes.Infrastructure.Persistence;

using Hermes.Core.Entities;
using Microsoft.EntityFrameworkCore;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<AgentProfile> AgentProfiles => Set<AgentProfile>();
    public DbSet<AgentInsight> AgentInsights => Set<AgentInsight>();
    public DbSet<UserSettings> UserSettings => Set<UserSettings>();
    public DbSet<BillingPayment> BillingPayments => Set<BillingPayment>();
    public DbSet<JobPreferences> JobPreferences => Set<JobPreferences>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<AgentLog> AgentLogs => Set<AgentLog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AgentProfile>(entity =>
        {
            entity.HasKey(e => e.UserId);
            entity.Property(e => e.SoulContent).HasColumnType("TEXT");
            entity.Property(e => e.MemoryBlob).HasColumnType("BLOB");
            entity.Property(e => e.StateDb).HasColumnType("BLOB");
            entity.Property(e => e.CronSchedule).HasMaxLength(100);
            entity.Property(e => e.SearchParameters).HasMaxLength(2000);
            entity.Property(e => e.OpenRouterApiKey).HasMaxLength(500);
            entity.Property(e => e.OpenRouterModel).HasMaxLength(200);
            entity.Property(e => e.LastError).HasMaxLength(4000);
            entity.Property(e => e.LastTavilySearchUtc);
            entity.HasIndex(e => e.IsActive);
        });

        modelBuilder.Entity<AgentInsight>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Summary).HasColumnType("TEXT");
            entity.Property(e => e.DataJson).HasColumnType("TEXT");
            entity.Property(e => e.SearchQuery).HasMaxLength(2000);
            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => e.CapturedAt);
            entity.HasOne(e => e.Profile)
                  .WithMany(p => p.Insights)
                  .HasForeignKey(e => e.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserSettings>(entity =>
        {
            entity.HasKey(e => e.UserId);
            entity.Property(e => e.DisplayName).HasMaxLength(200);
            entity.Property(e => e.Email).HasMaxLength(300);
            entity.Property(e => e.Username).HasMaxLength(200);
            entity.Property(e => e.PasswordHash).HasMaxLength(500);
            entity.Property(e => e.GoogleId).HasMaxLength(200);
            entity.Property(e => e.GoogleProfileImageUrl).HasMaxLength(1000);
            entity.Property(e => e.FacebookId).HasMaxLength(200);
            entity.Property(e => e.FacebookProfileImageUrl).HasMaxLength(1000);
            entity.Property(e => e.StripeCustomerId).HasMaxLength(200);
            entity.Property(e => e.StripePaymentMethodId).HasMaxLength(200);
            entity.Property(e => e.BillingCurrency).HasMaxLength(10);
            entity.Property(e => e.BillingStatus).HasMaxLength(50);
            entity.Property(e => e.Role).HasMaxLength(50).HasDefaultValue("user");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("datetime('now')");
            entity.HasOne(e => e.AgentProfile)
                  .WithOne(p => p.UserSettings)
                  .HasForeignKey<AgentProfile>(p => p.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BillingPayment>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Currency).HasMaxLength(10);
            entity.Property(e => e.Status).HasMaxLength(50);
            entity.Property(e => e.StripePaymentIntentId).HasMaxLength(200);
            entity.Property(e => e.StripeInvoiceId).HasMaxLength(200);
            entity.Property(e => e.FailureReason).HasMaxLength(2000);

            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => e.ChargedAtUtc);
            entity.HasIndex(e => e.Status);

            entity.HasOne(e => e.User)
                  .WithMany(u => u.BillingPayments)
                  .HasForeignKey(e => e.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<JobPreferences>(entity =>
        {
            entity.HasKey(e => e.UserId);
            entity.Property(e => e.JobTitle).HasMaxLength(500);
            entity.Property(e => e.WorkspaceType).HasMaxLength(50);
            entity.Property(e => e.Countries).HasMaxLength(2000);
            entity.Property(e => e.JobTypes).HasMaxLength(500);
            entity.Property(e => e.SearchMethods).HasMaxLength(500);
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("datetime('now')");
            entity.HasOne(e => e.UserSettings)
                                  .WithMany()
                                  .HasForeignKey(e => e.UserId)
                                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Job>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Status).HasMaxLength(50);
            entity.Property(e => e.Title).HasMaxLength(500);
            entity.Property(e => e.Company).HasMaxLength(300);
            entity.Property(e => e.Location).HasMaxLength(300);
            entity.Property(e => e.WorkspaceType).HasMaxLength(50);
            entity.Property(e => e.Url).HasMaxLength(2000);
            entity.Property(e => e.Notes).HasMaxLength(4000);
            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => e.Status);
                });

        modelBuilder.Entity<AgentLog>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Message).HasColumnType("TEXT");
            entity.Property(e => e.Level).HasMaxLength(50);
            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => e.Timestamp);
            entity.HasOne(e => e.Profile)
                  .WithMany()
                  .HasForeignKey(e => e.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
