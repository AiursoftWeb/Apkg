using System.Formats.Tar;
using System.IO.Compression;
using Aiursoft.Apkg.Authorization;
using Aiursoft.AptClient;
using Aiursoft.Apkg.Entities;
using Aiursoft.Apkg.Models.ApkgPackagesViewModels;
using Aiursoft.Apkg.Models.ApkgDebPackagesViewModels;
using Aiursoft.Apkg.Sdk.Models;
using Aiursoft.Apkg.Sdk.Services;
using Aiursoft.Apkg.Services;
using Aiursoft.Apkg.Services.FileStorage;
using Aiursoft.UiStack.Navigation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Apkg.Controllers;

[Authorize]
public class ApkgPackagesController(
    ApkgDbContext db,
    ManifestSerializer manifestSerializer,
    StorageService storageService,
    DebUploadService debUploadService,
    FeatureFoldersProvider folders,
    UserManager<User> userManager,
    AptVersionComparisonService versionComparer,
    DebResolutionService debResolution,
    ILogger<ApkgPackagesController> logger) : Controller
{
    [HttpGet]
    [RenderInNavBar(
        NavGroupName = "My Packages",
        NavGroupOrder = 25,
        CascadedLinksGroupName = "My Packages",
        CascadedLinksIcon = "package",
        CascadedLinksOrder = 10,
        LinkText = "Apkg Hybrid",
        LinkOrder = 2)]
    public async Task<IActionResult> Index()
    {
        var userId = userManager.GetUserId(User)!;
        var isAdmin = User.HasClaim(AppPermissions.Type, AppPermissionNames.CanManageRepositories);

        var query = db.ApkgPackages
            .Include(p => p.Revisions).ThenInclude(r => r.ApkgDebPackages)
            .Include(p => p.OwnerUser)
            .AsQueryable();

        if (!isAdmin)
            query = query.Where(p => p.OwnerUserId == userId);

        var packages = await query
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync();

        // Collect all ApkgDebPackages across all revisions for live-status computation
        var allLocalPackages = packages
            .SelectMany(p => p.Revisions)
            .SelectMany(r => r.ApkgDebPackages)
            .ToList();

        var allRepoIds = allLocalPackages.Select(lp => lp.RepositoryId).Distinct().ToList();

        var repoPrimaryBuckets = await db.AptRepositories
            .Where(r => allRepoIds.Contains(r.Id) && r.PrimaryBucketId != null)
            .Select(r => new { r.Id, r.PrimaryBucketId })
            .ToListAsync();
        var repoPrimaryMap = repoPrimaryBuckets.ToDictionary(r => r.Id, r => r.PrimaryBucketId!.Value);

        var allPrimaryBucketIds = repoPrimaryBuckets
            .Select(r => r.PrimaryBucketId!.Value)
            .Distinct()
            .ToList();

        var liveKeySet = new HashSet<(int BucketId, string Package, string Version, string Architecture)>();
        if (allPrimaryBucketIds.Count > 0)
        {
            var aptPackages = await db.AptPackages
                .Where(p => allPrimaryBucketIds.Contains(p.BucketId))
                .Select(p => new { p.BucketId, p.Package, p.Version, p.Architecture })
                .ToListAsync();
            foreach (var ap in aptPackages)
                liveKeySet.Add((ap.BucketId, ap.Package, ap.Version, ap.Architecture));
        }

        var indexItems = new List<ApkgPackageIndexItem>();

        foreach (var pkg in packages)
        {
            var orderedRevisions = pkg.Revisions.OrderByDescending(r => r.UploadedAt).ToList();
            if (orderedRevisions.Count == 0) continue;
            var latestRevision = orderedRevisions.First();

            // Find the latest published revision that has live packages
            ApkgRevision? liveRevision = null;
            // Check if any unlisted (disabled) packages are still in PrimaryBucket (pending removal)
            bool hasUnlisting = false;
            foreach (var revision in orderedRevisions.Where(r => r.TempApkgFileInVaultPath == null))
            {
                var hasLive = revision.ApkgDebPackages.Any(lp =>
                    lp.IsEnabled &&
                    repoPrimaryMap.TryGetValue(lp.RepositoryId, out var bucketId) &&
                    liveKeySet.Contains((bucketId, lp.Package, lp.Version, lp.Architecture)));
                if (hasLive)
                {
                    liveRevision = revision;
                    break;
                }
                if (!hasUnlisting)
                {
                    hasUnlisting = revision.ApkgDebPackages.Any(lp =>
                        !lp.IsEnabled &&
                        repoPrimaryMap.TryGetValue(lp.RepositoryId, out var bucketId) &&
                        liveKeySet.Contains((bucketId, lp.Package, lp.Version, lp.Architecture)));
                }
            }

            // If no live revision, use the latest published revision
            var displayRevision = liveRevision ?? orderedRevisions.FirstOrDefault(r => r.TempApkgFileInVaultPath == null) ?? latestRevision;

            var totalCount = displayRevision.ApkgDebPackages.Count;
            var livePackages = displayRevision.ApkgDebPackages
                .Where(lp =>
                    lp.IsEnabled &&
                    repoPrimaryMap.TryGetValue(lp.RepositoryId, out var bucketId) &&
                    liveKeySet.Contains((bucketId, lp.Package, lp.Version, lp.Architecture)))
                .ToList();

            int? nextVersionRevisionId = null;
            string? nextVersionSummary = null;
            if (liveRevision != null && latestRevision.Id != liveRevision.Id && latestRevision.TempApkgFileInVaultPath == null)
            {
                nextVersionRevisionId = latestRevision.Id;
                nextVersionSummary = latestRevision.ApkgDebPackages
                    .Select(lp => lp.Version)
                    .Distinct()
                    .FirstOrDefault();
            }

            indexItems.Add(new ApkgPackageIndexItem
            {
                Package = pkg,
                DisplayRevision = displayRevision,
                PublishedCount = livePackages.Count,
                TotalPackageCount = totalCount,
                LiveVersions = livePackages.Select(lp => lp.Version).Distinct().ToList(),
                SyncStatus = liveRevision != null ? UploadSyncStatus.Live
                    : hasUnlisting ? UploadSyncStatus.Unlisting
                    : UploadSyncStatus.Syncing,
                NextVersionRevisionId = nextVersionRevisionId,
                NextVersionSummary = nextVersionSummary,
                IsUnpublished = !string.IsNullOrEmpty(displayRevision.TempApkgFileInVaultPath)
            });
        }

        return this.StackView(new ApkgPackagesIndexViewModel
        {
            Packages = indexItems,
            IsAdmin = isAdmin
        });
    }

    [HttpGet]
    [RenderInNavBar(
        NavGroupName = "My Packages",
        NavGroupOrder = 25,
        CascadedLinksGroupName = "My Packages",
        CascadedLinksIcon = "history",
        CascadedLinksOrder = 20,
        LinkText = "Upload History",
        LinkOrder = 3)]
    public async Task<IActionResult> UploadHistory()
    {
        var userId = userManager.GetUserId(User)!;

        var revisions = await db.ApkgRevisions
            .Include(r => r.ApkgPackage)
            .Include(r => r.ApkgDebPackages).ThenInclude(d => d.Repository)
            .Where(r => r.UploadedByUserId == userId)
            .OrderByDescending(r => r.UploadedAt)
            .ToListAsync();

        var allDebs = revisions.SelectMany(r => r.ApkgDebPackages).ToList();
        var allStatuses = await BuildPackageStatusAsync(allDebs);
        var statusByDebId = allStatuses.ToDictionary(s => s.Package.Id, s => s);

        // Priority: Live > StagedForSigning > Disabling > PendingSync > Superseded > Disabled
        var statusPriority = new Dictionary<LocalPackageStatus, int>
        {
            [LocalPackageStatus.Live] = 0,
            [LocalPackageStatus.StagedForSigning] = 1,
            [LocalPackageStatus.Disabling] = 2,
            [LocalPackageStatus.PendingSync] = 3,
            [LocalPackageStatus.Superseded] = 4,
            [LocalPackageStatus.Disabled] = 5,
        };

        var items = revisions.Select(r =>
        {
            LocalPackageStatus? aggregate = null;
            string? message = null;
            var draft = !string.IsNullOrWhiteSpace(r.TempApkgFileInVaultPath);

            if (!draft)
            {
                var debStatuses = r.ApkgDebPackages
                    .Select(d => statusByDebId.GetValueOrDefault(d.Id))
                    .Where(s => s != null)
                    .ToList();

                if (debStatuses.Count > 0)
                {
                    var best = debStatuses
                        .OrderBy(s => statusPriority.GetValueOrDefault(s!.Status, 99))
                        .First()!;
                    aggregate = best.Status;
                    message = best.StatusMessage;
                }
            }

            return new ApkgRevisionHistoryItem
            {
                Revision = r,
                PackageId = r.ApkgPackageId,
                PackageName = r.ApkgPackage?.Name ?? "(deleted)",
                Distro = r.ApkgPackage?.Distro ?? "—",
                Component = r.ApkgPackage?.Component ?? "—",
                PackageCount = r.ApkgDebPackages.Count,
                AggregateStatus = aggregate,
                StatusMessage = message
            };
        }).ToList();

        return this.StackView(new ApkgRevisionHistoryViewModel
        {
            Revisions = items
        });
    }

    [HttpGet]
    public async Task<IActionResult> PackageHistory(string name, string? distro = null, string? component = null, string? versionsFilter = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest();

        var userId = userManager.GetUserId(User)!;
        var isAdmin = User.HasClaim(AppPermissions.Type, AppPermissionNames.CanManageRepositories);

        var query = db.ApkgPackages
            .Include(p => p.Revisions).ThenInclude(r => r.UploadedByUser)
            .Include(p => p.Revisions).ThenInclude(r => r.ApkgDebPackages).ThenInclude(lp => lp.Repository)
            .Where(p => p.Name == name)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(distro))
            query = query.Where(p => p.Distro == distro);
        if (!string.IsNullOrWhiteSpace(component))
            query = query.Where(p => p.Component == component);

        if (!isAdmin)
            query = query.Where(p => p.OwnerUserId == userId);

        var package = await query.FirstOrDefaultAsync();

        if (package == null)
            return NotFound();

        var revisions = package.Revisions.OrderByDescending(r => r.UploadedAt).ToList();
        var allLocalPackages = revisions.SelectMany(r => r.ApkgDebPackages).ToList();
        var allPackageStatuses = await BuildPackageStatusAsync(allLocalPackages);

        int? latestVersionId = revisions.FirstOrDefault(r => r.TempApkgFileInVaultPath == null)?.Id;
        var normalizedFilter = versionsFilter?.ToLowerInvariant() switch
        {
            "live" => "live",
            "all"  => "all",
            _      => "latest"
        };

        return this.StackView(new ApkgPackagesPackageHistoryViewModel
        {
            PackageId = package.Id,
            PackageName = name,
            Revisions = revisions,
            AllPackageStatuses = allPackageStatuses,
            IsAdmin = isAdmin,
            LatestVersionId = latestVersionId,
            VersionsFilter = normalizedFilter
        });
    }

    [HttpGet]
    public IActionResult Upload()
    {
        return this.StackView(new ApkgPackagesUploadViewModel());
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Upload(ApkgPackagesUploadViewModel model)
    {
        if (!ModelState.IsValid)
            return this.StackView(model);

        string physicalPath;
        try
        {
            physicalPath = storageService.GetFilePhysicalPath(model.ApkgFilePath!, isVault: true);
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }

        if (!System.IO.File.Exists(physicalPath))
        {
            ModelState.AddModelError(nameof(model.ApkgFilePath), "File upload failed or missing. Please re-upload.");
            return this.StackView(model);
        }

        ApkgPackageManifest manifest;
        try
        {
            manifest = await ReadManifestAsync(physicalPath)
                ?? throw new InvalidOperationException("manifest.xml was not found in the .apkg archive.");
        }
        catch (Exception ex)
        {
            ModelState.AddModelError(nameof(model.ApkgFilePath), $"Failed to parse .apkg file: {ex.Message}");
            return this.StackView(model);
        }

        if (manifest.Entries.Count == 0)
            ModelState.AddModelError(nameof(model.ApkgFilePath), "manifest.xml: at least one <Entry> is required.");

        var distro = manifest.Distro.Trim().ToLowerInvariant();
        var component = manifest.Component.Trim().ToLowerInvariant();

        if (string.IsNullOrWhiteSpace(distro))
            ModelState.AddModelError(nameof(model.ApkgFilePath), "manifest.xml: <Distro> is required.");
        if (string.IsNullOrWhiteSpace(component))
            ModelState.AddModelError(nameof(model.ApkgFilePath), "manifest.xml: <Component> is required.");

        if (!ModelState.IsValid)
            return this.StackView(model);

        var userId = userManager.GetUserId(User)!;
        var package = await EnsurePackageOwnershipAsync(manifest.Name, distro, component, userId);
        if (package == null)
        {
            ModelState.AddModelError(nameof(model.ApkgFilePath),
                $"Package '{manifest.Name}' for distro '{distro}' component '{component}' is already owned by another user.");
            return this.StackView(model);
        }

        var pendingRevision = await db.ApkgRevisions
            .FirstOrDefaultAsync(r => r.ApkgPackageId == package.Id
                                     && r.TempApkgFileInVaultPath == model.ApkgFilePath
                                     && r.TempApkgFileInVaultPath != null);

        var fileName = Path.GetFileName(model.ApkgFilePath!);
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = "upload.apkg";

        if (pendingRevision == null)
        {
            pendingRevision = new ApkgRevision
            {
                ApkgPackageId = package.Id,
                UploadedByUserId = userId,
                FileName = fileName,
                TempApkgFileInVaultPath = model.ApkgFilePath,
                
                IsListed = true
            };
            db.ApkgRevisions.Add(pendingRevision);
        }
        else
        {
            pendingRevision.FileName = fileName;
            pendingRevision.UploadedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync();

        return RedirectToAction(nameof(Preview), new { vaultPath = model.ApkgFilePath });
    }

    [HttpGet]
    public async Task<IActionResult> Preview(string vaultPath)
    {
        if (string.IsNullOrWhiteSpace(vaultPath))
            return BadRequest();

        string physicalPath;
        try
        {
            physicalPath = storageService.GetFilePhysicalPath(vaultPath, isVault: true);
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }

        if (!System.IO.File.Exists(physicalPath))
            return NotFound();

        ApkgPackageManifest manifest;
        try
        {
            manifest = await ReadManifestAsync(physicalPath)
                ?? throw new InvalidOperationException("manifest.xml was not found in the .apkg archive.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load preview for APKG {VaultPath}.", vaultPath);
            return BadRequest();
        }

        var userId = userManager.GetUserId(User)!;
        var revision = await db.ApkgRevisions
            .FirstOrDefaultAsync(r => r.UploadedByUserId == userId
                                      && r.TempApkgFileInVaultPath == vaultPath
                                      && r.TempApkgFileInVaultPath != null);

        var fileName = revision?.FileName;
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = Path.GetFileName(vaultPath);
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = "upload.apkg";

        var previewModel = await BuildPreviewModelAsync(manifest, vaultPath, fileName);
        return this.StackView(previewModel);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Publish(string vaultPath, string fileName)
    {
        fileName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(vaultPath))
            return BadRequest();
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = Path.GetFileName(vaultPath);

        string physicalPath;
        try
        {
            physicalPath = storageService.GetFilePhysicalPath(vaultPath, isVault: true);
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }

        if (!System.IO.File.Exists(physicalPath))
            return NotFound();

        var extractedEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ApkgPackageManifest manifest;
        try
        {
            manifest = await ExtractApkgAsync(physicalPath, extractedEntries)
                ?? throw new InvalidOperationException("manifest.xml was not found in the .apkg archive.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to publish APKG from {VaultPath}.", vaultPath);
            return BadRequest();
        }

        var distro = manifest.Distro.Trim().ToLowerInvariant();
        var component = manifest.Component.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(distro) ||
            !DebUploadService.IsValidComponent(component) ||
            !DebUploadService.IsValidPackageName(manifest.Name) ||
            manifest.Entries.Count == 0)
            return BadRequest();

        var userId = userManager.GetUserId(User)!;
        var package = await EnsurePackageOwnershipAsync(manifest.Name, distro, component, userId);
        if (package == null)
            return StatusCode(StatusCodes.Status403Forbidden,
                $"Package '{manifest.Name}' for distro '{distro}' component '{component}' is already owned by another user.");

        // Update package metadata from manifest
        package.Description = NullIfEmpty(manifest.Description) ?? package.Description;
        package.Maintainer = NullIfEmpty(manifest.Maintainer) ?? package.Maintainer;
        package.Homepage = SafeUrlHelper.TryGetSafeHttpUrl(NullIfEmpty(manifest.Homepage)) ?? package.Homepage;
        package.RepositoryUrl = SafeUrlHelper.TryGetSafeHttpUrl(NullIfEmpty(manifest.RepositoryUrl)) ?? package.RepositoryUrl;

        var revision = await db.ApkgRevisions
            .Include(r => r.ApkgDebPackages)
            .FirstOrDefaultAsync(r => r.ApkgPackageId == package.Id
                                      && r.TempApkgFileInVaultPath == vaultPath
                                      && r.TempApkgFileInVaultPath != null);

        if (revision == null)
        {
            revision = new ApkgRevision
            {
                ApkgPackageId = package.Id,
                UploadedByUserId = userId,
                FileName = fileName,
                TempApkgFileInVaultPath = vaultPath,
                
                IsListed = true
            };
            db.ApkgRevisions.Add(revision);
            await db.SaveChangesAsync();
        }

        var isAdmin = User.HasClaim(AppPermissions.Type, AppPermissionNames.CanManageRepositories);
        var canUploadRestricted = User.HasClaim(AppPermissions.Type, AppPermissionNames.CanUploadToRestrictedRepositories);
        var skippedRepos = new List<string>();

        try
        {
            foreach (var entry in manifest.Entries)
            {
                var archiveDebPath = NormalizeArchiveEntryName(entry.DebFile);
                if (!extractedEntries.TryGetValue(archiveDebPath, out var extractedDebSource))
                {
                    ModelState.AddModelError(string.Empty, $"Archive entry '{entry.DebFile}' was not found for target {distro} {entry.Suite} {entry.Architecture}.");
                    var previewModel = await BuildPreviewModelAsync(manifest, vaultPath, fileName);
                    return this.StackView(previewModel, "Preview");
                }

                // KEEP IN SYNC with ArchitectureMatches helper below and ApiPackagesController line 165
                var matchingRepositories = (await db.AptRepositories
                        .Where(r => r.Distro == distro
                                    && r.Suite == entry.Suite)
                        .ToListAsync())
                    .Where(r => r.Components
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Contains(component, StringComparer.OrdinalIgnoreCase)
                        && (r.Architecture
                                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                .Any(a => string.Equals(a, entry.Architecture, StringComparison.OrdinalIgnoreCase))
                            || string.Equals(entry.Architecture, "all", StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                if (matchingRepositories.Count == 0)
                {
                    logger.LogWarning(
                        "No repository found for {Distro} {Suite} {Architecture} with component {Component}.",
                        distro,
                        entry.Suite,
                        entry.Architecture,
                        component);
                    continue;
                }

                foreach (var repo in matchingRepositories)
                {
                    if (!CanUploadToRepository(repo, isAdmin, canUploadRestricted))
                    {
                        var repoName = DebUploadService.GetRepositoryDisplayName(repo);
                        logger.LogWarning(
                            "Skipping repository {Repository} because user {UserId} cannot upload to it.",
                            repoName,
                            userId);
                        skippedRepos.Add(repoName);
                        continue;
                    }

                    var uploadTempPath = CreateWorkspaceTempFilePath(".deb");
                    try
                    {
                        await using (var source = new FileStream(extractedDebSource, FileMode.Open, FileAccess.Read, FileShare.Read))
                        await using (var destination = System.IO.File.Create(uploadTempPath))
                            await source.CopyToAsync(destination);

                        var result = await debUploadService.UploadDebToRepositoryAsync(
                            repo,
                            component,
                            uploadTempPath,
                            userId,
                            revision.Id,
                            expectedPackageName: manifest.Name,
                            allowUpstreamOverride: isAdmin || canUploadRestricted);
                        if (result.Package != null)
                            continue;

                        ModelState.AddModelError(string.Empty, result.Error ?? $"Upload failed for repository {DebUploadService.GetRepositoryDisplayName(repo)}.");
                        var previewModel = await BuildPreviewModelAsync(manifest, vaultPath, fileName);
                        return this.StackView(previewModel, "Preview");
                    }
                    finally
                    {
                        DeleteIfExists(uploadTempPath);
                    }
                }
            }

            DeleteIfExists(physicalPath);

            revision.FileName = fileName;
            revision.TempApkgFileInVaultPath = null;
            revision.IsListed = true;
            await db.SaveChangesAsync();

            if (skippedRepos.Count > 0)
                TempData["SkippedRepoWarnings"] = string.Join("|", skippedRepos.Distinct());

            TempData["SuccessMessage"] = $"Package '{package.Name}' published successfully.";

            return RedirectToAction(nameof(Details), new { id = package.Id });
        }
        finally
        {
            foreach (var extractedEntry in extractedEntries.Values)
                DeleteIfExists(extractedEntry);
        }
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id, string? tab = null, string? versionsFilter = null)
    {
        var package = await db.ApkgPackages
            .AsNoTracking()
            .Include(p => p.OwnerUser)
            .Include(p => p.Revisions).ThenInclude(r => r.UploadedByUser)
            .Include(p => p.Revisions).ThenInclude(r => r.ApkgDebPackages).ThenInclude(lp => lp.Repository)
            .FirstOrDefaultAsync(p => p.Id == id);
        if (package == null)
            return NotFound();

        package.Homepage = SafeUrlHelper.TryGetSafeHttpUrl(package.Homepage);
        package.RepositoryUrl = SafeUrlHelper.TryGetSafeHttpUrl(package.RepositoryUrl);

        var userId = userManager.GetUserId(User)!;
        var isAdmin = User.HasClaim(AppPermissions.Type, AppPermissionNames.CanManageRepositories);
        var isOwner = package.OwnerUserId == userId;
        if (!isAdmin && !isOwner)
            return Forbid();

        var revisions = package.Revisions.OrderByDescending(r => r.UploadedAt).ToList();

        // All debs across ALL revisions
        var allDebs = revisions.SelectMany(r => r.ApkgDebPackages).ToList();

        // Resolve winning debs first — only the latest per (Package, Arch, Suite, RepoId) slot
        var winningDebs = debResolution.ResolveWinningDebs(allDebs);
        var winningIds = winningDebs.Select(d => d.Id).ToHashSet();

        var allPackageStatuses = await BuildPackageStatusAsync(allDebs, winningIds);

        // Effective deb list: only winners with their status
        var effectiveDebs = allPackageStatuses
            .Where(ps => winningIds.Contains(ps.Package.Id))
            .ToList();

        // Upload history: each Revision as an upload event
        var uploadHistory = revisions.Select(r => new UploadHistoryItem
        {
            Revision = r,
            DebStatuses = allPackageStatuses
                .Where(ps => ps.Package.ApkgRevisionId == r.Id)
                .ToList()
        }).ToList();

        var normalizedFilter = versionsFilter?.ToLowerInvariant() switch
        {
            "live" => "live",
            "all"  => "all",
            _      => "latest"
        };

        var activeTab = tab switch
        {
            "versions" => "versions",
            "history"  => "history",
            _          => "overview"
        };

        return this.StackView(new ApkgPackagesDetailsViewModel
        {
            Package = package,
            EffectivePackages = effectiveDebs,
            AllPackageStatuses = allPackageStatuses,
            UploadHistory = uploadHistory,
            ActiveTab = activeTab,
            IsAdmin = isAdmin,
            IsOwner = isOwner,
            VersionsFilter = normalizedFilter
        });
    }

    [HttpGet]
    public async Task<IActionResult> Unlist(int id)
    {
        var revision = await db.ApkgRevisions
            .Include(r => r.UploadedByUser)
            .Include(r => r.ApkgPackage)
            .Include(r => r.ApkgDebPackages).ThenInclude(lp => lp.Repository)
            .FirstOrDefaultAsync(r => r.Id == id);
        if (revision == null)
            return NotFound();

        var userId = userManager.GetUserId(User)!;
        var isAdmin = User.HasClaim(AppPermissions.Type, AppPermissionNames.CanManageRepositories);
        if (!isAdmin && revision.UploadedByUserId != userId)
            return Forbid();

        // Build impact analysis: for each deb in this revision, find what replaces it
        var allEnabled = await db.ApkgDebPackages
            .Include(lp => lp.Repository)
            .Where(lp => lp.ApkgRevision!.ApkgPackageId == revision.ApkgPackageId && lp.IsEnabled)
            .ToListAsync();

        var currentDebs = revision.ApkgDebPackages.ToList();
        var winningAfterRemoval = debResolution.ResolveWinningDebs(
            allEnabled.Where(d => d.ApkgRevisionId != revision.Id).ToList());

        var impacts = currentDebs.Select(deb =>
        {
            var replacement = winningAfterRemoval.FirstOrDefault(w =>
                w.Package == deb.Package &&
                w.Architecture == deb.Architecture &&
                w.RepositoryId == deb.RepositoryId);
            string? replacementVersion = null;
            bool isDowngrade = false;
            if (replacement != null)
            {
                replacementVersion = replacement.Version;
                isDowngrade = versionComparer.Compare(replacement.Version, deb.Version) < 0;
            }
            return new UnlistImpactItem
            {
                ReplacedDeb = deb,
                RepositoryDescription = DebUploadService.GetRepositoryDisplayName(deb.Repository!),
                ReplacementVersion = replacementVersion,
                IsDowngrade = isDowngrade
            };
        }).ToList();

        return this.StackView(new UnlistConfirmationViewModel
        {
            Revision = revision,
            Package = revision.ApkgPackage!,
            Impacts = impacts
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ActionName("Unlist")]
    public async Task<IActionResult> UnlistPost(int id)
    {
        var revision = await db.ApkgRevisions
            .Include(r => r.ApkgDebPackages)
            .FirstOrDefaultAsync(r => r.Id == id);
        if (revision == null)
            return NotFound();

        var userId = userManager.GetUserId(User)!;
        var isAdmin = User.HasClaim(AppPermissions.Type, AppPermissionNames.CanManageRepositories);
        if (!isAdmin && revision.UploadedByUserId != userId)
            return Forbid();

        revision.IsListed = false;
        foreach (var lp in revision.ApkgDebPackages)
            lp.IsEnabled = false;

        await db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Relist(int id)
    {
        var isAdmin = User.HasClaim(AppPermissions.Type, AppPermissionNames.CanManageRepositories);
        if (!isAdmin)
            return Forbid();

        var revision = await db.ApkgRevisions
            .Include(r => r.ApkgDebPackages)
            .FirstOrDefaultAsync(r => r.Id == id);
        if (revision == null)
            return NotFound();

        revision.IsListed = true;
        foreach (var lp in revision.ApkgDebPackages)
            lp.IsEnabled = true;

        await db.SaveChangesAsync();
        return RedirectToAction(nameof(Details), new { id = revision.ApkgPackageId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var isAdmin = User.HasClaim(AppPermissions.Type, AppPermissionNames.CanManageRepositories);
        if (!isAdmin)
            return Forbid();

        var revision = await db.ApkgRevisions
            .Include(r => r.ApkgDebPackages)
            .FirstOrDefaultAsync(r => r.Id == id);
        if (revision == null)
            return NotFound();

        if (!string.IsNullOrWhiteSpace(revision.TempApkgFileInVaultPath))
        {
            try
            {
                var physicalPath = storageService.GetFilePhysicalPath(revision.TempApkgFileInVaultPath, isVault: true);
                DeleteIfExists(physicalPath);
            }
            catch (ArgumentException)
            {
            }
        }

        db.ApkgDebPackages.RemoveRange(revision.ApkgDebPackages);
        db.ApkgRevisions.Remove(revision);
        await db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeletePackage(int id)
    {
        var userId = userManager.GetUserId(User)!;
        var isAdmin = User.HasClaim(AppPermissions.Type, AppPermissionNames.CanManageRepositories);

        var package = await db.ApkgPackages
            .Include(p => p.Revisions).ThenInclude(r => r.ApkgDebPackages)
            .FirstOrDefaultAsync(p => p.Id == id);
        if (package == null)
            return NotFound();

        if (!isAdmin && package.OwnerUserId != userId)
            return Forbid();

        // Clean up vault files for all revisions
        foreach (var revision in package.Revisions)
        {
            if (!string.IsNullOrWhiteSpace(revision.TempApkgFileInVaultPath))
            {
                try
                {
                    var physicalPath = storageService.GetFilePhysicalPath(revision.TempApkgFileInVaultPath, isVault: true);
                    DeleteIfExists(physicalPath);
                }
                catch (ArgumentException) { }
            }
        }

        db.ApkgPackages.Remove(package);
        await db.SaveChangesAsync();
        return RedirectToAction(nameof(Index));
    }

    private async Task<ApkgPackagesPreviewViewModel> BuildPreviewModelAsync(ApkgPackageManifest manifest, string vaultPath, string fileName)
    {
        var targets = await BuildTargetInfosAsync(manifest);
        return new ApkgPackagesPreviewViewModel
        {
            TempApkgFileInVaultPath = vaultPath,
            FileName = fileName,
            Manifest = manifest,
            Targets = targets
        };
    }

    private async Task<List<ApkgPreviewTargetInfo>> BuildTargetInfosAsync(ApkgPackageManifest manifest)
    {
        var distro = manifest.Distro.Trim().ToLowerInvariant();
        var component = manifest.Component.Trim().ToLowerInvariant();
        var targets = new List<ApkgPreviewTargetInfo>();
        foreach (var entry in manifest.Entries)
        {
            var matchingRepos = (await db.AptRepositories
                    .Where(r => r.Distro == distro
                                && r.Suite == entry.Suite)
                    .ToListAsync())
                .Where(r => r.Components
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Contains(component, StringComparer.OrdinalIgnoreCase)
                    && (r.Architecture
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Any(a => string.Equals(a, entry.Architecture, StringComparison.OrdinalIgnoreCase))
                        || string.Equals(entry.Architecture, "all", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            targets.Add(new ApkgPreviewTargetInfo
            {
                Entry = entry,
                MatchingRepositories = matchingRepos
            });
        }

        return targets;
    }

    private static bool CanUploadToRepository(AptRepository repo, bool isAdmin, bool canUploadRestricted)
    {
        return repo.AllowAnyoneToUpload || isAdmin || canUploadRestricted;
    }

    private async Task<ApkgPackageManifest?> ReadManifestAsync(string apkgPath)
    {
        await using var fileStream = new FileStream(apkgPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        using var tarReader = new TarReader(gzipStream);

        TarEntry? entry;
        while ((entry = await tarReader.GetNextEntryAsync()) != null)
        {
            if (entry.DataStream == null)
                continue;

            var entryName = NormalizeArchiveEntryName(entry.Name);
            if (!string.Equals(entryName, "manifest.xml", StringComparison.OrdinalIgnoreCase))
                continue;

            using var reader = new StreamReader(entry.DataStream);
            var manifestXml = await reader.ReadToEndAsync();
            return manifestSerializer.DeserializePackageManifest(manifestXml);
        }

        return null;
    }

    private async Task<ApkgPackageManifest?> ExtractApkgAsync(string apkgPath, Dictionary<string, string> extractedEntries)
    {
        await using var fileStream = new FileStream(apkgPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        using var tarReader = new TarReader(gzipStream);

        ApkgPackageManifest? manifest = null;
        TarEntry? entry;
        while ((entry = await tarReader.GetNextEntryAsync()) != null)
        {
            if (entry.DataStream == null)
                continue;

            var entryName = NormalizeArchiveEntryName(entry.Name);
            if (string.IsNullOrWhiteSpace(entryName))
                continue;

            var tempEntryPath = CreateWorkspaceTempFilePath(Path.GetExtension(entryName));
            await using (var tempStream = System.IO.File.Create(tempEntryPath))
                await entry.DataStream.CopyToAsync(tempStream);

            if (extractedEntries.Remove(entryName, out var oldEntryPath))
                DeleteIfExists(oldEntryPath);

            extractedEntries[entryName] = tempEntryPath;

            if (string.Equals(entryName, "manifest.xml", StringComparison.OrdinalIgnoreCase))
            {
                var manifestXml = await System.IO.File.ReadAllTextAsync(tempEntryPath);
                manifest = manifestSerializer.DeserializePackageManifest(manifestXml);
            }
        }

        return manifest;
    }

    private string CreateWorkspaceTempFilePath(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            extension = ".bin";
        if (!extension.StartsWith('.'))
            extension = $".{extension}";

        return Path.Combine(folders.GetWorkspaceFolder(), $"apkg-upload-{Guid.NewGuid()}{extension}");
    }

    private async Task<List<PackageStatusInfo>> BuildPackageStatusAsync(List<ApkgDebPackage> packages, HashSet<int>? winningIds = null)
    {
        if (packages.Count == 0)
            return [];

        var repoIds = packages.Select(p => p.RepositoryId).Distinct().ToList();
        var repoBuckets = await db.AptRepositories
            .Where(r => repoIds.Contains(r.Id))
            .Select(r => new { r.Id, r.PrimaryBucketId, r.SecondaryBucketId })
            .ToListAsync();

        var allRelevantBucketIds = repoBuckets
            .SelectMany(r => new[] { r.PrimaryBucketId, r.SecondaryBucketId })
            .Where(b => b.HasValue)
            .Select(b => b!.Value)
            .Distinct()
            .ToList();

        var existingInBuckets = await db.AptPackages
            .Where(ap => allRelevantBucketIds.Contains(ap.BucketId))
            .Select(ap => new { ap.BucketId, ap.Package, ap.Version, ap.Architecture, ap.Id })
            .ToListAsync();

        var bucketLookup = existingInBuckets
            .GroupBy(x => x.BucketId)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(x => (x.Package, x.Version, x.Architecture))
                    .ToDictionary(x => x.Key, x => x.First().Id));

        var anyVersionLookup = existingInBuckets
            .GroupBy(x => x.BucketId)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(x => (x.Package, x.Architecture))
                    .ToDictionary(x => x.Key, x => x.First().Version));

        var repoLookup = repoBuckets.ToDictionary(r => r.Id, r => r);

        return packages.Select(lp =>
        {
            var status = LocalPackageStatus.PendingSync;
            var message = "Waiting for the next Repository Sync job (runs every 20 minutes).";
            int? liveId = null;

            var repoInfo = repoLookup.GetValueOrDefault(lp.RepositoryId);
            int? foundId = null;
            bool isInPrimary = false;
            if (repoInfo?.PrimaryBucketId != null
                && bucketLookup.TryGetValue(repoInfo.PrimaryBucketId.Value, out var primaryDict)
                && primaryDict.TryGetValue((lp.Package, lp.Version, lp.Architecture), out var fid))
            {
                isInPrimary = true;
                foundId = fid;
            }

            if (!lp.IsEnabled)
            {
                if (isInPrimary)
                {
                    status = LocalPackageStatus.Disabling;
                    message = "Package has been unlisted but is still live. It will be removed on the next sync cycle (up to 20 minutes).";
                    liveId = foundId;
                }
                else
                {
                    status = LocalPackageStatus.Disabled;
                    message = "This package is disabled and will not be included in future syncs.";
                }
            }
            else if (isInPrimary)
            {
                status = LocalPackageStatus.Live;
                message = "Package is live and available for APT clients.";
                liveId = foundId;
            }
            else
            {
                var secondaryBucketPackages = repoInfo?.SecondaryBucketId != null
                    ? bucketLookup.GetValueOrDefault(repoInfo.SecondaryBucketId.Value)
                    : null;

                if (secondaryBucketPackages?.ContainsKey((lp.Package, lp.Version, lp.Architecture)) == true)
                {
                    status = LocalPackageStatus.StagedForSigning;
                    message = "Included in a pending bucket. Waiting for signing (up to 5 minutes).";
                }
                else if (winningIds != null && !winningIds.Contains(lp.Id))
                {
                    status = LocalPackageStatus.Superseded;
                    message = "A newer version exists in another upload. This version will not be synced.";
                }
                else if (repoInfo?.PrimaryBucketId != null
                         && anyVersionLookup.TryGetValue(repoInfo.PrimaryBucketId.Value, out var primaryByArch)
                         && primaryByArch.TryGetValue((lp.Package, lp.Architecture), out var liveVersion))
                {
                    var cmp = versionComparer.Compare(lp.Version, liveVersion);
                    if (cmp > 0)
                    {
                        status = LocalPackageStatus.PendingSync;
                        message = $"Newer version waiting to replace {liveVersion}. Waiting for the next Repository Sync job (runs every 20 minutes).";
                    }
                    else
                    {
                        status = LocalPackageStatus.PendingSync;
                    }
                }
            }

            return new PackageStatusInfo
            {
                Package = lp,
                Status = status,
                StatusMessage = message,
                LivePackageId = liveId
            };
        }).ToList();
    }

    private static string NormalizeArchiveEntryName(string entryName)
    {
        var normalized = entryName.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        return normalized;
    }

    private static void DeleteIfExists(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && System.IO.File.Exists(path))
            System.IO.File.Delete(path);
    }

    private static string? NullIfEmpty(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>
    /// Resolves or creates an <see cref="ApkgPackage"/> for the given (Name, Distro, Component)
    /// triplet. Returns null when the triplet exists but is owned by a different user —
    /// callers must treat null as an ownership conflict and return an appropriate error response.
    /// </summary>
    private async Task<ApkgPackage?> EnsurePackageOwnershipAsync(string name, string distro, string component, string userId)
    {
        var package = await db.ApkgPackages
            .FirstOrDefaultAsync(p => p.Name == name && p.Distro == distro && p.Component == component);

        if (package != null)
            return package.OwnerUserId != userId ? null : package;

        package = new ApkgPackage
        {
            Name = name,
            Distro = distro,
            Component = component,
            OwnerUserId = userId
        };
        db.ApkgPackages.Add(package);
        await db.SaveChangesAsync();
        return package;
    }

    internal static bool ArchitectureMatches(string repoArchitecture, string entryArchitecture)
    {
        return RepositoryTargetService.ArchitectureMatches(repoArchitecture, entryArchitecture);
    }
}
