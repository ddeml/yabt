namespace Yabt.RegionalValidation.Implementation;

internal sealed record RegionalDigest(string Key, string Version, long Length, string Sha256, string ContentHash);
