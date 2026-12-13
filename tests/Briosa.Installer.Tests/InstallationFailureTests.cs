using System.Security.Principal;
using Briosa.Installer.Cli;
using Briosa.Installer.Core;

namespace Briosa.Installer.Tests;

public sealed class InstallationFailureTests
{
    [Fact]
    public async Task StandaloneBootstrapCanRefreshAndManagedPayloadCannot()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var feed = new SignedFeed();
        var installer = feed.AddInstaller("1.0.0");
        feed.Publish();
        var store = new PackageStore(feed.StorePath);
        var installed = await store.InstallAsync(feed.Settings, CatalogComponent.Installer, installer.Id, feed.Hash);
        var managed = Path.Combine(installed.Directory, "payload");
        Assert.True(BootstrapUpdater.HasParentReceipt(managed + Path.DirectorySeparatorChar));
        var refused = await Assert.ThrowsAsync<ManagementException>(() =>
            BootstrapUpdater.RefreshAsync(store, installer.Id, Path.Combine(managed, "Briosa.Launcher.exe")));
        Assert.Equal(ManagementError.InvalidInput, refused.Code);

        var folder = Directory.CreateDirectory(Path.Combine(feed.Root, "portable")).FullName;
        InstallerJson.Write(Path.Combine(folder, "manifest.json"), new { component = "installer" });
        var original = Path.Combine(folder, "Briosa.Launcher.exe");
        await File.WriteAllTextAsync(original, "inert");

        await BootstrapUpdater.RefreshAsync(store, installer.Id, original);
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(managed, "Briosa.Launcher.exe")),
            await File.ReadAllBytesAsync(original));
    }

    [Fact]
    public async Task RefreshAtAnUnmappedDriveRootReachesTheManifestRead()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A missing drive has no parent receipt and no manifest. Never map a drive or write to its root.
        var root = "ZYXWVUTSRQPONMLKJIHGFEDCBA".Select(letter => letter + @":\")
            .Except(Directory.GetLogicalDrives(), StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (root is null) return;
        using var feed = new SignedFeed();
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            BootstrapUpdater.RefreshAsync(new PackageStore(feed.StorePath), "briosa-installer-1.0.0-win-x64",
                Path.Combine(root, "Briosa.Launcher.exe")));
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"Z:\")]
    [InlineData(@"\\server\share\")]
    public void PortableRootHasNoParentReceipt(string root)
    {
        if (OperatingSystem.IsWindows()) Assert.False(BootstrapUpdater.HasParentReceipt(root));
    }

    private sealed class ResetBody() : MemoryStream([1])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == 0 ? base.ReadAsync(buffer, cancellationToken) :
                ValueTask.FromException<int>(new IOException("Read failed.",
                    new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LostDownloadIsReportedByInstallRepairAndCli(bool repair, bool resetDuringBody)
    {
        using var feed = new SignedFeed();
        var server = feed.AddServer("1.0.0");
        feed.Publish();
        using var handler = new InterruptedDownload(feed)
        {
            Download = () => resetDuringBody
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(new ResetBody()) }
                : throw new HttpRequestException("Connection refused.")
        };
        var settings = feed.Settings with { ServerCatalog = "https://packages.example.test/catalog.json" };
        var store = new PackageStore(feed.StorePath, handler: handler);
        if (repair)
            await new PackageStore(feed.StorePath).InstallAsync(feed.Settings, CatalogComponent.Server, server.Id, feed.Hash);

        var failure = await Assert.ThrowsAsync<ManagementException>(() =>
            store.InstallAsync(settings, CatalogComponent.Server, server.Id, feed.Hash, repair));
        Assert.Equal(ManagementError.SourceUnavailable, failure.Code);
        Assert.Equal(1, handler.Downloads);

        var config = Path.Combine(feed.Root, "settings.json");
        await File.WriteAllTextAsync(config, SettingsCodec.Serialize(settings));
        using var error = new StringWriter();
        var exit = await ManagementCommands.RunAsync(
            ["packages", repair ? "repair" : "install", "--config", config, "--store", feed.StorePath,
             "--component", "server", "--id", server.Id, "--catalog-sha256", feed.Hash, "--yes"],
            TextWriter.Null, error, default, null, handler);
        Assert.Equal(6, exit);
        Assert.StartsWith("SourceUnavailable:", error.ToString());
        Assert.Equal(2, handler.Downloads);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(feed.StorePath, "transactions")));
        if (repair) await store.VerifyAsync(server.Id);
        else Assert.Empty(store.List());
    }

    [Theory]
    [InlineData(ManagementError.SourceUnavailable)]
    [InlineData(ManagementError.Cancelled)]
    [InlineData(ManagementError.TimedOut)]
    [InlineData(ManagementError.AccessDenied)]
    [InlineData(ManagementError.IntegrityFailure)]
    public async Task DownloadPreservesDistinctOutcomes(ManagementError expected)
    {
        using var feed = new SignedFeed();
        var installer = feed.AddInstaller("1.0.0");
        feed.Publish();
        using var cancellation = new CancellationTokenSource();
        using var handler = new InterruptedDownload(feed)
        {
            Download = () =>
            {
                if (expected == ManagementError.Cancelled) cancellation.Cancel();
                return expected switch
                {
                    ManagementError.Cancelled or ManagementError.TimedOut => throw new OperationCanceledException(),
                    ManagementError.AccessDenied => new(System.Net.HttpStatusCode.Forbidden),
                    ManagementError.IntegrityFailure => new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([0]) },
                    _ => throw new HttpIOException(HttpRequestError.ResponseEnded, "Response ended.")
                };
            }
        };
        var store = new PackageStore(feed.StorePath, handler: handler);
        var settings = feed.Settings with { ServerCatalog = "https://packages.example.test/catalog.json" };
        var failure = await Assert.ThrowsAsync<ManagementException>(() =>
            store.InstallAsync(settings, CatalogComponent.Installer, installer.Id, feed.Hash, token: cancellation.Token));
        Assert.Equal(expected, failure.Code);
        Assert.Equal(1, handler.Downloads);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task DownloadDoesNotClassifyLocalIoAsSourceUnavailable()
    {
        using var feed = new SignedFeed();
        var server = feed.AddServer("1.0.0");
        using var handler = new InterruptedDownload(feed)
        {
            Download = () => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([1]) }
        };
        using var transport = new SourceTransport(new SourceSettings("https://packages.example.test/catalog.json"), handler: handler);
        var failure = new IOException("Local progress output failed.");
        var reported = await Assert.ThrowsAsync<IOException>(() =>
            transport.DownloadAsync(server.Artifact, Path.Combine(feed.Root, "download.zip"), new FailingProgress(failure), default));
        Assert.Same(failure, reported);
        Assert.Equal(1, handler.Downloads);

        // An existing local destination fails before any request.
        await Assert.ThrowsAsync<IOException>(() =>
            transport.DownloadAsync(server.Artifact, Path.Combine(feed.Root, "download.zip"), null, default));
        Assert.Equal(1, handler.Downloads);
    }

    [Fact]
    public async Task AReadErrorFromALocalPackageIsNotAConnectionFailure()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var feed = new SignedFeed();
        var artifact = feed.AddServer("1.0.0").Artifact;
        using var transport = new SourceTransport(new SourceSettings(feed.CatalogPath));
        // Permit the second open, then make the first read fail on a locked byte.
        using (var file = new FileStream(transport.Location(artifact.Path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            file.Lock(0, 1);
            await Assert.ThrowsAsync<IOException>(() =>
                transport.DownloadAsync(artifact, Path.Combine(feed.Root, "locked.zip"), null, default));
        }
        await transport.DownloadAsync(artifact, Path.Combine(feed.Root, "unlocked.zip"), null, default);
    }

    private sealed class FailingProgress(IOException failure) : IProgress<long>
    {
        public void Report(long value) => throw failure;
    }

    [Fact]
    public void ReadOnlyLockIsAccessDeniedAndContentionIsStillStoreBusy()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var feed = new SignedFeed();
        var store = new PackageStore(feed.StorePath);
        store.Recover();
        var path = Path.Combine(feed.StorePath, "store.lock");
        var original = File.GetAttributes(path);
        try
        {
            File.SetAttributes(path, original | FileAttributes.ReadOnly);
            Assert.Equal(ManagementError.AccessDenied, Assert.Throws<ManagementException>(() => store.Recover()).Code);
        }
        finally { File.SetAttributes(path, original); }

        using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(ManagementError.StoreBusy, Assert.Throws<ManagementException>(() => store.Recover()).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void NonAdministratorCannotAssignTheMachineStoreOwner(bool file)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return;
        using var feed = new SignedFeed();
        var path = Path.Combine(feed.Root, "protected");
        if (file) File.WriteAllText(path, "inert");
        var failure = Assert.Throws<ManagementException>(() =>
        {
            if (file) WindowsStoreProtection.SealFile(path);
            else WindowsStoreProtection.EnsureDirectory(path);
        });
        Assert.Equal(ManagementError.AccessDenied, failure.Code);

        if (!file)
        {
            Directory.CreateDirectory(path);
            var directoryFailure = Assert.Throws<ManagementException>(() => WindowsStoreProtection.SealTree(path));
            Assert.Equal(ManagementError.AccessDenied, directoryFailure.Code);
        }
    }
}
