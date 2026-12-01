namespace Porchlight.Core.Configuration;

/// Normalized storage location for Porchlight settings and future machine-local state.
/// Performs no filesystem I/O during construction; a null StorageRoot means memory-only mode.
public sealed record StorageRoot
{
    public const string DefaultFileName = "settings.toml";

    public string DirectoryPath { get; }
    public string SettingsPath { get; }

    private StorageRoot(string directoryPath, string settingsPath)
    {
        DirectoryPath = directoryPath;
        SettingsPath = settingsPath;
    }

    public static StorageRoot InDirectory(string absoluteDirectory)
    {
        if (string.IsNullOrWhiteSpace(absoluteDirectory) || !Path.IsPathFullyQualified(absoluteDirectory))
            throw new ArgumentException("Storage directory must be an absolute path.", nameof(absoluteDirectory));
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(absoluteDirectory));
        return new(normalized, Path.Combine(normalized, DefaultFileName));
    }

    public static StorageRoot ForSettingsFile(string absoluteFile)
    {
        if (string.IsNullOrWhiteSpace(absoluteFile) || !Path.IsPathFullyQualified(absoluteFile) ||
            Path.EndsInDirectorySeparator(absoluteFile) || Path.GetFileName(absoluteFile) is "" or "." or "..")
            throw new ArgumentException("Settings file must be an absolute file path.", nameof(absoluteFile));
        var normalized = Path.GetFullPath(absoluteFile);
        var directory = Path.GetDirectoryName(normalized);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(Path.GetFileName(normalized)))
            throw new ArgumentException("Settings file must include a parent directory and file name.", nameof(absoluteFile));
        return new(Path.TrimEndingDirectorySeparator(directory), normalized);
    }
}

/// Validates storage CLI switches and selects a StorageRoot from explicit flags or OS identity probes.
public sealed class SettingsStorageOptions
{
    public const int ErrorInsufficientBuffer = 122;
    public const int AppModelErrorNoPackage = 15700;

    bool disabled;
    string? explicitPath;

    public bool IsDisabled => disabled;
    public string? ExplicitPath => explicitPath;

    public void Disable()
    {
        if (disabled) throw new FormatException("Duplicate --no-settings option.");
        if (explicitPath != null) throw new FormatException("--no-settings and --settings cannot be used together.");
        disabled = true;
    }

    public void SetPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new FormatException("--settings requires a file path.");
        if (disabled) throw new FormatException("--no-settings and --settings cannot be used together.");
        if (explicitPath != null) throw new FormatException("Duplicate --settings option.");
        explicitPath = path;
    }

    public StorageRoot? Resolve(
        string launchWorkingDirectory,
        Func<int> getPackageFullNameError,
        Func<string> getPackagedLocalPath,
        Func<string?> getLocalApplicationData)
    {
        if (disabled) return null;

        if (explicitPath != null)
        {
            if (string.IsNullOrWhiteSpace(launchWorkingDirectory) || !Path.IsPathFullyQualified(launchWorkingDirectory))
                throw new ArgumentException("Launch working directory must be an absolute path.", nameof(launchWorkingDirectory));
            if (Path.EndsInDirectorySeparator(explicitPath) || Path.GetFileName(explicitPath) is "" or "." or "..")
                throw new ArgumentException("Settings path must point to a file, not a directory.");
            return StorageRoot.ForSettingsFile(Path.GetFullPath(explicitPath, launchWorkingDirectory));
        }

        int status = getPackageFullNameError();
        if (status == ErrorInsufficientBuffer)
        {
            string localPath;
            try { localPath = getPackagedLocalPath(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { throw new IOException($"Cannot resolve packaged LocalState directory: {ex.Message}", ex); }
            if (string.IsNullOrWhiteSpace(localPath) || !Path.IsPathFullyQualified(localPath))
                throw new IOException("Packaged LocalState directory is unavailable.");
            return StorageRoot.InDirectory(localPath);
        }
        if (status == AppModelErrorNoPackage)
        {
            var localAppData = getLocalApplicationData();
            if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathFullyQualified(localAppData))
                throw new IOException("Local application data directory is unavailable.");
            return StorageRoot.InDirectory(Path.Combine(localAppData, "Porchlight"));
        }
        throw new IOException($"Cannot determine Windows package identity (error {status}).");
    }
}
