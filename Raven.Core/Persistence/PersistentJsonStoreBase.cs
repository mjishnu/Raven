using System.Text;
using System.Text.Json;

namespace Raven.Core.Persistence;

/// <summary>
/// A JSON file cached in memory. Writes go to a temp file next to the target, which then replaces
/// it atomically and keeps the previous version as <c>.backup</c>. Reads share the file with other
/// processes and retry while it is locked. Only unparsable content counts as corrupt: it is moved to
/// <c>.corrupted</c> and the backup is used instead. In read-only mode nothing is ever moved or written.
/// </summary>
public abstract class PersistentJsonStoreBase<TCache>
{
    private const string BackupSuffix = ".backup";
    private const string CorruptedSuffix = ".corrupted";
    private const string TempSuffix = ".tmp";

    // A lock held by another process (an antivirus scan, the other Raven process replacing the
    // file) usually lasts milliseconds. Six attempts span about 0.8 s before the error surfaces.
    private const int IoAttempts = 6;
    private const int FirstRetryDelayMs = 25;

    private readonly string _filePath;
    private readonly bool _readOnly;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private TCache? _cache;
    private bool _isInitialized;

    protected PersistentJsonStoreBase(string filePath, bool readOnly = false)
    {
        _filePath = filePath;
        _readOnly = readOnly;
    }

    protected async Task<TCache> LoadCacheAsync()
    {
        await _syncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await InitializeAsync().ConfigureAwait(false);
            return CloneCache(_cache!);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    protected async Task SaveCacheAsync(TCache cache)
    {
        ThrowIfReadOnly();
        await _syncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await InitializeAsync().ConfigureAwait(false);
            var staged = CloneCache(cache);
            await PersistAsync(staged).ConfigureAwait(false);
            _cache = staged;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    protected async Task UpdateCacheAsync(Action<TCache> update)
    {
        ThrowIfReadOnly();
        await _syncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await InitializeAsync().ConfigureAwait(false);
            var staged = CloneCache(_cache!);
            update(staged);
            await PersistAsync(staged).ConfigureAwait(false);
            _cache = staged;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    protected abstract TCache CreateEmptyCache();

    protected abstract TCache CloneCache(TCache cache);

    protected abstract TCache? DeserializeCache(string json);

    protected abstract string SerializeCache(TCache cache);

    protected virtual Encoding TextEncoding => Encoding.UTF8;

    private void ThrowIfReadOnly()
    {
        if (_readOnly)
            throw new InvalidOperationException($"'{_filePath}' was opened read-only.");
    }

    private async Task InitializeAsync()
    {
        if (_isInitialized)
            return;

        // An I/O failure propagates and leaves the store uninitialized, so the next call reads again
        // instead of writing an empty cache over the user's file.
        _cache = await LoadCoreAsync().ConfigureAwait(false);
        _isInitialized = true;
    }

    private async Task<TCache> LoadCoreAsync()
    {
        var main = await TryReadAsync(_filePath).ConfigureAwait(false);
        if (main.Exists && main.Cache is { } cache)
            return cache;

        var backup = await TryReadAsync(_filePath + BackupSuffix).ConfigureAwait(false);

        // Unparsable content is kept aside for diagnosis; the next write recreates the file.
        if (main.Exists && !_readOnly)
            QuarantineCorruptFile();

        return backup.Cache ?? CreateEmptyCache();
    }

    /// <summary>Reads and parses one file. A missing file and unparsable content are results; I/O errors throw.</summary>
    private async Task<(bool Exists, TCache? Cache)> TryReadAsync(string path)
    {
        string? json = await RetryOnIoErrorAsync(async () =>
        {
            try
            {
                var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    useAsync: true
                );
                await using var streamScope = stream.ConfigureAwait(false);
                using var reader = new StreamReader(stream, TextEncoding);
                return await reader.ReadToEndAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
        }).ConfigureAwait(false);

        if (json is null)
            return (false, default);

        try
        {
            return (true, string.IsNullOrWhiteSpace(json) ? default : DeserializeCache(json));
        }
        catch (JsonException)
        {
            return (true, default);
        }
    }

    private void QuarantineCorruptFile()
    {
        try
        {
            File.Move(_filePath, _filePath + CorruptedSuffix, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the next write replaces the corrupt file anyway.
        }
    }

    private async Task PersistAsync(TCache cache)
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var serialized = SerializeCache(cache);

        // Same folder as the target, so the swap below is a rename on one volume, never a copy.
        var tempPath = $"{_filePath}.{Guid.NewGuid():N}{TempSuffix}";
        try
        {
            var tempFile = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await using (tempFile.ConfigureAwait(false))
            {
                await tempFile.WriteAsync(new UTF8Encoding(false).GetBytes(serialized)).ConfigureAwait(false);
                tempFile.Flush(flushToDisk: true);
            }

            await RetryOnIoErrorAsync(() =>
            {
                try
                {
                    File.Replace(tempPath, _filePath, _filePath + BackupSuffix, ignoreMetadataErrors: true);
                }
                catch (FileNotFoundException) when (!File.Exists(_filePath))
                {
                    File.Move(tempPath, _filePath);
                }
                return Task.FromResult(true);
            }).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore cleanup errors.
            }
        }
    }

    private static async Task<T> RetryOnIoErrorAsync<T>(Func<Task<T>> operation)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            // Access denied is also transient while another process replaces the file (delete pending).
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < IoAttempts)
            {
                await Task.Delay(FirstRetryDelayMs << (attempt - 1)).ConfigureAwait(false);
            }
        }
    }
}
