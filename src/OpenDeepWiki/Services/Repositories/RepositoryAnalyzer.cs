using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenDeepWiki.Entities;
using GitRepository = LibGit2Sharp.Repository;

namespace OpenDeepWiki.Services.Repositories;

/// <summary>
/// Configuration options for the repository analyzer.
/// </summary>
public class RepositoryAnalyzerOptions
{
    /// <summary>
    /// The base directory for storing repository clones.
    /// Default: /data on Linux, C:\data on Windows.
    /// </summary>
    public string RepositoriesDirectory { get; set; } = 
        OperatingSystem.IsWindows() ? @"C:\data" : "/data";

    /// <summary>
    /// Whether to clean up the working directory after processing.
    /// </summary>
    public bool CleanupAfterProcessing { get; set; } = false;

    /// <summary>
    /// Maximum retry attempts for clone/pull operations.
    /// </summary>
    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>
    /// Delay between retry attempts in milliseconds.
    /// </summary>
    public int RetryDelayMs { get; set; } = 1000;

    /// <summary>
    /// Local directory roots allowed for import.
    /// </summary>
    public string[] AllowedLocalPathRoots { get; set; } = [];

    /// <summary>
    /// Existing host-to-container mounts used to translate user-entered local paths.
    /// Resolved paths must still be inside AllowedLocalPathRoots.
    /// </summary>
    public LocalPathMapping[] LocalPathMappings { get; set; } = [];

    /// <summary>
    /// Local directory import mode.
    /// </summary>
    public LocalDirectoryImportMode LocalDirectoryImportMode { get; set; } = LocalDirectoryImportMode.Copy;
}

/// <summary>
/// Implementation of IRepositoryAnalyzer using LibGit2Sharp.
/// Handles cloning, updating, and analyzing Git repositories.
/// </summary>
public class RepositoryAnalyzer : IRepositoryAnalyzer
{
    private readonly RepositoryAnalyzerOptions _options;
    private readonly ILogger<RepositoryAnalyzer> _logger;

    public RepositoryAnalyzer(
        IOptions<RepositoryAnalyzerOptions> options,
        ILogger<RepositoryAnalyzer> logger)
    {
        _options = options.Value;
        _logger = logger;

        _logger.LogDebug(
            "RepositoryAnalyzer initialized. RepositoriesDirectory: {RepoDir}, CleanupAfterProcessing: {Cleanup}, MaxRetryAttempts: {MaxRetry}",
            _options.RepositoriesDirectory, _options.CleanupAfterProcessing, _options.MaxRetryAttempts);
    }

    /// <inheritdoc />
    public async Task<string?> GetRemoteBranchHeadCommitAsync(
        Entities.Repository repository,
        string branchName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(branchName))
        {
            throw new ArgumentException("Branch name cannot be empty.", nameof(branchName));
        }

        var sourceInfo = RepositorySource.Parse(repository.GitUrl);
        var exactFailureReason = "not evaluated";
        if (sourceInfo.SourceType == RepositorySourceType.LocalDirectory &&
            TryResolveLocalGitSource(sourceInfo.Location, out var localGitSource, out exactFailureReason))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var local = new GitRepository(localGitSource);
            return ResolveLocalBranch(local, branchName)?.CommitId;
        }

        if (sourceInfo.SourceType == RepositorySourceType.LocalDirectory)
        {
            _logger.LogInformation(
                "Local source remote HEAD lookup skipped because decoded source is not an exact Git source. Repository: {Org}/{Repo}, Branch: {Branch}, SourcePath: {SourcePath}, Reason: {Reason}",
                repository.OrgName, repository.RepoName, branchName, sourceInfo.Location, exactFailureReason);
        }

        if (sourceInfo.SourceType != RepositorySourceType.Git)
        {
            _logger.LogDebug(
                "Skipping remote HEAD lookup for non-git source. Repository: {Org}/{Repo}, SourceType: {SourceType}",
                repository.OrgName, repository.RepoName, sourceInfo.SourceType);
            return null;
        }

        var credentials = BuildCredentials(repository);
        var branchRefName = $"refs/heads/{branchName}";

        _logger.LogDebug(
            "Looking up remote HEAD. Repository: {Org}/{Repo}, Branch: {Branch}, Ref: {Ref}",
            repository.OrgName, repository.RepoName, branchName, branchRefName);

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var references = credentials == null
                ? GitRepository.ListRemoteReferences(sourceInfo.Location)
                : GitRepository.ListRemoteReferences(sourceInfo.Location, (_, _, _) => credentials);

            var branchReference = references.FirstOrDefault(reference =>
                string.Equals(reference.CanonicalName, branchRefName, StringComparison.Ordinal));

            return branchReference?.TargetIdentifier;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RepositoryWorkspace> PrepareWorkspaceAsync(
        Entities.Repository repository,
        string branchName,
        string? previousCommitId = null,
        CancellationToken cancellationToken = default) =>
        PrepareWorkspaceCoreAsync(repository, branchName, previousCommitId, false, cancellationToken);

    public async Task<RepositoryWorkspace> PreparePlanningWorkspaceAsync(Entities.Repository repository,
        string branchName, CancellationToken cancellationToken)
    {
        var head = await GetRemoteBranchHeadCommitAsync(repository, branchName, cancellationToken);
        if (head is not null && FindSavedGitWorkspace(repository, branchName, head) is { } saved)
            return saved;
        return await PrepareWorkspaceCoreAsync(repository, branchName, null, true, cancellationToken);
    }

    public RepositoryWorkspace? FindSavedGitWorkspace(Entities.Repository repository, string branchName, string commitId)
    {
        var source = RepositorySource.Parse(repository.GitUrl);
        if (source.SourceType is not (RepositorySourceType.LocalDirectory or RepositorySourceType.Git))
            return null;
        var checkout = GetWorkingDirectory(repository.OrgName, repository.RepoName, branchName);
        var stores = source.SourceType == RepositorySourceType.LocalDirectory
            ? new[] { checkout, source.Location } : new[] { checkout };
        foreach (var store in stores)
        {
            if (!GitRepository.IsValid(store)) continue;
            using var git = new GitRepository(store);
            if (git.Lookup<Commit>(commitId) is null) continue;
            return new RepositoryWorkspace
            {
                WorkingDirectory = store, GitObjectDirectory = store, CommitId = commitId,
                Organization = repository.OrgName, RepositoryName = repository.RepoName,
                SourceType = source.SourceType, SourceLocation = source.Location, BranchName = branchName
            };
        }
        return null;
    }

    public async Task<RepositoryWorkspace?> FindSavedScanWorkspaceAsync(Entities.Repository repository, string branchName,
        string commitId, CancellationToken cancellationToken)
    {
        if (commitId.Length == 40)
            return FindSavedGitWorkspace(repository, branchName, commitId);
        var source = RepositorySource.Parse(repository.GitUrl);
        var checkout = GetWorkingDirectory(repository.OrgName, repository.RepoName, branchName);
        if (source.SourceType is not (RepositorySourceType.Archive or RepositorySourceType.LocalDirectory) ||
            !Directory.Exists(checkout) || File.GetAttributes(checkout).HasFlag(FileAttributes.ReparsePoint) ||
            !string.Equals(await ComputeDirectorySnapshotIdAsync(checkout, cancellationToken), commitId, StringComparison.OrdinalIgnoreCase))
            return null;
        return new RepositoryWorkspace
        {
            WorkingDirectory = checkout, CommitId = commitId, Organization = repository.OrgName,
            RepositoryName = repository.RepoName, SourceType = source.SourceType,
            SourceLocation = source.Location, BranchName = branchName
        };
    }

    private async Task<RepositoryWorkspace> PrepareWorkspaceCoreAsync(Entities.Repository repository,
        string branchName, string? previousCommitId, bool planning, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var sourceInfo = RepositorySource.Parse(repository.GitUrl);
        if (sourceInfo.SourceType == RepositorySourceType.Documentation)
            throw new InvalidOperationException("导入的知识库只有已生成文档，无法准备源码工作区");
        var workspace = new RepositoryWorkspace
        {
            Organization = repository.OrgName,
            RepositoryName = repository.RepoName,
            BranchName = branchName,
            SourceType = sourceInfo.SourceType,
            SourceLocation = sourceInfo.Location,
            GitUrl = sourceInfo.SourceType == RepositorySourceType.Git ? sourceInfo.Location : string.Empty,
            PreviousCommitId = previousCommitId,
            WorkingDirectory = GetWorkingDirectory(repository.OrgName, repository.RepoName, branchName) + (planning ? ".scan-plan" : ""),
            SupportsIncrementalUpdates = sourceInfo.SourceType == RepositorySourceType.Git,
            LocalDirectoryImportModeUsed = LocalDirectoryImportMode.Copy
        };

        _logger.LogInformation(
            "Preparing workspace. Repository: {Org}/{Repo}, Branch: {Branch}, SourceType: {SourceType}, SourceLocation: {SourceLocation}, WorkingDirectory: {Path}, PreviousCommit: {PreviousCommit}",
            workspace.Organization, workspace.RepositoryName, branchName,
            workspace.SourceType, workspace.SourceLocation,
            workspace.WorkingDirectory, previousCommitId ?? "none");

        // Ensure the parent directory exists
        var parentDir = Path.GetDirectoryName(workspace.WorkingDirectory);
        if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
        {
            _logger.LogDebug("Creating parent directory: {ParentDir}", parentDir);
            Directory.CreateDirectory(parentDir);
        }

        if (workspace.SourceType == RepositorySourceType.Git)
        {
            // Build credentials if provided
            var credentials = BuildCredentials(repository);
            var hasCredentials = credentials != null;
            _logger.LogDebug("Credentials configured: {HasCredentials}", hasCredentials);

            // Clone or pull the repository
            var repoExists = Directory.Exists(workspace.WorkingDirectory) &&
                             Directory.Exists(Path.Combine(workspace.WorkingDirectory, ".git"));

            if (repoExists)
            {
                _logger.LogDebug("Repository exists locally, pulling latest changes");
                await PullRepositoryAsync(workspace, credentials, cancellationToken);
            }
            else
            {
                _logger.LogDebug("Repository does not exist locally, cloning");
                await CloneRepositoryAsync(workspace, credentials, cancellationToken);
            }

            // Get the current HEAD commit ID
            workspace.CommitId = GetHeadCommitId(workspace.WorkingDirectory);
        }
        else if (workspace.SourceType == RepositorySourceType.Archive)
        {
            await PrepareArchiveWorkspaceAsync(workspace, cancellationToken);
            workspace.CommitId = await ComputeDirectorySnapshotIdAsync(workspace.WorkingDirectory, cancellationToken);
        }
        else if (TryResolveLocalGitSource(workspace.SourceLocation, out var localGitSource, out var localGitFailureReason))
        {
            await PrepareLocalGitWorkspaceAsync(workspace, localGitSource, cancellationToken);
            workspace.CommitId = GetHeadCommitId(workspace.WorkingDirectory);
            workspace.SupportsIncrementalUpdates = true;
        }
        else
        {
            if (workspace.SourceType == RepositorySourceType.LocalDirectory)
            {
                _logger.LogWarning(
                    "Decoded local source is not an exact Git source; falling back to local directory snapshot. SourcePath: {SourcePath}, Branch: {Branch}, WorkingDirectory: {Path}, Reason: {Reason}",
                    workspace.SourceLocation, workspace.BranchName, workspace.WorkingDirectory, localGitFailureReason);
            }

            await PrepareLocalDirectoryWorkspaceAsync(workspace, cancellationToken);
            workspace.CommitId = await ComputeDirectorySnapshotIdAsync(workspace.WorkingDirectory, cancellationToken);
        }

        stopwatch.Stop();
        _logger.LogInformation(
            "Workspace prepared successfully. Repository: {Org}/{Repo}, CurrentCommit: {CommitId}, PreviousCommit: {PreviousCommitId}, IsIncremental: {IsIncremental}, Duration: {Duration}ms",
            workspace.Organization, workspace.RepositoryName,
            workspace.CommitId, workspace.PreviousCommitId ?? "none",
            workspace.IsIncremental, stopwatch.ElapsedMilliseconds);

        return workspace;
    }


    /// <inheritdoc />
    public Task CleanupWorkspaceAsync(RepositoryWorkspace workspace, CancellationToken cancellationToken = default)
    {
        // Object stores belong to the source or an existing checkout. Planning only borrows them.
        if (workspace.GitObjectDirectory is not null) return Task.CompletedTask;
        if (!_options.CleanupAfterProcessing)
        {
            _logger.LogDebug(
                "Cleanup disabled, keeping workspace. Path: {Path}, Repository: {Org}/{Repo}",
                workspace.WorkingDirectory, workspace.Organization, workspace.RepositoryName);
            return Task.CompletedTask;
        }

        if (Directory.Exists(workspace.WorkingDirectory))
        {
            _logger.LogInformation(
                "Cleaning up workspace. Path: {Path}, Repository: {Org}/{Repo}",
                workspace.WorkingDirectory, workspace.Organization, workspace.RepositoryName);
            
            var stopwatch = Stopwatch.StartNew();
            try
            {
                // Force delete all files including read-only ones (common in .git folder)
                DeleteDirectoryRecursive(workspace.WorkingDirectory);
                stopwatch.Stop();
                _logger.LogInformation(
                    "Workspace cleanup completed. Path: {Path}, Duration: {Duration}ms",
                    workspace.WorkingDirectory, stopwatch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _logger.LogWarning(ex, 
                    "Failed to cleanup workspace. Path: {Path}, Duration: {Duration}ms",
                    workspace.WorkingDirectory, stopwatch.ElapsedMilliseconds);
            }
        }
        else
        {
            _logger.LogDebug("Workspace directory does not exist, nothing to cleanup. Path: {Path}", 
                workspace.WorkingDirectory);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<string[]> GetChangedFilesAsync(
        RepositoryWorkspace workspace,
        string? fromCommitId,
        string toCommitId,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        if (!workspace.SupportsIncrementalUpdates)
        {
            _logger.LogInformation(
                "Repository source does not support incremental updates. Repository: {Org}/{Repo}, SourceType: {SourceType}",
                workspace.Organization, workspace.RepositoryName, workspace.SourceType);
            return Task.FromResult(Array.Empty<string>());
        }

        if (string.IsNullOrEmpty(fromCommitId))
        {
            _logger.LogInformation(
                "No previous commit specified, returning all tracked files. Repository: {Org}/{Repo}",
                workspace.Organization, workspace.RepositoryName);
            var allFiles = GetAllTrackedFiles(workspace.WorkingDirectory);
            stopwatch.Stop();
            _logger.LogInformation(
                "Retrieved all tracked files. Count: {Count}, Duration: {Duration}ms",
                allFiles.Length, stopwatch.ElapsedMilliseconds);
            return Task.FromResult(allFiles);
        }

        _logger.LogInformation(
            "Getting changed files. Repository: {Org}/{Repo}, FromCommit: {FromCommit}, ToCommit: {ToCommit}",
            workspace.Organization, workspace.RepositoryName, fromCommitId, toCommitId);

        var changedFiles = GetChangedFilesBetweenCommits(
            workspace.WorkingDirectory, 
            fromCommitId, 
            toCommitId);

        stopwatch.Stop();
        _logger.LogInformation(
            "Changed files retrieved. Count: {Count}, Duration: {Duration}ms",
            changedFiles.Length, stopwatch.ElapsedMilliseconds);

        if (changedFiles.Length > 0 && changedFiles.Length <= 20)
        {
            _logger.LogDebug("Changed files: {Files}", string.Join(", ", changedFiles));
        }

        return Task.FromResult(changedFiles);
    }

    /// <summary>
    /// Gets the working directory path for a repository.
    /// Format: {RepositoriesDirectory}/{organization}/{name}/branches/{branch}/tree/
    /// </summary>
    private string GetWorkingDirectory(string organization, string repositoryName, string branchName)
    {
        // Sanitize organization and repository names to prevent path traversal. Unlike the
        // readers, the analyzer creates the workspace, so an unusable component must throw
        // instead of falling back to a placeholder.
        var safeOrg = SanitizePathComponent(organization);
        var safeRepo = SanitizePathComponent(repositoryName);
        var safeBranch = SanitizePathComponent(branchName);

        return RepositoryWorkspacePath.ForBranch(_options, safeOrg, safeRepo, safeBranch);
    }

    private async Task PrepareArchiveWorkspaceAsync(
        RepositoryWorkspace workspace,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(workspace.SourceLocation) || !File.Exists(workspace.SourceLocation))
        {
            throw new FileNotFoundException($"Archive source not found: {workspace.SourceLocation}");
        }

        if (Directory.Exists(workspace.WorkingDirectory))
        {
            DeleteDirectoryRecursive(workspace.WorkingDirectory);
        }

        Directory.CreateDirectory(workspace.WorkingDirectory);
        ZipFile.ExtractToDirectory(workspace.SourceLocation, workspace.WorkingDirectory, overwriteFiles: true);
        await Task.CompletedTask;
    }

    private async Task PrepareLocalDirectoryWorkspaceAsync(
        RepositoryWorkspace workspace,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(workspace.SourceLocation) || !Directory.Exists(workspace.SourceLocation))
        {
            throw new DirectoryNotFoundException($"Local directory source not found: {workspace.SourceLocation}");
        }

        if (Directory.Exists(workspace.WorkingDirectory))
        {
            DeleteDirectoryRecursive(workspace.WorkingDirectory);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(workspace.WorkingDirectory)!);

        if (_options.LocalDirectoryImportMode == LocalDirectoryImportMode.Link &&
            await TryCreateDirectoryLinkAsync(workspace.WorkingDirectory, workspace.SourceLocation, cancellationToken))
        {
            workspace.LocalDirectoryImportModeUsed = LocalDirectoryImportMode.Link;
            return;
        }

        workspace.LocalDirectoryImportModeUsed = LocalDirectoryImportMode.Copy;
        CopyDirectory(workspace.SourceLocation, workspace.WorkingDirectory);
    }

    private Task PrepareLocalGitWorkspaceAsync(
        RepositoryWorkspace workspace, string sourcePath, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            using var source = new GitRepository(sourcePath);
            var target = ResolveLocalBranch(source, workspace.BranchName)
                ?? throw new InvalidOperationException(
                    $"Branch '{workspace.BranchName}' not found in local git source: {sourcePath}");

            if (!IsValidWorkspaceForSource(workspace.WorkingDirectory, sourcePath, out var reason))
            {
                _logger.LogDebug("Initializing local workspace: {Reason}", reason);
                DeleteWorkspaceDirectoryWithinRepositoryRoot(workspace.WorkingDirectory, sourcePath);
                GitRepository.Init(workspace.WorkingDirectory);
                using var initialized = new GitRepository(workspace.WorkingDirectory);
                initialized.Network.Remotes.Add("origin", sourcePath);
            }

            // A local source may only have a remote-tracking ref. Fetch the exact
            // ref into our own workspace, never check out or reset the user's tree.
            using var checkout = new GitRepository(workspace.WorkingDirectory);
            var refSpec = $"+{target.Reference}:refs/remotes/origin/{workspace.BranchName}";
            Commands.Fetch(checkout, "origin", [refSpec], new FetchOptions(), null);
            cancellationToken.ThrowIfCancellationRequested();
            if (checkout.Branches[$"origin/{workspace.BranchName}"]?.Tip?.Sha != target.CommitId)
                throw new InvalidOperationException("Local branch changed while preparing the workspace.");
            CheckoutRemoteBranchHard(checkout, workspace.BranchName);
            workspace.LocalDirectoryImportModeUsed = LocalDirectoryImportMode.Copy;
        }, cancellationToken);

    private void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        var sourceInfo = new DirectoryInfo(sourceDirectory);
        Directory.CreateDirectory(destinationDirectory);

        foreach (var directory in sourceInfo.GetDirectories())
        {
            // Administrative data and local indexes are not part of the source snapshot.
            if (directory.Name is ".svn" or ".git" or ".hg" or ".codegraph")
                continue;
            if (IsSymbolicLink(directory))
            {
                _logger.LogWarning(
                    "Skipping symbolic link directory while copying local repository. Source: {SourcePath}, LinkTarget: {LinkTarget}",
                    directory.FullName,
                    directory.LinkTarget);
                continue;
            }

            if (IsBrokenSymbolicLink(directory))
            {
                _logger.LogWarning(
                    "Skipping broken symbolic link while copying local repository directory. Source: {SourcePath}, LinkTarget: {LinkTarget}",
                    directory.FullName,
                    directory.LinkTarget);
                continue;
            }

            CopyDirectory(directory.FullName, Path.Combine(destinationDirectory, directory.Name));
        }

        foreach (var file in sourceInfo.GetFiles())
        {
            if (file.Name == ".git") continue; // Nested worktree pointer
            if (IsBrokenSymbolicLink(file))
            {
                _logger.LogWarning(
                    "Skipping broken symbolic link while copying local repository file. Source: {SourcePath}, LinkTarget: {LinkTarget}",
                    file.FullName,
                    file.LinkTarget);
                continue;
            }

            TryCopyFile(file, Path.Combine(destinationDirectory, file.Name));
        }
    }

    private void TryCopyFile(FileInfo file, string destinationPath)
    {
        try
        {
            file.CopyTo(destinationPath, overwrite: true);
        }
        catch (FileNotFoundException) when (IsSymbolicLink(file) || !File.Exists(file.FullName))
        {
            _logger.LogWarning(
                "Skipping unresolved symbolic link while copying local repository file. Source: {SourcePath}, LinkTarget: {LinkTarget}",
                file.FullName,
                file.LinkTarget);
        }
    }

    private static bool IsBrokenSymbolicLink(FileSystemInfo fileSystemInfo)
    {
        if (string.IsNullOrEmpty(fileSystemInfo.LinkTarget))
        {
            return false;
        }

        return !File.Exists(fileSystemInfo.FullName) && !Directory.Exists(fileSystemInfo.FullName);
    }

    private static bool IsSymbolicLink(FileSystemInfo fileSystemInfo)
    {
        return !string.IsNullOrEmpty(fileSystemInfo.LinkTarget) ||
               fileSystemInfo.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    private static bool TryResolveLocalGitSource(
        string path, out string sourcePath, out string failureReason)
    {
        sourcePath = path;
        // Never discover a parent repository or launch an external Git process.
        // Linked worktrees use a .git file instead of a directory.
        var marker = Path.Combine(path, ".git");
        if (!Directory.Exists(marker) && !File.Exists(marker))
        {
            failureReason = "no Git metadata at the selected root";
            return false;
        }
        if (!TryOpenExactGitWorkdir(path, out var repository, out failureReason))
            return false;

        using (repository)
        {
            if (repository.Info.IsHeadUnborn && !repository.Branches.Any(b => b.Tip != null))
            {
                failureReason = "local repository has no commits";
                return false;
            }
        }
        return true;
    }

    private static (string Reference, string CommitId)? ResolveLocalBranch(
        GitRepository repository, string branchName)
    {
        foreach (var prefix in new[] { "refs/heads/", "refs/remotes/origin/", "refs/remotes/" })
        {
            var name = prefix + branchName;
            if (repository.Refs[name]?.ResolveToDirectReference().Target is Commit tip)
                return (name, tip.Sha);
        }
        return null;
    }

    private static bool IsValidWorkspaceForSource(string workspacePath, string sourcePath, out string reason)
    {
        if (!TryOpenExactGitWorkdir(workspacePath, out var repository, out reason))
        {
            return false;
        }

        using (repository)
        {
            var remote = repository.Network.Remotes["origin"];
            if (remote == null)
            {
                reason = "workspace has no origin remote";
                return false;
            }

            if (!LocalPathEquals(remote.Url, sourcePath))
            {
                reason = $"workspace origin '{remote.Url}' does not match source '{sourcePath}'";
                return false;
            }

            reason = "workspace is an exact Git workdir and origin matches source";
            return true;
        }
    }

    private static bool TryOpenExactGitWorkdir(string path, out GitRepository repository, out string reason)
    {
        repository = null!;
        reason = "unknown";

        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            reason = $"path does not exist or is not a directory: {path}";
            return false;
        }

        try
        {
            var candidate = new GitRepository(path);
            var workingDirectory = candidate.Info.WorkingDirectory;
            if (!LocalPathEquals(workingDirectory, path))
            {
                reason = $"opened Git workdir root '{workingDirectory}' does not equal requested path '{path}'";
                candidate.Dispose();
                return false;
            }

            repository = candidate;
            reason = "exact Git workdir";
            return true;
        }
        catch (RepositoryNotFoundException ex)
        {
            reason = ex.Message;
            return false;
        }
        catch (LibGit2SharpException ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    private void DeleteWorkspaceDirectoryWithinRepositoryRoot(string workspacePath, string sourcePath)
    {
        if (!Directory.Exists(workspacePath))
        {
            return;
        }

        var normalizedWorkspace = NormalizeLocalPath(workspacePath);
        var normalizedSource = NormalizeLocalPath(sourcePath);
        if (PathsEqual(normalizedWorkspace, normalizedSource))
        {
            throw new InvalidOperationException(
                $"Refusing to delete local git source while preparing workspace: {workspacePath}");
        }

        var normalizedRoot = NormalizeLocalPath(_options.RepositoriesDirectory);
        if (PathsEqual(normalizedWorkspace, normalizedRoot) ||
            !IsPathUnder(normalizedWorkspace, normalizedRoot))
        {
            throw new InvalidOperationException(
                $"Refusing to delete workspace outside repository root. Workspace: {workspacePath}, Root: {_options.RepositoriesDirectory}");
        }

        DeleteDirectoryRecursive(workspacePath);
    }

    private static bool LocalPathEquals(string pathA, string pathB)
    {
        return PathsEqual(NormalizeLocalPath(pathA), NormalizeLocalPath(pathB));
    }

    private static bool PathsEqual(string normalizedPathA, string normalizedPathB)
    {
        return string.Equals(normalizedPathA, normalizedPathB, GetPathComparison());
    }

    private static bool IsPathUnder(string normalizedPath, string normalizedParent)
    {
        var parentWithSeparator = normalizedParent.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedParent
            : normalizedParent + Path.DirectorySeparatorChar;

        return normalizedPath.StartsWith(parentWithSeparator, GetPathComparison());
    }

    private static string NormalizeLocalPath(string path)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            path = uri.LocalPath;
        }

        return Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static StringComparison GetPathComparison()
    {
        return OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
    }

    internal static async Task<string> ComputeDirectorySnapshotIdAsync(string directoryPath, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var options = new EnumerationOptions { RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        var files = Directory.EnumerateFiles(directoryPath, "*", options)
            .Select(path => Path.GetRelativePath(directoryPath, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal);
        foreach (var path in files)
        {
            ct.ThrowIfCancellationRequested();
            sha.AppendData(System.Text.Encoding.UTF8.GetBytes(path));
            sha.AppendData([0]);
            using var stream = File.OpenRead(Path.Combine(directoryPath, path));
            sha.AppendData(await SHA256.HashDataAsync(stream, ct));
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static async Task<bool> TryCreateDirectoryLinkAsync(
        string linkPath,
        string targetPath,
        CancellationToken cancellationToken)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "cmd",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };

                using var process = Process.Start(startInfo);
                if (process == null)
                {
                    return false;
                }

                await process.WaitForExitAsync(cancellationToken);
                return process.ExitCode == 0 && Directory.Exists(linkPath);
            }

            var psi = new ProcessStartInfo
            {
                FileName = "ln",
                Arguments = $"-s \"{targetPath}\" \"{linkPath}\"",
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };

            using var unixProcess = Process.Start(psi);
            if (unixProcess == null)
            {
                return false;
            }

            await unixProcess.WaitForExitAsync(cancellationToken);
            return unixProcess.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Sanitizes a path component to prevent directory traversal attacks.
    /// </summary>
    private static string SanitizePathComponent(string component)
    {
        if (string.IsNullOrWhiteSpace(component))
        {
            throw new ArgumentException("Path component cannot be empty.", nameof(component));
        }

        // Remove any path separators and dangerous characters
        var sanitized = component
            .Replace('/', '_')
            .Replace('\\', '_')
            .Replace("..", "_")
            .Trim();

        if (string.IsNullOrWhiteSpace(sanitized))
        {
            throw new ArgumentException("Path component is invalid after sanitization.", nameof(component));
        }

        return sanitized;
    }

    /// <summary>
    /// Builds LibGit2Sharp credentials from repository authentication info.
    /// </summary>
    private static Credentials? BuildCredentials(Entities.Repository repository)
    {
        if (string.IsNullOrWhiteSpace(repository.AuthAccount) && 
            string.IsNullOrWhiteSpace(repository.AuthPassword))
        {
            return null;
        }

        return new UsernamePasswordCredentials
        {
            Username = repository.AuthAccount ?? string.Empty,
            Password = repository.AuthPassword ?? string.Empty
        };
    }


    /// <summary>
    /// Clones a repository to the working directory.
    /// </summary>
    private async Task CloneRepositoryAsync(
        RepositoryWorkspace workspace,
        Credentials? credentials,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "Starting repository clone. GitUrl: {Url}, Branch: {Branch}, TargetPath: {Path}",
            workspace.GitUrl, workspace.BranchName, workspace.WorkingDirectory);

        // Clean up any existing partial clone
        if (Directory.Exists(workspace.WorkingDirectory))
        {
            _logger.LogDebug("Removing existing partial clone at {Path}", workspace.WorkingDirectory);
            DeleteDirectoryRecursive(workspace.WorkingDirectory);
        }

        var cloneOptions = new CloneOptions
        {
            BranchName = workspace.BranchName,
            RecurseSubmodules = false
        };

        // 跳过 SSL 证书验证（解决 TLS 解密错误）
        cloneOptions.FetchOptions.CertificateCheck = (_, _, _) => true;

        if (credentials != null)
        {
            cloneOptions.FetchOptions.CredentialsProvider = (_, _, _) => credentials;
        }

        var retryCount = 0;
        Exception? lastException = null;

        while (retryCount < _options.MaxRetryAttempts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                _logger.LogDebug(
                    "Clone attempt {Attempt}/{MaxAttempts}. GitUrl: {Url}",
                    retryCount + 1, _options.MaxRetryAttempts, workspace.GitUrl);

                await Task.Run(() =>
                {
                    GitRepository.Clone(workspace.GitUrl, workspace.WorkingDirectory, cloneOptions);
                    
                    using var repo = new GitRepository(workspace.WorkingDirectory);
                    CheckoutRemoteBranchHard(repo, workspace.BranchName);
                }, cancellationToken);

                stopwatch.Stop();
                _logger.LogInformation(
                    "Repository cloned successfully. GitUrl: {Url}, Branch: {Branch}, TargetPath: {Path}, Duration: {Duration}ms",
                    workspace.GitUrl, workspace.BranchName, workspace.WorkingDirectory, stopwatch.ElapsedMilliseconds);
                return;
            }
            catch (LibGit2SharpException ex)
            {
                lastException = ex;
                retryCount++;

                _logger.LogWarning(
                    ex,
                    "Clone attempt {Attempt}/{MaxAttempts} failed. GitUrl: {Url}, ErrorMessage: {ErrorMessage}",
                    retryCount, _options.MaxRetryAttempts, workspace.GitUrl, ex.Message);

                if (retryCount < _options.MaxRetryAttempts)
                {
                    _logger.LogInformation(
                        "Retrying clone in {Delay}ms. GitUrl: {Url}",
                        _options.RetryDelayMs, workspace.GitUrl);

                    await Task.Delay(_options.RetryDelayMs, cancellationToken);
                }
            }
        }

        stopwatch.Stop();
        _logger.LogError(
            lastException,
            "Repository clone failed after all retry attempts. GitUrl: {Url}, Attempts: {Attempts}, Duration: {Duration}ms",
            workspace.GitUrl, _options.MaxRetryAttempts, stopwatch.ElapsedMilliseconds);

        throw new InvalidOperationException(
            $"Failed to clone repository after {_options.MaxRetryAttempts} attempts: {workspace.GitUrl}",
            lastException);
    }

    /// <summary>
    /// Pulls latest changes from the remote repository.
    /// </summary>
    private async Task PullRepositoryAsync(
        RepositoryWorkspace workspace,
        Credentials? credentials,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "Starting repository pull. Path: {Path}, Branch: {Branch}",
            workspace.WorkingDirectory, workspace.BranchName);

        var retryCount = 0;
        Exception? lastException = null;

        while (retryCount < _options.MaxRetryAttempts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                _logger.LogDebug(
                    "Pull attempt {Attempt}/{MaxAttempts}. Path: {Path}",
                    retryCount + 1, _options.MaxRetryAttempts, workspace.WorkingDirectory);

                await Task.Run(() =>
                {
                    using var repo = new GitRepository(workspace.WorkingDirectory);

                    // Fetch from remote
                    var remote = repo.Network.Remotes["origin"];
                    var refSpecs = remote.FetchRefSpecs.Select(x => x.Specification);

                    var fetchOptions = new FetchOptions();
                    // 跳过 SSL 证书验证（解决 TLS 解密错误）
                    fetchOptions.CertificateCheck = (_, _, _) => true;
                    
                    if (credentials != null)
                    {
                        fetchOptions.CredentialsProvider = (_, _, _) => credentials;
                    }

                    _logger.LogDebug("Fetching from remote 'origin'");
                    Commands.Fetch(repo, remote.Name, refSpecs, fetchOptions, null);

                    CheckoutRemoteBranchHard(repo, workspace.BranchName);
                }, cancellationToken);

                stopwatch.Stop();
                _logger.LogInformation(
                    "Repository pulled successfully. Path: {Path}, Branch: {Branch}, Duration: {Duration}ms",
                    workspace.WorkingDirectory, workspace.BranchName, stopwatch.ElapsedMilliseconds);
                return;
            }
            catch (LibGit2SharpException ex)
            {
                lastException = ex;
                retryCount++;

                _logger.LogWarning(
                    ex,
                    "Pull attempt {Attempt}/{MaxAttempts} failed. Path: {Path}, ErrorMessage: {ErrorMessage}",
                    retryCount, _options.MaxRetryAttempts, workspace.WorkingDirectory, ex.Message);

                if (retryCount < _options.MaxRetryAttempts)
                {
                    _logger.LogInformation(
                        "Retrying pull in {Delay}ms. Path: {Path}",
                        _options.RetryDelayMs, workspace.WorkingDirectory);

                    await Task.Delay(_options.RetryDelayMs, cancellationToken);
                }
            }
        }

        stopwatch.Stop();
        _logger.LogError(
            lastException,
            "Repository pull failed after all retry attempts. Path: {Path}, Attempts: {Attempts}, Duration: {Duration}ms",
            workspace.WorkingDirectory, _options.MaxRetryAttempts, stopwatch.ElapsedMilliseconds);

        throw new InvalidOperationException(
            $"Failed to pull repository after {_options.MaxRetryAttempts} attempts",
            lastException);
    }

    private void CheckoutRemoteBranchHard(GitRepository repo, string branchName)
    {
        var remoteBranch = repo.Branches[$"origin/{branchName}"];
        if (remoteBranch is null)
        {
            throw new InvalidOperationException($"Remote branch 'origin/{branchName}' not found");
        }

        var localBranch = repo.Branches[branchName];
        if (localBranch is null)
        {
            _logger.LogDebug("Creating local branch from remote branch. Branch: {BranchName}", branchName);
            localBranch = repo.CreateBranch(branchName, remoteBranch.Tip);
        }
        else if (localBranch.Tip?.Sha != remoteBranch.Tip.Sha)
        {
            _logger.LogDebug(
                "Local branch differs from remote tip; hard reset will align it. Branch: {BranchName}, LocalTip: {LocalTip}, RemoteTip: {RemoteTip}",
                branchName,
                localBranch.Tip?.Sha ?? "none",
                remoteBranch.Tip.Sha);
        }

        repo.Branches.Update(localBranch, b => b.TrackedBranch = remoteBranch.CanonicalName);
        Commands.Checkout(repo, localBranch);
        repo.Reset(ResetMode.Hard, remoteBranch.Tip);

        _logger.LogDebug(
            "Checked out branch at remote tip. Branch: {BranchName}, Commit: {CommitId}",
            branchName,
            remoteBranch.Tip.Sha);
    }


    /// <summary>
    /// Gets the HEAD commit ID of a repository.
    /// </summary>
    private string GetHeadCommitId(string workingDirectory)
    {
        using var repo = new GitRepository(workingDirectory);
        return repo.Head.Tip.Sha;
    }

    /// <summary>
    /// Gets all tracked files in the repository.
    /// </summary>
    private string[] GetAllTrackedFiles(string workingDirectory)
    {
        using var repo = new GitRepository(workingDirectory);
        
        var files = new List<string>();
        var tree = repo.Head.Tip.Tree;

        CollectFilesFromTree(tree, string.Empty, files);

        return files.ToArray();
    }

    /// <summary>
    /// Recursively collects file paths from a Git tree.
    /// </summary>
    private static void CollectFilesFromTree(Tree tree, string basePath, List<string> files)
    {
        foreach (var entry in tree)
        {
            var path = string.IsNullOrEmpty(basePath) 
                ? entry.Name 
                : $"{basePath}/{entry.Name}";

            if (entry.TargetType == TreeEntryTargetType.Blob)
            {
                files.Add(path);
            }
            else if (entry.TargetType == TreeEntryTargetType.Tree)
            {
                CollectFilesFromTree((Tree)entry.Target, path, files);
            }
        }
    }

    /// <summary>
    /// Gets files changed between two commits.
    /// </summary>
    private string[] GetChangedFilesBetweenCommits(
        string workingDirectory,
        string fromCommitId,
        string toCommitId)
    {
        using var repo = new GitRepository(workingDirectory);

        var fromCommit = repo.Lookup<Commit>(fromCommitId);
        var toCommit = repo.Lookup<Commit>(toCommitId);

        if (fromCommit == null)
        {
            _logger.LogWarning("From commit {CommitId} not found, returning all files", fromCommitId);
            return GetAllTrackedFiles(workingDirectory);
        }

        if (toCommit == null)
        {
            throw new InvalidOperationException($"To commit {toCommitId} not found");
        }

        var changes = repo.Diff.Compare<TreeChanges>(fromCommit.Tree, toCommit.Tree);

        var changedFiles = new List<string>();

        foreach (var change in changes)
        {
            // Include added, modified, and renamed files
            switch (change.Status)
            {
                case ChangeKind.Added:
                case ChangeKind.Modified:
                case ChangeKind.Renamed:
                case ChangeKind.Copied:
                    changedFiles.Add(change.Path);
                    break;
                case ChangeKind.Deleted:
                    // We might want to track deleted files separately
                    // For now, we don't include them in the changed files list
                    break;
            }
        }

        return changedFiles.ToArray();
    }

    /// <inheritdoc />
    public Task<string?> DetectPrimaryLanguageAsync(
        RepositoryWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "Detecting primary language. Repository: {Org}/{Repo}, Path: {Path}",
            workspace.Organization, workspace.RepositoryName, workspace.WorkingDirectory);

        var languageStats = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var files = Directory.GetFiles(workspace.WorkingDirectory, "*", SearchOption.AllDirectories);

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 跳过隐藏目录和常见的非代码目录
                var relativePath = Path.GetRelativePath(workspace.WorkingDirectory, file);
                if (ShouldSkipPath(relativePath))
                    continue;

                var extension = Path.GetExtension(file).ToLowerInvariant();
                var language = GetLanguageFromExtension(extension);

                if (language != null)
                {
                    var fileInfo = new FileInfo(file);
                    if (languageStats.ContainsKey(language))
                        languageStats[language] += fileInfo.Length;
                    else
                        languageStats[language] = fileInfo.Length;
                }
            }

            string? primaryLanguage = null;
            if (languageStats.Count > 0)
            {
                primaryLanguage = languageStats.OrderByDescending(kv => kv.Value).First().Key;
            }

            stopwatch.Stop();
            _logger.LogInformation(
                "Primary language detected. Repository: {Org}/{Repo}, Language: {Language}, Duration: {Duration}ms",
                workspace.Organization, workspace.RepositoryName, primaryLanguage ?? "unknown", stopwatch.ElapsedMilliseconds);

            if (languageStats.Count > 0)
            {
                var topLanguages = languageStats.OrderByDescending(kv => kv.Value).Take(5)
                    .Select(kv => $"{kv.Key}:{kv.Value / 1024}KB");
                _logger.LogDebug("Language statistics: {Stats}", string.Join(", ", topLanguages));
            }

            return Task.FromResult(primaryLanguage);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogWarning(ex,
                "Failed to detect primary language. Repository: {Org}/{Repo}, Duration: {Duration}ms",
                workspace.Organization, workspace.RepositoryName, stopwatch.ElapsedMilliseconds);
            return Task.FromResult<string?>(null);
        }
    }

    /// <summary>
    /// Determines if a path should be skipped during language detection.
    /// </summary>
    private static bool ShouldSkipPath(string relativePath)
    {
        var skipPatterns = new[]
        {
            ".git", "node_modules", "vendor", "bin", "obj", "dist", "build",
            ".vs", ".idea", ".vscode", "__pycache__", ".next", "packages"
        };

        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(part => skipPatterns.Contains(part, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Maps file extensions to programming language names.
    /// </summary>
    private static string? GetLanguageFromExtension(string extension)
    {
        return extension switch
        {
            ".cs" => "C#",
            ".java" => "Java",
            ".py" => "Python",
            ".js" => "JavaScript",
            ".ts" => "TypeScript",
            ".tsx" => "TypeScript",
            ".jsx" => "JavaScript",
            ".go" => "Go",
            ".rs" => "Rust",
            ".rb" => "Ruby",
            ".php" => "PHP",
            ".swift" => "Swift",
            ".kt" => "Kotlin",
            ".kts" => "Kotlin",
            ".scala" => "Scala",
            ".c" => "C",
            ".h" => "C",
            ".cpp" => "C++",
            ".cc" => "C++",
            ".cxx" => "C++",
            ".hpp" => "C++",
            ".m" => "Objective-C",
            ".mm" => "Objective-C",
            ".lua" => "Lua",
            ".pl" => "Perl",
            ".pm" => "Perl",
            ".r" => "R",
            ".dart" => "Dart",
            ".ex" => "Elixir",
            ".exs" => "Elixir",
            ".erl" => "Erlang",
            ".hrl" => "Erlang",
            ".hs" => "Haskell",
            ".fs" => "F#",
            ".fsx" => "F#",
            ".clj" => "Clojure",
            ".cljs" => "Clojure",
            ".vue" => "Vue",
            ".svelte" => "Svelte",
            ".sh" => "Shell",
            ".bash" => "Shell",
            ".zsh" => "Shell",
            ".ps1" => "PowerShell",
            ".sql" => "SQL",
            ".groovy" => "Groovy",
            ".gradle" => "Groovy",
            ".zig" => "Zig",
            ".nim" => "Nim",
            ".v" => "V",
            ".jl" => "Julia",
            _ => null
        };
    }

    /// <summary>
    /// Recursively deletes a directory, handling read-only files.
    /// </summary>
    private static void DeleteDirectoryRecursive(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        var rootAttributes = File.GetAttributes(path);
        if ((rootAttributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
        {
            Directory.Delete(path, false);
            return;
        }

        // Remove read-only attributes from all files
        foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }

        // Delete the directory
        Directory.Delete(path, true);
    }
}
