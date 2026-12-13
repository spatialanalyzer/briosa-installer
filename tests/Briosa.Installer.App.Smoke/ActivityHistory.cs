using Briosa.Installer.App;
using Briosa.Installer.Core;

internal static partial class Program
{
    private static void ExerciseActivityHistory()
    {
        static ActivityView Row(string operation, string outcome = "Succeeded") =>
            new(new ActivityEntry(DateTimeOffset.UtcNow, operation, outcome));

        foreach (var code in new[]
        {
            "Settings.Save", "Settings.Import", "Settings.Load", "Settings.Test", "Settings.TestUpdater",
            "Credential.Settings", "Publisher.Settings", "Credentials.Save", "Credentials.Remove",
            "Catalog.Read", "Installer.Check", "Installer.Update", "Installer.Activate", "ControlCenter.Open",
            "Package.Install", "Package.Verify", "Package.Repair", "Package.Remove", "Package.Recover",
            "Package.Register", "Package.List", "Sdk.Inspect", "Sdk.Register", "Support.Export"
        })
            Require(Row(code).Title != "Installer operation", $"Missing activity title for {code}.");
        foreach (var action in new[] { "install", "verify", "repair", "remove", "recover", "register" })
        {
            var cli = "Package." + action;
            var gui = "Package." + char.ToUpperInvariant(action[0]) + action[1..];
            Require(Row(cli).Title == Row(gui).Title, $"Inconsistent CLI title for {action}.");
        }

        foreach (var code in new[] { "Catalog.Read", "Settings.Test", "Settings.TestUpdater", "Installer.Check" })
            Require(Row(code, "AccessDenied").Guidance == new CatalogFailure(CatalogError.AccessDenied).Message,
                $"The details for {code} lost the source guidance.");
        foreach (var code in new[] { "Settings.Save", "Settings.Load", "Settings.Import" })
            Require(Row(code, "UnsupportedSchema").Guidance == new ConfigurationFailure(ConfigurationError.UnsupportedSchema).Message,
                $"The details for {code} incorrectly describe a catalog.");
        foreach (var code in new[] { "Package.install", "Package.Register", "Installer.Update", "Installer.Activate", "ControlCenter.Open" })
            Require(Row(code, "AccessDenied").Guidance == ManagementException.MessageFor(ManagementError.AccessDenied),
                $"The details for {code} lost the package guidance.");
        foreach (var error in Enum.GetValues<SdkRegistrationError>())
            Require(Row("Sdk.Register", error.ToString()).Guidance == SdkRegistrationException.MessageFor(error),
                $"The SDK registration details misclassified {error}.");
        foreach (var result in Enum.GetValues<SdkRegistrationResultCode>())
            Require(Row("Sdk.Register", result.ToString()).Guidance == new SdkRegistrationResult(result, null, "").Message,
                $"The SDK registration outcome lost its guidance for {result}.");
        Require(Row("Installer.Check", "Cancelled").Guidance == new CatalogFailure(CatalogError.Cancelled).Message,
            "A cancelled catalog check gave package instructions.");
        Require(Row("Other.Operation", "AccessDenied").Guidance != ManagementException.MessageFor(ManagementError.AccessDenied),
            "An unknown activity was assumed to be package management.");
    }
}
