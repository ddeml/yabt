namespace Yabt.Sync.Implementation;

internal sealed record BackupRepresentationConflict(string RelativePath, bool IsFolder, string? Version = null);
