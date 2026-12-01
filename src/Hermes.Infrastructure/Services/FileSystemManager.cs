namespace Hermes.Infrastructure.Services;

using Hermes.Core.Constants;
using Hermes.Core.Entities;
using Microsoft.Extensions.Logging;
using System.IO.Compression;

public class FileSystemManager
{
    private readonly ILogger<FileSystemManager> _logger;

    public FileSystemManager(ILogger<FileSystemManager> logger)
    {
        _logger = logger;
    }

    public async Task PrepareWorkspaceAsync(AgentProfile profile, CancellationToken ct = default)
    {
        var workspacePath = HermesPaths.GetWorkspacePath(profile.UserId);
        Directory.CreateDirectory(workspacePath);

        // Copy SOUL.md from project's hermes/ folder
        var projectHermesPath = HermesPaths.GetProjectHermesPath();
        var projectSoulPath = Path.Combine(projectHermesPath, HermesPaths.SoulFileName);
        var soulPath = HermesPaths.GetSoulPath(profile.UserId);
        if (File.Exists(projectSoulPath))
        {
            await CopyFileAsync(projectSoulPath, soulPath, ct);
            _logger.LogDebug("Copied SOUL.md from project hermes/ folder");
        }
        else
        {
            await File.WriteAllTextAsync(soulPath, profile.SoulContent, ct);
            _logger.LogDebug("Written SOUL.md from profile content");
        }

        // Decompress MemoryBlob into MEMORY.md and USER.md
        if (profile.MemoryBlob is { Length: > 0 })
        {
            await ExtractMemoryArchiveAsync(profile.MemoryBlob, workspacePath, ct);
        }
        else
        {
            await File.WriteAllTextAsync(
                HermesPaths.GetMemoryPath(profile.UserId),
                "# Memory\n\nNo prior memories recorded.\n", ct);
            await File.WriteAllTextAsync(
                HermesPaths.GetUserPath(profile.UserId),
                "# User Profile\n\nNo user data recorded.\n", ct);
        }

        // Write state.db
        if (profile.StateDb is { Length: > 0 })
        {
            var stateDbPath = HermesPaths.GetStateDbPath(profile.UserId);
            await File.WriteAllBytesAsync(stateDbPath, profile.StateDb, ct);
            _logger.LogDebug("Written state.db for user {UserId}", profile.UserId);
        }

        // Copy config.yaml from project's hermes/ folder
        var configPath = HermesPaths.GetConfigPath(profile.UserId);
        var projectConfigPath = Path.Combine(projectHermesPath, HermesPaths.ConfigFileName);
        if (File.Exists(projectConfigPath))
        {
            await CopyFileAsync(projectConfigPath, configPath, ct);
            _logger.LogDebug("Copied config.yaml from project hermes/ folder");
        }
        else
        {
            var configContent = GenerateConfigYaml(profile);
            await File.WriteAllTextAsync(configPath, configContent, ct);
            _logger.LogDebug("Generated config.yaml from profile");
        }

        _logger.LogInformation("Workspace prepared for user {UserId} at {Path}", profile.UserId, workspacePath);
    }

    private static async Task CopyFileAsync(string sourcePath, string destPath, CancellationToken ct)
    {
        await using var sourceStream = File.OpenRead(sourcePath);
        await using var destStream = File.Create(destPath);
        await sourceStream.CopyToAsync(destStream, ct);
    }

    public async Task<byte[]> PackageMemoryArchiveAsync(Guid userId, CancellationToken ct = default)
    {
        var workspacePath = HermesPaths.GetWorkspacePath(userId);
        var memoryPath = HermesPaths.GetMemoryPath(userId);
        var userPath = HermesPaths.GetUserPath(userId);

        using var memoryStream = new MemoryStream();
        using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (File.Exists(memoryPath))
            {
                var entry = archive.CreateEntry(HermesPaths.MemoryFileName);
                await using var entryStream = entry.Open();
                await using var fileStream = File.OpenRead(memoryPath);
                await fileStream.CopyToAsync(entryStream, ct);
            }

            if (File.Exists(userPath))
            {
                var entry = archive.CreateEntry(HermesPaths.UserFileName);
                await using var entryStream = entry.Open();
                await using var fileStream = File.OpenRead(userPath);
                await fileStream.CopyToAsync(entryStream, ct);
            }
        }

        memoryStream.Position = 0;
        return memoryStream.ToArray();
    }

    public async Task<byte[]> ReadStateDbAsync(Guid userId, CancellationToken ct = default)
    {
        var stateDbPath = HermesPaths.GetStateDbPath(userId);
        if (!File.Exists(stateDbPath))
            return Array.Empty<byte>();

        return await File.ReadAllBytesAsync(stateDbPath, ct);
    }

    public async Task<string?> ReadResultsJsonAsync(Guid userId, CancellationToken ct = default)
    {
        var resultsPath = HermesPaths.GetResultsPath(userId);
        if (!File.Exists(resultsPath))
            return null;

        return await File.ReadAllTextAsync(resultsPath, ct);
    }

    public async Task WriteResultsJsonAsync(Guid userId, string content, CancellationToken ct = default)
    {
        var resultsPath = HermesPaths.GetResultsPath(userId);
        var dir = Path.GetDirectoryName(resultsPath);
        if (dir is not null) Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(resultsPath, content, ct);
    }

    public void CleanupWorkspace(Guid userId)
    {
        var workspacePath = HermesPaths.GetWorkspacePath(userId);
        if (Directory.Exists(workspacePath))
        {
            Directory.Delete(workspacePath, recursive: true);
            _logger.LogInformation("Cleaned up workspace for user {UserId}", userId);
        }
    }

    public async Task CleanupStaleWorkspacesAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        var rootPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, HermesPaths.WorkspaceRoot);
        if (!Directory.Exists(rootPath)) return;

        var cutoff = DateTime.UtcNow - maxAge;
        foreach (var dir in Directory.GetDirectories(rootPath))
        {
            var dirInfo = new DirectoryInfo(dir);
            if (dirInfo.LastWriteTimeUtc < cutoff)
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                    _logger.LogInformation("Cleaned up stale workspace: {Dir}", dirInfo.Name);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to clean up stale workspace: {Dir}", dirInfo.Name);
                }
            }
        }

        await Task.CompletedTask;
    }

    private async Task ExtractMemoryArchiveAsync(byte[] blob, string workspacePath, CancellationToken ct)
    {
        using var stream = new MemoryStream(blob);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

        foreach (var entry in archive.Entries)
        {
            var destPath = Path.Combine(workspacePath, entry.Name);
            entry.ExtractToFile(destPath, overwrite: true);
        }

        await Task.CompletedTask;
    }

    private static string GenerateConfigYaml(AgentProfile profile)
    {
        return $@"# Hermes Agent Configuration
# Auto-generated by HermesOrchestrator
model:
  default: {profile.OpenRouterModel ?? "qwen/qwen3.6-plus"}
  provider: openrouter
  base_url: https://openrouter.ai/api/v1
  api_mode: chat_completions

agent:
  max_turns: 150
  tool_use_enforcement: auto
  verbose: false
  reasoning_effort: medium

terminal:
  backend: local
  cwd: .
  timeout: 300

display:
  personality: technical
  streaming: true
  show_reasoning: false
";
    }
}
