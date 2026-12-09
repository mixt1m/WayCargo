using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;

using WayCargo.Documents.Application;

namespace WayCargo.Documents.Infrastructure;

// Any S3-compatible store (MinIO in Compose). PublicServiceUrl is the address browsers use for signed links,
// when it differs from the address the server reaches the store at.
public sealed record S3Options
{
    public string ServiceUrl { get; init; } = "http://localhost:9000";
    public string? PublicServiceUrl { get; init; }
    public string Bucket { get; init; } = "waycargo-documents";
    public string Region { get; init; } = "us-east-1";
    public string AccessKey { get; init; } = string.Empty;
    public string SecretKey { get; init; } = string.Empty;

    public void Validate()
    {
        if (!Uri.TryCreate(ServiceUrl, UriKind.Absolute, out _) || string.IsNullOrWhiteSpace(Bucket) ||
            string.IsNullOrEmpty(AccessKey) || string.IsNullOrEmpty(SecretKey) ||
            PublicServiceUrl is not null && !Uri.TryCreate(PublicServiceUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Documents:S3 needs ServiceUrl, Bucket, AccessKey and SecretKey.");
        }
    }
}

public sealed class S3DocumentObjectStore : IDocumentObjectStore, IDisposable
{
    private readonly S3Options _options;
    private readonly AmazonS3Client _client;
    private readonly AmazonS3Client _signer;

    public S3DocumentObjectStore(S3Options options)
    {
        options.Validate();
        _options = options;
        _client = Create(options.ServiceUrl);
        _signer = options.PublicServiceUrl is { } publicUrl ? Create(publicUrl) : _client;
    }

    public async Task PutAsync(string objectKey, ReadOnlyMemory<byte> content, string mediaType, CancellationToken ct)
    {
        using var stream = new MemoryStream(content.ToArray(), writable: false);
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _options.Bucket,
            Key = objectKey,
            InputStream = stream,
            ContentType = mediaType,
            AutoCloseStream = false
        }, ct);
    }

    public Task DeleteAsync(string objectKey, CancellationToken ct) =>
        _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _options.Bucket, Key = objectKey }, ct);

    public async Task<Uri> CreateDownloadUrlAsync(string objectKey, string fileName, DateTimeOffset expiresAt,
        CancellationToken ct)
    {
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _options.Bucket,
            Key = objectKey,
            Verb = HttpVerb.GET,
            Expires = expiresAt.UtcDateTime,
            Protocol = new Uri(_options.PublicServiceUrl ?? _options.ServiceUrl).Scheme == Uri.UriSchemeHttps
                ? Protocol.HTTPS
                : Protocol.HTTP
        };
        request.ResponseHeaderOverrides.ContentDisposition = $"attachment; filename=\"{fileName}\"";
        request.ResponseHeaderOverrides.CacheControl = "no-store";
        ct.ThrowIfCancellationRequested();
        return new Uri(await _signer.GetPreSignedURLAsync(request));
    }

    // Called by the Migrator: a new bucket is private; anonymous read and listing stay off.
    public async Task EnsureBucketAsync(CancellationToken ct)
    {
        if (!await AmazonS3Util.DoesS3BucketExistV2Async(_client, _options.Bucket))
        {
            await _client.PutBucketAsync(new PutBucketRequest { BucketName = _options.Bucket }, ct);
        }
    }

    public void Dispose()
    {
        if (!ReferenceEquals(_signer, _client))
        {
            _signer.Dispose();
        }

        _client.Dispose();
    }

    private AmazonS3Client Create(string serviceUrl) => new(new BasicAWSCredentials(_options.AccessKey,
        _options.SecretKey), new AmazonS3Config
        {
            ServiceURL = serviceUrl,
            ForcePathStyle = true,
            AuthenticationRegion = _options.Region,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            Timeout = TimeSpan.FromSeconds(30),
            MaxErrorRetry = 2
        });
}
