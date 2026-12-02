using Microsoft.Extensions.Configuration;

namespace SmeAssistant.Modules.ErpCore.Services;

public interface IImportFileStore
{
    Task<string> SaveAsync(Guid tenantId, Guid jobId, string fileName, byte[] content, CancellationToken ct = default);
    Task<byte[]> ReadAsync(string storageKey, CancellationToken ct = default);
}

public sealed class LocalDiskImportFileStore : IImportFileStore
{
    private readonly string _rootPath;

    public LocalDiskImportFileStore(IConfiguration configuration)
    {
        var configured = configuration["ImportStorage:RootPath"];
        _rootPath = Path.GetFullPath(
            string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(Path.GetTempPath(), "sme-assistant-imports")
                : configured);
    }

    public async Task<string> SaveAsync(
        Guid tenantId,
        Guid jobId,
        string fileName,
        byte[] content,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        var ext = Path.GetExtension(fileName)?.ToLowerInvariant() ?? string.Empty;
        var storageKey = $"{tenantId:D}/{jobId:D}{ext}";
        var fullPath = ResolveSafePath(storageKey);

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, content, ct).ConfigureAwait(false);
        return storageKey;
    }

    public async Task<byte[]> ReadAsync(string storageKey, CancellationToken ct = default)
    {
        var fullPath = ResolveSafePath(storageKey);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Stored import file '{storageKey}' was not found.", fullPath);
        }

        return await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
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
            throw new InvalidOperationException("Invalid import file storage key.");
        }

        return fullPath;
    }
}
