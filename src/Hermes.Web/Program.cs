using Hermes.Infrastructure;
using Hermes.Core.Interfaces;
using Hermes.Web.Hubs;
using Hermes.Web.Services;
using Hermes.Infrastructure.Persistence;
using Hangfire;
using Hangfire.Storage.SQLite;
using Microsoft.AspNetCore.Authentication.Facebook;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Add services
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Authentication is optional. Only configure Google authentication when both client ID and secret are provided.
var googleClientId = builder.Configuration["Authentication:Google:ClientId"];
var googleClientSecret = builder.Configuration["Authentication:Google:ClientSecret"];
var facebookAppId = builder.Configuration["Authentication:Facebook:AppId"]
    ?? builder.Configuration["Authentication:Facebook:ClientId"];
var facebookAppSecret = builder.Configuration["Authentication:Facebook:AppSecret"]
    ?? builder.Configuration["Authentication:Facebook:ClientSecret"];

// Always use a safe local default scheme to avoid automatic challenges to external providers.
var authBuilder = builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = "NoOp";
    options.DefaultAuthenticateScheme = "NoOp";
    options.DefaultChallengeScheme = "NoOp";
})
.AddCookie("NoOp", options => { });

if (!string.IsNullOrEmpty(googleClientId) && !string.IsNullOrEmpty(googleClientSecret))
{
    // Register Google explicitly for the /api/auth/google-login endpoint.
    authBuilder.AddGoogle(GoogleDefaults.AuthenticationScheme, options =>
    {
        options.ClientId = googleClientId;
        options.ClientSecret = googleClientSecret;
        options.SignInScheme = "NoOp";
        // Keep the external callback path separate from our controller endpoint.
        // Google returns to this path first; then middleware redirects to our controller RedirectUri.
        options.CallbackPath = "/signin-google";
        options.SaveTokens = true;
        options.Events.OnRemoteFailure = context =>
        {
            context.Response.Redirect("/profile-creation?error=google_auth_failed");
            context.HandleResponse();
            return Task.CompletedTask;
        };
    });
}

if (!string.IsNullOrEmpty(facebookAppId) && !string.IsNullOrEmpty(facebookAppSecret))
{
    authBuilder.AddFacebook(FacebookDefaults.AuthenticationScheme, options =>
    {
        options.AppId = facebookAppId;
        options.AppSecret = facebookAppSecret;
        options.SignInScheme = "NoOp";
        options.CallbackPath = "/signin-facebook";
        options.UsePkce = false;
        options.SaveTokens = true;
        options.Fields.Add("name");
        options.Fields.Add("picture");
        options.Events.OnRemoteFailure = context =>
        {
            context.Response.Redirect("/profile-creation?error=facebook_auth_failed");
            context.HandleResponse();
            return Task.CompletedTask;
        };
    });
}

builder.Services.AddControllers();
builder.Services.AddSignalR();
builder.Services.AddResponseCompression(opts =>
{
    opts.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
        new[] { "application/octet-stream" });
});

// Infrastructure
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

builder.Services.AddHermesInfrastructure(connectionString);

// Hangfire
builder.Services.AddHangfire(config => config
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSQLiteStorage());

builder.Services.AddHangfireServer(options =>
{
    options.WorkerCount = 20; // Max 20 concurrent agent executions
    options.Queues = new[] { "default", "agent-tasks" };
});

// Notification service
builder.Services.AddScoped<IAgentNotificationService, SignalRNotificationService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<UserAccessService>();

// Default HttpClient for Blazor components
builder.Services.AddHttpClient("api", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["ApiBaseAddress"] ?? "https://localhost:5001/");
});

// HttpClient for OpenRouter
builder.Services.AddHttpClient("OpenRouter", client =>
{
    client.BaseAddress = new Uri("https://openrouter.ai/api/v1/");
    client.Timeout = TimeSpan.FromSeconds(60);
    client.DefaultRequestHeaders.Add("HTTP-Referer", "https://hermes-orchestrator.local");
    client.DefaultRequestHeaders.Add("X-Title", "HermesOrchestrator");
});

var app = builder.Build();

// Configure pipeline
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<BillingAccessGuardMiddleware>();
app.UseAntiforgery();
app.UseResponseCompression();

// Ensure SQLite database is created
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    EnsureLegacyUserSettingsColumns(db);
    EnsureJobPreferencesTable(db);
    EnsureJobsTable(db);
    EnsureAgentLogsTable(db);
    EnsureAgentProfileColumns(db);
}

// Hangfire Dashboard
app.UseHangfireDashboard("/hangfire", new DashboardOptions
{
    Authorization = new[] { new Hangfire.Dashboard.LocalRequestsOnlyAuthorizationFilter() }
});

app.MapRazorComponents<Hermes.Web.Components.App>()
    .AddInteractiveServerRenderMode();

app.MapControllers();
app.MapHub<AgentHub>("/hubs/agent");

app.Run();

static void EnsureLegacyUserSettingsColumns(AppDbContext db)
{
    var connection = db.Database.GetDbConnection();
    var closeAfter = connection.State != System.Data.ConnectionState.Open;
    if (closeAfter)
    {
        connection.Open();
    }

    try
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info('UserSettings');";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                existingColumns.Add(reader.GetString(1));
            }
        }

        if (!existingColumns.Contains("GoogleId"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN GoogleId TEXT NULL;");
        }

        if (!existingColumns.Contains("GoogleProfileImageUrl"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN GoogleProfileImageUrl TEXT NULL;");
        }

        if (!existingColumns.Contains("FacebookId"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN FacebookId TEXT NULL;");
        }

        if (!existingColumns.Contains("FacebookProfileImageUrl"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN FacebookProfileImageUrl TEXT NULL;");
        }

        if (!existingColumns.Contains("BillingEnabled"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN BillingEnabled INTEGER NOT NULL DEFAULT 0;");
        }

        if (!existingColumns.Contains("StripeCustomerId"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN StripeCustomerId TEXT NULL;");
        }

        if (!existingColumns.Contains("StripePaymentMethodId"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN StripePaymentMethodId TEXT NULL;");
        }

        if (!existingColumns.Contains("BillingAmountCents"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN BillingAmountCents INTEGER NOT NULL DEFAULT 1990;");
        }

        // Migrate existing records to the new price
        db.Database.ExecuteSqlRaw("UPDATE UserSettings SET BillingAmountCents = 1990 WHERE BillingAmountCents < 1990 AND BillingAmountCents > 0;");

        if (!existingColumns.Contains("BillingCurrency"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN BillingCurrency TEXT NOT NULL DEFAULT 'usd';");
        }

        if (!existingColumns.Contains("NextBillingDateUtc"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN NextBillingDateUtc TEXT NULL;");
        }

        if (!existingColumns.Contains("BillingFailureCount"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN BillingFailureCount INTEGER NOT NULL DEFAULT 0;");
        }

        if (!existingColumns.Contains("BillingStatus"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN BillingStatus TEXT NOT NULL DEFAULT 'inactive';");
        }

        if (!existingColumns.Contains("LastBillingAttemptUtc"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN LastBillingAttemptUtc TEXT NULL;");
        }

        if (!existingColumns.Contains("LastBillingFailureUtc"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN LastBillingFailureUtc TEXT NULL;");
        }

        if (!existingColumns.Contains("Role"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN Role TEXT NOT NULL DEFAULT 'user';");
        }

        using (var paymentsTableCheck = connection.CreateCommand())
        {
            paymentsTableCheck.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='BillingPayments';";
            var exists = paymentsTableCheck.ExecuteScalar() is not null;
            if (!exists)
            {
                db.Database.ExecuteSqlRaw(@"
CREATE TABLE BillingPayments (
    Id INTEGER NOT NULL CONSTRAINT PK_BillingPayments PRIMARY KEY AUTOINCREMENT,
    UserId TEXT NOT NULL,
    ChargedAtUtc TEXT NOT NULL,
    AmountCents INTEGER NOT NULL,
    Currency TEXT NOT NULL,
    Status TEXT NOT NULL,
    StripePaymentIntentId TEXT NULL,
    StripeInvoiceId TEXT NULL,
    FailureReason TEXT NULL,
    CONSTRAINT FK_BillingPayments_UserSettings_UserId FOREIGN KEY (UserId) REFERENCES UserSettings (UserId) ON DELETE CASCADE
);");

                db.Database.ExecuteSqlRaw("CREATE INDEX IX_BillingPayments_UserId ON BillingPayments (UserId);");
                db.Database.ExecuteSqlRaw("CREATE INDEX IX_BillingPayments_ChargedAtUtc ON BillingPayments (ChargedAtUtc);");
                db.Database.ExecuteSqlRaw("CREATE INDEX IX_BillingPayments_Status ON BillingPayments (Status);");
            }
        }
    }
    finally
    {
        if (closeAfter)
        {
            connection.Close();
        }
    }
}

static void EnsureJobPreferencesTable(AppDbContext db)
{
    var connection = db.Database.GetDbConnection();
    var closeAfter = connection.State != System.Data.ConnectionState.Open;
    if (closeAfter)
    {
        connection.Open();
    }

    try
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='JobPreferences';";
        var exists = cmd.ExecuteScalar() is not null;
        if (!exists)
        {
            db.Database.ExecuteSqlRaw(@"
CREATE TABLE JobPreferences (
    UserId TEXT NOT NULL CONSTRAINT PK_JobPreferences PRIMARY KEY,
    JobTitle TEXT NOT NULL DEFAULT '',
    WorkspaceType TEXT NOT NULL DEFAULT 'remote',
    Countries TEXT NOT NULL DEFAULT '',
    JobTypes TEXT NOT NULL DEFAULT '',
    SearchMethods TEXT NOT NULL DEFAULT 'keywords',
    CreatedAt TEXT NOT NULL DEFAULT (datetime('now')),
    UpdatedAt TEXT NOT NULL DEFAULT (datetime('now')),
    CONSTRAINT FK_JobPreferences_UserSettings_UserId FOREIGN KEY (UserId) REFERENCES UserSettings (UserId) ON DELETE CASCADE
);");
        }
    }
    finally
    {
        if (closeAfter)
        {
            connection.Close();
        }
    }
}

static void EnsureJobsTable(AppDbContext db)
{
    var connection = db.Database.GetDbConnection();
    var closeAfter = connection.State != System.Data.ConnectionState.Open;
    if (closeAfter)
    {
        connection.Open();
    }

    try
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='Jobs';";
        var exists = cmd.ExecuteScalar() is not null;
        if (!exists)
        {
            db.Database.ExecuteSqlRaw(@"
CREATE TABLE Jobs (
    Id TEXT NOT NULL CONSTRAINT PK_Jobs PRIMARY KEY,
    UserId TEXT NOT NULL,
    Status TEXT NOT NULL DEFAULT 'found',
    Title TEXT NOT NULL DEFAULT '',
    Company TEXT NOT NULL DEFAULT '',
    Location TEXT NULL,
    WorkspaceType TEXT NULL,
    Url TEXT NULL,
    Notes TEXT NULL,
    FoundAt TEXT NOT NULL DEFAULT (datetime('now')),
    UpdatedAt TEXT NOT NULL DEFAULT (datetime('now')),
    CONSTRAINT FK_Jobs_UserSettings_UserId FOREIGN KEY (UserId) REFERENCES UserSettings (UserId) ON DELETE CASCADE
);");

            db.Database.ExecuteSqlRaw("CREATE INDEX IX_Jobs_UserId ON Jobs (UserId);");
            db.Database.ExecuteSqlRaw("CREATE INDEX IX_Jobs_Status ON Jobs (Status);");
        }
        else
        {
            // Add WorkspaceType column for existing databases
            using var colCmd = connection.CreateCommand();
            colCmd.CommandText = "PRAGMA table_info('Jobs');";
            var hasWorkspaceType = false;
            using (var reader = colCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (string.Equals(reader.GetString(1), "WorkspaceType", StringComparison.OrdinalIgnoreCase))
                    {
                        hasWorkspaceType = true;
                        break;
                    }
                }
            }
            if (!hasWorkspaceType)
            {
                db.Database.ExecuteSqlRaw("ALTER TABLE Jobs ADD COLUMN WorkspaceType TEXT NULL;");
            }
        }
    }
    finally
    {
        if (closeAfter)
        {
            connection.Close();
        }
    }
}

static void EnsureAgentLogsTable(AppDbContext db)
{
    var connection = db.Database.GetDbConnection();
    var closeAfter = connection.State != System.Data.ConnectionState.Open;
    if (closeAfter)
    {
        connection.Open();
    }

    try
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='AgentLogs';";
        var exists = cmd.ExecuteScalar() is not null;
        if (!exists)
        {
            db.Database.ExecuteSqlRaw(@"
            CREATE TABLE AgentLogs (
                Id INTEGER NOT NULL CONSTRAINT PK_AgentLogs PRIMARY KEY AUTOINCREMENT,
                UserId TEXT NOT NULL,
                Message TEXT NOT NULL,
                Level TEXT NOT NULL DEFAULT 'info',
                Timestamp TEXT NOT NULL DEFAULT (datetime('now')),
                CONSTRAINT FK_AgentLogs_AgentProfiles_UserId FOREIGN KEY (UserId) REFERENCES AgentProfiles (UserId) ON DELETE CASCADE
            );");
            db.Database.ExecuteSqlRaw("CREATE INDEX IX_AgentLogs_UserId ON AgentLogs (UserId);");
            db.Database.ExecuteSqlRaw("CREATE INDEX IX_AgentLogs_Timestamp ON AgentLogs (Timestamp);");
        }
    }
    finally
    {
        if (closeAfter)
        {
            connection.Close();
        }
    }
}

static void EnsureAgentProfileColumns(AppDbContext db)
{
    var connection = db.Database.GetDbConnection();
    var closeAfter = connection.State != System.Data.ConnectionState.Open;
    if (closeAfter)
    {
        connection.Open();
    }

    try
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info('AgentProfiles');";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                existingColumns.Add(reader.GetString(1));
            }
        }

        if (!existingColumns.Contains("LastTavilySearchUtc"))
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE AgentProfiles ADD COLUMN LastTavilySearchUtc TEXT NULL;");
        }
    }
    finally
    {
        if (closeAfter)
        {
            connection.Close();
        }
    }
}
