using System.Security.Cryptography;
using System.Text;

namespace Besm6.Session.Jobs;

/// <summary>
/// Immutable content captured at acceptance time. Later edits to the source file do not change
/// a pending job; a new revision must be submitted under a new job/command ID.
/// </summary>
public sealed class JobContentSnapshot
{
    private readonly byte[] _bytes;

    public JobContentSnapshot(string contentId, ReadOnlySpan<byte> content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        ContentId = contentId;
        _bytes = content.ToArray();
        Sha256 = Convert.ToHexString(SHA256.HashData(_bytes)).ToLowerInvariant();
    }

    /// <summary>Prepared content ID from which this snapshot was captured.</summary>
    public string ContentId { get; }

    /// <summary>Size of the captured content in bytes.</summary>
    public int Length => _bytes.Length;

    /// <summary>Lower-case hexadecimal SHA-256 fingerprint of the captured bytes.</summary>
    public string Sha256 { get; }

    /// <summary>Read-only view of the captured bytes.</summary>
    public ReadOnlySpan<byte> Bytes => _bytes;

    /// <summary>Decodes the captured UTF-8 text and strips a leading BOM.</summary>
    public string DecodeText() => Encoding.UTF8.GetString(_bytes).TrimStart('\uFEFF');

    /// <summary>Returns a defensive copy of the captured bytes.</summary>
    public byte[] ToArray() => (byte[])_bytes.Clone();
}
