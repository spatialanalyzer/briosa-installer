using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Briosa.Installer.Core;

public sealed record PackageReceipt(int SchemaVersion, CatalogPackage Package, string CatalogSha256,
    PublisherProof Publisher, DateTimeOffset InstalledAt, Dictionary<string, string> Files)
{
    public void RequireSameArtifact(CatalogPackage candidate, PublisherProof publisher)
    {
        // A newly signed catalog can move files within the publisher's mirror.
        // Keep all other metadata, including the optional provenance, in the comparison.
        static CatalogPackage Identity(CatalogPackage package) => package with
        {
            Id = package.Component == CatalogComponent.Installer ? package.Id.ToUpperInvariant() : package.Id,
            Artifact = package.Artifact with { Path = "" },
            Provenance = package.Provenance is null ? null : package.Provenance with { Path = "" }
        };
        if (Publisher.Fingerprint != publisher.Fingerprint || Identity(Package) != Identity(candidate))
            throw new ManagementException(ManagementError.IntegrityFailure);
    }
}
public sealed record InstalledPackage(PackageReceipt Receipt, string Directory)
{
    public string Id => Receipt.Package.Id;
    public string Version => Receipt.Package.Version;
    public string Target => Receipt.Package.TargetDisplay;
    public string Component => Receipt.Package.ComponentName;
    public bool HasControlCenter => Receipt.Package.Component == CatalogComponent.Server &&
        Receipt.Files.ContainsKey("Briosa.ControlCenter.exe");
}
public sealed record PackageProgress(string Phase, long Bytes = 0, long Total = 0);
public sealed record RecoveryJournal(string Id, string Operation);

public sealed class PackageStore
{
    public static string UserRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Briosa", "Packages");
    public static string MachineRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Briosa", "Packages");
    public string Root { get; }
    private readonly ICredentialStore? credentials;
    private readonly HttpMessageHandler? handler;
    private readonly IInstallationRegistry? installationRegistry;
    public PackageStore(string? root = null, ICredentialStore? credentials = null, HttpMessageHandler? handler = null,
        IInstallationRegistry? installationRegistry = null)
    { Root = Path.GetFullPath(root ?? UserRoot); this.credentials = credentials; this.handler = handler; this.installationRegistry = installationRegistry; }
    private string Products => SafeFiles.Child(Root, "products");
    private string Transactions => SafeFiles.Child(Root, "transactions");
    private bool IsMachineStore => Root.TrimEnd('\\', '/').Equals(MachineRoot, StringComparison.OrdinalIgnoreCase);
    private string Product(string id)
    {
        if (!ReleaseCatalogCodec.IsSafeReference(id) || id.Contains('/') || id.Length > 200) throw new ManagementException(ManagementError.InvalidInput);
        return SafeFiles.Child(Products, id);
    }
    private IDisposable Lock()
    {
        SafeFiles.NoLinks(Root);
        if (IsMachineStore && OperatingSystem.IsWindows())
        {
            WindowsStoreProtection.EnsureDirectory(Path.GetDirectoryName(Root)!);
            WindowsStoreProtection.EnsureDirectory(Root);
            WindowsStoreProtection.EnsureDirectory(Products);
            WindowsStoreProtection.EnsureDirectory(Transactions);
        }
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Products);
        Directory.CreateDirectory(Transactions);
        SafeFiles.NoLinks(Products); SafeFiles.NoLinks(Transactions);
        try { return new FileStream(Path.Combine(Root, "store.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new ManagementException(ManagementError.StoreBusy); }
    }
    private bool HasProducts()
    {
        SafeFiles.NoLinks(Products);
        if (!Directory.Exists(Products)) return false;
        if (IsMachineStore && OperatingSystem.IsWindows())
        {
            foreach (var folder in new[] { Path.GetDirectoryName(Root)!, Root, Products })
                WindowsStoreProtection.Validate(new DirectoryInfo(folder).GetAccessControl());
        }
        return true;
    }
    private string? FindDirectory(string id)
    {
        _ = Product(id);
        if (!HasProducts()) return null;
        // Preserve the actual directory spelling, even for case-sensitive test stores.
        var matches = Directory.EnumerateDirectories(Products)
            .Where(path => string.Equals(Path.GetFileName(path), id, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matches.Length > 1) throw new ManagementException(ManagementError.InvalidManifest);
        return matches.SingleOrDefault();
    }
    private InstalledPackage ReadPackage(string directory)
    {
        var path = Path.Combine(directory, "receipt.json");
        SafeFiles.NoLinks(directory);
        if (IsMachineStore && OperatingSystem.IsWindows()) WindowsStoreProtection.ValidateTree(directory);
        try
        {
            SafeFiles.NoLinks(path);
            return ReadReceipt(directory, InstallerJson.Read<PackageReceipt>(path, 8 * 1024 * 1024));
        }
        catch (Exception error) when (IsDamagedProduct(error))
        { throw ManagementException.InvalidReceipt(); }
    }

    // Invalid UTF-8 or unpaired surrogates in JSON property names can throw
    // InvalidOperationException when the decoded name is first accessed.
    private static bool IsDamagedProduct(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or
        ManagementException { Code: ManagementError.InvalidInput or ManagementError.InvalidManifest or
            ManagementError.LimitExceeded or ManagementError.IntegrityFailure };

    private static InstalledPackage ReadReceipt(string directory, PackageReceipt receipt)
    {
        static bool IsDigest(string? digest) => digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit);
        static bool IsArtifact(ArtifactReference? file) =>
            file is { Size: > 0 } && IsDigest(file.Sha256) && ReleaseCatalogCodec.IsSafeReference(file.Path);
        var package = receipt.Package;
        if (receipt.SchemaVersion != 1 || package is null || receipt.Files is null ||
            !string.Equals(package.Id, Path.GetFileName(directory), package.Component == CatalogComponent.Installer
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            !ReleaseCatalogCodec.IsValidVersion(package.Version) || package.RuntimeIdentifier != "win-x64" ||
            !IsArtifact(package.Artifact) || (package.Provenance is not null && !IsArtifact(package.Provenance)) ||
            (package.Component == CatalogComponent.Server && (package.Provenance is null || package.SpatialAnalyzerTarget is null)) ||
            (package.Component == CatalogComponent.Installer && package.SpatialAnalyzerTarget is not null) ||
            !IsDigest(receipt.Publisher?.Fingerprint) || !IsDigest(receipt.CatalogSha256) ||
            receipt.Files.Any(file => !IsDigest(file.Value) || !ReleaseCatalogCodec.IsSafeReference(file.Key)) ||
            receipt.Files.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != receipt.Files.Count)
            throw new ManagementException(ManagementError.InvalidManifest);
        _ = ReleaseCatalogCodec.ManagedArtifactName(package);
        if (package.Component == CatalogComponent.Installer)
            receipt = receipt with { Files = new(receipt.Files, StringComparer.OrdinalIgnoreCase) };
        if (!receipt.Files.ContainsKey("manifest.json") ||
            (package.Component == CatalogComponent.Server
                ? !receipt.Files.ContainsKey("Briosa.Server.exe") || !receipt.Files.ContainsKey("Briosa.Worker.exe")
                : !receipt.Files.ContainsKey("Briosa.Installer.exe") || !receipt.Files.ContainsKey("Briosa.Installer.Cli.exe") ||
                  !receipt.Files.ContainsKey("Briosa.Launcher.exe")))
            throw new ManagementException(ManagementError.InvalidManifest);
        return new(receipt, directory);
    }
    internal InstalledPackage GetPackage(string id) =>
        ReadPackage(FindDirectory(id) ?? throw new ManagementException(ManagementError.PackageNotFound));
    private InstalledPackage GetInstaller(string id)
    {
        var package = GetPackage(id);
        return package.Receipt.Package.Component == CatalogComponent.Installer ? package
            : throw new ManagementException(ManagementError.PackageNotFound);
    }
    public IReadOnlyList<InstalledPackage> List()
    {
        if (!HasProducts()) return [];
        var result = new List<InstalledPackage>();
        foreach (var directory in Directory.EnumerateDirectories(Products))
        {
            try { result.Add(ReadPackage(directory)); }
            catch (ManagementException error) when (error.Code == ManagementError.InvalidManifest)
            {
                // Inventory cannot establish this product's identity. Direct operations
                // still surface the damaged receipt and removal by known ID stays available.
            }
        }
        return result.OrderBy(p => p.Target, StringComparer.Ordinal).ThenBy(p => p.Version, StringComparer.Ordinal).ToList();
    }
    public async Task VerifyAsync(string id, CancellationToken token = default)
    {
        using var held = ReadLock();
        await VerifyUnlockedAsync(GetPackage(id), token).ConfigureAwait(false);
    }

    public async Task<string> ResolveControlCenterAsync(string id, CancellationToken token = default)
    {
        using var held = ReadLock();
        RequireRecovered();
        var product = GetPackage(id);
        if (!product.HasControlCenter) throw new ManagementException(ManagementError.InvalidInput);
        EnterprisePolicy.Load()?.ValidateInstalled(product.Receipt.Publisher.Fingerprint, Root);
        await VerifyUnlockedAsync(product, token).ConfigureAwait(false);
        return SafeFiles.Child(product.Directory, "payload/Briosa.ControlCenter.exe");
    }
    private IDisposable ReadLock()
    {
        SafeFiles.NoLinks(Root);
        try { return new FileStream(Path.Combine(Root, "store.lock"), FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { throw new ManagementException(ManagementError.PackageNotFound); }
        catch (DirectoryNotFoundException) { throw new ManagementException(ManagementError.PackageNotFound); }
        catch (IOException) { throw new ManagementException(ManagementError.StoreBusy); }
    }
    private static async Task VerifyUnlockedAsync(InstalledPackage product, CancellationToken token)
    {
        var payload = Path.Combine(product.Directory, "payload");
        var actual = SafeFiles.Files(payload).Select(p => Path.GetRelativePath(payload, p).Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!actual.SetEquals(product.Receipt.Files.Keys)) throw new ManagementException(ManagementError.IntegrityFailure);
        foreach (var (relative, expected) in product.Receipt.Files)
        {
            if (!ReleaseCatalogCodec.IsSafeReference(relative)) throw new ManagementException(ManagementError.InvalidManifest);
            await using var input = File.OpenRead(SafeFiles.Child(payload, relative));
            if (Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false)).ToLowerInvariant() != expected)
                throw new ManagementException(ManagementError.IntegrityFailure);
        }
    }
    public async Task<InstalledPackage> InstallAsync(InstallerSettings settings, CatalogComponent component, string id,
        string expectedCatalogHash, bool repair = false, IProgress<PackageProgress>? progress = null, CancellationToken token = default,
        Func<bool>? configurationStillMatches = null)
    {
        var source = settings.Source(component);
        EnterprisePolicy.Load()?.Validate(source, Root);
        using var held = Lock();
        RequireRecovered();
        var existing = FindDirectory(id) is { } directory ? ReadPackage(directory) : null;
        if (!repair && existing is not null) throw new ManagementException(ManagementError.AlreadyInstalled);
        if (repair && existing is null) throw new ManagementException(ManagementError.PackageNotFound);
        progress?.Report(new("Verifying catalog"));
        using var reader = new ReleaseCatalogClient(credentials: credentials);
        // The injectable handler is shared by the source transport for deterministic tests.
        using var testReader = handler is null ? null : new ReleaseCatalogClient(new BorrowedHandler(handler), credentials: credentials);
        var read = await (testReader ?? reader).ReadAsync(settings, component, token).ConfigureAwait(false);
        if (read is CatalogResult<CatalogSnapshot>.Failure failure) throw new ManagementException(failure.Error.Code switch
        {
            CatalogError.Expired => ManagementError.ExpiredCatalog,
            CatalogError.VerificationFailed => ManagementError.InvalidSignature,
            CatalogError.AuthenticationRequired => ManagementError.AuthenticationRequired,
            CatalogError.PolicyDenied => ManagementError.PolicyDenied,
            CatalogError.Cancelled => ManagementError.Cancelled,
            CatalogError.TimedOut => ManagementError.TimedOut,
            _ => ManagementError.SourceUnavailable,
        });
        var catalog = ((CatalogResult<CatalogSnapshot>.Success)read).Value;
        if (catalog.Publisher is null) throw new ManagementException(ManagementError.UntrustedPublisher);
        if (catalog.ContentSha256 != expectedCatalogHash) throw new ManagementException(ManagementError.InvalidInput);
        var package = catalog.Packages.SingleOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ManagementException(ManagementError.PackageNotFound);
        existing?.Receipt.RequireSameArtifact(package, catalog.Publisher);
        _ = ReleaseCatalogCodec.ManagedArtifactName(package);
        // A repair keeps the original directory spelling.
        id = existing is null ? package.Id : Path.GetFileName(existing.Directory);
        var destination = Product(id);
        var historyPath = Path.Combine(Root, "catalog-history.json");
        var history = File.Exists(historyPath) ? InstallerJson.Read<Dictionary<string, long>>(historyPath) : [];
        var historyKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.Catalog + "\n" + catalog.Publisher.Fingerprint)));
        if (history.TryGetValue(historyKey, out var issued) && issued > catalog.Publisher.IssuedAt) throw new ManagementException(ManagementError.CatalogRollback);
        history[historyKey] = catalog.Publisher.IssuedAt;
        InstallerJson.Write(historyPath, history);
        if (IsMachineStore && OperatingSystem.IsWindows()) WindowsStoreProtection.SealFile(historyPath);
        var transaction = SafeFiles.Child(Transactions, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(transaction);
        InstallerJson.Write(Path.Combine(transaction, "journal.json"), new RecoveryJournal(id, repair ? "repair" : "install"));
        var staged = Path.Combine(transaction, "new");
        Directory.CreateDirectory(staged);
        var committed = false;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(30));
            using var transport = new SourceTransport(source, credentials, handler);
            var archive = Path.Combine(transaction, "package.zip");
            progress?.Report(new("Downloading and verifying package", 0, package.Artifact.Size));
            await transport.DownloadAsync(package.Artifact, archive,
                progress is null ? null : new InlineProgress<long>(value => progress.Report(new("Downloading package", value, package.Artifact.Size))), deadline.Token).ConfigureAwait(false);
            string? provenance = null;
            if (package.Provenance is not null)
            {
                if (package.Provenance.Size > 1024 * 1024) throw new ManagementException(ManagementError.LimitExceeded);
                provenance = Path.Combine(transaction, "provenance.json");
                await transport.DownloadAsync(package.Provenance, provenance, null, deadline.Token).ConfigureAwait(false);
            }
            if (IsMachineStore && OperatingSystem.IsWindows())
            {
                WindowsStoreProtection.SealTree(transaction);
                await using var verifiedInput = File.OpenRead(archive);
                if (Convert.ToHexString(await SHA256.HashDataAsync(verifiedInput, deadline.Token).ConfigureAwait(false)).ToLowerInvariant() != package.Artifact.Sha256)
                    throw new ManagementException(ManagementError.IntegrityFailure);
            }
            progress?.Report(new("Validating package contents"));
            var files = await PackageArchive.ExtractAsync(archive, Path.Combine(staged, "payload"), package, provenance, deadline.Token).ConfigureAwait(false);
            // Released launchers compare the signed ID and directory case-sensitively.
            // For a case-only rename of the same installer, keep the original package
            // and its matching catalog proof together. The new download was verified above.
            var receipt = existing is not null && package.Component == CatalogComponent.Installer &&
                existing.Id != package.Id
                ? existing.Receipt with { InstalledAt = DateTimeOffset.UtcNow, Files = files }
                : new PackageReceipt(1, package, catalog.ContentSha256, catalog.Publisher, DateTimeOffset.UtcNow, files);
            InstallerJson.Write(Path.Combine(staged, "receipt.json"), receipt);
            if (IsMachineStore && OperatingSystem.IsWindows()) WindowsStoreProtection.SealTree(staged);
            deadline.Token.ThrowIfCancellationRequested();
            if (configurationStillMatches is not null && !configurationStillMatches()) throw new ManagementException(ManagementError.InvalidInput);
            EnterprisePolicy.Load()?.Validate(source, Root);
            SafeFiles.NoLinks(destination);
            progress?.Report(new("Committing package"));
            // Cancellation ends at the commit boundary; the following renames complete or recover.
            if (existing is not null)
            {
                // Windows cannot rename a parent while these probe handles are open.
                // Close the probes immediately before the rename; rename itself may reject new users.
                using (SafeFiles.LockFiles(destination)) { }
                try { Directory.Move(destination, Path.Combine(transaction, "old")); }
                catch (IOException) { throw new ManagementException(ManagementError.InUse); }
            }
            try { Directory.Move(staged, destination); committed = true; }
            catch
            {
                if (existing is not null && !Directory.Exists(destination)) Directory.Move(Path.Combine(transaction, "old"), destination);
                throw;
            }
            progress?.Report(new("Package installed"));
            var installed = new InstalledPackage(receipt, destination);
            if (package.Component == CatalogComponent.Server)
                installationRegistry?.Write(IsMachineStore, InstallationRegistration.From(installed));
            return installed;
        }
        catch (OperationCanceledException) { throw new ManagementException(token.IsCancellationRequested ? ManagementError.Cancelled : ManagementError.TimedOut); }
        finally
        {
            if (committed || !Directory.Exists(Path.Combine(transaction, "old")))
                try { SafeFiles.DeleteTree(Transactions, transaction); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* A complete package remains usable; Recover cleans retained transaction files. */ }
        }
    }
    public void Remove(string id)
    {
        EnterprisePolicy.Load()?.ValidateScope(Root);
        using var held = Lock();
        RequireRecovered();
        var destination = FindDirectory(id) ?? throw new ManagementException(ManagementError.PackageNotFound);
        id = Path.GetFileName(destination);
        var activePath = Path.Combine(Root, "active-installer.json");
        if (File.Exists(activePath) && string.Equals(InstallerJson.Read<ActiveInstaller>(activePath).Id, id, StringComparison.OrdinalIgnoreCase))
            throw new ManagementException(ManagementError.InUse);
        var transaction = SafeFiles.Child(Transactions, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(transaction);
        InstallerJson.Write(Path.Combine(transaction, "journal.json"), new RecoveryJournal(id, "remove"));
        try
        {
            using (SafeFiles.LockFiles(destination)) { }
            try { Directory.Move(destination, Path.Combine(transaction, "old")); }
            catch (IOException) { throw new ManagementException(ManagementError.InUse); }
            installationRegistry?.Remove(IsMachineStore, InstallationRegistration.IdFor(destination));
            SafeFiles.DeleteTree(Transactions, transaction);
        }
        catch
        {
            if (!Directory.Exists(Path.Combine(transaction, "old"))) SafeFiles.DeleteTree(Transactions, transaction);
            throw;
        }
    }
    private void RequireRecovered()
    { if (Directory.EnumerateDirectories(Transactions).Any()) throw new ManagementException(ManagementError.RecoveryRequired); }
    public void Recover()
    {
        EnterprisePolicy.Load()?.ValidateScope(Root);
        using var held = Lock();
        foreach (var transaction in Directory.EnumerateDirectories(Transactions))
        {
            if (!Guid.TryParseExact(Path.GetFileName(transaction), "N", out _)) throw new ManagementException(ManagementError.RecoveryRequired);
            SafeFiles.NoLinks(transaction);
            var journalPath = Path.Combine(transaction, "journal.json");
            if (!File.Exists(journalPath)) { SafeFiles.DeleteTree(Transactions, transaction); continue; }
            var journal = InstallerJson.Read<RecoveryJournal>(journalPath);
            if (journal.Operation is not ("install" or "repair" or "remove")) throw new ManagementException(ManagementError.RecoveryRequired);
            var destination = Product(journal.Id);
            var old = Path.Combine(transaction, "old");
            if (journal.Operation == "repair" && !Directory.Exists(destination) && Directory.Exists(old))
            {
                SafeFiles.NoLinks(destination); _ = SafeFiles.Files(old);
                Directory.Move(old, destination);
            }
            SafeFiles.DeleteTree(Transactions, transaction);
        }
        ReconcileRegistrations();
    }
    public void RegisterInstallations()
    {
        EnterprisePolicy.Load()?.ValidateScope(Root);
        using var held = Lock();
        RequireRecovered();
        ReconcileRegistrations();
    }
    private void ReconcileRegistrations()
    {
        if (installationRegistry is null) return;
        var installed = new List<InstallationRegistration>();
        foreach (var package in List().Where(p => p.Receipt.Package.Component == CatalogComponent.Server))
        {
            try { installed.Add(InstallationRegistration.From(package)); }
            catch (Exception error) when (IsDamagedProduct(error))
            {
                // Leave the damaged product unregistered. Registry writes and
                // store-wide policy checks must still report their own failures.
            }
        }
        foreach (var registration in installed) installationRegistry.Write(IsMachineStore, registration);
        foreach (var registration in installationRegistry.Read(IsMachineStore))
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(registration.ProductDirectory));
            if (string.Equals(parent, Path.GetFullPath(Products), StringComparison.OrdinalIgnoreCase) &&
                !installed.Any(p => p.InstallationId == registration.InstallationId))
                installationRegistry.Remove(IsMachineStore, registration.InstallationId);
        }
    }
    public Task ActivateInstallerAsync(string id, CancellationToken token = default) =>
        ActivateInstallerCoreAsync(id, null, token);

    public Task ActivateInstallerAsync(CatalogPackage reviewed, PublisherProof publisher, CancellationToken token = default) =>
        ActivateInstallerCoreAsync(reviewed.Id, (reviewed, publisher), token);

    private async Task ActivateInstallerCoreAsync(string id,
        (CatalogPackage Package, PublisherProof Publisher)? reviewed, CancellationToken token)
    {
        using var held = Lock();
        RequireRecovered();
        var package = GetPackage(id);
        if (reviewed is { } expected) package.Receipt.RequireSameArtifact(expected.Package, expected.Publisher);
        if (package.Receipt.Package.Component != CatalogComponent.Installer) throw new ManagementException(ManagementError.InvalidInput);
        EnterprisePolicy.Load()?.ValidateInstalled(package.Receipt.Publisher.Fingerprint, Root);
        await VerifyUnlockedAsync(package, token).ConfigureAwait(false);
        InstallerJson.Write(Path.Combine(Root, "active-installer.json"), new ActiveInstaller(1, package.Id));
        if (IsMachineStore && OperatingSystem.IsWindows()) WindowsStoreProtection.SealFile(Path.Combine(Root, "active-installer.json"));
    }
    // A completed conventional setup may supersede an older selection. Newer
    // selections and all immutable products stay intact; later explicit rollback
    // remains possible through ActivateInstallerAsync.
    public bool PreferBundledInstaller(string version)
    {
        if (!ReleaseVersion.IsValid(version)) throw new ManagementException(ManagementError.InvalidInput);
        SafeFiles.NoLinks(Root);
        if (!Directory.Exists(Root)) return false;
        using var held = Lock();
        RequireRecovered();
        var pointer = SafeFiles.Child(Root, "active-installer.json");
        SafeFiles.NoLinks(pointer);
        if (!File.Exists(pointer)) return false;
        var selected = InstallerJson.Read<ActiveInstaller>(pointer);
        if (selected.SchemaVersion != 1) throw new ManagementException(ManagementError.InvalidManifest);
        var package = GetInstaller(selected.Id);
        EnterprisePolicy.Load()?.ValidateInstalled(package.Receipt.Publisher.Fingerprint, Root);
        if (ReleaseVersion.Compare(package.Version, version) >= 0) return false;
        File.Delete(pointer);
        return true;
    }
    // Selection metadata is useful for UI status; launching still requires ResolveActiveInstallerAsync verification.
    public InstalledPackage? ReadInstallerSelection()
    {
        SafeFiles.NoLinks(Root);
        var pointer = Path.Combine(Root, "active-installer.json");
        if (!File.Exists(pointer)) return null;
        SafeFiles.NoLinks(pointer);
        using var held = ReadLock();
        var active = InstallerJson.Read<ActiveInstaller>(pointer);
        if (active.SchemaVersion != 1) throw new ManagementException(ManagementError.InvalidManifest);
        return GetInstaller(active.Id);
    }
    public async Task<string?> ResolveActiveInstallerAsync(CancellationToken token = default)
    {
        if (!Directory.Exists(Root)) return null;
        var pointer = Path.Combine(Root, "active-installer.json");
        if (!File.Exists(pointer)) return null;
        using var held = ReadLock();
        var active = InstallerJson.Read<ActiveInstaller>(pointer);
        if (active.SchemaVersion != 1) throw new ManagementException(ManagementError.InvalidManifest);
        var product = GetInstaller(active.Id);
        EnterprisePolicy.Load()?.ValidateInstalled(product.Receipt.Publisher.Fingerprint, Root);
        await VerifyUnlockedAsync(product, token).ConfigureAwait(false);
        var executable = product.Receipt.Files.Keys.Single(name =>
            name.Equals("Briosa.Installer.exe", StringComparison.OrdinalIgnoreCase));
        return SafeFiles.Child(product.Directory, "payload/" + executable);
    }
    public sealed record ActiveInstaller(int SchemaVersion, string Id);
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T> { public void Report(T value) => report(value); }
    private sealed class BorrowedHandler(HttpMessageHandler inner) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker invoker = new(inner, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => invoker.SendAsync(request, token);
        protected override void Dispose(bool disposing) { if (disposing) invoker.Dispose(); base.Dispose(disposing); }
    }
}
