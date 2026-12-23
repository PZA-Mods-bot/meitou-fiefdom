using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>
/// Batch-toggles Town Stock status across either one specific building (<paramref name="BuildingSite"/> non-empty, setting
/// <see cref="BuildingRule.TownStock"/> on that building) or every storage container in <paramref name="Town"/> (<paramref name="BuildingSite"/>
/// empty, marking every non-armory storage box in the town).
/// </summary>
public sealed record BatchSetTownStock(int Town, string BuildingSite, bool TownStock) : SimCommand;

/// <summary>
/// Creates a new custom job in <paramref name="Town"/> from a saved cross-save preset's town-wide duties (networked so multiplayer clients can
/// apply their own local presets deterministically).
/// </summary>
public sealed record ApplyCustomJobPreset(
    int Town,
    string Name,
    int Capacity,
    bool GuardClass,
    bool StewardFills,
    IReadOnlyList<CustomDutyKind> Duties) : SimCommand;

/// <summary>
/// One row of the Economy &amp; Stock tab's Stock &amp; Reserves breakdown: total units in Town Stock, how many are held back by Fiefdom's reserves
/// (meals, medical/repair kits, machine input buffers), and how many count as exportable surplus.
/// </summary>
public sealed record StockReserveLine(string Label, string Category, int TotalInStock, int Reserved, int Surplus);

/// <summary>
/// Per-building storage summary for batch storage controls on the Economy &amp; Stock tab.
/// </summary>
public sealed record BuildingBoxSummary(string SiteId, string Name, int TownStockBoxes, int PrivateBoxes, bool AllTownStockRule);

public sealed partial class FiefdomSystem
{
    bool ApplyStorageBatchCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case BatchSetTownStock batch:
                ApplyBatchSetTownStock(world, batch);
                return true;
            case ApplyCustomJobPreset preset:
                ApplyCustomJobPresetCommand(world, preset);
                return true;
            default:
                return false;
        }
    }

    void ApplyBatchSetTownStock(World world, BatchSetTownStock command)
    {
        if (FindTownByNumber(world, command.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);

        if (!string.IsNullOrEmpty(command.BuildingSite))
        {
            if (OwnedInTown(world, command.BuildingSite) is not { } bld || TownOf(world, bld) != town.Number || !RuleRecords.Contains(bld.Record))
                return;
            var rules = _rules.GetValueOrDefault(bld.Id);
            // Protect guardhouse armories from being mass-flipped to Town Stock
            if (command.TownStock && (rules & BuildingRule.Guards) != 0) return;
            rules = command.TownStock ? rules | BuildingRule.TownStock : rules & ~BuildingRule.TownStock;
            if (rules == BuildingRule.None) _rules.Remove(bld.Id);
            else _rules[bld.Id] = rules;
            state.Tell(world.GameHours, $"{ActorPrefix(world, command)}{(command.TownStock ? "marked all boxes in" : "reverted boxes in")} {EngineHooks.SiteDisplayName(bld)}");
            ResetStoreCache();
            _dirty = true;
            return;
        }

        int changed = 0;
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (!StorageRecords.Contains(site.Record) || IsArmory(site)) continue;
            if (command.TownStock)
            {
                if (!IsTownStock(world, site))
                {
                    _marks[site.Id] = StorageMark.TownStock;
                    changed++;
                }
            }
            else
            {
                if (_marks.Remove(site.Id)) changed++;
            }
        }
        if (!command.TownStock)
        {
            foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
            {
                if (RuleRecords.Contains(site.Record) && (_rules.GetValueOrDefault(site.Id) & BuildingRule.TownStock) != 0)
                {
                    var next = _rules[site.Id] & ~BuildingRule.TownStock;
                    if (next == BuildingRule.None) _rules.Remove(site.Id);
                    else _rules[site.Id] = next;
                    changed++;
                }
            }
        }
        if (changed > 0)
        {
            state.Tell(world.GameHours, $"{ActorPrefix(world, command)}{(command.TownStock ? "marked all town storage boxes as Town stock" : "reverted town storage boxes to private")} ({changed})");
            ResetStoreCache();
            _dirty = true;
        }
    }

    void ApplyCustomJobPresetCommand(World world, ApplyCustomJobPreset command)
    {
        if (FindTownByNumber(world, command.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        bool isCity = IsCityProperty(town);
        string cleanName = (command.Name ?? "").Trim();
        if (cleanName.Length == 0) cleanName = "Custom Job";
        if (cleanName.Length > 36) cleanName = cleanName[..36].Trim();

        string id = $"cj{++_serial}";
        var def = new CustomJobDef
        {
            Id = id,
            Town = key,
            Name = cleanName,
            Capacity = Math.Clamp(command.Capacity, 0, 50),
            GuardClass = !isCity && command.GuardClass,
            StewardFills = !isCity && command.StewardFills,
        };
        var seen = new HashSet<CustomDutyKind>();
        if (command.Duties is not null)
        {
            foreach (var kind in command.Duties)
            {
                if (Array.IndexOf(CustomDuty.AllTownWide, kind) < 0 || !seen.Add(kind)) continue;
                if (isCity && !IsAllowedCityCustomDuty(kind)) continue;
                def.Duties.Add(new CustomDuty(kind));
            }
        }
        _customJobs[id] = def;
        TownOf(key).Tell(world.GameHours, $"{ActorPrefix(world, command)}created custom job {def.Name} from preset");
        _dirty = true;
    }

    /// <summary>
    /// Pure helper producing sorted <see cref="StockReserveLine"/> rows from measured town-stock totals and reserves.
    /// </summary>
    internal static List<StockReserveLine> BuildReserveLines(
        int foodTotal,
        int foodKept,
        int firstAidTotal,
        int firstAidKept,
        int robotKitTotal,
        int robotKitKept,
        bool hasRobots,
        IReadOnlyDictionary<string, (string Name, int Total, int Reserved)> machineItems)
    {
        var list = new List<StockReserveLine>
        {
            new("Food / Meals", "Essentials", foodTotal, foodKept, Math.Max(0, foodTotal - foodKept)),
            new("First Aid Kits", "Medical", firstAidTotal, firstAidKept, Math.Max(0, firstAidTotal - firstAidKept)),
        };
        if (hasRobots || robotKitTotal > 0)
            list.Add(new StockReserveLine("Robot Repair Kits", "Medical", robotKitTotal, robotKitKept, Math.Max(0, robotKitTotal - robotKitKept)));

        foreach (var (_, entry) in machineItems.OrderBy(p => p.Value.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Key, StringComparer.Ordinal))
        {
            list.Add(new StockReserveLine(entry.Name, "Production", entry.Total, entry.Reserved, Math.Max(0, entry.Total - entry.Reserved)));
        }
        return list;
    }

    /// <summary>
    /// Computes the Stock &amp; Reserves breakdown for <paramref name="town"/> (called only during <see cref="Detail"/>).
    /// </summary>
    List<StockReserveLine> BuildStockReserveSummary(World world, PlayerTown town, TownState state, int foodUnits, int firstAidKits, int robotKits,
        List<(Meitou.Simulation.Production.Machine Box, Inventory Stock)> stockBoxes)
    {
        var table = world.Characters;
        int robotic = 0;
        foreach (var (rid, r) in _residents)
        {
            if (r.Town != state.Key) continue;
            var c = world.LastingIds.Find(new LastingId(rid));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { } cold) continue;
            if (IsRobot(cold)) robotic++;
        }
        foreach (var (aid, a) in _animals)
        {
            if (a.Town != state.Key) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Cold(aslot) is { } acold && IsRoboticAnimal(acold))
                robotic++;
        }

        int foodKept = FoodReserve(world, state.Key);
        int firstAidKept = KitReserve(state.Key);
        int robotKitKept = RobotKitReserve(world, state.Key);

        var needs = MachineNeeds(world, town.Number);
        var totalsByRec = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, stock) in stockBoxes)
        {
            foreach (var item in stock.Items)
            {
                if (item.Quantity <= 0 || !needs.ContainsKey(item.Record)) continue;
                totalsByRec[item.Record] = totalsByRec.GetValueOrDefault(item.Record) + item.Quantity;
            }
        }
        var machineItems = new Dictionary<string, (string Name, int Total, int Reserved)>(StringComparer.Ordinal);
        foreach (var (rec, reserved) in needs)
            machineItems[rec] = (DisplayItemName(rec), totalsByRec.GetValueOrDefault(rec), reserved);

        return BuildReserveLines(foodUnits, foodKept, firstAidKits, firstAidKept, robotKits, robotKitKept, robotic > 0, machineItems);
    }

    /// <summary>
    /// Summarizes Town Stock vs Private box counts per building in <paramref name="town"/> for batch storage controls.
    /// </summary>
    List<BuildingBoxSummary> BuildBuildingBoxSummaries(World world, PlayerTown town)
    {
        var counts = new Dictionary<string, (string Name, int Stock, int Priv, bool Rule)>(StringComparer.Ordinal);
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (!StorageRecords.Contains(site.Record) || IsArmory(site)) continue;
            bool isStock = IsTownStock(world, site);
            if (ResolveCanonicalParentKey(world, site) is { Length: > 0 } parent && FindParentSiteOrShell(world, site) is { } outer && RuleRecords.Contains(outer.Record))
            {
                var cur = counts.TryGetValue(parent, out var existing)
                    ? existing
                    : (EngineHooks.SiteDisplayName(outer), 0, 0, (_rules.GetValueOrDefault(parent) & BuildingRule.TownStock) != 0);
                counts[parent] = (cur.Item1, cur.Item2 + (isStock ? 1 : 0), cur.Item3 + (isStock ? 0 : 1), cur.Item4);
            }
        }
        var list = new List<BuildingBoxSummary>(counts.Count);
        foreach (var (id, c) in counts)
            list.Add(new BuildingBoxSummary(id, c.Name, c.Stock, c.Priv, c.Rule));
        list.Sort(static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.SiteId, b.SiteId);
        });
        return list;
    }
}
