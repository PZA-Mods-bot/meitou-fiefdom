using Meitou.Simulation.Items;

namespace Fiefdom;

/// <summary>
/// What a town keeps back in its town stock, so a merchant carries only the rest to a counter: meals for its residents, first aid kits for its
/// guards, and what its own machines use. Counted by item, so goods and machines other mods add count by themselves. Built fresh each time a
/// merchant plans or takes (once a game second per town at most), and lowered as goods leave.
/// </summary>
sealed class TownReserve
{
    /// <summary>
    /// Food units in town stock above the meals kept back for residents.
    /// </summary>
    int _food;

    /// <summary>
    /// Animal-edible food units (cooked meals plus raw meat) above combined human and animal food reserves.
    /// </summary>
    int _animalFeed;

    /// <summary>
    /// First aid kits in town stock above those kept back.
    /// </summary>
    int _kits;

    /// <summary>
    /// Robot repair kits in town stock above those kept back for robotic residents and robotic town animals.
    /// </summary>
    int _robotKits;

    /// <summary>
    /// For each item the town's machines use, the units in town stock above what they keep back (negative when short).
    /// </summary>
    readonly Dictionary<string, int> _machines = new(StringComparer.Ordinal);
    readonly Dictionary<Goods, int> _goodsSpare = [];

    /// <summary>
    /// The reserve of a town whose town stock is <paramref name="stock"/>: <paramref name="foodKept"/> cooked food units for residents,
    /// <paramref name="kitsKept"/> first aid kits, and <paramref name="robotKitsKept"/> robot repair kits kept back, plus each item
    /// <paramref name="machineNeeds"/> names, <paramref name="animalFoodKept"/> total animal-edible food units (cooked plus raw meat),
    /// and optional per-category <paramref name="goodsFloors"/>.
    /// </summary>
    public TownReserve(IEnumerable<Inventory> stock, int foodKept, int kitsKept, IReadOnlyDictionary<string, int> machineNeeds,
        int robotKitsKept = 0, int animalFoodKept = 0, IReadOnlyDictionary<Goods, int>? goodsFloors = null)
    {
        _food = -foodKept;
        _animalFeed = -animalFoodKept;
        _kits = -kitsKept;
        _robotKits = -robotKitsKept;
        foreach (var (record, units) in machineNeeds) _machines[record] = -units;
        if (goodsFloors is not null)
        {
            foreach (var (kind, floor) in goodsFloors)
                if (floor > 0) _goodsSpare[kind] = -floor;
        }

        foreach (var box in stock)
        {
            foreach (var item in box.Items)
            {
                if (item.IsFood) _food += item.Quantity;
                if (IsAnimalEdibleFood(item)) _animalFeed += item.Quantity;
                if (IsFirstAidKit(item)) _kits += item.Quantity;
                if (IsRobotKit(item)) _robotKits += item.Quantity;
                if (_machines.ContainsKey(item.Record)) _machines[item.Record] += item.Quantity;
                if (_goodsSpare.Count > 0)
                {
                    var kind = FiefdomSystem.KindOf(item);
                    if (_goodsSpare.ContainsKey(kind)) _goodsSpare[kind] += item.Quantity;
                }
            }
        }
    }

    public int SpareFood => _food;
    public int SpareKits => _kits;
    public int SpareRobotKits => _robotKits;
    public int SpareGoods(Goods kind) => _goodsSpare.TryGetValue(kind, out int sp) ? sp : int.MaxValue;

    /// <summary>
    /// Animal-edible food units (cooked plus raw meat) above the combined human and animal feed reserve.
    /// </summary>
    public int SpareAnimalFeed => _animalFeed;

    /// <summary>
    /// How many units of <paramref name="item"/> may leave town stock: all of it, less whatever its reserves hold back (0 when none may).
    /// </summary>
    public int Spare(ItemInstance item)
    {
        int units = item.Quantity;
        if (item.IsFood) units = Math.Min(units, _food);
        if (IsAnimalEdibleFood(item)) units = Math.Min(units, _animalFeed);
        if (IsFirstAidKit(item)) units = Math.Min(units, _kits);
        if (IsRobotKit(item)) units = Math.Min(units, _robotKits);
        if (_machines.TryGetValue(item.Record, out int machines)) units = Math.Min(units, machines);
        if (_goodsSpare.Count > 0 && _goodsSpare.TryGetValue(FiefdomSystem.KindOf(item), out int gSpare)) units = Math.Min(units, gSpare);

        return Math.Max(0, units);
    }

    /// <summary>
    /// Records that <paramref name="units"/> of <paramref name="item"/> left town stock.
    /// </summary>
    public void Took(ItemInstance item, int units)
    {
        if (item.IsFood) _food -= units;
        if (IsAnimalEdibleFood(item)) _animalFeed -= units;
        if (IsFirstAidKit(item)) _kits -= units;
        if (IsRobotKit(item)) _robotKits -= units;
        if (_machines.ContainsKey(item.Record)) _machines[item.Record] -= units;
        if (_goodsSpare.Count > 0)
        {
            var kind = FiefdomSystem.KindOf(item);
            if (_goodsSpare.ContainsKey(kind)) _goodsSpare[kind] -= units;
        }
    }

    /// <summary>
    /// Whether an item counts as edible feed for town animals (cooked food or raw meat with enough charges left, never foul dead-body meat or containers).
    /// </summary>
    public static bool IsAnimalEdibleFood(ItemInstance item) =>
        !item.Death && item.Contents is null && item.Charges >= 5f
        && (item.IsFood || item.ItemFunction == FeedSystem.RawFoodFunction);

    /// <summary>
    /// Whether an item is a first aid kit (the game's item function 1).
    /// </summary>
    public static bool IsFirstAidKit(ItemInstance item) => item.ItemFunction == ItemInfo.FirstAidKitFunction;

    /// <summary>
    /// Whether an item is a robot repair kit (the game's item function 12).
    /// </summary>
    public static bool IsRobotKit(ItemInstance item) => item.ItemFunction == ItemInfo.RobotKitFunction;
}
