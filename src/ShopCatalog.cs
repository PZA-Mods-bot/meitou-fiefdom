using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Characters;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Economy;
using Meitou.Simulation;
using Meitou.Simulation.Items;

namespace Fiefdom;

/// <summary>
/// One item a Fiefdom merchant can bring in from outside, read from the merged game database's real trader vendor lists so modded items appear
/// automatically and dungeon/bandit loot tables are left out.
/// </summary>
public readonly record struct CatalogItem(string Record, FcsRecordType Type, int Value, int Weight, IReadOnlyList<RecordLink> Makers,
    int CrossbowLevels, int RoboticsLevels);

/// <summary>
/// The outside goods available to Fiefdom merchants, grouped by <see cref="Goods"/> flag. Built once when the mod starts, sorted deterministically
/// by record id, and read-only during play.
/// </summary>
public static class ShopCatalog
{
    /// <summary>
    /// Item function for money items (never stocked as trade goods).
    /// </summary>
    const int MoneyFunction = Meitou.Simulation.Player.PlayerSystem.MoneyFunction;

    /// <summary>
    /// Items by single <see cref="Goods"/> bit, sorted by record id.
    /// </summary>
    static readonly Dictionary<Goods, List<CatalogItem>> s_byKind = [];

    /// <summary>
    /// Every catalog item by record id, for mending stock made before items carried their grade.
    /// </summary>
    static readonly Dictionary<string, CatalogItem> s_byRecord = new(StringComparer.Ordinal);

    /// <summary>
    /// Builds the catalog from every trader SQUAD_TEMPLATE's VENDOR_LIST records in the merged game database.
    /// </summary>
    public static string Load(GameDatabase db, Action<string> log)
    {
        s_byKind.Clear();
        s_byRecord.Clear();
        // Each vendor list's grade levels come from the first trader template (by record id) that names it, as its shop would roll them.
        var levels = new Dictionary<string, (int Crossbow, int Robotics)>(StringComparer.Ordinal);
        int traders = 0;
        foreach (var r in db.OfType(FcsRecordType.SquadTemplate).OrderBy(static r => r.StringId, StringComparer.Ordinal))
        {
            if (!r.GetBool("is trader")) continue;
            var vendors = r.GetReferences("vendors");
            if (vendors.Count == 0) continue;
            traders++;
            var lv = (r.GetInt("crossbow levels", 1), r.GetInt("robotics levels", 1));
            foreach (var link in vendors) levels.TryAdd(link.TargetStringId, lv);
        }

        // Accumulate best weight per (kind, record) so duplicates across vendor lists do not skew or repeat entries.
        var weights = new Dictionary<(Goods Kind, string Record), (FcsRecordType Type, int Value, int Weight, IReadOnlyList<RecordLink> Makers,
            int Crossbow, int Robotics)>();
        foreach (string vid in levels.Keys.OrderBy(static id => id, StringComparer.Ordinal))
        {
            if (db.Find(vid) is not { Type: FcsRecordType.VendorList } vr) continue;
            var list = VendorList.From(db, vr);
            var (crossbow, robotics) = levels[vid];
            foreach (var entry in list.Entries)
            {
                if (entry.Type is not (FcsRecordType.Item or FcsRecordType.Weapon or FcsRecordType.Armour
                    or FcsRecordType.Crossbow or FcsRecordType.LimbReplacement or FcsRecordType.Container)) continue;
                if (db.Find(entry.Id) is not { } item) continue;
                if (item.GetBool("unique")) continue;
                if (entry.Type == FcsRecordType.Item && item.GetInt("item function") == MoneyFunction) continue;

                int value = item.GetInt("value");
                if (value <= 0) continue;

                var kind = KindOfRecord(item);
                var key = (kind, item.StringId);
                int w = Math.Max(1, entry.Weight);
                if (weights.TryGetValue(key, out var existing))
                    weights[key] = existing with
                    {
                        Weight = Math.Min(1000, existing.Weight + w),
                        Makers = existing.Makers.Count > 0 ? existing.Makers : list.Manufacturers,
                    };
                else
                    weights[key] = (entry.Type, value, w, list.Manufacturers, crossbow, robotics);
            }
        }

        int total = 0;
        foreach (var ((kind, record), info) in weights.OrderBy(static p => p.Key.Kind).ThenBy(static p => p.Key.Record, StringComparer.Ordinal))
        {
            // A trader makes a weapon only with a manufacturer from its list; a weapon no list gives one is never stocked.
            if (info.Type == FcsRecordType.Weapon && info.Makers.Count == 0) continue;
            if (!s_byKind.TryGetValue(kind, out var list)) s_byKind[kind] = list = [];
            var made = new CatalogItem(record, info.Type, info.Value, info.Weight, info.Makers, info.Crossbow, info.Robotics);
            list.Add(made);
            s_byRecord.TryAdd(record, made);
            total++;
        }

        string summary = $"shop catalog: {total} item(s) across {s_byKind.Count} kind(s) from {levels.Count} trader vendor list(s) ({traders} trader templates)";
        log(summary);
        return summary;
    }

    /// <summary>
    /// Classifies an FCS item record into one <see cref="Goods"/> flag.
    /// </summary>
    public static Goods KindOfRecord(GameRecord record) => record.Type switch
    {
        FcsRecordType.Weapon or FcsRecordType.Crossbow => Goods.Weapons,
        FcsRecordType.Armour => Goods.Armour,
        FcsRecordType.Container => Goods.Bags,
        FcsRecordType.LimbReplacement => Goods.Robotics,
        FcsRecordType.Item => record.GetInt("item function") switch
        {
            3 or 15 => Goods.Food,
            1 or 12 => Goods.Medicine,
            2 => Goods.Robotics,
            8 => Goods.Drugs,
            5 => Goods.Weapons,
            6 => Goods.Armour,
            4 => Goods.Bags,
            _ => Goods.Other,
        },
        _ => Goods.Other,
    };

    /// <summary>
    /// Picks one deterministic item matching <paramref name="sells"/> whose base value is at most <paramref name="maxValue"/> (falling back to
    /// the cheapest matching items if none fit under the cap); null when no items exist for <paramref name="sells"/>.
    /// </summary>
    public static CatalogItem? Pick(Goods sells, long maxValue, ulong roll)
    {
        if (sells == Goods.None) return null;

        long totalWeight = 0;
        int cheapest = int.MaxValue;
        foreach (var (kind, list) in s_byKind)
        {
            if ((sells & kind) == 0) continue;
            foreach (var item in list)
            {
                if (item.Value < cheapest) cheapest = item.Value;
                if (item.Value <= maxValue) totalWeight += item.Weight;
            }
        }

        long cap = totalWeight > 0 ? maxValue : cheapest;
        if (totalWeight <= 0)
        {
            foreach (var (kind, list) in s_byKind)
            {
                if ((sells & kind) == 0) continue;
                foreach (var item in list)
                    if (item.Value <= cap) totalWeight += item.Weight;
            }
        }
        if (totalWeight <= 0) return null;

        long target = (long)(roll % (ulong)totalWeight);
        long seen = 0;
        foreach (var (kind, list) in s_byKind)
        {
            if ((sells & kind) == 0) continue;
            foreach (var item in list)
            {
                if (item.Value > cap) continue;
                seen += item.Weight;
                if (target < seen) return item;
            }
        }
        return null;
    }

    /// <summary>
    /// Armour grade chances (grades 0..5) when the shop's faction record sets none, and when there is no faction: the game's own constants for a
    /// trader's fill (MeitouClient's ShopFiller, read from the original).
    /// </summary>
    static readonly int[] DefaultGradeChances = [50, 100, 50, 2, 0, 0];

    static readonly int[] NoFactionGradeChances = [50, 80, 25, 5, 0, 0];

    /// <summary>
    /// A new unit of <paramref name="pick"/> made as a trader's restock makes it: armour at a grade rolled from <paramref name="faction"/>'s
    /// armour chances, a crossbow or robotic limb at a grade spread round its trader's levels, a weapon by a manufacturer from its trader's list
    /// in one of that maker's models (its level the model's). Null when the record makes none.
    /// </summary>
    public static ItemInstance? Make(ItemFactory items, GameDatabase db, CatalogItem pick, GameRecord? faction, ulong roll)
    {
        if (items.Create(pick.Record) is not { } item) return null;
        Grade(item, db, pick, faction, roll);
        return item;
    }

    /// <summary>
    /// Gives a stocked unit made without its grade (armour, a crossbow or a limb of level 0; a weapon with no model) the grade a
    /// trader would have made it at. True when it changed anything.
    /// </summary>
    public static bool Mend(ItemInstance item, GameDatabase db, GameRecord? faction, ulong roll)
    {
        bool ungraded = item.Type switch
        {
            FcsRecordType.Armour or FcsRecordType.Crossbow or FcsRecordType.LimbReplacement => item.Level == 0,
            FcsRecordType.Weapon => item.MaterialId.Length == 0,
            _ => false,
        };
        if (!ungraded) return false;
        var pick = s_byRecord.GetValueOrDefault(item.Record, new CatalogItem(item.Record, item.Type, 0, 1, [], 1, 1));
        return Grade(item, db, pick, faction, roll);
    }

    /// <summary>
    /// Sets <paramref name="item"/>'s grade fields as a trader's restock sets them; false when nothing could be set.
    /// </summary>
    static bool Grade(ItemInstance item, GameDatabase db, CatalogItem pick, GameRecord? faction, ulong roll)
    {
        switch (item.Type)
        {
            case FcsRecordType.Armour:
                // Armour's stats and price follow its level, which a made piece takes from its grade quality, as the game's item factory sets both.
                int quality = CharacterGenerator.QualityOfGrade(ArmourGrade(faction, Rng.Mix(roll ^ 0xA1)));
                item.Quality = quality;
                item.Level = quality;
                return true;
            case FcsRecordType.Crossbow:
                item.Level = CharacterGenerator.QualityOfGrade(CrossbowGrade(pick.CrossbowLevels, Rng.Mix(roll ^ 0xA2)));
                return true;
            case FcsRecordType.LimbReplacement:
                item.Level = CharacterGenerator.QualityOfGrade(LimbGrade(pick.RoboticsLevels, Rng.Mix(roll ^ 0xA3)));
                return true;
            case FcsRecordType.Weapon:
                // A maker already on the item (stock made before this) keeps it; else one from the trader's list.
                var maker = db.Find(item.CompanyId) ?? PickMaker(pick.Makers, db, Rng.Mix(roll ^ 0xA4));
                if (maker is null) return false;
                var (made, model, level) = MakerModel(maker, db, Rng.Mix(roll ^ 0xA5));
                item.CompanyId = made.StringId;
                item.MaterialId = model ?? "";
                item.Level = level;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// A grade 0..5 by the faction's <c>armors 0</c> .. <c>armors 5</c> chances; a single grade with a chance is taken as it is.
    /// </summary>
    static int ArmourGrade(GameRecord? faction, ulong roll)
    {
        Span<int> w = stackalloc int[6];
        int total = 0, kinds = 0, only = 0;
        for (int g = 0; g < 6; g++)
        {
            w[g] = Math.Max(faction is null ? NoFactionGradeChances[g] : faction.GetInt($"armors {g}", DefaultGradeChances[g]), 0);
            total += w[g];
            if (w[g] > 0) { kinds++; only = g; }
        }
        if (kinds <= 1) return only;
        float r = Rng.Float(roll) * total;
        for (int g = 0; g < 6; g++)
        {
            if (w[g] > 0 && r < w[g]) return g;
            r -= w[g];
        }
        return only;
    }

    /// <summary>
    /// A crossbow's grade spread round its trader's <c>crossbow levels</c> <paramref name="g"/> (the game's weights: g 100, g - 2 20, g - 1 33,
    /// g + 1 33, g + 2 5, each only where the grade exists; g 5 is taken as it is).
    /// </summary>
    static int CrossbowGrade(int g, ulong roll)
    {
        g = Math.Clamp(g, 0, 5);
        if (g == 5) return g;
        return Spread([(g, 100), (g - 2, g > 1 ? 20 : 0), (g - 1, g > 0 ? 33 : 0), (g + 1, 33), (g + 2, g < 4 ? 5 : 0)], g, roll);
    }

    /// <summary>
    /// A robotic limb's grade spread round its trader's <c>robotics levels</c> <paramref name="g"/> (the game's weights: g 100, g - 2 22,
    /// g - 1 44, g + 1 44, g + 2 22, each only where the grade exists).
    /// </summary>
    static int LimbGrade(int g, ulong roll)
    {
        g = Math.Clamp(g, 0, 5);
        return Spread([(g, 100), (g - 2, g > 1 ? 22 : 0), (g - 1, g > 0 ? 44 : 0), (g + 1, g < 5 ? 44 : 0), (g + 2, g < 4 ? 22 : 0)], g, roll);
    }

    static int Spread(ReadOnlySpan<(int Grade, int Weight)> w, int g, ulong roll)
    {
        int total = 0;
        foreach (var (_, weight) in w) total += weight;
        int r = Rng.Int(roll, total);
        foreach (var (grade, weight) in w)
        {
            if (r < weight) return grade;
            r -= weight;
        }
        return g;
    }

    /// <summary>
    /// A manufacturer from a trader's list, weighted by its v0 (0 counting as 100); null when the list has none the data holds.
    /// </summary>
    static GameRecord? PickMaker(IReadOnlyList<RecordLink> makers, GameDatabase db, ulong roll)
    {
        long total = 0;
        foreach (var m in makers)
            if (db.Find(m.Id) is not null && (m.V0 == 0 ? 100 : m.V0) > 0) total += m.V0 == 0 ? 100 : m.V0;
        if (total <= 0) return null;
        long r = (long)(roll % (ulong)total);
        foreach (var m in makers)
        {
            int w = m.V0 == 0 ? 100 : m.V0;
            if (w <= 0 || db.Find(m.Id) is not { } rec) continue;
            if (r < w) return rec;
            r -= w;
        }
        return null;
    }

    /// <summary>
    /// The model a weapon of <paramref name="maker"/> is made in: one of its <c>weapon models</c> weighted by v1 (0 counting as 100, negative left
    /// out), the level that entry's v0; no model or a level of 0 takes the game's fixed fallback maker and model.
    /// </summary>
    static (GameRecord Maker, string? Model, int Level) MakerModel(GameRecord maker, GameDatabase db, ulong roll)
    {
        long total = 0;
        foreach (var m in maker.GetReferences("weapon models"))
            if (m.Values.Value1 >= 0 && db.Find(m.TargetStringId) is not null) total += m.Values.Value1 == 0 ? 100 : m.Values.Value1;
        if (total > 0)
        {
            long r = (long)(roll % (ulong)total);
            foreach (var m in maker.GetReferences("weapon models"))
            {
                if (m.Values.Value1 < 0 || db.Find(m.TargetStringId) is null) continue;
                int w = m.Values.Value1 == 0 ? 100 : m.Values.Value1;
                if (r < w)
                {
                    if (m.Values.Value0 != 0) return (maker, m.TargetStringId, m.Values.Value0);
                    break;
                }
                r -= w;
            }
        }
        var (fallback, model, level) = CharacterGenerator.FallbackWeaponMaker(db, maker);
        return (fallback, model?.StringId, level);
    }
}
