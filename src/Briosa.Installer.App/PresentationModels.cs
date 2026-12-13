using Briosa.Installer.Core;

namespace Briosa.Installer.App;

public sealed record ServerRow(CatalogPackage Package, InstalledPackage? Installed, bool Available, bool Latest)
{
    public string Id => Package.Id;
    public string Version => Package.Version;
    public string Target => Package.TargetDisplay;
    public string Status => Installed is not null ? (Latest ? "Installed · latest in source" : "Installed") :
        Latest ? "Available · latest in source" : "Available";
    public string SizeDisplay => Available ? Package.SizeDisplay : "—";
    public string AccessibleName => $"Briosa server {Version}, SpatialAnalyzer {Target}, {Status}";
}
public sealed record DownloadedInstaller(InstalledPackage Package)
{
    public string Version => Package.Version;
    public string AccessibleName => $"Downloaded Briosa Installer {Version}";
}
public sealed record ActivityView(ActivityEntry Entry)
{
    public string Title => ActionTitle(Entry.Operation);
    public string Outcome => Entry.Outcome switch { "Succeeded" => "Completed", "Cancelled" => "Cancelled", _ => "Needs attention" };
    public string Time => Entry.Time.ToLocalTime().ToString("g");
    public string Context => Entry.Component is null ? "" :
        $"Briosa {(Entry.Component == "server" ? "server" : "Installer")} {Entry.Version}" +
        (Entry.Target is null ? "" : $" · SA {Entry.Target}");
    public string AccessibleName => string.Join(", ", new[] { Title, Context, Outcome, Time }.Where(value => value.Length > 0));
    public string Guidance => Operations.GetValueOrDefault(Entry.Operation).Domain switch
    {
        Domain.Registration when IsOutcome<SdkRegistrationError>(out var error) => SdkRegistrationException.MessageFor(error),
        Domain.Registration when IsOutcome<SdkRegistrationResultCode>(out var result) => SdkRegistrationResult.MessageFor(result),
        Domain.Settings when IsOutcome<ConfigurationError>(out var settings) => new ConfigurationFailure(settings).Message,
        Domain.Catalog when IsOutcome<CatalogError>(out var catalog) => new CatalogFailure(catalog).Message,
        Domain.Management when IsOutcome<ManagementError>(out var management) => ManagementException.MessageFor(management),
        _ when Entry.Outcome == "Succeeded" => "The operation completed.",
        _ when Entry.Outcome == "Cancelled" => "The operation was cancelled.",
        _ => "Review the operation in Settings. Export a support report if the issue continues.",
    };

    private bool IsOutcome<T>(out T value) where T : struct, Enum =>
        Enum.TryParse(Entry.Outcome, out value) && Enum.GetName(value) == Entry.Outcome;
    private enum Domain { General, Settings, Catalog, Management, Registration }

    // The CLI and the window use different casing for the same package operations.
    private static readonly Dictionary<string, (string Title, Domain Domain)> Operations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Settings.Save"] = ("Saved settings", Domain.Settings),
        ["Settings.Import"] = ("Imported settings", Domain.Settings),
        ["Settings.Load"] = ("Loaded settings", Domain.Settings),
        ["Settings.Test"] = ("Tested server source", Domain.Catalog),
        ["Settings.TestUpdater"] = ("Tested installer update source", Domain.Catalog),
        ["Credential.Settings"] = ("Changed source credentials", Domain.Settings),
        ["Publisher.Settings"] = ("Changed publisher approval", Domain.Settings),
        ["Credentials.Save"] = ("Saved source credential", Domain.Settings),
        ["Credentials.Remove"] = ("Removed source credential", Domain.Settings),
        ["Catalog.Read"] = ("Checked server source", Domain.Catalog),
        ["Installer.Check"] = ("Checked for installer updates", Domain.Catalog),
        ["Installer.Update"] = ("Prepared installer update", Domain.Management),
        ["Installer.Activate"] = ("Selected installer version", Domain.Management),
        ["Package.Install"] = ("Installed package", Domain.Management),
        ["Package.Verify"] = ("Verified package files", Domain.Management),
        ["ControlCenter.Open"] = ("Opened Control Center", Domain.Management),
        ["Package.Repair"] = ("Repaired package", Domain.Management),
        ["Package.Remove"] = ("Removed package", Domain.Management),
        ["Package.Recover"] = ("Recovered interrupted operations", Domain.Management),
        ["Package.Register"] = ("Registered installed servers", Domain.Management),
        ["Package.List"] = ("Refreshed local inventory", Domain.Management),
        ["Sdk.Inspect"] = ("Inspected SDK setup", Domain.General),
        ["Sdk.Register"] = ("Changed SDK registration", Domain.Registration),
        ["Support.Export"] = ("Exported support report", Domain.General)
    };

    public static string ActionTitle(string code) =>
        Operations.TryGetValue(code, out var operation) ? operation.Title : "Installer operation";
}
