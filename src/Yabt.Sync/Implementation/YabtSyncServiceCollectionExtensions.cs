using Microsoft.Extensions.DependencyInjection.Extensions;
using Yabt.Sync;
using Yabt.Sync.Implementation;

#pragma warning disable IDE0130 // Namespace does not match folder structure - Intentionally kept in the root namespace of the extended class for easier discoverability
namespace Microsoft.Extensions.DependencyInjection;
#pragma warning restore IDE0130 // Namespace does not match folder structure

public static class YabtSyncServiceCollectionExtensions
{
    public static IServiceCollection AddYabtSync
    (
        this IServiceCollection services,
        string? configSectionPath = null
    )
    {
        if (configSectionPath is not null && string.IsNullOrWhiteSpace(configSectionPath))
        {
            throw new ArgumentException(
                "YABT synchronization configuration section path must not be empty.",
                nameof(configSectionPath));
        }

        var optionsBuilder = services.AddOptions<YabtSyncOptions>();
        if (configSectionPath is not null)
        {
            optionsBuilder.BindYabtConfiguration(configSectionPath);
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddYabtTemporaryContent();
        services.AddSingleton<ArchiveBackupOperation>();
        services.AddSingleton<ArchiveRestoreOperation>();
        services.AddSingleton<IncrementalRestoreOperation>();
        services.AddSingleton<ArchiveOperationContextFactory>();
        services.AddSingleton<ArchiveRootDocuments>();
        services.AddSingleton<RecoveryPointCatalog>();
        services.AddSingleton<IRecoveryPointCatalog>(provider => provider.GetRequiredService<RecoveryPointCatalog>());
        services.AddSingleton<RestorePlanner>();
        services.AddSingleton<RestoreReconciler>();
        services.AddSingleton<RestoreExecutor>();
        services.AddSingleton<BackupTargetReconciler>();
        services.AddSingleton<ArchiveContentTransfer>();
        services.AddSingleton<ArchiveManifestStore>();
        services.AddSingleton<OperationProgressFactory>();
        services.AddSingleton<IArchiveSynchronizer, ArchiveSynchronizer>();
        services.AddSingleton<IRestorePathVerifier, RestorePathVerifier>();
        services.AddSingleton<IHistoryDeduplicator, HistoryDeduplicator>();
        return services;
    }
}
