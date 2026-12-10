using System.Net;

using WayCargo.Documents.Contracts.V1;
using WayCargo.Documents.Domain;
using WayCargo.Documents.Infrastructure;

namespace WayCargo.Documents.Tests;

public sealed class DocumentUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("%PDF-1.4", "a.pdf", "application/pdf", FileFormat.Pdf)]
    [InlineData("%PDF-1.4", "a.PDF", "application/pdf; charset=binary", FileFormat.Pdf)]
    [InlineData("%PDF-1.4", "a.pdf.exe", "application/pdf", null)]
    [InlineData("%PDF-1.4", "a.pdf", "application/octet-stream", null)]
    [InlineData("%PDF-1.4", null, "application/pdf", null)]
    [InlineData("<html>", "a.pdf", "application/pdf", null)]
    public void FormatComesFromTheSignature(string head, string? fileName, string mediaType, FileFormat? expected) =>
        Assert.Equal(expected, DocumentFiles.Detect(System.Text.Encoding.ASCII.GetBytes(head), fileName, mediaType));

    [Fact]
    public void OnlyAPendingDocumentIsDecidedAndRejectionNeedsAReason()
    {
        var reviewer = Guid.CreateVersion7();
        var document = DocumentRecord.Upload(Guid.CreateVersion7(), Guid.CreateVersion7(), DocumentPurpose.DriverLicense,
            "documents/x", FileFormat.Pdf, 10, new string('a', 64), Now);
        Assert.Equal(DocumentState.Pending, document.State);
        Assert.Equal("InvalidInput", document.Review(false, reviewer, "  ", Now, out _));
        Assert.Null(document.Review(false, reviewer, " Нечитаемо ", Now, out var rejected));
        Assert.Equal(("Нечитаемо", 2L), (rejected.RejectionReason, rejected.Version));
        Assert.Equal("StateConflict", rejected.Review(true, reviewer, null, Now, out _));

        var evidence = DocumentRecord.Upload(Guid.CreateVersion7(), Guid.CreateVersion7(),
            DocumentPurpose.DeliveryEvidence, "documents/y", FileFormat.Jpeg, 10, new string('b', 64), Now);
        Assert.Equal(DocumentState.Available, evidence.State);
        Assert.Equal("StateConflict", evidence.Review(true, reviewer, null, Now, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => DocumentRecord.Upload(Guid.CreateVersion7(),
            Guid.CreateVersion7(), DocumentPurpose.DriverLicense, "k", FileFormat.Pdf, 10_000_001, "", Now));
    }
}

public sealed class S3FactAttribute : FactAttribute
{
    public const string Variable = "WAYCARGO_TEST_S3";

    public S3FactAttribute(bool requiresPostgres = false)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = $"Set {Variable} to an S3 URL with credentials, e.g. http://user:secret@localhost:55333.";
        }
        else if (requiresPostgres && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(
            TestKit.PostgresFactAttribute.Variable)))
        {
            Skip = $"Set {TestKit.PostgresFactAttribute.Variable} for the Documents HTTP test.";
        }
    }

    internal static S3Options ReadOptions()
    {
        var server = new Uri(Environment.GetEnvironmentVariable(Variable)!);
        var credentials = Uri.UnescapeDataString(server.UserInfo).Split(':', 2);
        return new S3Options
        {
            ServiceUrl = new UriBuilder(server) { UserName = "", Password = "" }.Uri.AbsoluteUri.TrimEnd('/'),
            Bucket = $"waycargo-test-{Guid.NewGuid():N}"[..40],
            AccessKey = credentials[0],
            SecretKey = credentials[1]
        };
    }
}

// Against a real private bucket: a signed link works for its lifetime, anonymous access never does.
public sealed class S3ObjectStoreTests
{
    [S3Fact]
    public async Task SignedLinksExpireAndTheBucketStaysPrivate()
    {
        var options = S3FactAttribute.ReadOptions();
        using var store = new S3DocumentObjectStore(options);
        await store.EnsureBucketAsync(CancellationToken.None);
        await store.EnsureBucketAsync(CancellationToken.None);
        string key = $"documents/{Guid.NewGuid():N}";
        byte[] content = [.. "%PDF-1.7 test"u8];
        await store.PutAsync(key, content, "application/pdf", CancellationToken.None);

        using var http = new HttpClient();
        var url = await store.CreateDownloadUrlAsync(key, "document.pdf", DateTimeOffset.UtcNow.AddSeconds(3),
            CancellationToken.None);
        using (var signed = await http.GetAsync(url))
        {
            Assert.Equal(HttpStatusCode.OK, signed.StatusCode);
            Assert.Equal(content, await signed.Content.ReadAsByteArrayAsync());
            Assert.Contains("attachment", signed.Content.Headers.ContentDisposition?.ToString() ?? "",
                StringComparison.Ordinal);
        }

        using (var anonymous = await http.GetAsync(new Uri(new Uri(options.ServiceUrl), $"{options.Bucket}/{key}")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, anonymous.StatusCode);
        }

        using (var listing = await http.GetAsync(new Uri(new Uri(options.ServiceUrl), options.Bucket)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, listing.StatusCode);
        }

        await Task.Delay(TimeSpan.FromSeconds(5));
        using (var expired = await http.GetAsync(url))
        {
            Assert.Equal(HttpStatusCode.Forbidden, expired.StatusCode);
        }

        await store.DeleteAsync(key, CancellationToken.None);
    }
}
