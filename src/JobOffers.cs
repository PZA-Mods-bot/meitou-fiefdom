using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// A job another code mod offers on its buildings for people or animals to take (the game's job offers, <c>ModContext.AddJobOffer</c>): its job
/// type, the building records it is offered on, the caption the building's menu shows, and who may take it.
/// </summary>
public sealed record OfferedJob(int Type, IReadOnlySet<string> Buildings, string Caption, bool ForPeople = true, bool ForAnimals = false);

/// <summary>
/// The jobs code mods offer to people and animals, read once per world from <see cref="PlayerSystem.Extensions"/>.
/// Multiple registrations sharing the same <c>TaskType</c> (for example, when an expansion mod extends another mod's building list) are merged cleanly.
/// </summary>
static class JobOffers
{
    static PlayerSystem? s_player;
    static IReadOnlyList<OfferedJob>? s_offers;
    static IReadOnlyList<OfferedJob>? s_animalOffers;
    static Dictionary<int, OfferedJob> s_byType = [];
    static HashSet<string> s_buildings = new(StringComparer.Ordinal);

    static void EnsureLoaded()
    {
        if (s_offers is not null) return;

        var all = Read();
        var people = all.Where(o => o.ForPeople).ToList();
        var animals = all.Where(o => o.ForAnimals).ToList();
        s_byType = new Dictionary<int, OfferedJob>(all.Count);
        foreach (var offer in all) s_byType[offer.Type] = offer;
        s_buildings = new HashSet<string>(people.SelectMany(o => o.Buildings), StringComparer.Ordinal);
        s_offers = people;
        s_animalOffers = animals;
        foreach (var offer in people) FiefdomSystem.Context?.Log($"other mods' work: \"{offer.Caption}\" (job {offer.Type}) on {offer.Buildings.Count} building kind(s)");
        foreach (var offer in animals) FiefdomSystem.Context?.Log($"other mods' animal work: \"{offer.Caption}\" (job {offer.Type}) on {offer.Buildings.Count} building kind(s)");
    }

    /// <summary>
    /// The offers for people, in the order the mods registered them.
    /// </summary>
    public static IReadOnlyList<OfferedJob> All()
    {
        EnsureLoaded();
        return s_offers!;
    }

    /// <summary>
    /// The offers for animals, in the order the mods registered them.
    /// </summary>
    public static IReadOnlyList<OfferedJob> AllAnimals()
    {
        EnsureLoaded();
        return s_animalOffers!;
    }

    /// <summary>
    /// Points the reader at a new world's player system; the offers are read again on the next call.
    /// </summary>
    public static void Bind(PlayerSystem? player)
    {
        s_player = player;
        s_offers = null;
        s_animalOffers = null;
    }

    /// <summary>
    /// The offer of job type <paramref name="type"/>, if any mod offers it.
    /// </summary>
    public static OfferedJob? Of(int type)
    {
        EnsureLoaded();
        return s_byType.GetValueOrDefault(type);
    }

    /// <summary>
    /// Whether some people offer names building record <paramref name="record"/>.
    /// </summary>
    public static bool OnAny(string record)
    {
        EnsureLoaded();
        return s_buildings.Contains(record);
    }

    static List<OfferedJob> Read()
    {
        var offers = new List<OfferedJob>();
        if (s_player?.Extensions?.JobOffers is not { } list) return offers;

        var indexByType = new Dictionary<int, int>();
        foreach (var offer in list)
        {
            bool forPeople = (offer.Takers & ModJobTakers.People) != 0;
            bool forAnimals = (offer.Takers & ModJobTakers.Animals) != 0;
            if (!forPeople && !forAnimals) continue;

            int type = (int)offer.Type;
            string caption = offer.Caption ?? "";
            if (indexByType.TryGetValue(type, out int idx))
            {
                var prev = offers[idx];
                var union = new HashSet<string>(prev.Buildings, StringComparer.Ordinal);
                if (offer.Buildings is not null) union.UnionWith(offer.Buildings);
                string mergedCaption = prev.Caption.Length > 0 ? prev.Caption : caption;
                offers[idx] = new OfferedJob(type, union, mergedCaption, prev.ForPeople || forPeople, prev.ForAnimals || forAnimals);
                continue;
            }

            var buildings = offer.Buildings is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(offer.Buildings, StringComparer.Ordinal);
            indexByType[type] = offers.Count;
            offers.Add(new OfferedJob(type, buildings, caption, forPeople, forAnimals));
        }
        return offers;
    }
}
