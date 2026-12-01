namespace Hermes.Core.Constants;

public static class HermesPaths
{
    public const string WorkspaceRoot = "hermesworkspaces";
    public const string SoulFileName = "SOUL.md";
    public const string MemoryFileName = "MEMORY.md";
    public const string UserFileName = "USER.md";
    public const string StateDbFileName = "state.db";
    public const string ConfigFileName = "config.yaml";
    public const string ResultsFileName = "results.json";
    public const string MemoryArchiveEntry = "memory_archive.zip";
    public const string ProjectHermesFolder = "hermes";

    public static string GetWorkspacePath(Guid userId) =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, WorkspaceRoot, userId.ToString());

    public static string GetSoulPath(Guid userId) =>
        Path.Combine(GetWorkspacePath(userId), SoulFileName);

    public static string GetMemoryPath(Guid userId) =>
        Path.Combine(GetWorkspacePath(userId), MemoryFileName);

    public static string GetUserPath(Guid userId) =>
        Path.Combine(GetWorkspacePath(userId), UserFileName);

    public static string GetStateDbPath(Guid userId) =>
        Path.Combine(GetWorkspacePath(userId), StateDbFileName);

    public static string GetConfigPath(Guid userId) =>
        Path.Combine(GetWorkspacePath(userId), ConfigFileName);

    public static string GetResultsPath(Guid userId) =>
        Path.Combine(GetWorkspacePath(userId), ResultsFileName);

    /// <summary>
    /// Gets the path to the project's hermes/ folder by navigating up from the
    /// bin directory to the solution root (src/Hermes.Web -> .. -> .. -> ..).
    /// </summary>
    public static string GetProjectHermesPath() =>
        Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "..", "..", "..", "..", "..",
            ProjectHermesFolder);
}
