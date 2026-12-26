using Aiursoft.Apkg.Entities;
using Aiursoft.Apkg.Services;
using Aiursoft.Apkg.Services.BackgroundJobs;
using Aiursoft.Apkg.Services.FileStorage;
using Aiursoft.Apkg.Sqlite;
using Aiursoft.AptClient;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.Apkg.WebTests.IntegrationTests;

/// <summary>
/// Tests for slot-based superseded ApkgDebPackage pruning in <see cref="GarbageCollectionJob"/>
/// and <see cref="DebResolutionService.ResolveSupersededDebs"/>.
/// </summary>
[TestClass]
public class GarbageCollectionRetentionTests : TestBase
{
    private ApkgDbContext _db = null!;
    private FeatureFoldersProvider _folders = null!;
    private string _objectsRoot = null!;
    private readonly List<string> _createdFiles = [];

    [TestInitialize]
    public override async Task SetupTestContext()
    {
        await base.SetupTestContext();
        _db = GetService<ApkgDbContext>();
        _folders = GetService<FeatureFoldersProvider>();
        _objectsRoot = _folders.GetObjectsFolder();
    }

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var f in _createdFiles.Where(File.Exists))
        {
            File.Delete(f);
        }
    }

    private string CreateCasFile(string sha256)
    {
        var dir = Path.Combine(_objectsRoot, sha256[..2]);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{sha256}.deb");
        File.WriteAllBytes(path, [0xDE, 0xAD]);
        _createdFiles.Add(path);
        return path;
    }

    private static string NewSha256() => Guid.NewGuid().ToString("N").PadRight(64, 'a')[..64];

    private async Task<User> GetAdminAsync()
    {
        var userManager = GetService<UserManager<User>>();
        return (await userManager.FindByEmailAsync("admin@default.com"))!;
    }

    private async Task<AptRepository> CreateRepoAsync(string suite)
    {
        var repo = new AptRepository
        {
            Name = $"retention-repo-{suite}-{Guid.NewGuid():N}",
            Distro = "anduinos",
            Suite = suite,
            Components = "main",
            Architecture = "amd64,arm64"
        };
        _db.AptRepositories.Add(repo);
        await _db.SaveChangesAsync();
        return repo;
    }

    private async Task<ApkgPackage> CreateApkgPackageAsync(string ownerId, string name)
    {
        var pkg = new ApkgPackage
        {
            Name = name,
            Distro = "anduinos",
            Component = "main",
            OwnerUserId = ownerId
        };
        _db.ApkgPackages.Add(pkg);
        await _db.SaveChangesAsync();
        return pkg;
    }

    private async Task<ApkgRevision> CreateRevisionAsync(
        int apkgPackageId,
        string ownerId,
        string fileName,
        string? tempVaultPath = null,
        bool isListed = true)
    {
        var rev = new ApkgRevision
        {
            ApkgPackageId = apkgPackageId,
            UploadedByUserId = ownerId,
            FileName = fileName,
            TempApkgFileInVaultPath = tempVaultPath,
            IsListed = isListed
        };
        _db.ApkgRevisions.Add(rev);
        await _db.SaveChangesAsync();
        return rev;
    }

    private async Task<(ApkgDebPackage Deb, string CasPath)> AddDebAsync(
        int repoId,
        int? revisionId,
        string ownerId,
        string packageName,
        string version,
        string arch = "amd64",
        bool isEnabled = true)
    {
        var sha = NewSha256();
        var casPath = CreateCasFile(sha);
        var deb = new ApkgDebPackage
        {
            UploadedByUserId = ownerId,
            RepositoryId = repoId,
            ApkgRevisionId = revisionId,
            Package = packageName,
            Version = version,
            Architecture = arch,
            Maintainer = "test",
            Filename = $"pool/main/{packageName[0]}/{packageName}/{packageName}_{version}_{arch}.deb",
            Size = "2",
            SHA256 = sha,
            IsEnabled = isEnabled
        };
        _db.ApkgDebPackages.Add(deb);
        await _db.SaveChangesAsync();
        return (deb, casPath);
    }

    /// <summary>
    /// Reproduces the real cross-suite revision scenario (e.g. anduinos-why-ai Rev 1426):
    /// Rev1 holds winning noble-addon deb AND superseded resolute-addon deb;
    /// Rev2 holds superseded resolute-addon deb; Rev3 holds winning resolute-addon deb.
    /// GC must prune superseded resolute debs, delete now-empty Rev2 and its CAS files,
    /// and preserve Rev1 along with its live noble-addon deb and CAS file.
    /// </summary>
    [TestMethod]
    public async Task GcJob_PrunesSupersededDebsPerSlot_PreservesCrossSuiteLiveRevision()
    {
        var admin = await GetAdminAsync();
        var nobleRepo = await CreateRepoAsync("noble-addon");
        var resoluteRepo = await CreateRepoAsync("resolute-addon");
        var family = await CreateApkgPackageAsync(admin.Id, $"why-ai-{Guid.NewGuid():N}");

        var rev1 = await CreateRevisionAsync(family.Id, admin.Id, "why-ai-0.1.5.apkg");
        var rev2 = await CreateRevisionAsync(family.Id, admin.Id, "why-ai-2.0.2.apkg");
        var rev3 = await CreateRevisionAsync(family.Id, admin.Id, "why-ai-2.0.3.apkg");

        var (nobleWin, nobleWinCas) = await AddDebAsync(nobleRepo.Id, rev1.Id, admin.Id, "why-ai", "0.1.5+noble");
        var (resOld1, resOld1Cas) = await AddDebAsync(resoluteRepo.Id, rev1.Id, admin.Id, "why-ai", "0.1.5+resolute");
        var (resOld2, resOld2Cas) = await AddDebAsync(resoluteRepo.Id, rev2.Id, admin.Id, "why-ai", "2.0.2-1+resolute");
        var (resWin, resWinCas) = await AddDebAsync(resoluteRepo.Id, rev3.Id, admin.Id, "why-ai", "2.0.3-2+resolute");

        var gc = GetService<GarbageCollectionJob>();
        await gc.ExecuteAsync();
        _db.ChangeTracker.Clear();

        // Winning debs and their CAS files must remain
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(nobleWin.Id));
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(resWin.Id));
        Assert.IsTrue(File.Exists(nobleWinCas));
        Assert.IsTrue(File.Exists(resWinCas));

        // Superseded debs and their CAS files must be removed
        Assert.IsNull(await _db.ApkgDebPackages.FindAsync(resOld1.Id));
        Assert.IsNull(await _db.ApkgDebPackages.FindAsync(resOld2.Id));
        Assert.IsFalse(File.Exists(resOld1Cas));
        Assert.IsFalse(File.Exists(resOld2Cas));

        // Rev1 still owns nobleWin so it must survive; Rev2 became empty so it must be deleted; Rev3 survives
        Assert.IsNotNull(await _db.ApkgRevisions.FindAsync(rev1.Id));
        Assert.IsNull(await _db.ApkgRevisions.FindAsync(rev2.Id));
        Assert.IsNotNull(await _db.ApkgRevisions.FindAsync(rev3.Id));
    }

    /// <summary>
    /// Architecture slots are independent: a newer amd64 package must not prune an older arm64 package.
    /// </summary>
    [TestMethod]
    public async Task GcJob_RespectsArchitectureIsolation_AndDebianVersionOrder()
    {
        var admin = await GetAdminAsync();
        var repo = await CreateRepoAsync("resolute-arch");
        var family = await CreateApkgPackageAsync(admin.Id, $"arch-pkg-{Guid.NewGuid():N}");
        var rev1 = await CreateRevisionAsync(family.Id, admin.Id, "pkg-1.2.apkg");
        var rev2 = await CreateRevisionAsync(family.Id, admin.Id, "pkg-1.10.apkg");

        var (amdOld, amdOldCas) = await AddDebAsync(repo.Id, rev1.Id, admin.Id, "arch-pkg", "1.2");
        var (armOnly, armOnlyCas) = await AddDebAsync(repo.Id, rev1.Id, admin.Id, "arch-pkg", "1.2", "arm64");
        var (amdNew, amdNewCas) = await AddDebAsync(repo.Id, rev2.Id, admin.Id, "arch-pkg", "1.10");

        var gc = GetService<GarbageCollectionJob>();
        await gc.ExecuteAsync();
        _db.ChangeTracker.Clear();

        // Debian version 1.10 > 1.2 (even though lexicographically "1.10" < "1.2")
        Assert.IsNull(await _db.ApkgDebPackages.FindAsync(amdOld.Id));
        Assert.IsFalse(File.Exists(amdOldCas));

        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(amdNew.Id));
        Assert.IsTrue(File.Exists(amdNewCas));

        // arm64 has its own slot and must remain untouched
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(armOnly.Id));
        Assert.IsTrue(File.Exists(armOnlyCas));
    }

    /// <summary>
    /// Even if a superseded ApkgDebPackage row is pruned before RepositorySyncJob promotes the new
    /// version, its physical CAS file must stay on disk while an active PrimaryBucket AptPackage references it.
    /// </summary>
    [TestMethod]
    public async Task GcJob_PreservesPhysicalCasFile_WhileActivePrimaryBucketStillReferencesSupersededVersion()
    {
        var admin = await GetAdminAsync();
        var bucket = new AptBucket { CreatedAt = DateTime.UtcNow };
        _db.AptBuckets.Add(bucket);
        await _db.SaveChangesAsync();

        var repo = new AptRepository
        {
            Name = $"bucket-guard-{Guid.NewGuid():N}",
            Distro = "anduinos",
            Suite = "resolute-guard",
            Components = "main",
            Architecture = "amd64",
            PrimaryBucketId = bucket.Id
        };
        _db.AptRepositories.Add(repo);
        await _db.SaveChangesAsync();

        var family = await CreateApkgPackageAsync(admin.Id, $"guard-pkg-{Guid.NewGuid():N}");
        var rev1 = await CreateRevisionAsync(family.Id, admin.Id, "guard-1.0.apkg");
        var rev2 = await CreateRevisionAsync(family.Id, admin.Id, "guard-2.0.apkg");

        var (debOld, casOld) = await AddDebAsync(repo.Id, rev1.Id, admin.Id, "guard-pkg", "1.0");
        var (debNew, casNew) = await AddDebAsync(repo.Id, rev2.Id, admin.Id, "guard-pkg", "2.0");

        // PrimaryBucket still points to debOld
        _db.AptPackages.Add(new AptPackage
        {
            BucketId = bucket.Id,
            Component = "main",
            Architecture = "amd64",
            Package = "guard-pkg",
            Version = "1.0",
            Filename = debOld.Filename,
            SHA256 = debOld.SHA256,
            IsVirtual = false,
            OriginSuite = repo.Suite,
            OriginComponent = "main",
            Maintainer = "test",
            Description = "test",
            DescriptionMd5 = "test",
            Section = "test",
            Priority = "test",
            Origin = "ApkgDebPackage",
            Bugs = string.Empty,
            Size = "2",
            MD5sum = string.Empty,
            SHA1 = string.Empty,
            SHA512 = string.Empty
        });
        await _db.SaveChangesAsync();

        var gc = GetService<GarbageCollectionJob>();
        await gc.ExecuteAsync();
        _db.ChangeTracker.Clear();

        // Superseded ApkgDebPackage row is pruned, but physical CAS file is still protected by PrimaryBucket
        Assert.IsNull(await _db.ApkgDebPackages.FindAsync(debOld.Id));
        Assert.IsTrue(File.Exists(casOld), "Physical CAS file must remain while PrimaryBucket references its SHA256.");
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(debNew.Id));
        Assert.IsTrue(File.Exists(casNew));
    }

    /// <summary>
    /// Safety guards:
    /// - Unpublished revision (TempApkgFileInVaultPath != null) must not be pruned.
    /// - Disabled higher version or sole disabled version must not be pruned.
    /// - In-flight empty revision (0 debs, not touched by pruning) must not be deleted.
    /// </summary>
    [TestMethod]
    public async Task GcJob_PreservesPendingUnlistedAndInFlightRevisions()
    {
        var admin = await GetAdminAsync();
        var repo = await CreateRepoAsync("resolute-safe");
        var family = await CreateApkgPackageAsync(admin.Id, $"safe-pkg-{Guid.NewGuid():N}");

        // 1. Pending upload revision (TempApkgFileInVaultPath != null)
        var pendingRev = await CreateRevisionAsync(family.Id, admin.Id, "pending.apkg", tempVaultPath: "vault/pending.apkg");
        var (pendingDeb, pendingCas) = await AddDebAsync(repo.Id, pendingRev.Id, admin.Id, "safe-pkg", "0.5");

        // 2. Live enabled 1.0 + disabled higher 2.0
        var liveRev = await CreateRevisionAsync(family.Id, admin.Id, "live-1.0.apkg");
        var (liveDeb, liveCas) = await AddDebAsync(repo.Id, liveRev.Id, admin.Id, "safe-pkg", "1.0", isEnabled: true);

        var unlistedHigherRev = await CreateRevisionAsync(family.Id, admin.Id, "unlisted-2.0.apkg", isListed: false);
        var (unlistedHigherDeb, unlistedHigherCas) = await AddDebAsync(repo.Id, unlistedHigherRev.Id, admin.Id, "safe-pkg", "2.0", isEnabled: false);

        // 3. Sole disabled package in another slot
        var soleDisabledRev = await CreateRevisionAsync(family.Id, admin.Id, "sole-disabled.apkg", isListed: false);
        var (soleDisabledDeb, soleDisabledCas) = await AddDebAsync(repo.Id, soleDisabledRev.Id, admin.Id, "disabled-only-pkg", "1.0", isEnabled: false);

        // 4. In-flight empty revision (simulates ApkgUploadProcessor before its deb upload loop finishes)
        var inFlightRev = await CreateRevisionAsync(family.Id, admin.Id, "inflight.apkg", tempVaultPath: null);

        var gc = GetService<GarbageCollectionJob>();
        await gc.ExecuteAsync();
        _db.ChangeTracker.Clear();

        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(pendingDeb.Id));
        Assert.IsTrue(File.Exists(pendingCas));

        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(liveDeb.Id));
        Assert.IsTrue(File.Exists(liveCas));

        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(unlistedHigherDeb.Id));
        Assert.IsTrue(File.Exists(unlistedHigherCas));

        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(soleDisabledDeb.Id));
        Assert.IsTrue(File.Exists(soleDisabledCas));

        Assert.IsNotNull(await _db.ApkgRevisions.FindAsync(inFlightRev.Id),
            "GC must never delete an empty revision that was not emptied by superseded-deb pruning.");
    }

    /// <summary>
    /// Unit test for ResolveSupersededDebs with retainVersionsPerSlot = 2 and = 0 (disabled).
    /// </summary>
    [TestMethod]
    public void ResolveSupersededDebs_HonorsRetentionCountAndDisabledMode()
    {
        var service = new DebResolutionService(new AptVersionComparisonService());
        ApkgDebPackage MakeDeb(int id, string version) => new()
        {
            Id = id,
            UploadedByUserId = "u",
            RepositoryId = 1,
            Package = "demo",
            Version = version,
            Architecture = "amd64",
            Maintainer = "m",
            Filename = $"pool/main/d/demo/demo_{version}_amd64.deb",
            Size = "10",
            SHA256 = NewSha256(),
            IsEnabled = true
        };

        var debs = new[]
        {
            MakeDeb(1, "1.0~rc1"),
            MakeDeb(2, "1.0"),
            MakeDeb(3, "1.2"),
            MakeDeb(4, "1.10")
        };

        // Keep top 2 => 1.10 and 1.2 kept; 1.0 and 1.0~rc1 superseded
        var supersededKeep2 = service.ResolveSupersededDebs(debs, retainVersionsPerSlot: 2);
        CollectionAssert.AreEquivalent(new[] { 1, 2 }, supersededKeep2.Select(d => d.Id).ToList());

        // Keep top 1 => only 1.10 kept
        var supersededKeep1 = service.ResolveSupersededDebs(debs, retainVersionsPerSlot: 1);
        CollectionAssert.AreEquivalent(new[] { 1, 2, 3 }, supersededKeep1.Select(d => d.Id).ToList());

        // 0 disables pruning
        var supersededDisabled = service.ResolveSupersededDebs(debs, retainVersionsPerSlot: 0);
        Assert.AreEqual(0, supersededDisabled.Count);
    }

    /// <summary>
    /// Verifies GarbageCollectionJob config parsing: 0 disables pruning, invalid string fails safe
    /// (skips pruning), and 2 retains the top 2 versions per slot.
    /// </summary>
    [TestMethod]
    public async Task GcJob_HonorsRetainedVersionsPerSlotConfig_AndSkipsOnInvalidValue()
    {
        var admin = await GetAdminAsync();
        var repo = await CreateRepoAsync("resolute-cfg");
        var family = await CreateApkgPackageAsync(admin.Id, $"cfg-pkg-{Guid.NewGuid():N}");
        var rev1 = await CreateRevisionAsync(family.Id, admin.Id, "cfg-1.0.apkg");
        var rev2 = await CreateRevisionAsync(family.Id, admin.Id, "cfg-2.0.apkg");
        var rev3 = await CreateRevisionAsync(family.Id, admin.Id, "cfg-3.0.apkg");

        var (d1, c1) = await AddDebAsync(repo.Id, rev1.Id, admin.Id, "cfg-pkg", "1.0");
        var (d2, c2) = await AddDebAsync(repo.Id, rev2.Id, admin.Id, "cfg-pkg", "2.0");
        var (d3, c3) = await AddDebAsync(repo.Id, rev3.Id, admin.Id, "cfg-pkg", "3.0");

        GarbageCollectionJob BuildJob(string configuredValue)
        {
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:RetainedVersionsPerSlot"] = configuredValue
                })
                .Build();
            return new GarbageCollectionJob(
                _db,
                _folders,
                new DebResolutionService(new AptVersionComparisonService()),
                cfg,
                NullLogger<GarbageCollectionJob>.Instance);
        }

        // Invalid string -> fail-safe, nothing pruned
        await BuildJob("not-a-number").ExecuteAsync();
        _db.ChangeTracker.Clear();
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(d1.Id));
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(d2.Id));
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(d3.Id));

        // 0 -> pruning disabled, nothing pruned
        await BuildJob("0").ExecuteAsync();
        _db.ChangeTracker.Clear();
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(d1.Id));
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(d2.Id));
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(d3.Id));

        // 2 -> keeps 3.0 and 2.0, prunes 1.0 and deletes empty rev1 + CAS file
        await BuildJob("2").ExecuteAsync();
        _db.ChangeTracker.Clear();
        Assert.IsNull(await _db.ApkgDebPackages.FindAsync(d1.Id));
        Assert.IsNull(await _db.ApkgRevisions.FindAsync(rev1.Id));
        Assert.IsFalse(File.Exists(c1));
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(d2.Id));
        Assert.IsTrue(File.Exists(c2));
        Assert.IsNotNull(await _db.ApkgDebPackages.FindAsync(d3.Id));
        Assert.IsTrue(File.Exists(c3));
    }

    /// <summary>
    /// End-to-end relational SQL verification against a real SQLite database (not InMemory)
    /// to guarantee EF Core SQL translation, FK cascade deletes, and CAS cleanup work on real SQL engines.
    /// </summary>
    [TestMethod]
    public async Task GcJob_RealSqliteDatabase_PrunesSupersededDebsAndEmptyRevisions()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"apkg-gc-sqlite-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var sqlitePath = Path.Combine(tempRoot, "apkg-test.db");

        try
        {
            var options = new DbContextOptionsBuilder<SqliteContext>()
                .UseSqlite($"Data Source={sqlitePath}")
                .Options;

            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:Path"] = tempRoot,
                    ["Storage:RetainedVersionsPerSlot"] = "1"
                })
                .Build();
            var folders = new FeatureFoldersProvider(new StorageRootPathProvider(cfg));
            var objectsRoot = folders.GetObjectsFolder();

            string WriteRealCas(string sha)
            {
                var dir = Path.Combine(objectsRoot, sha[..2]);
                Directory.CreateDirectory(dir);
                var p = Path.Combine(dir, $"{sha}.deb");
                File.WriteAllBytes(p, [0x21, 0x3C, 0x61, 0x72, 0x63, 0x68, 0x3E]);
                return p;
            }

            int rev1Id, rev2Id, rev3Id;
            int nobleWinId, resOld1Id, resOld2Id, resWinId;
            string nobleWinCas, resOld1Cas, resOld2Cas, resWinCas;

            await using (var seedDb = new SqliteContext(options))
            {
                await seedDb.MigrateAsync(CancellationToken.None);

                var user = new User
                {
                    Id = Guid.NewGuid().ToString(),
                    UserName = "sqlite-admin",
                    NormalizedUserName = "SQLITE-ADMIN",
                    Email = "sqlite-admin@example.com",
                    NormalizedEmail = "SQLITE-ADMIN@EXAMPLE.COM",
                    DisplayName = "SQLite Admin"
                };
                seedDb.Users.Add(user);

                var nobleRepo = new AptRepository
                {
                    Name = "noble-addon",
                    Distro = "anduinos",
                    Suite = "noble-addon",
                    Components = "main",
                    Architecture = "amd64"
                };
                var resoluteRepo = new AptRepository
                {
                    Name = "resolute-addon",
                    Distro = "anduinos",
                    Suite = "resolute-addon",
                    Components = "main",
                    Architecture = "amd64"
                };
                seedDb.AptRepositories.AddRange(nobleRepo, resoluteRepo);
                await seedDb.SaveChangesAsync();

                var pkg = new ApkgPackage
                {
                    Name = "anduinos-why-ai",
                    Distro = "anduinos",
                    Component = "main",
                    OwnerUserId = user.Id
                };
                seedDb.ApkgPackages.Add(pkg);
                await seedDb.SaveChangesAsync();

                var rev1 = new ApkgRevision { ApkgPackageId = pkg.Id, UploadedByUserId = user.Id, FileName = "0.1.5.apkg" };
                var rev2 = new ApkgRevision { ApkgPackageId = pkg.Id, UploadedByUserId = user.Id, FileName = "2.0.2.apkg" };
                var rev3 = new ApkgRevision { ApkgPackageId = pkg.Id, UploadedByUserId = user.Id, FileName = "2.0.3.apkg" };
                seedDb.ApkgRevisions.AddRange(rev1, rev2, rev3);
                await seedDb.SaveChangesAsync();

                var s1 = NewSha256(); nobleWinCas = WriteRealCas(s1);
                var s2 = NewSha256(); resOld1Cas = WriteRealCas(s2);
                var s3 = NewSha256(); resOld2Cas = WriteRealCas(s3);
                var s4 = NewSha256(); resWinCas = WriteRealCas(s4);

                ApkgDebPackage BuildDeb(int repoId, int revId, string ver, string sha) => new()
                {
                    UploadedByUserId = user.Id,
                    RepositoryId = repoId,
                    ApkgRevisionId = revId,
                    Package = "anduinos-why-ai",
                    Version = ver,
                    Architecture = "amd64",
                    Maintainer = "test",
                    Filename = $"pool/main/a/anduinos-why-ai/anduinos-why-ai_{ver}_amd64.deb",
                    Size = "7",
                    SHA256 = sha,
                    IsEnabled = true
                };

                var nobleWin = BuildDeb(nobleRepo.Id, rev1.Id, "0.1.5+noble", s1);
                var resOld1 = BuildDeb(resoluteRepo.Id, rev1.Id, "0.1.5+resolute", s2);
                var resOld2 = BuildDeb(resoluteRepo.Id, rev2.Id, "2.0.2-1+resolute", s3);
                var resWin = BuildDeb(resoluteRepo.Id, rev3.Id, "2.0.3-2+resolute", s4);
                seedDb.ApkgDebPackages.AddRange(nobleWin, resOld1, resOld2, resWin);
                await seedDb.SaveChangesAsync();

                rev1Id = rev1.Id; rev2Id = rev2.Id; rev3Id = rev3.Id;
                nobleWinId = nobleWin.Id; resOld1Id = resOld1.Id; resOld2Id = resOld2.Id; resWinId = resWin.Id;
            }

            await using (var gcDb = new SqliteContext(options))
            {
                var gc = new GarbageCollectionJob(
                    gcDb,
                    folders,
                    new DebResolutionService(new AptVersionComparisonService()),
                    cfg,
                    NullLogger<GarbageCollectionJob>.Instance);
                await gc.ExecuteAsync();
            }

            await using (var verifyDb = new SqliteContext(options))
            {
                Assert.IsNotNull(await verifyDb.ApkgDebPackages.FindAsync(nobleWinId));
                Assert.IsNotNull(await verifyDb.ApkgDebPackages.FindAsync(resWinId));
                Assert.IsNull(await verifyDb.ApkgDebPackages.FindAsync(resOld1Id));
                Assert.IsNull(await verifyDb.ApkgDebPackages.FindAsync(resOld2Id));
                Assert.IsNotNull(await verifyDb.ApkgRevisions.FindAsync(rev1Id));
                Assert.IsNull(await verifyDb.ApkgRevisions.FindAsync(rev2Id));
                Assert.IsNotNull(await verifyDb.ApkgRevisions.FindAsync(rev3Id));
            }

            Assert.IsTrue(File.Exists(nobleWinCas));
            Assert.IsTrue(File.Exists(resWinCas));
            Assert.IsFalse(File.Exists(resOld1Cas));
            Assert.IsFalse(File.Exists(resOld2Cas));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
