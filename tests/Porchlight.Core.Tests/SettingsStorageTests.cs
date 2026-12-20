using Microsoft.VisualStudio.TestTools.UnitTesting;
using Porchlight.Core.Configuration;

namespace Porchlight.Core.Tests;

[TestClass]
public class SettingsStorageTests
{
    [TestMethod]
    public void InDirectoryAndForSettingsFileNormalizeAbsolutePathsWithoutIo()
    {
        var missingDir = Path.Combine(Path.GetTempPath(), "porchlight-nonexistent-" + Guid.NewGuid().ToString("N"));
        var fromDir = StorageRoot.InDirectory(missingDir + Path.DirectorySeparatorChar + "sub" + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar);
        Assert.AreEqual(Path.GetFullPath(missingDir), fromDir.DirectoryPath);
        Assert.AreEqual(Path.Combine(Path.GetFullPath(missingDir), "settings.toml"), fromDir.SettingsPath);
        Assert.IsFalse(Directory.Exists(missingDir));

        var customFile = Path.Combine(missingDir, "nested", "custom.toml");
        var fromFile = StorageRoot.ForSettingsFile(customFile);
        Assert.AreEqual(Path.Combine(Path.GetFullPath(missingDir), "nested"), fromFile.DirectoryPath);
        Assert.AreEqual(Path.GetFullPath(customFile), fromFile.SettingsPath);
        Assert.IsFalse(Directory.Exists(missingDir));

        Assert.ThrowsExactly<ArgumentException>(() => StorageRoot.InDirectory("relative/dir"));
        Assert.ThrowsExactly<ArgumentException>(() => StorageRoot.InDirectory(""));
        Assert.ThrowsExactly<ArgumentException>(() => StorageRoot.ForSettingsFile("relative/settings.toml"));
        Assert.ThrowsExactly<ArgumentException>(() => StorageRoot.ForSettingsFile(missingDir + Path.DirectorySeparatorChar));
        Assert.ThrowsExactly<ArgumentException>(() => StorageRoot.ForSettingsFile(Path.GetPathRoot(missingDir)!));
    }

    [TestMethod]
    public void ExplicitStorageFlagsTakePrecedenceAndRejectDuplicatesOrConflicts()
    {
        var noSettings = new SettingsStorageOptions();
        noSettings.Disable();
        Assert.IsNull(noSettings.Resolve(
            @"C:\work",
            () => throw new AssertFailedException("Package probe must not run for --no-settings."),
            () => throw new AssertFailedException("Packaged path probe must not run."),
            () => throw new AssertFailedException("Unpackaged path probe must not run.")));

        Assert.ThrowsExactly<FormatException>(() => noSettings.Disable());
        Assert.ThrowsExactly<FormatException>(() => noSettings.SetPath("profile.toml"));

        var explicitPath = new SettingsStorageOptions();
        explicitPath.SetPath(@"profiles\work.toml");
        Assert.ThrowsExactly<FormatException>(() => explicitPath.SetPath("other.toml"));
        Assert.ThrowsExactly<FormatException>(() => explicitPath.Disable());

        var resolved = explicitPath.Resolve(
            @"C:\work\subdir",
            () => throw new AssertFailedException("Package probe must not run for --settings."),
            () => throw new AssertFailedException("Packaged path probe must not run."),
            () => throw new AssertFailedException("Unpackaged path probe must not run."));
        Assert.IsNotNull(resolved);
        Assert.AreEqual(@"C:\work\subdir\profiles", resolved.DirectoryPath);
        Assert.AreEqual(@"C:\work\subdir\profiles\work.toml", resolved.SettingsPath);
    }

    [TestMethod]
    public void DefaultResolutionSelectsPackagedOrUnpackagedAndFailsClosed()
    {
        const int ERROR_INSUFFICIENT_BUFFER = 122;
        const int APPMODEL_ERROR_NO_PACKAGE = 15700;
        const int ERROR_ACCESS_DENIED = 5;
        var options = new SettingsStorageOptions();

        var packaged = options.Resolve(
            @"C:\work",
            () => ERROR_INSUFFICIENT_BUFFER,
            () => @"C:\Users\alice\AppData\Local\Packages\Porchlight_abc\LocalState",
            () => throw new AssertFailedException("Unpackaged probe must not run when packaged."));
        Assert.IsNotNull(packaged);
        Assert.AreEqual(@"C:\Users\alice\AppData\Local\Packages\Porchlight_abc\LocalState", packaged.DirectoryPath);
        Assert.AreEqual(@"C:\Users\alice\AppData\Local\Packages\Porchlight_abc\LocalState\settings.toml", packaged.SettingsPath);

        var unpackaged = options.Resolve(
            @"C:\work",
            () => APPMODEL_ERROR_NO_PACKAGE,
            () => throw new AssertFailedException("Packaged probe must not run when unpackaged."),
            () => @"C:\Users\alice\AppData\Local");
        Assert.IsNotNull(unpackaged);
        Assert.AreEqual(@"C:\Users\alice\AppData\Local\Porchlight", unpackaged.DirectoryPath);
        Assert.AreEqual(@"C:\Users\alice\AppData\Local\Porchlight\settings.toml", unpackaged.SettingsPath);

        // Unexpected identity error must fail closed without falling back to unpackaged.
        Assert.ThrowsExactly<IOException>(() => options.Resolve(
            @"C:\work",
            () => ERROR_ACCESS_DENIED,
            () => throw new AssertFailedException("Packaged probe must not run on unexpected identity error."),
            () => throw new AssertFailedException("Unpackaged probe must not run on unexpected identity error.")));

        // Packaged LocalPath failure must fail closed without redirecting to unpackaged.
        Assert.ThrowsExactly<IOException>(() => options.Resolve(
            @"C:\work",
            () => ERROR_INSUFFICIENT_BUFFER,
            () => throw new InvalidOperationException("ApplicationData unavailable"),
            () => throw new AssertFailedException("Must never fall back to unpackaged when packaged lookup fails.")));

        Assert.ThrowsExactly<IOException>(() => options.Resolve(
            @"C:\work",
            () => ERROR_INSUFFICIENT_BUFFER,
            () => "",
            () => throw new AssertFailedException("Must never fall back to unpackaged when packaged LocalPath is empty.")));

        Assert.ThrowsExactly<IOException>(() => options.Resolve(
            @"C:\work",
            () => APPMODEL_ERROR_NO_PACKAGE,
            () => throw new AssertFailedException("Packaged probe must not run when unpackaged."),
            () => ""));
    }

    [TestMethod]
    public void ExplicitSettingsPathSupportsAbsoluteRootFileAndRejectsDirectories()
    {
        var rootFile = StorageRoot.ForSettingsFile(@"C:\settings.toml");
        Assert.AreEqual(@"C:\", rootFile.DirectoryPath);
        Assert.AreEqual(@"C:\settings.toml", rootFile.SettingsPath);

        var absolute = new SettingsStorageOptions();
        absolute.SetPath(@"D:\portable\porchlight.toml");
        var resolved = absolute.Resolve(
            @"C:\work",
            () => throw new AssertFailedException("No OS probes for explicit path."),
            () => throw new AssertFailedException("No OS probes for explicit path."),
            () => throw new AssertFailedException("No OS probes for explicit path."));
        Assert.AreEqual(@"D:\portable", resolved!.DirectoryPath);
        Assert.AreEqual(@"D:\portable\porchlight.toml", resolved.SettingsPath);

        foreach (var bad in new[] { ".", "..", @"sub\", @"C:\dir\" })
        {
            var dirOpt = new SettingsStorageOptions();
            dirOpt.SetPath(bad);
            Assert.ThrowsExactly<ArgumentException>(() => dirOpt.Resolve(
                @"C:\work", () => 0, () => "", () => ""));
        }
    }
}
