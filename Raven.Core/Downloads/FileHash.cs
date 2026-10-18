using System.Security.Cryptography;

namespace Raven.Core.Downloads;

/// <summary>Checks a downloaded file against its published digest: FE3's SHA-1 (base64) or an installer's SHA-256 (hex).</summary>
internal static class FileHash
{
    private const int BufferSize = 1024 * 1024;

    /// <summary>
    /// True when the file's hash equals <paramref name="expected"/>. A missing or unrecognized digest
    /// can't be checked and counts as a match, as before.
    /// </summary>
    /// <param name="onRead">Called after each chunk is hashed, so a stall timer knows work is happening.</param>
    public static async Task<bool> MatchesAsync(string path, string? expected, Action? onRead, CancellationToken cancellationToken)
    {
        if (!TryDecode(expected, out var expectedBytes))
            return true;

        using var hash = IncrementalHash.CreateHash(expectedBytes.Length == SHA1.HashSizeInBytes
            ? HashAlgorithmName.SHA1
            : HashAlgorithmName.SHA256);

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        await using var streamScope = stream.ConfigureAwait(false);
        var buffer = new byte[BufferSize];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            onRead?.Invoke();
        }

        return CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expectedBytes);
    }

    internal static bool TryDecode(string? digest, out byte[] bytes)
    {
        bytes = [];
        var value = digest?.Trim();
        if (string.IsNullOrEmpty(value))
            return false;

        if (value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit))
        {
            bytes = Convert.FromHexString(value);
            return true;
        }

        var buffer = new byte[64];
        if (Convert.TryFromBase64String(value, buffer, out var written) && written is SHA1.HashSizeInBytes or SHA256.HashSizeInBytes)
        {
            bytes = buffer[..written];
            return true;
        }

        return false;
    }
}
