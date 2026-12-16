using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Haby.Application;
using Haby.Domain;

namespace Haby.Operator.Host;

/// <summary>One working AES key domain per fresh Host process and installation.</summary>
internal sealed class MasterKeySecretProtector : ISecretProtector, IDisposable
{
    private const int SaltBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int HeaderBytes = SaltBytes + NonceBytes + TagBytes;
    private readonly Lock _rootLock = new();
    private readonly byte[] _root;
    private readonly byte[] _epoch = RandomNumberGenerator.GetBytes(SaltBytes);
    private long _invocations;
    private bool _disposed;

    internal MasterKeySecretProtector(string path)
    {
        if (!AesGcm.IsSupported || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("MasterKey protection is unavailable.");
        var root = new byte[32];
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            file.ReadExactly(root);
            if (file.ReadByte() != -1) throw new InvalidDataException();
            _root = root;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            CryptographicOperations.ZeroMemory(root);
            throw new InvalidOperationException("MasterKey file must contain exactly 32 bytes and be readable.");
        }
    }

    public string FormatId => "haby-aes256gcm-epoch";
    public int FormatVersion => 1;

    public ValueTask<ProtectedPayload> ProtectAsync(SecretProtectionContext context, SecretMaterial material, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bytes = material.CopyBytes();
        try
        {
            if (bytes.Length is < 1 or > SecretAdministration.MaxBytes) throw new InvalidDataException("Invalid secret payload size.");
            // Every attempted encryption burns an invocation, including a failed storage transaction.
            var invocation = Interlocked.Increment(ref _invocations);
            if (invocation is <= 0 or > uint.MaxValue) throw new InvalidOperationException("MasterKey writer invocation limit reached.");
            var payload = new byte[HeaderBytes + bytes.Length];
            _epoch.CopyTo(payload, 0);
            var nonce = payload.AsSpan(SaltBytes, NonceBytes);
            var tag = payload.AsSpan(SaltBytes + NonceBytes, TagBytes);
            BinaryPrimitives.WriteInt64BigEndian(nonce[4..], invocation);
            using var aes = CreateCipher(context, _epoch);
            aes.Encrypt(nonce, bytes, payload.AsSpan(HeaderBytes), tag, AssociatedData(context));
            return ValueTask.FromResult(new ProtectedPayload(FormatId, FormatVersion, payload));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public ValueTask<SecretMaterial> UnprotectAsync(SecretProtectionContext context, ProtectedPayload payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (payload.FormatId != FormatId || payload.FormatVersion != FormatVersion ||
            payload.Bytes.Length is <= HeaderBytes or > HeaderBytes + SecretAdministration.MaxBytes)
            throw new InvalidDataException("Invalid protected secret payload.");
        var bytes = payload.Bytes.AsSpan();
        var plaintext = new byte[bytes.Length - HeaderBytes];
        try
        {
            using var aes = CreateCipher(context, bytes[..SaltBytes]);
            aes.Decrypt(bytes.Slice(SaltBytes, NonceBytes), bytes[HeaderBytes..],
                bytes.Slice(SaltBytes + NonceBytes, TagBytes), plaintext, AssociatedData(context));
            return ValueTask.FromResult(new SecretMaterial(plaintext));
        }
        catch (CryptographicException) { throw new InvalidDataException("Protected secret authentication failed."); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private AesGcm CreateCipher(SecretProtectionContext context, ReadOnlySpan<byte> epoch)
    {
        if (context.Installation == Guid.Empty) throw new InvalidDataException("Invalid secret protection scope.");
        Span<byte> working = stackalloc byte[32];
        try
        {
            lock (_rootLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                HKDF.DeriveKey(HashAlgorithmName.SHA256, _root, working, epoch,
                    Encoding.UTF8.GetBytes("Haby/SecretProtection/AES256GCM/Epoch/v1/" + context.Installation.ToString("N")));
            }
            return new AesGcm(working, TagBytes);
        }
        finally { CryptographicOperations.ZeroMemory(working); }
    }

    // BinaryWriter strings are UTF-8 length-prefixed. The field order and discriminators are part of format v1.
    private byte[] AssociatedData(SecretProtectionContext context)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write(FormatId);
        writer.Write(FormatVersion);
        writer.Write(context.Installation.ToString("N"));
        switch (context)
        {
            case SecretProtectionContext.Permanent permanent when permanent.Definition.IsSupported:
                writer.Write((byte)1);
                writer.Write(permanent.Definition.Purpose.ToString());
                writer.Write(permanent.Definition.Environment.ToString());
                if (permanent.Definition.Owner is SecretOwner.Resource resource)
                {
                    writer.Write((byte)1);
                    writer.Write(resource.Key.ApplicationRecordId.ToString());
                    writer.Write(resource.Key.ResourceLocalId.Value);
                }
                else writer.Write((byte)2);
                Reference(permanent.Reference);
                break;
            case SecretProtectionContext.PlanCandidate candidate when candidate.Group != Guid.Empty:
                writer.Write((byte)2);
                writer.Write(candidate.Purpose.ToString());
                writer.Write(candidate.Owner.EnvironmentRecordId.ToString());
                writer.Write(candidate.Owner.ApplicationRecordId.ToString());
                writer.Write(candidate.Owner.ResourceLocalId.Value);
                writer.Write(candidate.Plan.ToString());
                writer.Write(candidate.Group.ToString("N"));
                writer.Write(candidate.InputSlot.Value);
                Reference(candidate.Reference);
                break;
            case SecretProtectionContext.InstallationCheck:
                writer.Write((byte)3);
                break;
            default:
                throw new InvalidDataException("Invalid secret protection scope.");
        }
        writer.Flush();
        return buffer.ToArray();

        void Reference(SecretRef reference)
        {
            writer.Write(reference.SecretId.ToString());
            writer.Write(reference.SecretVersionId.ToString());
        }
    }

    public void Dispose()
    {
        lock (_rootLock)
        {
            CryptographicOperations.ZeroMemory(_root);
            _disposed = true;
        }
    }
}
