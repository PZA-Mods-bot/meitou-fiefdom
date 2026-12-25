using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Production;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Pre-grouped buildings and machines for one player-owned town during the current tick/revision.
    /// Lists preserve the exact iteration order of <c>world.Buildings.All</c> and <c>world.Machines.All</c> for determinism.
    /// </summary>
    internal sealed class TownSiteBucket
    {
        public static readonly TownSiteBucket Empty = new();

        /// <summary>Every building in this town owned by the town's owning faction (complete or under construction).</summary>
        public readonly List<BuildSite> AllOwnedSites = [];

        /// <summary>Complete, non-destroyed buildings in this town owned by the town's owning faction.</summary>
        public readonly List<BuildSite> CompleteSites = [];

        /// <summary>Complete, non-destroyed wall gates in this town owned by the town's owning faction.</summary>
        public readonly List<BuildSite> CompleteGates = [];

        /// <summary>Complete, non-destroyed shop counters in this town owned by the town's owning faction.</summary>
        public readonly List<BuildSite> CompleteCounters = [];

        /// <summary>Machines belonging to complete, non-destroyed buildings in this town owned by the town's owning faction.</summary>
        public readonly List<(Machine Machine, BuildSite Site)> CompleteMachines = [];
    }

    /// <summary>
    /// Single-pass per-tick world building and machine index shared across all Fiefdom subsystems, eliminating repeated
    /// <c>O(Towns * WorldBuildings)</c> and <c>O(Towns * WorldMachines)</c> scans during <see cref="SlowWorld"/> and <see cref="BuildView"/>.
    /// </summary>
    internal sealed class TownWorldIndex
    {
        public readonly Dictionary<int, TownSiteBucket> ByTown = [];
        public readonly Dictionary<string, List<BuildSite>> CompleteChildrenByParent = new(StringComparer.Ordinal);
        public readonly List<BuildSite> AllHumanSites = [];
        public readonly List<Machine> UnboundOperableMachines = [];
        public readonly List<(Machine Machine, BuildSite Site)> HumanStorageMachines = [];

        public TownSiteBucket ForTown(int townNumber) =>
            ByTown.TryGetValue(townNumber, out var bucket) ? bucket : TownSiteBucket.Empty;

        public IReadOnlyList<BuildSite> ChildrenOf(string parentId) =>
            !string.IsNullOrEmpty(parentId) && CompleteChildrenByParent.TryGetValue(parentId, out var list) ? list : [];
    }

    static readonly Func<MachineRegistry, long> s_machineRevision = BuildMachineRevisionGetter();

    static Func<MachineRegistry, long> BuildMachineRevisionGetter()
    {
        var prop = typeof(MachineRegistry).GetProperty("Revision", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (prop?.PropertyType == typeof(long) && prop.GetMethod is { } getter)
        {
            try
            {
                var p = System.Linq.Expressions.Expression.Parameter(typeof(MachineRegistry), "m");
                return System.Linq.Expressions.Expression.Lambda<Func<MachineRegistry, long>>(System.Linq.Expressions.Expression.Property(p, getter), p).Compile();
            }
            catch { }
        }
        return static m => m.Version;
    }

    (World? World, long Tick, long BuildingRev, int MachineCount, long MachineRev) _worldIndexKey = (null, -1, -1, -1, -1);
    TownWorldIndex? _worldIndex;

    /// <summary>
    /// Cached language-invariant English <c>BaseName</c> (falling back to <c>Name</c> for custom records with empty <c>BaseName</c>) by record id.
    /// </summary>
    readonly Dictionary<string, string> _recordBaseNames = new(StringComparer.Ordinal);

    internal void InvalidateWorldIndex()
    {
        _worldIndex = null;
        _worldIndexKey = (null, -1, -1, -1, -1);
    }

    /// <summary>
    /// Returns the per-tick/revision building and machine index for <paramref name="world"/>, building it in one linear pass when needed.
    /// </summary>
    internal TownWorldIndex GetWorldIndex(World world)
    {
        var key = (world, world.Tick, world.Buildings.Revision, world.Machines.All.Count, s_machineRevision(world.Machines));
        if (_worldIndex is not null && _worldIndexKey == key)
            return _worldIndex;

        var idx = new TownWorldIndex();
        var cityRt = EnsureCityPropertyRuntime(world);
        var townOwners = new Dictionary<int, int>();
        foreach (var pt in world.Buildings.Towns)
        {
            if (!IsHumanFaction(world, pt.Owner)) continue;
            townOwners[pt.Number] = pt.Owner;
            idx.ByTown[pt.Number] = new TownSiteBucket();
        }
        foreach (var (cityTown, _) in cityRt.ActiveList)
        {
            townOwners[cityTown.Number] = cityTown.Owner;
            idx.ByTown[cityTown.Number] = new TownSiteBucket();
        }
        foreach (var shell in cityRt.ShellsByKey.Values)
        {
            idx.AllHumanSites.Add(shell);
            if (cityRt.SiteToTown.TryGetValue(shell.Id, out int cityNum) && idx.ByTown.TryGetValue(cityNum, out var cBucket))
            {
                cBucket.AllOwnedSites.Add(shell);
                cBucket.CompleteSites.Add(shell);
            }
        }

        foreach (var site in world.Buildings.All)
        {
            if (site.Complete && !site.Destroyed && !string.IsNullOrEmpty(site.Parent))
            {
                if (!idx.CompleteChildrenByParent.TryGetValue(site.Parent, out var children))
                    idx.CompleteChildrenByParent[site.Parent] = children = [];
                children.Add(site);

                if (cityRt.FurnitureCanonicalHost.TryGetValue(site.Id, out string? canonHost)
                    && !string.Equals(canonHost, site.Parent, StringComparison.Ordinal))
                {
                    if (!idx.CompleteChildrenByParent.TryGetValue(canonHost, out var hostChildren))
                        idx.CompleteChildrenByParent[canonHost] = hostChildren = [];
                    hostChildren.Add(site);
                }
            }

            if (!IsHumanFaction(world, site.Owner)) continue;
            idx.AllHumanSites.Add(site);

            int townNum = TownOf(world, site);
            if (townNum == 0 || !townOwners.TryGetValue(townNum, out int townOwner) || site.Owner != townOwner) continue;

            var bucket = idx.ByTown[townNum];
            bucket.AllOwnedSites.Add(site);
            if (!site.Complete || site.Destroyed) continue;

            bucket.CompleteSites.Add(site);
            if (townNum > 0 && GateRecords.Contains(site.Record)) bucket.CompleteGates.Add(site);
            if (CounterRecords.Contains(site.Record)) bucket.CompleteCounters.Add(site);
        }

        foreach (var m in world.Machines.All)
        {
            var site = world.Buildings.Find(m.Site);
            if (site is null)
            {
                if (m.Data.Operable) idx.UnboundOperableMachines.Add(m);
                continue;
            }
            if (!site.Complete || site.Destroyed || !IsHumanFaction(world, site.Owner)) continue;

            if (m.Data.IsStorage && m.Storage is not null)
                idx.HumanStorageMachines.Add((m, site));

            int townNum = TownOf(world, site);
            if (townNum != 0 && townOwners.TryGetValue(townNum, out int townOwner) && site.Owner == townOwner)
                idx.ByTown[townNum].CompleteMachines.Add((m, site));
        }

        _worldIndexKey = key;
        _worldIndex = idx;
        return idx;
    }

    /// <summary>
    /// Resolves a cage's owning <see cref="BuildSite"/> from either a standalone cage furniture id or an interior cage fixture id
    /// (<c>cold.InWhat</c>, which for interior building cages is <c>&lt;buildingId&gt;@...</c> while <see cref="Fixture.Building"/>
    /// holds the <see cref="BuildSite.Id"/>).
    /// </summary>
    internal static BuildSite? CageBuildingOf(World world, string? cageId)
    {
        if (string.IsNullOrEmpty(cageId)) return null;
        if (world.Buildings.Find(cageId) is { } direct) return direct;
        return world.Fixtures.Find(cageId) is { Building.Length: > 0 } fix ? world.Buildings.Find(fix.Building) : null;
    }

    internal static Vector3 CagePositionOf(World world, string cageId, BuildSite cageSite) =>
        world.Fixtures.Find(cageId) is { } fix ? fix.Position : cageSite.Position;

    /// <summary>
    /// Enumerates every complete cage fixture (both standalone prisoner cage furniture and interior layout cages built into buildings)
    /// belonging to <paramref name="townNumber"/> (optionally filtered to <paramref name="ownerFaction"/>) in deterministic building order.
    /// </summary>
    internal IEnumerable<Fixture> TownCages(World world, int townNumber, int? ownerFaction = null)
    {
        foreach (var site in GetWorldIndex(world).ForTown(townNumber).CompleteSites)
        {
            if (site.Carried is not null) continue;
            if (ownerFaction is { } f && site.Owner != f) continue;
            bool any = false;
            foreach (var fix in world.Fixtures.OfBuilding(site.Id))
            {
                if (fix.Kind != FixtureKind.Cage) continue;
                any = true;
                yield return fix;
            }
            if (!any && world.Fixtures.Find(site.Id) is { Kind: FixtureKind.Cage } direct)
                yield return direct;
        }
    }

    /// <summary>Live world faction relations from <see cref="_aggro"/> when bound, falling back to static database relations.</summary>
    internal bool IsLiveEnemy(int factionA, int factionB) => Meitou.Simulation.Aggro.AggroSystem.IsEnemy(_aggro?.Relations ?? _data.Relations, factionA, factionB);

    /// <summary>Whether <paramref name="cold"/> belongs to any human-controlled faction in <paramref name="world"/> (single-player or Free Clans).</summary>
    internal static bool IsHumanMember(World world, CharacterCold cold) => IsHumanFaction(world, cold.Faction);

    /// <summary>
    /// Language-invariant English base name for <paramref name="recordId"/> (<c>GameRecord.BaseName</c>, falling back to <c>Name</c> when a mod
    /// record leaves <c>BaseName</c> blank). Cached per database record so lookups are O(1) and zero-allocation.
    /// </summary>
    internal string BaseNameOf(string recordId)
    {
        if (string.IsNullOrEmpty(recordId)) return "";
        if (_recordBaseNames.TryGetValue(recordId, out string? cached)) return cached;
        var rec = _data.Db.Find(recordId);
        string name = rec?.BaseName is { Length: > 0 } bn ? bn : rec?.Name ?? "";
        _recordBaseNames[recordId] = name;
        return name;
    }

    /// <summary>
    /// Language-invariant name for <paramref name="site"/> used in saved and hashed work-line keys (<c>_lineHours</c>, <c>_linePlaces</c>,
    /// <c>_lineSexRules</c>), preventing saves or mixed-language multiplayer sessions from desyncing across game translations.
    /// </summary>
    internal string InvariantSiteName(BuildSite site)
    {
        string bn = BaseNameOf(site.Record);
        return bn.Length > 0 ? bn : site.Name;
    }
}
