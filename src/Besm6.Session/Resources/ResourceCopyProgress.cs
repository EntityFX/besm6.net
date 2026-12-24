namespace Besm6.Session.Resources;

/// <summary>Progress sample of an asynchronous working-copy operation.</summary>
public sealed record ResourceCopyProgress(
    string ResourceName,
    long BytesCopied,
    long TotalBytes);
