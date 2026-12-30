using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yabt.Common;
using Yabt.Core.Abstractions;
using Yabt.Core.Models;
using Yabt.Metadata;

namespace Yabt.Sync.Implementation;

internal sealed class HistoryDeduplicator
(
    ILogger<HistoryDeduplicator> _logger,
    IBackupRootLocator _backupRootLocator,
    IArchiveLocationResolver _locationResolver,
    IEnumerable<IBackupRootStoreResolver> storeResolvers,
    IHistoryManifestSerializer _historyManifestSerializer,
    IHistoryReferenceSerializer _historyReferenceSerializer,
    IOptionsMonitor<YabtSyncOptions> _options,
    ITemporaryContentFactory _temporaryContentFactory,
    IOptionsMonitor<TemporaryContentOptions> _temporaryOptions
) : IHistoryDeduplicator
{
    private const int BufferSize = 81_920;

    private static readonly byte[] InvalidationMarkerContent = Encoding.UTF8.GetBytes
    (
        "{\"documentType\":\"yabt.historyManifestInvalidation\",\"schemaVersion\":1}\n"
    );

    private static readonly IReadOnlyDictionary<string, string> EmptyMetadata =
        new Dictionary<string, string>(StringComparer.Ordinal).ToFrozenDictionary(StringComparer.Ordinal);

    private readonly FrozenDictionary<string, IBackupRootStoreResolver> _storeResolvers =
        storeResolvers.ToFrozenDictionary(resolver => resolver.StoreKind, StringComparer.Ordinal);

    public async Task<HistoryDeduplicationResult> DeduplicateAsync
    (
        HistoryDeduplicationRequest request,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogTrace(nameof(DeduplicateAsync));

        using var configurationWarnings = ConfigurationWarnings.BeginOperation();
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ArchiveRoot))
        {
            throw new YabtSyncException("History deduplication requires an archive root path.");
        }

        try
        {
            var archiveRootPath = Path.GetFullPath(request.ArchiveRoot);
            var rootLocation = await _backupRootLocator.LocateRootAsync(
                archiveRootPath,
                cancellationToken);
            var descriptor = rootLocation.Descriptor;
            if (descriptor.RecoveryPoints == true)
            {
                throw new YabtSyncException("History deduplication is disabled for recovery point archives.");
            }
            ValidateLayout(descriptor.Layout);
            var historyPrefix = ArchiveLayout.NormalizeObjectKey(descriptor.Layout.HistPrefix);

            var tinyFileMaximumBytes = ArchiveHistoryDeduplication.GetEffectiveTinyFileMaximumBytes(
                descriptor.HistoryDeduplicationTinyFileMaximumBytes);
            if (!ArchiveHistoryDeduplication.IsSupportedTinyFileMaximumBytes(tinyFileMaximumBytes))
            {
                throw new YabtSyncException(
                    "History deduplication tiny-file maximum bytes must not be negative.");
            }

            var selected = GetTargetStoreConfiguration(descriptor, request.TargetStoreId);
            var targetStore = ResolveTargetStore(selected, rootLocation.RootPath);
            using var temporaryStorage = TemporaryStorageValidation.BeginOperation
            (
                path => _locationResolver.ValidateTemporaryStorageLocations(path, source: null, targetStore)
            );
            using var indexOperation = TemporaryIndex.BeginOperation(_temporaryOptions.CurrentValue);
            using var index = TemporaryIndex.Create();
            if (targetStore is not IArchiveMutableObjectStore mutableTargetStore)
            {
                throw new YabtSyncException(
                    "The selected target store does not support guarded history compaction mutations.");
            }

            await targetStore.EnsureReadyAsync(cancellationToken);

            await using IArchiveMutationLock? mutationLock = request.DryRun ?
                null :
                await mutableTargetStore.AcquireArchiveMutationLockAsync
                (
                    cancellationToken,
                    _options.CurrentValue.GetValidatedLockDocumentMaximumBytes()
                );
            using var operationCancellation = mutationLock is null ?
                null :
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    mutationLock.LockLostToken);
            var operationCancellationToken = operationCancellation?.Token ?? cancellationToken;
            if (_storeResolvers[selected.Kind].SupportsRecoveryPoints)
            {
                await PointFiles.RejectProtectedTargetAsync(targetStore, operationCancellationToken);
            }
            if (targetStore is IArchiveMoveRecovery recovery)
            {
                await recovery.CheckPendingMoveAsync(canResume: null, operationCancellationToken);
            }

            var manifestKey = descriptor.Layout.ToHistoryObjectKey(ArchiveHistoryFileNames.Manifest);
            var invalidationMarkerKey = descriptor.Layout.ToHistoryObjectKey(
                ArchiveHistoryManifest.InvalidationMarkerFileName);
            var markerExists = await targetStore.ExistsAsync(
                invalidationMarkerKey,
                operationCancellationToken);
            var existingManifest = await ReadExistingManifestAsync(
                targetStore,
                manifestKey,
                trustManifest: !markerExists,
                operationCancellationToken);
            var scan = await ScanHistoryAsync(
                mutableTargetStore,
                descriptor.Layout,
                index,
                operationCancellationToken);
            using var referenceBackings = SelectIndependentReferenceBackings
            (
                scan.Occurrences.Concat(scan.OrphanReferences),
                index,
                operationCancellationToken
            );

            using var plans = await CreateDeduplicationPlansAsync(
                targetStore,
                descriptor.Layout,
                scan.Occurrences,
                scan.StoredRelativePaths,
                tinyFileMaximumBytes,
                index,
                operationCancellationToken);
            using var canonicalBackings = index.CreateDictionary<HistoryOccurrence>();
            var backingCandidates = referenceBackings.Concat(plans.Select(plan => plan.Canonical));
            foreach (var candidate in backingCandidates)
            {
                operationCancellationToken.ThrowIfCancellationRequested();
                canonicalBackings.TryAdd(candidate.PhysicalKey, candidate);
            }
            await EnsureCanonicalBackingsStillMatchAsync
            (
                mutableTargetStore,
                canonicalBackings.Values,
                operationCancellationToken
            );
            var objectsToRemove = plans.Select(plan => plan.Original).Concat(scan.OrphanReferences);
            foreach (var original in objectsToRemove)
            {
                await EnsureIndependentMaterializationAsync(mutableTargetStore, original, operationCancellationToken);
            }

            LogUnchangedHistoryOccurrences(
                scan.Occurrences,
                plans,
                tinyFileMaximumBytes,
                index,
                operationCancellationToken);

            using var nextEntries = index.CreateDictionary<ArchiveHistoryManifestEntry>();
            var tinyObjectCount = 0;
            var referenceObjectCount = 0;
            foreach (var occurrence in scan.Occurrences)
            {
                operationCancellationToken.ThrowIfCancellationRequested();
                nextEntries.Add(occurrence.Entry.RelativePath, occurrence.Entry);
                if (occurrence.IsDeduplicationEligible && occurrence.Entry.ContentLength <= tinyFileMaximumBytes)
                {
                    tinyObjectCount++;
                }
                if (string.Equals
                (
                    occurrence.Entry.Representation, ArchiveHistoryEntryRepresentation.Reference, StringComparison.Ordinal
                )) { referenceObjectCount++; }
            }
            long bytesSaved = 0;
            foreach (var plan in plans)
            {
                operationCancellationToken.ThrowIfCancellationRequested();
                nextEntries[plan.Original.Entry.RelativePath] = plan.Reference.Entry;
                bytesSaved = checked(bytesSaved + plan.BytesSaved);
            }

            using var nextManifest = _historyManifestSerializer.Create
            (
                nextEntries.Enumerate(operationCancellationToken).Select(pair => pair.Value)
            );
            var duplicateGroupCount = CountDuplicateGroups(scan.Occurrences, index, operationCancellationToken);

            if (request.DryRun)
            {
                foreach (var plan in plans)
                {
                    operationCancellationToken.ThrowIfCancellationRequested();
                    _logger.LogHistoryWouldDeduplicateObject(
                        plan.Original.Entry.RelativePath,
                        plan.Canonical.Entry.RelativePath,
                        plan.BytesSaved);
                }

                foreach (var orphanReference in scan.OrphanReferences)
                {
                    operationCancellationToken.ThrowIfCancellationRequested();
                    _logger.LogHistoryControlMetadataOperation(
                        "Would delete orphan reference",
                        orphanReference.Entry.StoredRelativePath);
                }

                return CreateResult(
                    dryRun: true,
                    scan,
                    referenceObjectCount,
                    duplicateGroupCount,
                    plans.Count,
                    tinyObjectCount,
                    bytesSaved);
            }

            var manifestNeedsWrite = markerExists ||
                existingManifest.ManifestHash is null ||
                !string.Equals(
                    existingManifest.ManifestHash,
                    nextManifest.ManifestHash,
                    StringComparison.Ordinal) ||
                plans.Count != 0 ||
                scan.OrphanReferences.Count != 0;
            if (manifestNeedsWrite)
            {
                await ApplyPlansAsync(
                    mutableTargetStore,
                    descriptor.Layout,
                    manifestKey,
                    invalidationMarkerKey,
                    markerExists,
                    existingManifest,
                    nextManifest,
                    plans,
                    canonicalBackings.Values,
                    scan.OrphanReferences,
                    operationCancellationToken);
            }
            else
            {
                _logger.LogHistoryControlMetadataOperation(
                    "Determined unchanged",
                    manifestKey);
            }

            return CreateResult(
                dryRun: false,
                scan,
                referenceObjectCount,
                duplicateGroupCount,
                plans.Count,
                tinyObjectCount,
                bytesSaved);
        }
        catch (Exception ex)
        {
            throw new YabtSyncException(
                $"History deduplication failed for archive root '{request.ArchiveRoot}'.",
                ex);
        }
    }

    private IObjectStore ResolveTargetStore
    (
        BackupRootStore targetStoreConfiguration,
        string descriptorRootPath
    )
    {
        _logger.LogTrace(nameof(ResolveTargetStore));

        if (!_storeResolvers.TryGetValue(targetStoreConfiguration.Kind, out var resolver))
        {
            throw new YabtSyncException(
                $"No object store resolver is registered for store kind '{targetStoreConfiguration.Kind}'.");
        }

        return resolver.ResolveStore(targetStoreConfiguration, descriptorRootPath);
    }

    private BackupRootStore GetTargetStoreConfiguration
    (
        BackupRootDescriptor descriptor,
        string? requestedStoreId
    )
    {
        _logger.LogTrace(nameof(GetTargetStoreConfiguration));

        var stores = descriptor.Stores?.ToArray() ?? [];
        if (stores.Length == 0)
        {
            throw new YabtSyncException("Backup root descriptor does not define any target stores.");
        }

        var effectiveStoreId = string.IsNullOrWhiteSpace(requestedStoreId) ?
            descriptor.DefaultStoreId :
            requestedStoreId;
        if (!string.IsNullOrWhiteSpace(effectiveStoreId))
        {
            var selectedStore = stores.FirstOrDefault(store => string.Equals(
                store.Id,
                effectiveStoreId,
                StringComparison.OrdinalIgnoreCase));
            return selectedStore ??
                throw new YabtSyncException(
                    $"Backup root descriptor does not define target store '{effectiveStoreId}'.");
        }

        if (stores.Length > 1)
        {
            _logger.LogMultipleTargetStoresWithoutSelection(descriptor.ArchiveId, stores[0].Id);
        }

        return stores[0];
    }

    private async Task<HistoryScan> ScanHistoryAsync
    (
        IArchiveMutableObjectStore targetStore,
        ArchiveLayout layout,
        TemporaryIndex index,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(ScanHistoryAsync));

        var historyPrefix = ArchiveLayout.NormalizeObjectKey(layout.HistPrefix);
        using var listedObjects = index.CreateCollection<ArchiveObjectInfo>();
        _logger.LogHistoryObjectRead(historyPrefix, "history enumeration");
        var folderItems = targetStore.GetFolderItemsAsync(
            historyPrefix,
            recursive: true,
            cancellationToken);
        await foreach (var item in folderItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Object is not null)
            {
                listedObjects.Add(item.Object, item.Object.Key);
            }
        }

        using var actuals = index.CreateDictionary<HistoryOccurrence>();
        using var references = index.CreateCollection<HistoryOccurrence>();
        var storedRelativePaths = index.CreateSet();
        var orderedObjects = listedObjects.EnumerateOrdered(cancellationToken);
        foreach (var archiveObject in orderedObjects)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relativePath = ArchiveLayout.RemovePrefix(archiveObject.Key, historyPrefix);
            if (IsHistoryControlPath(relativePath))
            {
                continue;
            }

            storedRelativePaths.Add(relativePath);
            var referenceOccurrence = await TryReadReferenceAsync(
                targetStore,
                archiveObject,
                relativePath,
                cancellationToken);
            if (referenceOccurrence is not null)
            {
                references.Add
                (
                    referenceOccurrence,
                    referenceOccurrence.Entry.RelativePath + "\0" + referenceOccurrence.Entry.StoredRelativePath
                );
                continue;
            }

            var occurrence = await ReadMaterializedOccurrenceAsync(
                targetStore,
                archiveObject,
                relativePath,
                cancellationToken);
            if (!actuals.TryAdd(relativePath, occurrence))
            {
                throw new YabtSyncException(
                    $"History contains more than one materialized occurrence for '{relativePath}'.");
            }
        }

        using var occurrencesByPath = index.CreateDictionary<HistoryOccurrence>();
        foreach (var actual in actuals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            occurrencesByPath.Add(actual.Key, actual.Value);
        }

        var orphanReferences = index.CreateCollection<HistoryOccurrence>();
        HistoryOccurrence? selectedReference = null;
        var orderedReferences = references.EnumerateOrdered(cancellationToken);
        foreach (var reference in orderedReferences)
        {
            if (actuals.TryGetValue(reference.Entry.RelativePath, out var actual))
            {
                EnsureActualAndReferenceDescribeSameOccurrence(actual, reference);
                orphanReferences.Add(reference);
                continue;
            }

            if (selectedReference is not null && string.Equals
                (
                    selectedReference.Entry.RelativePath,
                    reference.Entry.RelativePath,
                    StringComparison.Ordinal
                ))
            {
                EnsureReferencesDescribeSameContent(selectedReference, reference);
                orphanReferences.Add(reference);
                continue;
            }

            selectedReference = reference;
            occurrencesByPath.Add(reference.Entry.RelativePath, reference);
        }

        var occurrences = index.CreateCollection<HistoryOccurrence>();
        foreach (var occurrence in occurrencesByPath.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            occurrences.Add(occurrence);
        }

        return new(occurrences, orphanReferences, storedRelativePaths);
    }

    private async Task<HistoryOccurrence?> TryReadReferenceAsync
    (
        IObjectStore targetStore,
        ArchiveObjectInfo archiveObject,
        string storedRelativePath,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(TryReadReferenceAsync));

        if (!storedRelativePath.EndsWith(
                ArchiveHistoryFileNames.ReferenceSuffix,
                StringComparison.Ordinal))
        {
            return null;
        }

        _logger.LogHistoryControlMetadataOperation(
            "Reading",
            storedRelativePath);
        await using var content = await targetStore.OpenReadAsync(
            archiveObject.Key,
            cancellationToken);
        await using var serializedReference = _temporaryContentFactory.Create();
        using var hashingContent = new ContentHashingReadStream(content.Content);
        await hashingContent.CopyToAsync(serializedReference, cancellationToken);
        var rawContentHash = hashingContent.CompleteHash();
        await serializedReference.SealAsync(cancellationToken);
        await using var typeCheckContent = serializedReference.OpenRead();
        if (!await HasHistoryReferenceDocumentTypeAsync(typeCheckContent, cancellationToken))
        {
            return null;
        }

        await using var parseContent = serializedReference.OpenRead();
        var reference = await _historyReferenceSerializer.ReadAsync(
            parseContent,
            cancellationToken);
        if (!string.Equals(
                reference.Entry.StoredRelativePath,
                storedRelativePath,
                StringComparison.Ordinal))
        {
            throw new YabtSyncException(
                $"History reference '{storedRelativePath}' declares stored path " +
                $"'{reference.Entry.StoredRelativePath}'.");
        }

        return new
        (
            reference.Entry,
            archiveObject.Key,
            rawContentHash,
            IsDeduplicationEligiblePath(reference.Entry.RelativePath)
        );
    }

    private static async Task<bool> HasHistoryReferenceDocumentTypeAsync
    (
        Stream serializedReference,
        CancellationToken cancellationToken
    ) => await MetadataJsonDocumentType.HasAsync
    (
        serializedReference,
        ArchiveHistoryContentReference.ExpectedDocumentType,
        cancellationToken
    );

    private async Task<HistoryOccurrence> ReadMaterializedOccurrenceAsync
    (
        IArchiveMutableObjectStore targetStore,
        ArchiveObjectInfo archiveObject,
        string relativePath,
        CancellationToken cancellationToken
    )
    {
        _logger.LogHistoryObjectRead(relativePath, "history scan");
        await using var content = await targetStore.OpenReadAsync(
            archiveObject.Key,
            cancellationToken);
        using var hashingContent = new ContentHashingReadStream(content.Content);
        await hashingContent.CopyToAsync(Stream.Null, cancellationToken);
        var contentHash = hashingContent.CompleteHash();
        var metadata = content.Metadata is null ?
            null :
            new Dictionary<string, string>(content.Metadata, StringComparer.Ordinal);
        var entry = new ArchiveHistoryManifestEntry
        (
            relativePath,
            relativePath,
            ArchiveHistoryEntryRepresentation.Materialized,
            hashingContent.BytesRead,
            contentHash,
            archiveObject.LastModifiedUtc?.ToUniversalTime(),
            content.ContentType,
            metadata
        );

        return new
        (
            entry,
            archiveObject.Key,
            contentHash,
            IsDeduplicationEligiblePath(relativePath),
            await targetStore.IsIndependentMaterializationAsync(archiveObject.Key, cancellationToken)
        );
    }

    private async Task<DiskEntryCollection<ReferencePlan>> CreateDeduplicationPlansAsync
    (
        IObjectStore targetStore,
        ArchiveLayout layout,
        IEnumerable<HistoryOccurrence> occurrences,
        ISet<string> storedRelativePaths,
        long tinyFileMaximumBytes,
        TemporaryIndex index,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(CreateDeduplicationPlansAsync));

        var plans = index.CreateCollection<ReferencePlan>();
        using var candidates = index.CreateCollection<HistoryOccurrence>();
        foreach (var occurrence in occurrences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (occurrence.IsDeduplicationEligible && occurrence.IsIndependentMaterialization &&
                occurrence.Entry.ContentLength > tinyFileMaximumBytes && string.Equals
                (
                    occurrence.Entry.Representation,
                    ArchiveHistoryEntryRepresentation.Materialized,
                    StringComparison.Ordinal
                ))
            {
                candidates.Add
                (
                    occurrence,
                    ContentGroupKey(occurrence) + "\0" + occurrence.Entry.RelativePath
                );
            }
        }

        HistoryOccurrence? canonical = null;
        string? currentGroup = null;
        var orderedCandidates = candidates.EnumerateOrdered(cancellationToken);
        foreach (var duplicate in orderedCandidates)
        {
            var groupKey = ContentGroupKey(duplicate);
            if (canonical is null || !string.Equals(currentGroup, groupKey, StringComparison.Ordinal))
            {
                canonical = duplicate;
                currentGroup = groupKey;
                continue;
            }

            _logger.LogHistoryObjectRead
            (
                canonical.Entry.RelativePath,
                "byte-for-byte deduplication comparison"
            );
            _logger.LogHistoryObjectRead
            (
                duplicate.Entry.RelativePath,
                "byte-for-byte deduplication comparison"
            );
            if (!await HaveSameBytesAsync
                (
                    targetStore,
                    canonical.PhysicalKey,
                    duplicate.PhysicalKey,
                    cancellationToken
                ))
            {
                throw new YabtSyncException
                (
                    $"History objects '{canonical.Entry.RelativePath}' and " +
                    $"'{duplicate.Entry.RelativePath}' have the same content hash and length " +
                    "but different bytes."
                );
            }

            var referenceRelativePath = await AllocateReferenceRelativePathAsync
            (
                targetStore,
                layout,
                duplicate.Entry.RelativePath,
                storedRelativePaths,
                cancellationToken
            );
            var referenceEntry = duplicate.Entry with
            {
                StoredRelativePath = referenceRelativePath,
                Representation = ArchiveHistoryEntryRepresentation.Reference,
            };
            var reference = _historyReferenceSerializer.Create(referenceEntry);
            await using var serializedReference = _temporaryContentFactory.Create();
            await _historyReferenceSerializer.WriteAsync(reference, serializedReference, cancellationToken);
            var manifestEntryAdditionalBytes = GetManifestEntryAdditionalBytes(duplicate.Entry, referenceEntry);
            var bytesSaved = duplicate.Entry.ContentLength - serializedReference.Length - manifestEntryAdditionalBytes;
            if (bytesSaved <= 0)
            {
                storedRelativePaths.Remove(referenceRelativePath);
                continue;
            }

            plans.Add(new(canonical, duplicate, reference, bytesSaved));
        }

        return plans;
    }

    private static async Task<string> AllocateReferenceRelativePathAsync
    (
        IObjectStore targetStore,
        ArchiveLayout layout,
        string originalRelativePath,
        ISet<string> storedRelativePaths,
        CancellationToken cancellationToken
    )
    {
        for (var sequence = 0; ; sequence++)
        {
            var candidate = sequence == 0 ?
                ArchiveHistoryFileNames.CreateReferencePath(originalRelativePath) :
                $"{originalRelativePath}.{sequence}{ArchiveHistoryFileNames.ReferenceSuffix}";
            if (!storedRelativePaths.Add(candidate))
            {
                continue;
            }

            var candidateKey = layout.ToHistoryObjectKey(candidate);
            if (!await targetStore.ExistsAsync(candidateKey, cancellationToken))
            {
                return candidate;
            }

            storedRelativePaths.Remove(candidate);
        }
    }

    private async Task ApplyPlansAsync
    (
        IArchiveMutableObjectStore targetStore,
        ArchiveLayout layout,
        string manifestKey,
        string invalidationMarkerKey,
        bool markerExists,
        ExistingManifest existingManifest,
        ArchiveHistoryManifest nextManifest,
        IReadOnlyList<ReferencePlan> plans,
        IEnumerable<HistoryOccurrence> canonicalBackings,
        IReadOnlyList<HistoryOccurrence> orphanReferences,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(ApplyPlansAsync));

        if (markerExists)
        {
            _logger.LogHistoryControlMetadataOperation(
                "Reading",
                invalidationMarkerKey);
        }
        var markerHash = markerExists ?
            await ComputeObjectHashAsync(targetStore, invalidationMarkerKey, cancellationToken) :
            ArchiveHash.Compute(InvalidationMarkerContent);
        if (!markerExists)
        {
            await targetStore.UploadAsync(
                invalidationMarkerKey,
                new MemoryStream(InvalidationMarkerContent, writable: false),
                "application/json",
                EmptyMetadata,
                cancellationToken);
            _logger.LogHistoryControlMetadataOperation(
                "Wrote",
                invalidationMarkerKey);
        }

        foreach (var plan in plans)
        {
            var referenceKey = layout.ToHistoryObjectKey(plan.Reference.Entry.StoredRelativePath);
            await using var serializedReference = _temporaryContentFactory.Create();
            await _historyReferenceSerializer.WriteAsync
            (
                plan.Reference,
                serializedReference,
                cancellationToken
            );
            await serializedReference.SealAsync(cancellationToken);
            await using var referenceContent = serializedReference.OpenRead();
            await targetStore.UploadAsync(
                referenceKey,
                referenceContent,
                "application/json",
                EmptyMetadata,
                cancellationToken);
            _logger.LogHistoryControlMetadataOperation(
                "Wrote",
                plan.Reference.Entry.StoredRelativePath);
        }

        await using var serializedManifest = _temporaryContentFactory.Create();
        await _historyManifestSerializer.WriteAsync(
            nextManifest,
            serializedManifest,
            cancellationToken);
        await serializedManifest.SealAsync(cancellationToken);
        await using var manifestContent = serializedManifest.OpenRead();
        if (existingManifest.Exists)
        {
            var replaced = await targetStore.TryReplaceIfContentHashMatchesAsync(
                manifestKey,
                existingManifest.RawContentHash ??
                    throw new YabtSyncException("Existing history manifest did not have a byte hash."),
                manifestContent,
                "application/json",
                EmptyMetadata,
                cancellationToken);
            if (!replaced)
            {
                throw new YabtSyncException(
                    "History manifest changed while the replacement was being published.");
            }

            _logger.LogHistoryControlMetadataOperation("Replaced", manifestKey);
        }
        else
        {
            await targetStore.UploadAsync(
                manifestKey,
                manifestContent,
                "application/json",
                EmptyMetadata,
                cancellationToken);
            _logger.LogHistoryControlMetadataOperation("Wrote", manifestKey);
        }

        await EnsureCanonicalBackingsStillMatchAsync(
            targetStore,
            canonicalBackings,
            cancellationToken);

        // Remove obsolete references while their corresponding materialized objects still exist.
        // If cleanup is interrupted, the next rebuild can therefore prefer the complete object.
        // Deleting planned originals only after this loop prevents two disagreeing references from
        // becoming the only descriptions of one logical historical occurrence.
        foreach (var orphanReference in orphanReferences)
        {
            await EnsureIndependentMaterializationAsync(targetStore, orphanReference, cancellationToken);
            var deleted = await targetStore.TryDeleteIfContentHashMatchesAsync(
                orphanReference.PhysicalKey,
                orphanReference.StoredObjectContentHash,
                cancellationToken);
            if (!deleted)
            {
                throw new YabtSyncException(
                    $"Orphan history reference '{orphanReference.Entry.StoredRelativePath}' changed before cleanup.");
            }

            _logger.LogHistoryControlMetadataOperation(
                "Deleted",
                orphanReference.Entry.StoredRelativePath);
        }

        foreach (var plan in plans)
        {
            await EnsureIndependentMaterializationAsync(targetStore, plan.Original, cancellationToken);
            var deleted = await targetStore.TryDeleteIfContentHashMatchesAsync(
                plan.Original.PhysicalKey,
                plan.Original.StoredObjectContentHash,
                cancellationToken);
            if (!deleted)
            {
                throw new YabtSyncException(
                    $"Historical object '{plan.Original.Entry.RelativePath}' changed before it could be replaced.");
            }

            _logger.LogHistoryObjectDeduplicated(
                plan.Original.Entry.RelativePath,
                plan.Canonical.Entry.RelativePath,
                plan.BytesSaved);
        }

        var markerDeleted = await targetStore.TryDeleteIfContentHashMatchesAsync(
            invalidationMarkerKey,
            markerHash,
            cancellationToken);
        if (!markerDeleted)
        {
            throw new YabtSyncException(
                "History manifest invalidation marker changed before it could be cleared.");
        }
        _logger.LogHistoryControlMetadataOperation(
            "Deleted",
            invalidationMarkerKey);
    }

    private async Task<ExistingManifest> ReadExistingManifestAsync
    (
        IObjectStore targetStore,
        string manifestKey,
        bool trustManifest,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(ReadExistingManifestAsync));

        if (!await targetStore.ExistsAsync(manifestKey, cancellationToken))
        {
            return new(false, null, null);
        }

        _logger.LogHistoryControlMetadataOperation("Reading", manifestKey);
        await using var content = await targetStore.OpenReadAsync(manifestKey, cancellationToken);
        await using var serializedManifest = _temporaryContentFactory.Create();
        using var hashingContent = new ContentHashingReadStream(content.Content);
        await hashingContent.CopyToAsync
        (
            trustManifest ? serializedManifest : Stream.Null,
            cancellationToken
        );
        var rawContentHash = hashingContent.CompleteHash();
        string? manifestHash = null;
        if (trustManifest)
        {
            try
            {
                await serializedManifest.SealAsync(cancellationToken);
                await using var parseContent = serializedManifest.OpenRead();
                using var manifest = await _historyManifestSerializer.ReadAsync(
                    parseContent,
                    cancellationToken);
                manifestHash = manifest.ManifestHash;
            }
            catch (Exception)
            {
                _logger.LogHistoryControlMetadataOperation(
                    "Ignored invalid or unreadable; scan will rebuild",
                    manifestKey);
                manifestHash = null;
            }
        }

        return new(true, manifestHash, rawContentHash);
    }

    private static async Task<string> ComputeObjectHashAsync
    (
        IObjectStore targetStore,
        string key,
        CancellationToken cancellationToken
    )
    {
        await using var content = await targetStore.OpenReadAsync(key, cancellationToken);
        using var hashingContent = new ContentHashingReadStream(content.Content);
        await hashingContent.CopyToAsync(Stream.Null, cancellationToken);
        return hashingContent.CompleteHash();
    }

    private async Task EnsureCanonicalBackingsStillMatchAsync
    (
        IArchiveMutableObjectStore targetStore,
        IEnumerable<HistoryOccurrence> canonicalOccurrences,
        CancellationToken cancellationToken
    )
    {
        _logger.LogTrace(nameof(EnsureCanonicalBackingsStillMatchAsync));

        foreach (var canonicalOccurrence in canonicalOccurrences)
        {
            await EnsureIndependentMaterializationAsync(targetStore, canonicalOccurrence, cancellationToken);
            _logger.LogHistoryObjectRead(
                canonicalOccurrence.Entry.RelativePath,
                "deduplication backing validation");
            var currentHash = await ComputeObjectHashAsync(
                targetStore,
                canonicalOccurrence.PhysicalKey,
                cancellationToken);
            if (!string.Equals(
                    currentHash,
                    canonicalOccurrence.StoredObjectContentHash,
                    StringComparison.Ordinal))
            {
                throw new YabtSyncException(
                    $"Materialized history backing '{canonicalOccurrence.Entry.RelativePath}' " +
                    "changed before redundant objects could be removed.");
            }
        }
    }

    private static async Task EnsureIndependentMaterializationAsync
    (
        IArchiveMutableObjectStore targetStore,
        HistoryOccurrence occurrence,
        CancellationToken cancellationToken
    )
    {
        if (!await targetStore.IsIndependentMaterializationAsync(occurrence.PhysicalKey, cancellationToken))
        {
            throw new YabtSyncException
            (
                $"History object '{occurrence.Entry.StoredRelativePath}' does not have independent storage. " +
                    "Shared materializations cannot back references or be removed by deduplication."
            );
        }
    }

    private static async Task<bool> HaveSameBytesAsync
    (
        IObjectStore targetStore,
        string leftKey,
        string rightKey,
        CancellationToken cancellationToken
    )
    {
        await using var left = await targetStore.OpenReadAsync(leftKey, cancellationToken);
        await using var right = await targetStore.OpenReadAsync(rightKey, cancellationToken);
        var leftBuffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var rightBuffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                var leftLength = await FillBufferAsync(
                    left.Content,
                    leftBuffer.AsMemory(0, BufferSize),
                    cancellationToken);
                var rightLength = await FillBufferAsync(
                    right.Content,
                    rightBuffer.AsMemory(0, BufferSize),
                    cancellationToken);
                if (leftLength != rightLength)
                {
                    return false;
                }

                if (leftLength == 0)
                {
                    return true;
                }

                if (!leftBuffer.AsSpan(0, leftLength).SequenceEqual(
                        rightBuffer.AsSpan(0, rightLength)))
                {
                    return false;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(leftBuffer);
            ArrayPool<byte>.Shared.Return(rightBuffer);
        }
    }

    private static async Task<int> FillBufferAsync
    (
        Stream stream,
        Memory<byte> buffer,
        CancellationToken cancellationToken
    )
    {
        var totalBytesRead = 0;
        while (totalBytesRead < buffer.Length)
        {
            var bytesRead = await stream.ReadAsync(buffer[totalBytesRead..], cancellationToken);
            if (bytesRead == 0)
            {
                break;
            }

            totalBytesRead += bytesRead;
        }

        return totalBytesRead;
    }

    private static int CountDuplicateGroups
    (
        IEnumerable<HistoryOccurrence> occurrences,
        TemporaryIndex index,
        CancellationToken cancellationToken
    )
    {
        using var counts = index.CreateDictionary<int>();
        var duplicates = 0;
        foreach (var occurrence in occurrences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!occurrence.IsDeduplicationEligible) { continue; }
            var key = ContentGroupKey(occurrence);
            counts.TryGetValue(key, out var count);
            if (count == 0) { counts.Add(key, 1); }
            else if (count == 1)
            {
                counts[key] = 2;
                duplicates++;
            }
        }

        return duplicates;
    }

    private static string ContentGroupKey(HistoryOccurrence occurrence) => string.Create
    (
        CultureInfo.InvariantCulture,
        $"{occurrence.Entry.ContentHash}\0{occurrence.Entry.ContentLength:D20}"
    );

    private static bool IsHistoryControlPath(string relativePath) =>
        string.Equals(relativePath, ArchiveHistoryFileNames.Manifest, StringComparison.Ordinal) ||
        string.Equals(
            relativePath,
            ArchiveHistoryManifest.InvalidationMarkerFileName,
            StringComparison.Ordinal);

    private static bool IsDeduplicationEligiblePath(string relativePath)
    {
        var normalizedPath = ArchiveLayout.NormalizeObjectKey(relativePath);
        var separator = normalizedPath.LastIndexOf('/');
        var fileName = separator < 0 ? normalizedPath : normalizedPath[(separator + 1)..];
        return !string.Equals(fileName, ArchiveFolderMarkerFileNames.EmptyFolder, StringComparison.Ordinal) &&
            !fileName.EndsWith(ArchiveHistoryFileNames.ReferenceSuffix, StringComparison.Ordinal) &&
            !string.Equals(fileName, BackupRootFileNames.Primary, StringComparison.Ordinal) &&
            !string.Equals(fileName, FolderPolicyFileNames.Primary, StringComparison.Ordinal) &&
            !string.Equals(fileName, ArchiveChangeManifest.UncompressedFileName, StringComparison.Ordinal) &&
            !string.Equals(fileName, ArchiveChangeManifest.BrotliFileName, StringComparison.Ordinal) &&
            !string.Equals(fileName, ArchiveChangeManifest.InvalidationMarkerFileName, StringComparison.Ordinal) &&
            !fileName.EndsWith(
                ArchivePackageManifestFileNames.AdjacentSuffix,
                StringComparison.Ordinal) &&
            !string.Equals(fileName, ArchiveHistoryFileNames.Manifest, StringComparison.Ordinal) &&
            !string.Equals(
                fileName,
                ArchiveHistoryManifest.InvalidationMarkerFileName,
                StringComparison.Ordinal);
    }

    private static void ValidateLayout(ArchiveLayout layout)
    {
        var historyPrefix = ArchiveLayout.NormalizeObjectPrefix(layout.HistPrefix);
        if (historyPrefix is null)
        {
            throw new YabtSyncException("History deduplication requires a nonempty history prefix.");
        }

        var temporaryPrefix = ArchiveInternalFolderNames.TemporaryUploads;
        var livePrefix = ArchiveLayout.NormalizeObjectPrefix(layout.LivePrefix);
        if (livePrefix is not null && PrefixesOverlap(livePrefix, temporaryPrefix))
        {
            throw new YabtSyncException(
                $"Archive live prefix '{livePrefix}' conflicts with reserved internal prefix " +
                $"'{temporaryPrefix}'.");
        }

        if (PrefixesOverlap(historyPrefix, temporaryPrefix))
        {
            throw new YabtSyncException(
                $"Archive history prefix '{historyPrefix}' conflicts with reserved internal prefix " +
                $"'{temporaryPrefix}'.");
        }

        if (livePrefix is not null && PrefixesOverlap(livePrefix, historyPrefix))
        {
            throw new YabtSyncException(
                $"Archive live prefix '{livePrefix}' overlaps history prefix '{historyPrefix}'.");
        }
    }

    private static bool PrefixesOverlap(string firstPrefix, string secondPrefix) =>
        IsSameOrUnderPrefix(firstPrefix, secondPrefix) ||
        IsSameOrUnderPrefix(secondPrefix, firstPrefix);

    private static bool IsSameOrUnderPrefix(string objectKey, string prefix)
    {
        var normalizedObjectKey = ArchiveLayout.NormalizeObjectKey(objectKey);
        var normalizedPrefix = ArchiveLayout.NormalizeObjectKey(prefix);
        return string.Equals(
                normalizedObjectKey,
                normalizedPrefix,
                StringComparison.OrdinalIgnoreCase) ||
            normalizedObjectKey.StartsWith(
                $"{normalizedPrefix}/",
                StringComparison.OrdinalIgnoreCase);
    }

    private static DiskEntryCollection<HistoryOccurrence> SelectIndependentReferenceBackings
    (
        IEnumerable<HistoryOccurrence> occurrences,
        TemporaryIndex index,
        CancellationToken cancellationToken
    )
    {
        using var groups = index.CreateDictionary<ReferenceBackingGroup>();
        foreach (var occurrence in occurrences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = ContentGroupKey(occurrence);
            var group = groups.TryGetValue(key, out var existing) ?
                existing : new ReferenceBackingGroup(occurrence.Entry.ContentHash, false, null);
            var hasReference = group.HasReference || string.Equals
            (
                occurrence.Entry.Representation,
                ArchiveHistoryEntryRepresentation.Reference,
                StringComparison.Ordinal
            );
            var backing = group.Backing;
            if (occurrence.IsIndependentMaterialization && string.Equals
                (
                    occurrence.Entry.Representation,
                    ArchiveHistoryEntryRepresentation.Materialized,
                    StringComparison.Ordinal
                ) && (backing is null || string.Compare
                (
                    occurrence.Entry.RelativePath,
                    backing.Entry.RelativePath,
                    StringComparison.Ordinal
                ) < 0))
            {
                backing = occurrence;
            }

            groups[key] = group with { HasReference = hasReference, Backing = backing };
        }

        var backings = index.CreateCollection<HistoryOccurrence>();
        var orderedGroups = groups.Enumerate(cancellationToken);
        foreach (var pair in orderedGroups)
        {
            var group = pair.Value;
            if (!group.HasReference) { continue; }
            if (group.Backing is null)
            {
                throw new YabtSyncException(
                    $"History references for hash '{group.ContentHash}' have no " +
                    "independent materialized backing object.");
            }

            backings.Add(group.Backing);
        }

        return backings;
    }

    private static void EnsureActualAndReferenceDescribeSameOccurrence
    (
        HistoryOccurrence actual,
        HistoryOccurrence reference
    )
    {
        var actualEntry = actual.Entry;
        var referenceEntry = reference.Entry;
        if (!string.Equals(actualEntry.ContentHash, referenceEntry.ContentHash, StringComparison.Ordinal) ||
            actualEntry.ContentLength != referenceEntry.ContentLength ||
            !HaveSameExactTimestamp(actualEntry.LastModifiedUtc, referenceEntry.LastModifiedUtc) ||
            !string.Equals(actualEntry.ContentType, referenceEntry.ContentType, StringComparison.Ordinal) ||
            !HaveSameMetadata(actualEntry.Metadata, referenceEntry.Metadata))
        {
            throw new YabtSyncException(
                $"Materialized history object '{actualEntry.RelativePath}' and its reference " +
                "describe different occurrence metadata; both were preserved for manual recovery.");
        }
    }

    private static bool HaveSameExactTimestamp(DateTimeOffset? left, DateTimeOffset? right) =>
        left.HasValue && right.HasValue ?
            left.Value.EqualsExact(right.Value) :
            left.HasValue == right.HasValue;

    private static bool HaveSameMetadata
    (
        IReadOnlyDictionary<string, string>? left,
        IReadOnlyDictionary<string, string>? right
    )
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var rightValue) ||
                !string.Equals(pair.Value, rightValue, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static long GetManifestEntryAdditionalBytes
    (
        ArchiveHistoryManifestEntry materializedEntry,
        ArchiveHistoryManifestEntry referenceEntry
    )
    {
        var materializedStoredPathLength = JsonSerializer.SerializeToUtf8Bytes(
            materializedEntry.StoredRelativePath).LongLength;
        var referenceStoredPathLength = JsonSerializer.SerializeToUtf8Bytes(
            referenceEntry.StoredRelativePath).LongLength;
        var materializedRepresentationLength = JsonSerializer.SerializeToUtf8Bytes(
            materializedEntry.Representation).LongLength;
        var referenceRepresentationLength = JsonSerializer.SerializeToUtf8Bytes(
            referenceEntry.Representation).LongLength;
        return referenceStoredPathLength - materializedStoredPathLength +
            referenceRepresentationLength - materializedRepresentationLength;
    }

    private void LogUnchangedHistoryOccurrences
    (
        IEnumerable<HistoryOccurrence> occurrences,
        IEnumerable<ReferencePlan> plans,
        long tinyFileMaximumBytes,
        TemporaryIndex index,
        CancellationToken cancellationToken
    )
    {
        if (!_logger.IsEnabled(LogLevel.Debug)) { return; }

        using var plannedPaths = index.CreateSet();
        using var canonicalPaths = index.CreateSet();
        foreach (var plan in plans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            plannedPaths.Add(plan.Original.Entry.RelativePath);
            canonicalPaths.Add(plan.Canonical.Entry.RelativePath);
        }

        foreach (var occurrence in occurrences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (plannedPaths.Contains(occurrence.Entry.RelativePath))
            {
                continue;
            }

            if (!occurrence.IsDeduplicationEligible)
            {
                _logger.LogHistoryControlMetadataOperation(
                    "Left unchanged",
                    occurrence.Entry.RelativePath);
                continue;
            }

            var reason = canonicalPaths.Contains(occurrence.Entry.RelativePath) ?
                "it is the stable materialized backing for a deduplicated content group" :
                string.Equals(
                    occurrence.Entry.Representation,
                    ArchiveHistoryEntryRepresentation.Reference,
                    StringComparison.Ordinal) ?
                "it is already represented by a deduplication reference" :
                !occurrence.IsIndependentMaterialization ?
                    "its storage is shared with another object or path" :
                occurrence.Entry.ContentLength <= tinyFileMaximumBytes ?
                    $"its length is at or below the {tinyFileMaximumBytes}-byte threshold" :
                    "no space-saving duplicate was selected";
            _logger.LogHistoryObjectUnchanged(
                occurrence.Entry.RelativePath,
                reason);
        }
    }

    private static void EnsureReferencesDescribeSameContent
    (
        HistoryOccurrence first,
        HistoryOccurrence second
    )
    {
        if (!string.Equals(
                first.Entry.ContentHash,
                second.Entry.ContentHash,
                StringComparison.Ordinal) ||
            first.Entry.ContentLength != second.Entry.ContentLength ||
            !HaveSameExactTimestamp(
                first.Entry.LastModifiedUtc,
                second.Entry.LastModifiedUtc) ||
            !string.Equals(
                first.Entry.ContentType,
                second.Entry.ContentType,
                StringComparison.Ordinal) ||
            !HaveSameMetadata(first.Entry.Metadata, second.Entry.Metadata))
        {
            throw new YabtSyncException(
                $"History references for '{first.Entry.RelativePath}' disagree about their " +
                "original content or occurrence metadata.");
        }
    }

    private static HistoryDeduplicationResult CreateResult
    (
        bool dryRun,
        HistoryScan scan,
        int referenceObjectCount,
        int duplicateGroupCount,
        int replacedObjectCount,
        int tinyObjectCount,
        long bytesSaved
    )
    {
        var action = dryRun ? "would replace" : "replaced";
        var message =
            $"History deduplication {(dryRun ? "dry run " : string.Empty)}completed: " +
            $"scanned {scan.Occurrences.Count} object(s), found {duplicateGroupCount} duplicate group(s), " +
            $"{action} {replacedObjectCount} object(s), skipped {tinyObjectCount} tiny object(s), " +
            $"and {(dryRun ? "would save" : "saved")} {bytesSaved} byte(s).";
        return new
        (
            true,
            message,
            scan.Occurrences.Count,
            referenceObjectCount,
            duplicateGroupCount,
            replacedObjectCount,
            tinyObjectCount,
            bytesSaved
        );
    }

    private sealed record ExistingManifest
    (
        bool Exists,
        string? ManifestHash,
        string? RawContentHash
    );

    private sealed record HistoryOccurrence
    (
        ArchiveHistoryManifestEntry Entry,
        string PhysicalKey,
        string StoredObjectContentHash,
        bool IsDeduplicationEligible,
        bool IsIndependentMaterialization = false
    );

    private sealed record HistoryScan
    (
        IReadOnlyList<HistoryOccurrence> Occurrences,
        IReadOnlyList<HistoryOccurrence> OrphanReferences,
        ISet<string> StoredRelativePaths
    );

    private sealed record ReferencePlan
    (
        HistoryOccurrence Canonical,
        HistoryOccurrence Original,
        ArchiveHistoryContentReference Reference,
        long BytesSaved
    );

    private sealed record ReferenceBackingGroup
    (
        string ContentHash,
        bool HasReference,
        HistoryOccurrence? Backing
    );
}
