using System.Globalization;
using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.Apkg.Entities;
using Aiursoft.Apkg.Services.FileStorage;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Apkg.Services.BackgroundJobs;

public class GarbageCollectionJob(
    ApkgDbContext db,
    FeatureFoldersProvider folders,
    DebResolutionService debResolution,
    IConfiguration configuration,
    ILogger<GarbageCollectionJob> logger) : IBackgroundJob
{
    public const int DefaultRetainedVersionsPerSlot = 1;

    private string BucketsRoot => folders.GetBucketsFolder();
    private string ObjectsRoot => folders.GetObjectsFolder();
    private string AppStreamObjectsRoot => folders.GetAppStreamObjectsFolder();

    public string Name => "APT Garbage Collection";

    public string Description => "Prunes superseded package versions per slot and cleans up orphaned buckets, packages, and physical files to free up disk and DB space.";

    public async Task ExecuteAsync()
    {
        logger.LogInformation("GarbageCollectionJob started.");

        // 0. Prune superseded historical ApkgDebPackages per (RepositoryId, Package, Architecture) slot
        //    so their unreferenced CAS .deb files can be reclaimed in step 4.
        await PruneSupersededLocalPackagesAsync();

        // 1. Identify active buckets
        var activeMirrorPrimary = await db.AptMirrors
            .Where(m => m.PrimaryBucketId != null)
            .Select(m => m.PrimaryBucketId!.Value)
            .ToListAsync();

        var activeMirrorSecondary = await db.AptMirrors
            .Where(m => m.SecondaryBucketId != null)
            .Select(m => m.SecondaryBucketId!.Value)
            .ToListAsync();

        var activeRepoPrimaryBuckets = await db.AptRepositories
            .Where(r => r.PrimaryBucketId != null)
            .Select(r => r.PrimaryBucketId!.Value)
            .ToListAsync();

        // SecondaryBucketId buckets are being staged for signing — they must never be deleted,
        // even though they are not yet referenced by PrimaryBucketId.
        var activeRepoSecondaryBuckets = await db.AptRepositories
            .Where(r => r.SecondaryBucketId != null)
            .Select(r => r.SecondaryBucketId!.Value)
            .ToListAsync();

        var activeBucketIds = activeMirrorPrimary
            .Union(activeMirrorSecondary)
            .Union(activeRepoPrimaryBuckets)
            .Union(activeRepoSecondaryBuckets)
            .Distinct()
            .ToList();

        // Unreferenced buckets are definitively orphaned and safe to delete immediately.
        // Both MirrorSyncJob and RepositorySyncJob set SecondaryBucketId right after bucket
        // creation (before any long-running work), so any bucket not in the active set is
        // either a crash remnant or a completed old build — both are safe to remove.
        var orphanedBuckets = await db.AptBuckets
            .Where(b => !activeBucketIds.Contains(b.Id))
            .Select(b => b.Id)
            .ToListAsync();

        logger.LogInformation("Found {Count} orphaned buckets to delete.", orphanedBuckets.Count);

        var isInMemoryDb = db.Database.IsInMemory();

        foreach (var bucketId in orphanedBuckets)
        {
            // 1. Delete physical bucket directory (Packages, Packages.gz)
            var bucketDir = Path.Combine(BucketsRoot, bucketId.ToString());
            if (Directory.Exists(bucketDir))
            {
                Directory.Delete(bucketDir, true);
            }

            // 2. Delete packages from DB
            // For real databases (Sqlite, MySQL): Use ExecuteDeleteAsync() for zero memory allocation
            // For InMemory tests: Use RemoveRange() since InMemory doesn't support ExecuteDeleteAsync()
            if (isInMemoryDb)
            {
                var packagesToDelete = await db.AptPackages.Where(p => p.BucketId == bucketId).ToListAsync();
                db.AptPackages.RemoveRange(packagesToDelete);
                var bucketToDelete = await db.AptBuckets.FirstOrDefaultAsync(b => b.Id == bucketId);
                if (bucketToDelete != null)
                {
                    db.AptBuckets.Remove(bucketToDelete);
                }
                await db.SaveChangesAsync();
            }
            else
            {
                // Direct SQL DELETE: avoids loading 70k rows into EF ChangeTracker
                await db.AptPackages.Where(p => p.BucketId == bucketId).ExecuteDeleteAsync();
                await db.AptBuckets.Where(b => b.Id == bucketId).ExecuteDeleteAsync();
            }
        }

        // 4. Clean up orphaned CAS physical files (.deb)
        if (Directory.Exists(ObjectsRoot))
        {
            // Get all referenced hashes
            var referencedHashes = await db.AptPackages
                .Select(p => p.SHA256)
                .Distinct()
                .ToListAsync();

            var localPackageHashes = await db.ApkgDebPackages
                .Select(lp => lp.SHA256)
                .Distinct()
                .ToListAsync();

            var hashSet = new HashSet<string>(
                referencedHashes.Concat(localPackageHashes).Select(h => h.ToLowerInvariant()));

            var debFiles = Directory.GetFiles(ObjectsRoot, "*.deb", SearchOption.AllDirectories);
            int deletedFiles = 0;
            foreach (var file in debFiles)
            {
                var hash = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                if (!hashSet.Contains(hash))
                {
                    File.Delete(file);
                    deletedFiles++;
                }
            }

            logger.LogInformation("Deleted {Count} orphaned physical .deb files.", deletedFiles);
        }

        // 5. Clean up normalized AppStream media objects no longer referenced
        // by any revision. Assets are content-addressed and may be shared.
        if (Directory.Exists(AppStreamObjectsRoot))
        {
            var referencedAppStreamHashes = new HashSet<string>(
                await db.ApkgAppStreamAssets
                    .Select(asset => asset.ObjectSha256)
                    .Distinct()
                    .ToListAsync(),
                StringComparer.OrdinalIgnoreCase);
            var deletedAssets = 0;
            foreach (var file in Directory.GetFiles(AppStreamObjectsRoot, "*.png", SearchOption.AllDirectories))
            {
                if (referencedAppStreamHashes.Contains(Path.GetFileNameWithoutExtension(file)))
                    continue;
                File.Delete(file);
                deletedAssets++;
            }
            logger.LogInformation("Deleted {Count} orphaned AppStream media object(s).", deletedAssets);
        }

        // 6. Clean up expired dependency check reports (older than 72 hours)
        var expiredReports = await db.DependencyCheckReports
            .Where(r => r.ExpireAt < DateTime.UtcNow)
            .ToListAsync();

        if (expiredReports.Count > 0)
        {
            db.DependencyCheckReports.RemoveRange(expiredReports);
            await db.SaveChangesAsync();
            logger.LogInformation("Deleted {Count} expired dependency check reports.", expiredReports.Count);
        }

        logger.LogInformation("GarbageCollectionJob finished.");
    }

    private async Task PruneSupersededLocalPackagesAsync()
    {
        var configuredValue = configuration["Storage:RetainedVersionsPerSlot"];
        var retainCount = DefaultRetainedVersionsPerSlot;
        if (!string.IsNullOrWhiteSpace(configuredValue))
        {
            if (!int.TryParse(configuredValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out retainCount))
            {
                logger.LogWarning(
                    "Invalid Storage:RetainedVersionsPerSlot value '{ConfiguredValue}'; skipping superseded package pruning.",
                    configuredValue);
                return;
            }
        }

        if (retainCount < 1)
        {
            logger.LogInformation(
                "Superseded package pruning is disabled (Storage:RetainedVersionsPerSlot={RetainCount}).",
                retainCount);
            return;
        }

        var allLocalPackages = await db.ApkgDebPackages
            .Include(lp => lp.ApkgRevision)
            .ToListAsync();

        var superseded = debResolution.ResolveSupersededDebs(allLocalPackages, retainCount);
        if (superseded.Count == 0)
        {
            return;
        }

        var affectedRevisionIds = superseded
            .Where(lp => lp.ApkgRevisionId != null)
            .Select(lp => lp.ApkgRevisionId!.Value)
            .Distinct()
            .ToList();

        db.ApkgDebPackages.RemoveRange(superseded);
        await db.SaveChangesAsync();

        var deletedRevisions = 0;
        if (affectedRevisionIds.Count > 0)
        {
            var emptyRevisions = await db.ApkgRevisions
                .Where(r => affectedRevisionIds.Contains(r.Id)
                            && r.TempApkgFileInVaultPath == null
                            && !r.ApkgDebPackages.Any())
                .ToListAsync();

            if (emptyRevisions.Count > 0)
            {
                db.ApkgRevisions.RemoveRange(emptyRevisions);
                await db.SaveChangesAsync();
                deletedRevisions = emptyRevisions.Count;
            }
        }

        logger.LogInformation(
            "Pruned {DebCount} superseded local .deb package(s) and {RevisionCount} empty revision(s) (retaining top {RetainCount} version(s) per slot).",
            superseded.Count,
            deletedRevisions,
            retainCount);
    }
}
