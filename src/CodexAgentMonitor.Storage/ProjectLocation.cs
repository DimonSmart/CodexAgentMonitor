namespace CodexAgentMonitor.Storage;

internal sealed record ProjectLocation(string Id, string Root, string? RepositoryDirectory, string Worktree)
{
    public static ProjectLocation? Resolve(string? path, bool inspectGit)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return null;
        try
        {
            var workingDirectory = Normalize(path);
            if (inspectGit && Path.IsPathFullyQualified(path))
            {
                for (var directory = new DirectoryInfo(workingDirectory); directory is not null; directory = directory.Parent)
                {
                    var marker = Path.Combine(directory.FullName, ".git");
                    string? gitDirectory = null;
                    if (Directory.Exists(marker)) gitDirectory = marker;
                    else if (File.Exists(marker))
                    {
                        var line = File.ReadLines(marker).FirstOrDefault();
                        if (line?.StartsWith("gitdir: ", StringComparison.OrdinalIgnoreCase) == true)
                            gitDirectory = Path.GetFullPath(line[8..].Trim(), directory.FullName);
                    }
                    if (gitDirectory is null || !Directory.Exists(gitDirectory)) continue;
                    var commonFile = Path.Combine(gitDirectory, "commondir");
                    var common = File.Exists(commonFile)
                        ? Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDirectory) : gitDirectory;
                    if (!Directory.Exists(common)) continue;
                    common = Normalize(common);
                    var root = Path.GetFileName(common).Equals(".git", StringComparison.OrdinalIgnoreCase)
                        ? Path.GetDirectoryName(common)! : directory.FullName;
                    return new ProjectLocation("git:" + Key(common), Normalize(root), common, Normalize(directory.FullName));
                }
            }
            return new ProjectLocation("path:" + Key(workingDirectory), workingDirectory, null, workingDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            try
            {
                var normalized = Normalize(path);
                return new ProjectLocation("path:" + Key(normalized), normalized, null, normalized);
            }
            catch (Exception inner) when (inner is ArgumentException or NotSupportedException or IOException) { return null; }
        }
    }

    private static string Normalize(string path) => Path.IsPathFullyQualified(path)
        ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : path;
    private static string Key(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
}
