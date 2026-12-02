using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;
using Microsoft.Extensions.Configuration;

namespace SmeAssistant.Modules.DocumentRag.Services;

public interface IDocumentStorage
{
    Task<string> SaveAsync(string storageKey, Stream content, string contentType, CancellationToken ct = default);
    Task<Stream> OpenReadAsync(string storageKey, CancellationToken ct = default);
    Task DeleteAsync(string storageKey, CancellationToken ct = default);
}

public static class DocumentStorageKeyBuilder
{
    public static string Build(Guid tenantId, Guid documentId, string fileName)
    {
        var safeFileName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "document.bin" : fileName.Trim());
        if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName is "." or "..")
        {
            safeFileName = "document.bin";
        }

        return $"tenants/{tenantId:D}/documents/{documentId:D}/{safeFileName}";
    }
}

public sealed class LocalFileDocumentStorage : IDocumentStorage
{
    private readonly string _rootPath;

    public LocalFileDocumentStorage(IConfiguration configuration)
    {
        var configured = configuration["DocumentStorage:RootPath"];
        _rootPath = Path.GetFullPath(
            string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(Path.GetTempPath(), "sme-assistant-documents")
                : configured);
    }

    public async Task<string> SaveAsync(string storageKey, Stream content, string contentType, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        var fullPath = ResolveSafePath(storageKey);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        if (content.CanSeek)
        {
            content.Position = 0;
        }

        await using var fileStream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await content.CopyToAsync(fileStream, ct).ConfigureAwait(false);
        return storageKey;
    }

    public Task<Stream> OpenReadAsync(string storageKey, CancellationToken ct = default)
    {
        var fullPath = ResolveSafePath(storageKey);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Stored document '{storageKey}' was not found.", fullPath);
        }

        Stream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult(stream);
    }

    public Task DeleteAsync(string storageKey, CancellationToken ct = default)
    {
        var fullPath = ResolveSafePath(storageKey);
        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }

        return Task.CompletedTask;
    }

    private string ResolveSafePath(string storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey))
        {
            throw new InvalidOperationException("Storage key cannot be empty.");
        }

        var normalizedRelative = storageKey.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(_rootPath, normalizedRelative));
        var rootWithSep = _rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? _rootPath
            : _rootPath + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Invalid document storage key.");
        }

        return fullPath;
    }
}

public sealed class MinioDocumentStorage : IDocumentStorage, IDisposable
{
    private readonly IAmazonS3 _s3Client;
    private readonly string _bucketName;
    private volatile bool _bucketVerified;
    private readonly SemaphoreSlim _bucketLock = new(1, 1);

    public MinioDocumentStorage(IConfiguration configuration)
    {
        var endpoint = configuration["DocumentStorage:Endpoint"]
            ?? configuration["Minio:Endpoint"]
            ?? "http://localhost:9000";
        var accessKey = configuration["DocumentStorage:AccessKey"]
            ?? configuration["Minio:AccessKey"]
            ?? "minioadmin";
        var secretKey = configuration["DocumentStorage:SecretKey"]
            ?? configuration["Minio:SecretKey"]
            ?? "minioadmin";
        _bucketName = configuration["DocumentStorage:BucketName"]
            ?? configuration["Minio:BucketName"]
            ?? "sme-documents";

        var s3Config = new AmazonS3Config
        {
            ServiceURL = endpoint,
            ForcePathStyle = true,
            AuthenticationRegion = configuration["DocumentStorage:Region"] ?? RegionEndpoint.APSoutheast1.SystemName
        };

        _s3Client = new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), s3Config);
    }

    public async Task<string> SaveAsync(string storageKey, Stream content, string contentType, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        await EnsureBucketExistsAsync(ct).ConfigureAwait(false);

        if (content.CanSeek)
        {
            content.Position = 0;
        }

        var request = new PutObjectRequest
        {
            BucketName = _bucketName,
            Key = storageKey,
            InputStream = content,
            ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
            AutoCloseStream = false
        };

        await _s3Client.PutObjectAsync(request, ct).ConfigureAwait(false);
        return storageKey;
    }

    public async Task<Stream> OpenReadAsync(string storageKey, CancellationToken ct = default)
    {
        using var response = await _s3Client.GetObjectAsync(_bucketName, storageKey, ct).ConfigureAwait(false);
        var memory = new MemoryStream();
        await using (var responseStream = response.ResponseStream)
        {
            await responseStream.CopyToAsync(memory, ct).ConfigureAwait(false);
        }

        memory.Position = 0;
        return memory;
    }

    public async Task DeleteAsync(string storageKey, CancellationToken ct = default)
    {
        await _s3Client.DeleteObjectAsync(_bucketName, storageKey, ct).ConfigureAwait(false);
    }

    private async Task EnsureBucketExistsAsync(CancellationToken ct)
    {
        if (_bucketVerified)
        {
            return;
        }

        await _bucketLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_bucketVerified)
            {
                return;
            }

            var exists = await AmazonS3Util.DoesS3BucketExistV2Async(_s3Client, _bucketName).ConfigureAwait(false);
            if (!exists)
            {
                await _s3Client.PutBucketAsync(new PutBucketRequest { BucketName = _bucketName }, ct).ConfigureAwait(false);
            }

            _bucketVerified = true;
        }
        finally
        {
            _bucketLock.Release();
        }
    }

    public void Dispose()
    {
        _s3Client.Dispose();
        _bucketLock.Dispose();
    }
}
