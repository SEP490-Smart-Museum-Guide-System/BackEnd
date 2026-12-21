using SMGS.Application.Interfaces;
using SMGS.Infrastructure.Services;

internal sealed class TestFileStorage : IFileStorageService
{
    private readonly Dictionary<string, byte[]> files = [];
    public async Task UploadAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        R2FileStorageService.ValidateKey(key);
        using var stream = new MemoryStream();
        await content.CopyToAsync(stream, cancellationToken);
        files[key] = stream.ToArray();
    }
    public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        R2FileStorageService.ValidateKey(key);
        return Task.FromResult<Stream>(new MemoryStream(files[key]));
    }
    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        R2FileStorageService.ValidateKey(key);
        files.Remove(key);
        return Task.CompletedTask;
    }
    public Task<StoredFileMetadata?> GetMetadataAsync(string key, CancellationToken cancellationToken = default)
    {
        R2FileStorageService.ValidateKey(key);
        return Task.FromResult(files.TryGetValue(key, out var bytes) ? new StoredFileMetadata(bytes.Length, "application/octet-stream") : null);
    }
    public Task<string> GetDownloadUrlAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
