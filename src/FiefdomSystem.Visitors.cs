using Meitou.Data.Gameplay.Ai;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Fiefdom's task row for seating visitors on open chairs, stools and benches in public buildings (from <see cref="SimulationExtensions.FirstModCode"/> up).
    /// </summary>
    public const int VisitorSitRow = 7314;

    /// <summary>
    /// Fiefdom's visitors' package (in Fiefdom.mod): shopping at the town's counters, sitting about in its public buildings and wandering the
    /// town, all day.
    /// </summary>
    public const string VisitorPackage = "3-Fiefdom.mod";

    /// <summary>
    /// How long, in game hours, visitors stay once in town.
    /// </summary>
    const double VisitHours = 8;

    /// <summary>
    /// The hours visitors take inn beds: from nightfall (<see cref="InnFrom"/>) to before dawn (<see cref="InnUntil"/>); a stay ends at 8 in the
    /// morning.
    /// </summary>
    const double InnFrom = 18, InnUntil = 5;

    /// <summary>
    /// Floor on hours between visitor groups when multiple active merchants increase town draw.
    /// </summary>
    const double MinVisitorHours = 3;

    /// <summary>
    /// Active staffed merchant shops in <paramref name="town"/> whose counter is complete and open to visitors (in a public building or outdoors)
    /// and whose squad has an open faction shop.
    /// </summary>
    IEnumerable<(BuildSite Site, Squad Squad, Inventory Stock)> ActiveMerchantShops(World world, PlayerTown town)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var holder in _holders.Values)
        {
            if (holder.Offer != 0 || !seen.Add(holder.Site)) continue;
            if (world.Buildings.Find(holder.Site) is not { Complete: true } site || site.Owner != town.Owner) continue;
            if (!SellsToVisitors(world, town, site)) continue;
            if (ShopSquadOf(world, holder.Site) is not { Shop: { } shop } squad || LivingIn(world, squad) == 0) continue;
            yield return (site, squad, shop.Stock);
        }
    }

    /// <summary>
    /// Where visitors go in a town: its public building with the most stocked shop goods (from active merchant shops or unstaffed player counters),
    /// or an outdoor stall/counter, else none (they stay at the town's middle).
    /// </summary>
    BuildSite? ShopBuilding(World world, PlayerTown town)
    {
        var scores = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (site, _, stock) in ActiveMerchantShops(world, town))
        {
            if (stock.Items.Count == 0) continue;
            string key = site.Parent ?? site.Id;
            scores[key] = scores.GetValueOrDefault(key) + stock.Items.Count;
        }
        foreach (var (site, stock) in PublicCounters(world, town))
        {
            if (stock.Items.Count == 0) continue;
            string key = site.Parent ?? site.Id;
            scores[key] = scores.GetValueOrDefault(key) + stock.Items.Count;
        }
        return scores.OrderByDescending(static p => p.Value).ThenBy(static p => p.Key, StringComparer.Ordinal)
            .Select(p => world.Buildings.Find(p.Key)).FirstOrDefault();
    }

    /// <summary>
    /// The town's unstaffed player shop counters that sell to visitors, with their goods: complete, and inside a complete public building of the
    /// town or standing outdoors in it (where the placement rule lets furniture stand; such a counter is open while the town is).
    /// </summary>
    IEnumerable<(BuildSite Site, Inventory Stock)> PublicCounters(World world, PlayerTown town)
    {
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (m.Data.Function != ShopCounterFunction || m.Storage is not { } stock) continue;
            if (!SellsToVisitors(world, town, site)) continue;
            yield return (site, stock);
        }
    }

    /// <summary>
    /// Whether a counter of the town sells to its visitors: its building is complete, public and in the town, or it stands outdoors in the town.
    /// </summary>
    bool SellsToVisitors(World world, PlayerTown town, BuildSite counter) => counter.Parent is not null
        ? FindParentSiteOrShell(world, counter) is { Complete: true, Public: true } building && TownOf(world, building) == town.Number
        : !IsCityProperty(town) && TownOf(world, counter) == town.Number;

    /// <summary>
    /// Effective visitor draw of <paramref name="town"/>: weighted sum of stocked merchant shops (Specialty 1.25, Mixed 1.0, Overstretched 0.5),
    /// plus the town's open inn contribution (which scales with the town's nightly bed price vs its fair ceiling).
    /// </summary>
    double VisitorDrawOf(World world, PlayerTown town, out int stockedShops)
    {
        double draw = 0;
        stockedShops = 0;
        foreach (var (site, _, stock) in ActiveMerchantShops(world, town))
        {
            if (stock.Items.Count == 0) continue;
            stockedShops++;
            draw += ShopTierOf(SellsAt(site.Id)).DrawWeight;
        }
        bool hasInn = HasOpenInn(world, town);
        string? townKey = KeyOf(town);
        if (hasInn && townKey is not null)
            draw = Math.Max(0.0, draw + InnVisitorDrawDelta(world, town, TownOf(townKey)));
        if ((stockedShops > 0 || hasInn) && townKey is not null)
            draw += SettlementTierVisitorBonus(SettlementTierOfCounts(townKey, stockedShops, hasInn));
        return draw;
    }

    /// <summary>
    /// Expected hours between visitor groups and maximum concurrent visiting groups for <paramref name="town"/>.
    /// </summary>
    (double EveryHours, int MaxConcurrent, int StockedShops) VisitorCadenceOf(World world, PlayerTown town)
    {
        double baseEvery = FiefdomSettings.Current.VisitorHours;
        double draw = VisitorDrawOf(world, town, out int stocked);
        double every = draw > 0 ? Math.Max(MinVisitorHours, baseEvery / (1.0 + 0.35 * draw)) : baseEvery;
        int maxConcurrent = Math.Clamp(1 + (int)Math.Floor(draw / 2.0), 1, 4);
        return (every, maxConcurrent, stocked);
    }

    /// <summary>
    /// Plain summary of how often visitors arrive and how many groups can visit at once, for the Town tab.
    /// </summary>
    string VisitorDrawSummary(World world, PlayerTown town)
    {
        var (every, maxConcurrent, stocked) = VisitorCadenceOf(world, town);
        bool inn = HasOpenInn(world, town);
        bool playerCounter = PublicCounters(world, town).Any(c => c.Stock.Items.Count > 0);
        if (stocked == 0 && !inn && !playerCounter)
            return "none yet (open a stocked public shop or inn to draw travelers).";
        string hours = every.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        string groupsText = maxConcurrent == 1 ? "1 group at a time" : FiefdomText.Sub($"up to {maxConcurrent} groups at once");
        var parts = new List<string>(2);
        if (stocked > 0) parts.Add(stocked == 1 ? "1 stocked shop" : FiefdomText.Sub($"{stocked} stocked shops"));
        else if (playerCounter) parts.Add("player counter");
        if (inn) parts.Add(KeyOf(town) is { } key ? InnDrawTag(world, town, TownOf(key)) : "open inn");
        // A Sub text, so each player's window shows it in their own language (the view is sent to multiplayer clients as it is).
        return parts.Count == 2
            ? FiefdomText.Sub($"about every {hours} hours, {groupsText} ({parts[0]}, {parts[1]}). Specialty shops add more draw.")
            : FiefdomText.Sub($"about every {hours} hours, {groupsText} ({parts[0]}). Specialty shops add more draw.");
    }

    /// <summary>
    /// Visitors buy across all stocked shops in town (spreading purchases across specialty shops, mixed shops, and player counters rather than
    /// buying only the first food item). When a wandering group arrives with a tiny purse, their shopping purse is topped up proportionally to the
    /// town's commercial draw so visitors can afford armor, weapons, narcotics, medicine, and bar food in a thriving town.
    /// </summary>
    void VisitorsBuy(World world, PlayerTown town, TownState state, SettlerGroup group, Squad squad)
    {
        var merchantShops = ActiveMerchantShops(world, town).Where(s => s.Stock.Items.Count > 0).ToList();
        var counters = PublicCounters(world, town).Where(c => c.Stock.Items.Count > 0).ToList();
        var table = world.Characters;
        double draw = VisitorDrawOf(world, town, out _);

        // Ensure wandering groups arriving to shop in a commercial town have enough travel coin to browse more than a single cheap snack.
        int aliveMembers = 0;
        foreach (var m in squad.Members)
            if (table.TryResolveNext(m, out int s) && table.Next[s].Alive && table.Cold(s) is { Medical.Incapacitated: false }) aliveMembers++;
        if (aliveMembers > 0 && (merchantShops.Count > 0 || counters.Count > 0))
        {
            long purseFloor = (long)(aliveMembers * (500 + 350 * Math.Min(draw, 8.0)));
            if (squad.Money < purseFloor) squad.Money = purseFloor;
        }

        // Build one shopping stop per stocked counter so each visitor browses multiple distinct shops.
        var stops = new List<(string SiteId, Inventory Stock, Squad? Merchant, double Weight)>();
        foreach (var (site, merchant, stock) in merchantShops)
            stops.Add((site.Id, stock, merchant, ShopTierOf(SellsAt(site.Id)).DrawWeight));
        foreach (var (site, stock) in counters)
            stops.Add((site.Id, stock, null, 1.0));
        if (stops.Count == 0)
        {
            string emptyName = _data.Db.Find(group.Template)?.Name ?? "travellers";
            state.Tell(world.GameHours, $"visitors ({emptyName}) found nothing they could buy");
            return;
        }

        int bought = 0;
        long spent = 0;
        long playerCutTotal = 0;
        bool touchedCounters = false;
        int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);
        int memberIdx = 0;

        foreach (var m in squad.Members)
        {
            memberIdx++;
            if (!table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { Medical.Incapacitated: false, Inventory: { } inv }) continue;

            // Each visitor browses up to 1-3 distinct shops (deterministic per visitor).
            ulong countRoll = Rng.Hash(world.Seed, ((ulong)(uint)group.Serial << 16) | (uint)memberIdx, RollPurpose, 0x510B);
            int wantItems = Math.Min(stops.Count, 1 + (int)(countRoll % 3));

            // Order shops deterministically for this visitor, preferring specialty shops (higher weight) slightly.
            var order = stops
                .Select((st, idx) =>
                {
                    ulong r = Rng.Hash(world.Seed, (((ulong)(uint)group.Serial * 31 + (ulong)memberIdx) << 32) ^ Rng.StableHash(st.SiteId), RollPurpose, 0x510C);
                    double score = Rng.Float(r) * st.Weight;
                    return (Stop: st, Score: score, Idx: idx);
                })
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Idx)
                .ToList();

            int boughtByMember = 0;
            foreach (var entry in order)
            {
                if (boughtByMember >= wantItems) break;
                var st = entry.Stop;
                if (st.Stock.Items.Count == 0) continue;

                // Attempt 0 is the visitor's normal purchase at this counter; when another mod's decision on that sale says so, the visitor
                // buys that many extra items at this same counter (never pushing them to extra stops elsewhere).
                int extraItems = 0;
                for (int pass = 0; pass <= extraItems; pass++)
                {
                    if (st.Stock.Items.Count == 0) break;

                    // Collect affordable items in this shop that fit in the visitor's pack and pick one deterministically.
                    var candidates = new List<ItemInstance>();
                    foreach (var it in st.Stock.Items)
                    {
                        if (PriceOf(it) > squad.Money) continue;
                        var sample = it.Quantity == 1 ? it : it.WithQuantity(1);
                        if (inv.HasRoomIn(Carried, sample)) candidates.Add(it);
                    }
                    if (candidates.Count == 0) break;

                    ulong itemRoll = Rng.Hash(world.Seed, (((ulong)(uint)group.Serial * 97 + (ulong)memberIdx) << 32) ^ Rng.StableHash(st.SiteId), RollPurpose, (ulong)(boughtByMember * 2 + pass) + 0x510D);
                    var item = candidates[(int)(itemRoll % (ulong)candidates.Count)];
                    long price = PriceOf(item);
                    var one = item.Quantity == 1 ? item : item.WithQuantity(1);
                    if (one == item) st.Stock.Remove(item);
                    else item.Quantity -= 1;
                    inv.AddTo(Carried, one);
                    squad.Money -= price;

                    if (st.Merchant is { } merchantSquad)
                    {
                        long cut = price * cutPercent / 100;
                        ulong? merchantLid = MerchantOf(world, st.SiteId);
                        if (merchantLid is { } dlid && FiefdomApi.DecisionHooks.Length > 0)
                        {
                            var (decidedCut, extra) = DecideSaleSplit(world, state.Key, dlid, price, cut);
                            cut = decidedCut;
                            if (pass == 0) extraItems = Math.Min(extra, 5);
                        }
                        // While town crime is on, a merchant a crime hook gives a chance of skimming may take half the player's cut, at most
                        // once per crime cooldown and never while a skimming case against them is open; the merchant receives (price - cut),
                        // which then holds the skimmed half.
                        if (CrimeActive && merchantLid is { } mlid && cut >= 2 && CanLogCrime(mlid, CrimeKind.Skimming, world.GameHours)
                            && world.LastingIds.Find(new LastingId(mlid)) is var mcid && !mcid.IsNone
                            && world.Characters.TryResolveNext(mcid, out int ms) && world.Characters.Cold(ms) is { } mc)
                        {
                            int risk = FiefdomApi.HasBehaviorProviders ? ExternalBehaviorOf(world, mlid, state.Key).CrimeRiskPercent : 100;
                            int chance = ScaledCrimeChance(AskCrimeChance(world, mlid, state.Key, CrimeKind.Skimming), risk);
                            ulong skimRoll = Rng.Hash(world.Seed, mlid, RollPurpose, (ulong)world.Tick + 0x5C1BUL);
                            if (chance > 0 && Rng.Int(skimRoll, 1000) < chance)
                            {
                                long skim = cut / 2;
                                cut -= skim;
                                _lastCrimeAt[mlid] = world.GameHours;
                                ReportOrHideCrime(world, town, state, mlid, mc.Name, world.Characters.Next[ms].Position, CrimeKind.Skimming, skim);
                            }
                        }
                        AddTownMoney(world, town, cut);
                        merchantSquad.Money += price - cut;
                        playerCutTotal += cut;
                        RecordPlayerCut(state.Key, cut);
                        if (FiefdomApi.HasTownEventListeners)
                            EmitTownEvent(world, FiefdomTownEventKind.SaleMade, state.Key, town.Name, actorLastingId: merchantLid ?? 0,
                                targetLastingId: BuyerLid(table, slot), detail: one.Name, amount: price);
                        Log($"group {group.Serial}: {table.Cold(slot)!.Name} bought {one.Name} from merchant squad {merchantSquad.Id} for {price} (player cut {cut}, merchant purse {merchantSquad.Money})");
                    }
                    else
                    {
                        AddTownMoney(world, town, price);
                        RecordDirectTaking(state.Key, price);
                        if (FiefdomApi.HasTownEventListeners)
                            EmitTownEvent(world, FiefdomTownEventKind.SaleMade, state.Key, town.Name, targetLastingId: BuyerLid(table, slot), detail: one.Name,
                                amount: price);
                        touchedCounters = true;
                        Log($"group {group.Serial}: {table.Cold(slot)!.Name} bought {one.Name} from player counter for {price}");
                    }

                    bought++;
                    if (pass == 0) boughtByMember++;
                    spent += price;
                }
            }
        }
        if (touchedCounters) world.Machines.Touch();
        string name = _data.Db.Find(group.Template)?.Name ?? "travellers";
        if (bought == 0) state.Tell(world.GameHours, $"visitors ({name}) found nothing they could buy");
        else if (playerCutTotal > 0)
            state.Tell(world.GameHours, bought == 1, $"visitors ({name}) bought 1 item for {spent} cats (your cut: {playerCutTotal} cats)",
                $"visitors ({name}) bought {bought} items for {spent} cats (your cut: {playerCutTotal} cats)");
        else state.Tell(world.GameHours, bought == 1, $"visitors ({name}) bought 1 item for {spent} cats", $"visitors ({name}) bought {bought} items for {spent} cats");
        Log($"group {group.Serial}: bought {bought} for {spent}; purse now {squad.Money}, faction has {TownMoney(world, state.Key)}");
    }

    /// <summary>
    /// The one way Fiefdom values one of <paramref name="item"/> (what a visitor pays, what a merchant pays for surplus, what stock is worth):
    /// gear (armour, weapons, crossbows, robotic limbs) at the value the game's tooltip shows for its grade and maker; anything else at its
    /// record's value. At least 1. Never read the record's <c>value</c> directly for an item.
    /// </summary>
    long PriceOf(ItemInstance item) => Math.Max(1, item.Type is Meitou.Data.Fcs.FcsRecordType.Armour or Meitou.Data.Fcs.FcsRecordType.Weapon or Meitou.Data.Fcs.FcsRecordType.Crossbow
        or Meitou.Data.Fcs.FcsRecordType.LimbReplacement
        ? (_valueMarket ??= new Meitou.Simulation.Trading.Market(_data, 0)).BaseValue(item)
        : _data.Db.Find(item.Record)?.GetInt("value") ?? 1);

    /// <summary>
    /// A market used only for item values, which do not depend on the world's seed.
    /// </summary>
    Meitou.Simulation.Trading.Market? _valueMarket;

    /// <summary>
    /// Brings visitors to a town open to the public when they are due: up to <c>MaxConcurrent</c> groups at once (scaling with stocked merchant
    /// draw and inns), every so often (shortened by active stocked merchants and inns).
    /// </summary>
    void Visits(World world, PlayerTown town, TownState state)
    {
        double baseEvery = FiefdomSettings.Current.VisitorHours;
        if (!town.Public || baseEvery <= 0) return;

        var (every, maxConcurrent, _) = VisitorCadenceOf(world, town);
        int activeVisits = _groups.Values.Count(g => g.Town == state.Key && g.Visiting && !g.Trading);
        if (activeVisits >= maxConcurrent) return;

        double now = world.GameHours;
        if (double.IsNaN(state.NextVisit))
        {
            ulong roll = Rng.Hash(world.Seed, (ulong)_serial + 1, RollPurpose, 0x7151);
            state.NextVisit = now + every * (0.5 + Rng.Float(roll));
            _dirty = true;
            return;
        }
        if (now < state.NextVisit) return;
        if (Bring(world, town, state, 99, visiting: true))
        {
            ulong roll = Rng.Hash(world.Seed, (ulong)_serial + 7, RollPurpose, 0x7152);
            state.NextVisit = now + every * (0.65 + 0.7 * Rng.Float(roll));
        }
        else
        {
            state.NextVisit = now + every;
        }
    }

    /// <summary>
    /// Complete, public buildings in <paramref name="town"/> marked <see cref="BuildingRule.Guests"/> that hold at least one complete bed,
    /// with their free bed fixtures (ordered deterministically by building id then bed id).
    /// </summary>
    List<(BuildSite Building, List<Fixture> FreeBeds)> OpenInns(World world, PlayerTown town)
    {
        var inns = new List<(BuildSite Building, List<Fixture> FreeBeds)>();
        foreach (var (id, rules) in _rules)
        {
            if ((rules & BuildingRule.Guests) == 0) continue;
            if (world.Buildings.Find(id) is not { Complete: true, Destroyed: false, Ruined: false, Public: true } building) continue;
            if (TownOf(world, building) != town.Number) continue;
            var freeBeds = new List<Fixture>();
            foreach (var site in GetWorldIndex(world).ChildrenOf(id))
            {
                if (!IsBedAllowedForVisitor(site.Id)) continue;
                if (world.Fixtures.Find(site.Id + "@bed0") is { Kind: FixtureKind.Bed, Occupant.IsNone: true } bed) freeBeds.Add(bed);
            }
            if (freeBeds.Count > 0)
            {
                freeBeds.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
                inns.Add((building, freeBeds));
            }
        }
        return inns;
    }

    /// <summary>
    /// Whether <paramref name="town"/> has at least one complete, public guest building with a complete bed.
    /// </summary>
    bool HasOpenInn(World world, PlayerTown town)
    {
        if (IsCityProperty(town)) return false;
        foreach (var (id, rules) in _rules)
        {
            if ((rules & BuildingRule.Guests) == 0) continue;
            if (world.Buildings.Find(id) is not { Complete: true, Destroyed: false, Ruined: false, Public: true } building) continue;
            if (TownOf(world, building) != town.Number) continue;
            foreach (var site in GetWorldIndex(world).ChildrenOf(id))
            {
                if (IsBedAllowedForVisitor(site.Id)
                    && world.Fixtures.Find(site.Id + "@bed0") is { Kind: FixtureKind.Bed })
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Checks a visiting group into an open inn for the night: living non-robot members judge the town's nightly bed price against what the
    /// town offers, rent free guest beds at <see cref="InnNightPriceOf(TownState)"/> cats per bed (paid from the group's purse to the player's
    /// money), receive a <see cref="TaskType.UseBed"/> order, and stay until morning.
    /// </summary>
    void VisitorsStayNight(World world, PlayerTown town, TownState state, SettlerGroup group, Squad squad, BuildSite inn, List<Fixture> freeBeds)
    {
        var table = world.Characters;
        var sleepers = new List<CharacterId>();
        foreach (var m in squad.Members)
        {
            if (!table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical.Incapacitated: false } cold || IsRobot(cold)) continue;
            sleepers.Add(m);
        }
        if (sleepers.Count == 0) return;

        int price = InnNightPriceOf(state);
        string name = _data.Db.Find(group.Template)?.Name ?? "travellers";
        if (!VisitorsAcceptInnPrice(world, town, group, squad.Money, sleepers.Count, price))
        {
            state.Tell(world.GameHours, $"visitors ({name}) passed on the {inn.Name} ({price} cats/bed was too steep)");
            Log($"group {group.Serial}: passed on {inn.Name} ({inn.Id}) because {price} cats/bed exceeded their willingness (fair ceiling {FairInnPriceOf(world, town)})");
            return;
        }

        int affordable = price > 0 ? (int)Math.Min(sleepers.Count, squad.Money / price) : sleepers.Count;
        int count = Math.Min(affordable, freeBeds.Count);
        if (count <= 0)
        {
            if (price > 0 && freeBeds.Count > 0)
            {
                state.Tell(world.GameHours, $"visitors ({name}) could not afford the {inn.Name} ({price} cats/bed)");
                Log($"group {group.Serial}: could not afford {inn.Name} ({price} cats/bed, purse {squad.Money})");
            }
            return;
        }

        long paid = (long)count * price;
        if (paid > 0)
        {
            squad.Money -= paid;
            AddTownMoney(world, state.Key, paid);
            RecordDirectTaking(state.Key, paid);
        }
        for (int i = 0; i < count; i++) world.GiveOrder(sleepers[i], TaskType.UseBed, site: freeBeds[i].Id);

        double now = world.GameHours;
        double morning = Math.Floor(now / 24.0) * 24.0 + 8.0;
        if (now >= morning) morning += 24.0;   // checked in in the evening: the next morning; after midnight: this morning
        double baseLeave = double.IsNaN(group.LeaveAt) ? group.ArrivedAt + VisitHours : group.LeaveAt;
        group.LeaveAt = Math.Max(baseLeave, morning);

        string cost = paid > 0 ? $"{paid} cats" : "free";
        state.Tell(now, count == 1, $"visitors ({name}) stayed the night at the {inn.Name} (1 bed, {cost})", $"visitors ({name}) stayed the night at the {inn.Name} ({count} beds, {cost})");
        Log($"group {group.Serial}: {count} visitor(s) rented beds at {inn.Name} ({inn.Id}) for {paid} cats; leaving at {group.LeaveAt:0.0}h");
    }

    /// <summary>
    /// Moves one visiting group on: on its way, walks its leader in once it is in the world; in town, it runs the visitors' package until its
    /// stay is over, shops, optionally rents beds for the night in a public guest building, then gets its own package back and goes on.
    /// </summary>
    void StepVisit(World world, SettlerGroup group)
    {
        double now = world.GameHours;
        var state = TownOf(group.Town);
        if (FindTown(world, group.Town) is not { } town || !town.Public)
        {
            EndVisit(world, group, state, "turned back: the town is not open to the public");
            return;
        }
        if (PlatoonOf(world, group) is not { Dead: false } p)
        {
            _groups.Remove(group.Serial);
            _platoons.Remove(group.Serial);
            state.NextVisit = double.NaN;
            return;
        }

        var squad = p.State == PlatoonState.Loaded ? world.Squads.Find(p.SquadId) : null;
        if (group.Stage == GroupStage.Travelling)
        {
            if (now - group.Since > TravelHours)
            {
                EndVisit(world, group, state, "gave up on the way");
                return;
            }
            if (squad is null || !Arrived(world, town, group, squad)) return;

            group.Stage = GroupStage.Waiting;
            group.ArrivedAt = now;
            group.LeaveAt = now + VisitHours;
            group.Walks = 0;
            _lastDistance.Remove(group.Serial);
            foreach (var id in squad.Members)
                if (world.Characters.TryResolveNext(id, out int slot)) StopWalk(world, slot);
            group.Package = squad.Ai?.Current?.Id ?? "";
            if (_ai is not null && _data.Db.Find(VisitorPackage) is not null)
                _ai.Inputs(world, [new ChangeAi(squad.Id, VisitorPackage) { Tick = world.Tick }]);
            string name = _data.Db.Find(group.Template)?.Name ?? "travellers";
            state.Tell(now, group.Trading, $"a caravan ({name}) came to trade", $"visitors ({name}) came to town");
            EmitTownEvent(world, FiefdomTownEventKind.VisitorGroupArrived, state.Key, town.Name, detail: name);
            Log($"group {group.Serial}: visitors in {town.Name}, package {group.Package} -> {VisitorPackage}, squad {squad.Id} of {squad.Members.Count}, purse {squad.Money}");
            _dirty = true;
            return;
        }
        double leaveAt = double.IsNaN(group.LeaveAt) ? group.ArrivedAt + VisitHours : group.LeaveAt;
        if (now > leaveAt)
        {
            EndVisit(world, group, state, "finished their visit and went on");
            return;
        }
        if (squad is null) return;
        if (group.Trading)
        {
            StepTradingVisit(world, town, state, group, squad);
            return;
        }
        if (!group.Shopped)
        {
            if (ShopBuilding(world, town) is { } shop)
            {
                if (!Arrived(world, town, group, squad, new System.Numerics.Vector2(shop.Position.X, shop.Position.Z), 80)) return;
                foreach (var id in squad.Members)
                    if (world.Characters.TryResolveNext(id, out int slot)) StopWalk(world, slot);
                VisitorsBuy(world, town, state, group, squad);
            }
            group.Shopped = true;
            _dirty = true;
            return;
        }
        if (!group.StayedNight)
        {
            // Visitors take beds for the night only: by day a group whose visit ends before nightfall goes on as usual, and one still in town
            // at nightfall goes to the inn then.
            double hour = now - Math.Floor(now / 24.0) * 24.0;
            bool night = hour >= InnFrom || hour < InnUntil;
            if (!night && leaveAt > Math.Floor(now / 24.0) * 24.0 + InnFrom && HasOpenInn(world, town))
            {
                SeatVisitors(world, town, group, squad);
                return;
            }
            List<(BuildSite Building, List<Fixture> FreeBeds)> inns = night ? OpenInns(world, town) : [];
            if (inns.Count == 0)
            {
                group.StayedNight = true;
                _dirty = true;
                SeatVisitors(world, town, group, squad);
                return;
            }
            StandVisitors(world, squad);
            var chosen = inns[0];
            if (!Arrived(world, town, group, squad, new System.Numerics.Vector2(chosen.Building.Position.X, chosen.Building.Position.Z), 80)) return;
            foreach (var id in squad.Members)
                if (world.Characters.TryResolveNext(id, out int slot)) StopWalk(world, slot);
            VisitorsStayNight(world, town, state, group, squad, chosen.Building, chosen.FreeBeds);
            group.StayedNight = true;
            _dirty = true;
            return;
        }
        SeatVisitors(world, town, group, squad);
    }

    /// <summary>
    /// Complete, standing player-owned furniture in <paramref name="town"/> that stands inside a complete public building (or outdoors in the
    /// public town); <see cref="ProductionSystem.CanSit"/> filters to chairs, stools and thrones and checks doors and occupancy.
    /// </summary>
    List<(BuildSite Site, bool Indoors)> PublicSeats(World world, PlayerTown town)
    {
        var list = new List<(BuildSite Site, bool Indoors)>();
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (!SeatRecords.Contains(site.Record) || _cosmeticPosts.Contains(site.Id)) continue;
            if (site.Parent is not null)
            {
                if (FindParentSiteOrShell(world, site) is not { Complete: true, Destroyed: false, Ruined: false, Public: true }) continue;
                list.Add((site, true));
            }
            else if (site.Public && !IsCityProperty(town))
            {
                list.Add((site, false));
            }
        }
        return list;
    }

    /// <summary>
    /// Seats idle visitors on open chairs, stools or benches in the town's public buildings (preferring indoors over outdoors, then nearest
    /// seat, tie-broken by building id). Skips anyone already seated on <see cref="VisitorSitRow"/>, in bed, on an order, or held by another
    /// system.
    /// </summary>
    void SeatVisitors(World world, PlayerTown town, SettlerGroup group, Squad squad)
    {
        if (_production is null) return;
        var table = world.Characters;
        List<(BuildSite Site, bool Indoors)>? seats = null;

        foreach (var id in squad.Members)
        {
            if (!table.TryResolveNext(id, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold) continue;
            if (cold.Running is { Row: (TaskType)VisitorSitRow } && table.Next[slot].Task == (byte)CharacterTask.Operate) continue;
            if (cold.InCombat || cold.Medical is { Incapacitated: true } || !cold.Carrying.IsNone || cold.OrderQueue.Count > 0
                || cold.Ai is { Behaviour: AiBehaviour.Shop }
                || table.Next[slot].Task == (byte)CharacterTask.Sleep || cold.InSomething == HeldState.Bed || PlayerOrders.Holds(world, slot)) continue;
            if (table.Next[slot].Task != (byte)CharacterTask.Idle && !AiSystem.Holds(in table.Next[slot], cold)) continue;

            seats ??= PublicSeats(world, town);
            if (seats.Count == 0) return;

            var pos = table.Next[slot].Position;
            BuildSite? best = null;
            bool bestIndoors = false;
            float bestD2 = float.MaxValue;
            foreach (var (site, indoors) in seats)
            {
                if (best is not null && bestIndoors && !indoors) continue;
                float d2 = System.Numerics.Vector3.DistanceSquared(pos, site.Position);
                if (best is not null && indoors == bestIndoors)
                {
                    if (d2 > bestD2) continue;
                    if (d2 == bestD2 && StringComparer.Ordinal.Compare(site.Id, best.Id) >= 0) continue;
                }
                if (_production.CanSit(world, slot, site.Id) != SeatAnswer.Seated) continue;
                best = site;
                bestIndoors = indoors;
                bestD2 = d2;
            }
            if (best is null) continue;
            if (_production.SitOn(world, slot, best.Id, (TaskType)VisitorSitRow, TaskSource.Goal) == SeatAnswer.Seated)
                Log($"group {group.Serial}: {cold.Name} took a seat at {best.Name} ({best.Id})");
        }
    }

    /// <summary>
    /// Stands up any visitors currently seated on <see cref="VisitorSitRow"/> so they can walk to an inn or leave town.
    /// </summary>
    static void StandVisitors(World world, Squad squad)
    {
        var table = world.Characters;
        foreach (var id in squad.Members)
        {
            if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { Running.Row: (TaskType)VisitorSitRow }) continue;
            TaskStart.End(world, slot, TaskEnd.Stopped);
        }
    }

    /// <summary>
    /// Ends a visit: wakes any sleeping visitors, stands up any seated visitors, gives the group its own package back (when it was in the world) and gives it back to the population.
    /// </summary>
    void EndVisit(World world, SettlerGroup group, TownState state, string reason)
    {
        if (PlatoonOf(world, group) is { State: PlatoonState.Loaded } p && world.Squads.Find(p.SquadId) is { } squad)
        {
            // Clear every visitor's order queue, wake sleepers, stand seated visitors, and stop any stuck UseBed walk before restoring their AI package.
            var table = world.Characters;
            foreach (var id in squad.Members)
            {
                if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { } cold) continue;
                cold.OrderQueue.Clear();
                if (cold.InSomething == HeldState.Bed) world.Fixtures.GetOutOfBed(world, id);
                TaskStart.End(world, slot, TaskEnd.Stopped);
            }

            if (_ai is not null && group.Package.Length > 0 && _data.Db.Find(group.Package) is not null)
            {
                _ai.Inputs(world, [new ChangeAi(squad.Id, group.Package) { Tick = world.Tick }]);
                Log($"group {group.Serial}: back on its own package {group.Package}, purse {squad.Money}");
            }
        }
        Release(world, group, state, reason);
    }

    /// <summary>
    /// A trader caravan in town: walks to the shops and trades with the merchants once, then waits about there and leaves two hours later.
    /// </summary>
    void StepTradingVisit(World world, PlayerTown town, TownState state, SettlerGroup group, Squad squad)
    {
        if (group.Shopped) return;
        if (ShopBuilding(world, town) is { } shop)
        {
            if (!Arrived(world, town, group, squad, new System.Numerics.Vector2(shop.Position.X, shop.Position.Z), 80)) return;
            foreach (var id in squad.Members)
                if (world.Characters.TryResolveNext(id, out int slot)) StopWalk(world, slot);
        }
        bool leader = LeaderOf(world, squad, out _, out ulong lid);
        Log($"group {group.Serial}: caravan at the shops; leader {(leader ? lid.ToString() : "none up")}, goods {(squad.Shop is { } goods ? goods.Stock.Items.Count.ToString() : "none")}, purse {squad.Money}");
        if (leader) CaravanTrade(world, town, state, squad, lid);
        group.Shopped = true;
        group.StayedNight = true;
        double leaveAt = double.IsNaN(group.LeaveAt) ? group.ArrivedAt + VisitHours : group.LeaveAt;
        group.LeaveAt = Math.Min(leaveAt, world.GameHours + 2);
        _dirty = true;
    }

    /// <summary>
    /// A buyer's lasting id for a sale report, or 0 when they have none.
    /// </summary>
    static ulong BuyerLid(CharacterTable table, int slot) =>
        table.Cold(slot) is { LastingId.IsNone: false } buyer ? buyer.LastingId.Value : 0;
}
