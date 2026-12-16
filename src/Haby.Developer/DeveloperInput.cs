namespace Haby.Developer;

internal static class DeveloperInput
{
    internal static async Task<byte[]> ReadBoundedAsync(string path, int maxBytes, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        if (length is < 1 || length > maxBytes) throw new InvalidDataException("Invalid local input size.");
        var bytes = new byte[(int)length];
        try
        {
            await stream.ReadExactlyAsync(bytes, token);
            if (stream.ReadByte() != -1) throw new InvalidDataException("Local input changed during reading.");
            return bytes;
        }
        catch
        {
            Array.Clear(bytes);
            throw;
        }
    }
}
