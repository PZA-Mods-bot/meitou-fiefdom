using Meitou.Simulation.Items;

namespace Fiefdom;

/// <summary>
/// Moving goods between inventories. The game's add puts in as many units of a stack as fit and leaves the rest in the item; goods that do not
/// stack in a character's pack (flour, wheat, water, bread) fit far fewer than a storage box holds, so every move goes through here and restores
/// anything that did not fit without ever losing items.
/// </summary>
static class ItemMoves
{
    /// <summary>
    /// Moves up to <paramref name="units"/> of <paramref name="item"/>, an item of <paramref name="from"/>, into <paramref name="to"/> (into its
    /// <paramref name="section"/> when given, else where its own add puts it). As many as fit move; the rest stays in <paramref name="from"/>.
    /// Returns how many moved.
    /// </summary>
    public static int Move(Inventory from, ItemInstance item, int units, Inventory to, string? section)
    {
        units = Math.Min(units, item.Quantity);
        if (units <= 0) return 0;

        string origSection = item.Section;
        int origX = item.X;
        int origY = item.Y;
        bool origRotated = item.Rotated;
        var origInv = OwnerOf(from, item);
        int origIndex = origInv.Items.IndexOf(item);

        var part = units == item.Quantity ? item : item.WithQuantity(units);
        if (part == item) origInv.Remove(item);
        else item.Quantity -= units;

        bool all = section is null ? to.Add(part) : to.AddTo(section, part);
        if (all) return units;

        // The add left the units that did not fit in the part: restore them to their original stack or exact original container slot.
        int left = part.Quantity;
        if (part != item)
        {
            item.Quantity += left;
        }
        else if (!origInv.AddTo(origSection, item))
        {
            item.Section = origSection;
            item.X = origX;
            item.Y = origY;
            item.Rotated = origRotated;
            if (!origInv.Items.Contains(item))
            {
                int insertAt = origIndex >= 0 && origIndex <= origInv.Items.Count ? origIndex : origInv.Items.Count;
                origInv.Items.Insert(insertAt, item);
            }
            FiefdomSystem.Log($"item move rollback: restored {item.Quantity} {item.Name} directly to {origSection} at ({origX},{origY})");
        }

        return units - left;
    }

    static Inventory OwnerOf(Inventory root, ItemInstance target)
    {
        if (root.Items.Contains(target)) return root;
        foreach (var i in root.Items)
            if (i.Contents is { } bag && FindContaining(bag, target) is { } found) return found;
        return root;
    }

    static Inventory? FindContaining(Inventory inv, ItemInstance target)
    {
        if (inv.Items.Contains(target)) return inv;
        foreach (var i in inv.Items)
            if (i.Contents is { } bag && FindContaining(bag, target) is { } found) return found;
        return null;
    }
}
