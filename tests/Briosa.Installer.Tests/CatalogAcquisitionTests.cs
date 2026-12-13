using System.Net;
using System.Text;
using Briosa.Installer.Cli;
using Briosa.Installer.Core;

namespace Briosa.Installer.Tests;

public sealed class CatalogAcquisitionTests
{
    private const string RemoteCatalog = "https://mirror.example.test/packages/catalog.json";

    [Theory]
    [InlineData("release catalog.json")]
    [InlineData("catalog(2).json")]
    [InlineData("版本.json")]
    [InlineData("my%20catalog.json")]
    public async Task SignedLocalCatalogUsesItsExactSiblingName(string name)
    {
        using var feed = new SignedFeed();
        feed.AddServer("1.0.0");
        feed.Publish();
        var path = Path.Combine(feed.FeedPath, name);
        File.Copy(feed.CatalogPath, path);
        File.Copy(feed.CatalogPath + ".signature.json", path + ".signature.json");
        using var client = new ReleaseCatalogClient();
        var settings = feed.Settings with { ServerCatalog = path };
        var catalog = Assert.IsType<CatalogResult<CatalogSnapshot>.Success>(
            await client.ReadAsync(settings, CatalogComponent.Server));
        Assert.Equal(feed.Hash, catalog.Value.ContentSha256);
        Assert.Equal(PublisherTrust.Fingerprint(feed.PublicKey), catalog.Value.Publisher?.Fingerprint);
    }

    [Theory]
    [InlineData("https://mirror.example.test/lab/my%20catalog.json")]
    [InlineData("https://mirror.example.test/lab/catalog%2520copy.json")]
    [InlineData("https://mirror.example.test/")]
    [InlineData("https://mirror.example.test")]
    public async Task HttpsSignaturePreservesTheCatalogLocation(string catalog)
    {
        using var feed = new SignedFeed();
        feed.AddServer("1.0.0");
        feed.Publish();
        var urls = new List<string>();
        using var handler = new Handler(uri =>
        {
            urls.Add(uri.AbsoluteUri);
            return Bytes(File.ReadAllBytes(urls.Count == 1 ? feed.CatalogPath : feed.CatalogPath + ".signature.json"));
        });
        using var client = new ReleaseCatalogClient(handler);
        var result = await client.ReadAsync(feed.Settings with { ServerCatalog = catalog }, CatalogComponent.Server);
        var absolute = new Uri(catalog).AbsoluteUri;
        Assert.Equal([absolute, absolute + ".signature.json"], urls);
        Assert.NotNull(Assert.IsType<CatalogResult<CatalogSnapshot>.Success>(result).Value.Publisher);
    }

    [Fact]
    public async Task SignatureMayHaveOneUtf8PreambleWithoutWeakeningVerification()
    {
        using var feed = new SignedFeed();
        feed.AddServer("1.0.0");
        feed.Publish();
        var path = feed.CatalogPath + ".signature.json";
        var text = File.ReadAllText(path);
        var bytes = Encoding.UTF8.GetBytes("\uFEFF" + text);
        File.WriteAllBytes(path, bytes);
        Assert.Equal(PublisherTrust.Fingerprint(feed.PublicKey),
            PublisherTrust.Verify(feed.PublicKey, feed.Hash, bytes, DateTimeOffset.UtcNow).Fingerprint);
        using var client = new ReleaseCatalogClient();
        Assert.IsType<CatalogResult<CatalogSnapshot>.Success>(await client.ReadAsync(feed.Settings, CatalogComponent.Server));

        var signature = System.Text.Json.JsonSerializer.Deserialize<CatalogSignature>(text, InstallerJson.Options)!;
        var changed = Convert.FromBase64String(signature.Signature);
        changed[0] ^= 1;
        foreach (var invalid in new[] { text.Replace(feed.Hash, new string('0', 64), StringComparison.Ordinal),
            System.Text.Json.JsonSerializer.Serialize(signature with { Signature = Convert.ToBase64String(changed) }, InstallerJson.Options),
            text.Insert(1, "\"schemaVersion\":1,"), "\uFEFF" + text })
        {
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes("\uFEFF" + invalid));
            var failure = Assert.IsType<CatalogResult<CatalogSnapshot>.Failure>(
                await client.ReadAsync(feed.Settings, CatalogComponent.Server));
            Assert.Equal(CatalogError.VerificationFailed, failure.Error.Code);
        }
    }

    [Theory]
    [InlineData(CatalogError.VerificationFailed, ManagementError.InvalidSignature)]
    [InlineData(CatalogError.Expired, ManagementError.ExpiredCatalog)]
    [InlineData(CatalogError.PolicyDenied, ManagementError.PolicyDenied)]
    [InlineData(CatalogError.TimedOut, ManagementError.TimedOut)]
    [InlineData(CatalogError.Cancelled, ManagementError.Cancelled)]
    [InlineData(CatalogError.InvalidPackage, ManagementError.InvalidInput)]
    [InlineData(CatalogError.SourceUnavailable, ManagementError.SourceUnavailable)]
    public void ManagementPreservesTheKindOfCatalogFailure(CatalogError code, ManagementError expected)
    {
        var read = CatalogResult<CatalogSnapshot>.Fail(code);
        Assert.Equal(expected, Assert.Throws<ManagementException>(() => read.RequireForManagement()).Code);
    }

    [Fact]
    public async Task CatalogReferencesStillRequireSafeRelativeNames()
    {
        using var handler = new Handler(_ => throw new InvalidOperationException("An invalid reference reached the transport."));
        using var transport = new SourceTransport(new(RemoteCatalog), handler: handler);
        var failure = await Assert.ThrowsAsync<ManagementException>(() =>
            transport.MetadataAsync("../other.json", 16384, CancellationToken.None));
        Assert.Equal(ManagementError.InvalidInput, failure.Code);
    }

    [Theory]
    [InlineData(403, ManagementError.AccessDenied)]
    [InlineData(302, ManagementError.RedirectRejected)]
    [InlineData(404, ManagementError.PackageNotFound)]
    [InlineData(401, ManagementError.AuthenticationRequired)]
    [InlineData(200, ManagementError.LimitExceeded)]
    [InlineData(0, ManagementError.InvalidInput)]
    public async Task InstallationPreservesCatalogFailure(int status, ManagementError expected)
    {
        using var feed = new SignedFeed();
        using var handler = new Handler(_ => status == 200
            ? Bytes(new byte[ReleaseCatalogCodec.MaximumBytes + 1])
            : new HttpResponseMessage((HttpStatusCode)status));
        var store = new PackageStore(feed.StorePath, handler: handler);
        var settings = new InstallerSettings(status == 0 ? "invalid" : RemoteCatalog);
        var error = await Assert.ThrowsAsync<ManagementException>(() =>
            store.InstallAsync(settings, CatalogComponent.Server, "sample", "unused"));
        Assert.Equal(expected, error.Code);
        Assert.Empty(store.List());
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("identity")]
    public async Task CatalogAndPackageDownloadsRejectContentEncodingWithSpecificGuidance(string encoding)
    {
        using var feed = new SignedFeed();
        var package = feed.AddServer("1.0.0");
        feed.Publish();
        var settings = feed.Settings with { ServerCatalog = RemoteCatalog };
        var config = Path.Combine(feed.Root, "settings.json");
        File.WriteAllText(config, SettingsCodec.Serialize(settings));
        using var handler = new Handler(uri =>
        {
            var response = Bytes(File.ReadAllBytes(Path.Combine(feed.FeedPath, uri.Segments.Last())));
            if (uri.Segments.Last() is "catalog.json") response.Content.Headers.ContentEncoding.Add(encoding);
            return response;
        });
        using var client = new ReleaseCatalogClient(handler);
        var failure = Assert.IsType<CatalogResult<CatalogSnapshot>.Failure>(
            await client.ReadAsync(settings, CatalogComponent.Server));
        Assert.Equal(CatalogError.UnsupportedEncoding, failure.Error.Code);
        var error = new StringWriter();
        var result = await CatalogCommands.RunAsync(["list", "--component", "server"], TextWriter.Null, error, new(config), client);
        Assert.Equal(5, result);
        Assert.Contains("UnsupportedEncoding", error.ToString(), StringComparison.Ordinal);

        var store = new PackageStore(feed.StorePath, handler: handler);
        var rejected = await Assert.ThrowsAsync<ManagementException>(() =>
            store.InstallAsync(settings, CatalogComponent.Server, package.Id, feed.Hash));
        Assert.Equal(ManagementError.UnsupportedEncoding, rejected.Code);
        Assert.Contains("content encoding", rejected.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(store.List());
    }

    [Theory]
    [InlineData("catalog.json.signature.json")]
    [InlineData(".provenance.json")]
    [InlineData(".zip")]
    public async Task RefusesEncodingAtEachStageOfRepair(string suffix)
    {
        using var feed = new SignedFeed();
        var package = feed.AddServer("1.0.0");
        feed.Publish();
        using var handler = new Handler(uri =>
        {
            var response = Bytes(File.ReadAllBytes(Path.Combine(feed.FeedPath, uri.Segments.Last())));
            if (uri.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal))
                response.Content.Headers.ContentEncoding.Add("gzip");
            return response;
        });
        var store = new PackageStore(feed.StorePath, handler: handler);
        var before = await store.InstallAsync(feed.Settings, CatalogComponent.Server, package.Id, feed.Hash);
        var error = await Assert.ThrowsAsync<ManagementException>(() => store.InstallAsync(
            feed.Settings with { ServerCatalog = RemoteCatalog }, CatalogComponent.Server, package.Id, feed.Hash, repair: true));
        Assert.Equal(ManagementError.UnsupportedEncoding, error.Code);
        Assert.Equal(before.Directory, Assert.Single(store.List()).Directory);
        await store.VerifyAsync(package.Id);
    }

    private static HttpResponseMessage Bytes(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private sealed class Handler(Func<Uri, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(reply(request.RequestUri!));
    }
}
