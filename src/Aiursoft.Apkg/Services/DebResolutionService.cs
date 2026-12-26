using Aiursoft.AptClient;
using Aiursoft.Apkg.Entities;

namespace Aiursoft.Apkg.Services;

/// <summary>
/// Resolves which debs "win" each slot when multiple uploads have produced
/// different versions for the same (Package, Architecture, Suite, Repository).
/// The winner is always the highest version per slot.
/// </summary>
public class DebResolutionService(AptVersionComparisonService versionComparer)
{
    /// <summary>
    /// Returns only the latest-version deb per (Package, Architecture, Suite, RepositoryId) slot.
    /// Disabled debs are excluded.
    /// </summary>
    public List<ApkgDebPackage> ResolveWinningDebs(IEnumerable<ApkgDebPackage> debs)
    {
        var enabled = debs.Where(d => d.IsEnabled).ToList();
        if (enabled.Count == 0)
            return [];

        var comparer = Comparer<string>.Create(versionComparer.Compare);

        return enabled
            .GroupBy(d => (
                d.Package,
                d.Architecture,
                d.Repository?.Suite ?? "",
                d.RepositoryId))
            .Select(g => g.OrderByDescending(d => d.Version, comparer).First())
            .ToList();
    }

    /// <summary>
    /// Identifies published <see cref="ApkgDebPackage"/> rows that have been superseded by newer
    /// enabled versions in the same (RepositoryId, Package, Architecture) slot.
    ///
    /// Safety invariants:
    /// <list type="bullet">
    ///   <item>Rows belonging to an unpublished revision (<c>TempApkgFileInVaultPath != null</c>) are never selected.</item>
    ///   <item>Slots with zero enabled packages are never pruned (preserving temporarily unlisted/disabled packages).</item>
    ///   <item>Disabled rows with a strictly higher version than the retained threshold are never pruned.</item>
    ///   <item>Passing <paramref name="retainVersionsPerSlot"/> &lt; 1 disables pruning and returns an empty list.</item>
    /// </list>
    /// </summary>
    public List<ApkgDebPackage> ResolveSupersededDebs(
        IEnumerable<ApkgDebPackage> debs,
        int retainVersionsPerSlot = 1)
    {
        if (retainVersionsPerSlot < 1)
            return [];

        var comparer = Comparer<string>.Create(versionComparer.Compare);
        var superseded = new List<ApkgDebPackage>();

        var published = debs
            .Where(d => d.ApkgRevision == null || d.ApkgRevision.TempApkgFileInVaultPath == null)
            .ToList();

        foreach (var slot in published.GroupBy(d => (d.RepositoryId, d.Package, d.Architecture)))
        {
            var enabledOrdered = slot
                .Where(d => d.IsEnabled)
                .OrderByDescending(d => d.Version, comparer)
                .ThenByDescending(d => d.CreatedAt)
                .ThenByDescending(d => d.Id)
                .ToList();

            if (enabledOrdered.Count == 0)
                continue;

            var retained = enabledOrdered.Take(retainVersionsPerSlot).ToList();
            var retainedSet = new HashSet<ApkgDebPackage>(retained, ReferenceEqualityComparer.Instance);
            var lowestRetained = retained[^1];

            foreach (var candidate in slot)
            {
                if (retainedSet.Contains(candidate))
                    continue;

                var cmp = versionComparer.Compare(candidate.Version, lowestRetained.Version);
                if (cmp < 0 ||
                    (cmp == 0 && (candidate.CreatedAt < lowestRetained.CreatedAt ||
                                  (candidate.CreatedAt == lowestRetained.CreatedAt && candidate.Id < lowestRetained.Id))))
                {
                    superseded.Add(candidate);
                }
            }
        }

        return superseded;
    }
}
