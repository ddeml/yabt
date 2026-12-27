using Yabt.Core.Models;

namespace Yabt.Sync.Implementation;

/// <summary>Evidence for a target version only. Never a source or completion claim.</summary>
internal sealed record RecoveryDigest(string Version, long Length, string Sha256, string ContentHash)
{
    internal bool IsValid() =>
        !string.IsNullOrWhiteSpace(Version) && Length >= 0 &&
        Sha256 is { Length: 64 } && Sha256.All(char.IsAsciiHexDigitUpper) &&
        ArchiveHash.IsValid(ContentHash);
}
