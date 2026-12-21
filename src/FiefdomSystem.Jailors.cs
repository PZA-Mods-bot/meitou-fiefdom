using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Kidnap;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Turns a town's enslaving policy on or off (when on, jailors shackle and enslave non-player prisoners held in the town's cages and put them
/// to work on open town machines by day).
/// </summary>
public sealed record SetEnslavePolicy(int Town, bool On) : SettlerCommand;

/// <summary>
/// Frees an enslaved town worker: breaks their shackles, clears their slave state, releases them from their cage if caged, and removes them from
/// Fiefdom's slave roster.
/// </summary>
public sealed record FreeTownSlave(int Town, CharacterId Character) : SettlerCommand;

/// <summary>
/// For testing: spawns a non-player prisoner into a free player-owned cage in <paramref name="Town"/>.
/// </summary>
public sealed record SpawnTestPrisoner(int Town) : SettlerCommand;

public sealed partial class FiefdomSystem
{
    #region Jailors, enslaving policy, and slave labor

    /// <summary>
    /// Fiefdom's claimed job row for town jailors (caging downed hostiles and escaped slaves, enslaving caged prisoners, releasing slaves to
    /// work by day, and feeding hungry prisoners and slaves). Permanent: never renumber.
    /// </summary>
    public const int JailorRow = 7316;

    /// <summary>
    /// Fiefdom's claimed job row for an enslaved town worker walking back into their cage at night or when off work. Permanent: never renumber.
    /// </summary>
    public const int SlaveCageRow = 7318;

    /// <summary>
    /// The jailors' Work tab line key prefix.
    /// </summary>
    public const string JailorLine = "jailors|";

    /// <summary>
    /// How many ticks (10 game seconds) an enslaved worker may remain outside their cage with zero conscious jailors on duty before making a
    /// break for it.
    /// </summary>
    const long UnwatchedEscapeTicks = 300;

    /// <summary>
    /// Fiefdom's own empty AI package (<c>6-Fiefdom.mod</c>, "Fiefdom town slaves"): replaces raid/assault/retreat packages on enslaved town
    /// workers without adding vanilla <c>Slave get in Cage</c> or <c>Go Home (Run away)</c>, so former campaign raiders neither flee nor dive
    /// back into cages during daytime work. Falls back to <see cref="VanillaSlavePackage"/> if <c>6-Fiefdom.mod</c> is not present.
    /// </summary>
    const string TownSlavePackage = "6-Fiefdom.mod";

    /// <summary>
    /// Kenshi's own "Slave only squad" AI package: restored when a slave escapes or is freed so they can run away/leave normally.
    /// </summary>
    const string VanillaSlavePackage = "5344-gamedata.base";

    /// <summary>
    /// How far past a town's radius an uncaged, uncarried slave may wander before being tagged as an escaped runaway.
    /// </summary>
    const float SlaveFleeMargin = 80f;

    /// <summary>
    /// The jailors, by lasting id, with their town's key (saved in format 18).
    /// </summary>
    readonly SortedDictionary<ulong, string> _jailors = [];

    /// <summary>
    /// One enslaved town worker: their town key, display name, home cage building id, and assigned machine building id (empty when not assigned).
    /// </summary>
    sealed class SlaveRecord
    {
        public string Town = "";
        public string Name = "";
        public string CageId = "";
        public string WorkSite = "";
    }

    /// <summary>
    /// Enslaved non-player workers belonging to Fiefdom towns, by lasting id (saved in format 20).
    /// </summary>
    readonly SortedDictionary<ulong, SlaveRecord> _slaves = [];

    /// <summary>
    /// Tick when an out-of-cage slave was first noticed with no conscious jailor on duty (not saved).
    /// </summary>
    readonly Dictionary<ulong, long> _slaveUnwatchedSince = [];

    /// <summary>
    /// Active jailor errand (not saved: replanned on load).
    /// </summary>
    sealed class JailorRound
    {
        public JailorTask Task;
        public CharacterId Target;
        public string? CageId;
        public string? FoodBox;
        public bool Walking;
        public bool CagingSent;
        public long WalkStarted;
        public long WalkLimit;
        public long LastActiveTick;
    }

    enum JailorTask : byte
    {
        None,
        CageHostile,
        EnslavePrisoner,
        ReleaseSlaveToWork,
        FeedPrisoner,
    }

    readonly Dictionary<ulong, JailorRound> _jailorRounds = [];

    /// <summary>
    /// Counts complete player-owned prisoner cages inside <paramref name="town"/>.
    /// </summary>
    int TownCageCount(World world, int town)
    {
        int count = 0;
        foreach (var site in world.Buildings.All)
        {
            if (!site.Complete || !IsHumanFaction(world, site.Owner) || TownOf(world, site) != town) continue;
            if (world.Fixtures.Find(site.Id) is { Kind: FixtureKind.Cage }) count++;
        }
        return count;
    }

    /// <summary>
    /// How many jailors a town may have: one for every four cages, at least one when the town has any cages (0 with no cages).
    /// </summary>
    int JailorPlaces(World world, int town)
    {
        int cages = TownCageCount(world, town);
        return cages == 0 ? 0 : Math.Max(1, (cages + 3) / 4);
    }

    /// <summary>
    /// Applies a jailor, enslaving-policy, or slave command; false when it is not one.
    /// </summary>
    bool ApplyJailors(World world, SettlerCommand command)
    {
        switch (command)
        {
            case SetEnslavePolicy policy:
                if (world.Buildings.FindTown(policy.Town) is not { } pt || !IsFiefdom(world, pt) || KeyOf(pt) is not { } pkey) return true;
                var st = TownOf(pkey);
                if (st.EnslavePrisoners != policy.On) ForgetStewardSentences(world, pt.Number);
                st.EnslavePrisoners = policy.On;
                st.Tell(world.GameHours, policy.On
                    ? "town policy: slavery allowed; jailors enslave prisoners sentenced to it and put slaves to work by day"
                    : "town policy: no slavery; jailors enslave no one and send no slaves out to work");
                Log($"{pt.Name}: enslave prisoners policy {(policy.On ? "ON" : "OFF")}");
                _dirty = true;
                return true;

            case FreeTownSlave free:
                ApplyFreeSlave(world, free);
                return true;

            case SpawnTestPrisoner spawn:
                ApplySpawnTestPrisoner(world, spawn);
                return true;

            case AddWorker add when add.Line.StartsWith(JailorLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? FirstEligibleIdle(world, key, add.Line) : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || IsGuard(id) || !EligibleForLine(world, key, add.Line, id)) return true;
                int cap = JailorPlaces(world, town.Number);
                if (cap <= 0 || _jailors.Count(j => j.Value == key) >= cap) return true;
                if (RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: false, automatic: false, out string? jailWhy))
                {
                    if (jailWhy is not null) PostFactionMessage(world, town.Owner, jailWhy);
                    return true;
                }
                ClearOtherRoles(world, id);
                _jailors[id] = key;
                TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} is now a town jailor");
                Log($"{town.Name}: {_residents[id].Name} is a jailor");
                _dirty = true;
                return true;

            case RemoveWorker remove when remove.Line.StartsWith(JailorLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } rt || KeyOf(rt) is not { } rkey) return true;
                var last = _jailors.Where(j => j.Value == rkey).Select(j => j.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopJailor(world, last);
                return true;

            case ClearPost clear when ResidentLasting(world, clear.Character, clear.LastingId) is var cid and not 0 && _jailors.ContainsKey(cid):
                StopJailor(world, cid);
                return true;
        }
        return false;
    }

    /// <summary>
    /// Frees an enslaved town worker: releases them from their cage if caged, clears slave work jobs, breaks their shackles, and removes them
    /// from Fiefdom's slave roster.
    /// </summary>
    void ApplyFreeSlave(World world, FreeTownSlave cmd)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(cmd.Character, out int slot) || table.Cold(slot) is not { } cold) return;
        ulong lid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;

        int ownerFaction = world.Buildings.FindTown(cmd.Town)?.Owner ?? world.Player.Faction;
        bool tracked = lid != 0 && _slaves.ContainsKey(lid);
        bool ownedByPlayer = cold.SlaveState != 0 && cold.SlaveOwner == ownerFaction;
        if (!tracked && !ownedByPlayer) return;

        string? townKey = null;
        if (tracked && _slaves.Remove(lid, out var rec))
        {
            townKey = rec.Town;
            _slaveUnwatchedSince.Remove(lid);
        }
        else if (world.Buildings.FindTown(cmd.Town) is { } ft && KeyOf(ft) is { } fk)
        {
            townKey = fk;
        }

        ClearSlaveJobs(world, slot, cold);
        if (cold.IsImprisoned && cold.InWhat is { } cageId
            && world.Buildings.Find(cageId) is { } cageSite && cageSite.Owner == ownerFaction)
            world.Fixtures.Release(world, cmd.Character, ownerFaction, jailer: true);
        if (ownedByPlayer)
            FixtureRegistry.FreeSlave(world, slot, cold);
        RestoreReleasedSlaveAi(world, cold);

        if (townKey is not null)
        {
            TownOf(townKey).Tell(world.GameHours, $"{cold.Name} was freed from slavery");
            Log($"{FindTown(world, townKey)?.Name ?? townKey}: freed slave {cold.Name}");
        }
        _dirty = true;
    }

    /// <summary>
    /// For testing: puts a live non-player humanoid into a free player-owned cage in the town so the full slavery loop can be tested headlessly.
    /// </summary>
    void ApplySpawnTestPrisoner(World world, SpawnTestPrisoner cmd)
    {
        if (world.Buildings.FindTown(cmd.Town) is not { } town || !IsFiefdom(world, town)) return;
        var cage = FreeTownCage(world, town.Number);
        if (cage is null) { Log($"{town.Name}: no free cage to spawn test prisoner"); return; }

        // Prefer a live, healthy, unheld non-player humanoid already in the world (instant and deterministic).
        var table = world.Characters;
        CharacterId cid = CharacterId.None;
        int bestSlot = -1;
        float bestD2 = float.MaxValue;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: false, IsImprisoned: false, InSomething: HeldState.None, Medical: { Dead: false, Incapacitated: false, Blood: > 50 } } c) continue;
            if (!c.CarriedBy.IsNone || !c.Carrying.IsNone) continue;
            if (SquadRegistry.IsAnimal(c) || c.SlaveOwner == town.Owner) continue;
            float d2 = Vector3.DistanceSquared(table.Next[s].Position, cage.Position);
            if (d2 < bestD2) { bestD2 = d2; bestSlot = s; cid = table.IdOf(s); }
        }

        if (cid.IsNone || bestSlot < 0 || table.Cold(bestSlot) is not { } cold)
        {
            Log($"{town.Name}: no live non-player humanoid available to cage for testing");
            return;
        }
        world.LastingIds.GetOrGive(cid);
        if (!world.Fixtures.Imprison(world, cid, cage, prisonTime: 100f))
        {
            Log($"{town.Name}: failed to imprison test prisoner {cold.Name} in cage {cage.Id}");
            return;
        }
        cold.Medical!.Hunger = 2.6f;
        Log($"{town.Name}: placed test prisoner {cold.Name} into cage {cage.Id} (testing)");
        _dirty = true;
    }

    /// <summary>
    /// Takes a resident off the jailors and removes Fiefdom's jailor job.
    /// </summary>
    void StopJailor(World world, ulong id)
    {
        if (!_jailors.Remove(id, out string? key)) return;
        _jailorRounds.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            HandInJobUniform(world, cold, key, JailorTitleKey);
            DropRow(world, slot, cold, JailorRow);
        }
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a jailor");
        _dirty = true;
    }

    /// <summary>
    /// Pays jailors two shifts' wages at a day change, as porters are paid.
    /// </summary>
    void PayJailors(World world)
    {
        if (_slaves.Count > 0)
        {
            var kept = world.LastingIds.KeptIds();
            foreach (ulong sid in _slaves.Keys.ToList())
                if (!kept.Contains(new LastingId(sid))) { _slaves.Remove(sid); _slaveUnwatchedSince.Remove(sid); _dirty = true; }
        }
        var table = world.Characters;
        foreach (var (id, key) in _jailors.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _jailors.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true } squad) continue;

            int wage = WorkerShiftWageOf(key) * 2;
            var pay = PayOf(id);
            if (!TryPayRoleWage(world, id, key, wage, pay, squad, out _, out bool shouldLeave))
            {
                if (shouldLeave)
                {
                    TownOf(key).Tell(world.GameHours, pay.Unpaid == 1, $"{r.Name} left the town: unpaid 1 day running", $"{r.Name} left the town: unpaid {pay.Unpaid} days running");
                    StopJailor(world, id);
                    _pay.Remove(id);
                    Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
                }
                else if (StoppedUnpaid(id, pay.Unpaid))
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} went unpaid and stopped working");
                }
            }
        }
    }

    /// <summary>
    /// Returns the squad id of a conscious, active jailor in <paramref name="townKey"/>, or -1 when none is on duty.
    /// </summary>
    int ActiveJailorSquad(World world, string townKey)
    {
        var table = world.Characters;
        foreach (var (jid, jkey) in _jailors)
        {
            if (jkey != townKey) continue;
            var jc = world.LastingIds.Find(new LastingId(jid));
            if (jc.IsNone || !table.TryResolveNext(jc, out int jslot) || table.Cold(jslot) is not { } jcold) continue;
            if (jcold.Medical is { Dead: true } or { Incapacitated: true } || jcold.IsImprisoned) continue;
            if (PayOf(jid).Unpaid > 0) continue;
            if (jcold.SquadId >= 0) return jcold.SquadId;
        }
        foreach (var (jid, _) in _customJobHolders)
        {
            if (!_residents.TryGetValue(jid, out var jr) || jr.Town != townKey || !HasCustomDuty(jid, CustomDutyKind.Jailor)) continue;
            var jc = world.LastingIds.Find(new LastingId(jid));
            if (jc.IsNone || !table.TryResolveNext(jc, out int jslot) || table.Cold(jslot) is not { } jcold) continue;
            if (jcold.Medical is { Dead: true } or { Incapacitated: true } || jcold.IsImprisoned) continue;
            if (PayOf(jid).Unpaid > 0) continue;
            if (jcold.SquadId >= 0) return jcold.SquadId;
        }
        return -1;
    }

    /// <summary>
    /// Keeps every jailor's job list in step and drives active jailor errands (once a second).
    /// </summary>
    void StepJailors(World world)
    {
        if (world.Tick % 30 != 0) return;
        if (_jailors.Count == 0 && _customJobHolders.Count == 0) return;

        var table = world.Characters;
        foreach (var (id, key) in _jailors.ToList())
        {
            if (!_residents.TryGetValue(id, out var r) || r.Town != key || FindTown(world, key) is not { } town)
            {
                StopJailor(world, id);
                continue;
            }
            StepOneJailor(world, table, town, key, id, r, isCustom: false);
        }
        foreach (var (id, _) in _customJobHolders)
        {
            if (!HasCustomDuty(id, CustomDutyKind.Jailor)) continue;
            if (!_residents.TryGetValue(id, out var r) || FindTown(world, r.Town) is not { } town) continue;
            StepOneJailor(world, table, town, r.Town, id, r, isCustom: true);
        }
    }

    void StepOneJailor(World world, CharacterTable table, PlayerTown town, string key, ulong id, Resident r, bool isCustom)
    {
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) return;

        var pay = PayOf(id);
        bool hungry = TooHungry(cold, pay, r.Name);
        bool on = !hungry && pay.Unpaid == 0 && !IsResidentAwayCaptured(world, id, key) && TownCageCount(world, town.Number) > 0
            && (!isCustom || CustomDutyActive(world, id, CustomDutyKind.Jailor));
        bool hasJob = cold.Jobs.Any(j => j.Type == (TaskType)JailorRow);

        if (on)
        {
            if ((cold.Orders & CharacterOrders.Jobs) == 0)
            {
                cold.Orders |= CharacterOrders.Jobs;
                DecisionSystem.Request(cold);
            }
            if (!hasJob)
            {
                cold.Jobs.Add(new PermaJob((TaskType)JailorRow, ""));
                DecisionSystem.Request(cold);
            }
        }
        else if (!on && hasJob)
        {
            DropRow(world, slot, cold, JailorRow);
            _jailorRounds.Remove(id);
        }

        if (on)
        {
            if (!_jailorRounds.TryGetValue(id, out var round))
            {
                if (!cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned
                    && !_corpseJobs.ContainsKey(id)
                    && PlanJailorRound(world, town, TownOf(key), id) is { } planned)
                {
                    planned.LastActiveTick = world.Tick;
                    _jailorRounds[id] = planned;
                    Log($"{town.Name}: jailor {cold.Name} planned {planned.Task}");
                    if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(cold);
                }
            }
            else
            {
                if (cold.OrderQueue.Front is { Row: TaskType.UseBed }) WakeForDuty(world, c, slot, cold, id);
                bool runningJailor = cold.Running is { Row: (TaskType)JailorRow }
                    || (round.Task == JailorTask.CageHostile && (cold.Carrying == round.Target || round.Walking));
                if (runningJailor && !cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned)
                {
                    round.LastActiveTick = world.Tick;
                    DriveJailorRound(world, town, TownOf(key), id, c, slot, cold, round);
                }
                else if (world.Tick - round.LastActiveTick > PreemptedRoundTicks)
                {
                    FinishJailorRound(world, id, slot);
                }
            }
        }
    }

    /// <summary>
    /// Steps every enslaved town worker (once a second): assigns open town machines by day while jailors are on watch, returns slaves to cages
    /// at night or when off work, and triggers an escape attempt when unwatched outside their cage.
    /// </summary>
    void StepSlaves(World world)
    {
        if (world.Tick % 30 != 0 || _slaves.Count == 0) return;

        var table = world.Characters;
        foreach (var (id, rec) in _slaves.ToList())
        {
            var c = world.LastingIds.Find(new LastingId(id));
            // Off-screen or still spawning back in after a load: keep the record until the platoon loads.
            if (c.IsNone) continue;
            if (!table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (cold.Medical is { Dead: true })
            {
                _slaves.Remove(id);
                _slaveUnwatchedSince.Remove(id);
                _dirty = true;
                continue;
            }

            int slaveTownOwner = TownOwnerIndex(world, rec.Town);
            // Freed, laid low as ex-slave (state >= 3), or taken by another faction: drop from roster.
            if (cold.SlaveState is 0 or >= 3 || cold.SlaveOwner != slaveTownOwner)
            {
                ClearSlaveJobs(world, slot, cold);
                RestoreReleasedSlaveAi(world, cold);
                _slaves.Remove(id);
                _slaveUnwatchedSince.Remove(id);
                _dirty = true;
                continue;
            }

            if (FindTown(world, rec.Town) is not { } town || !IsFiefdom(world, town))
            {
                ClearSlaveJobs(world, slot, cold);
                rec.WorkSite = "";
                continue;
            }

            // Already escaped (SlaveState == 2): no longer obeys Fiefdom work jobs until recaptured and re-enslaved.
            if (cold.SlaveState != 1)
            {
                ClearSlaveJobs(world, slot, cold);
                RestoreReleasedSlaveAi(world, cold);
                rec.WorkSite = "";
                _slaveUnwatchedSince.Remove(id);
                continue;
            }

            // Caged slave: still ensure they are detached from any campaign/assault squad (migrates older saves cleanly), then wait for daytime release.
            if (cold.IsImprisoned)
            {
                EnsureSlaveSquadAndPackage(world, slot, c, cold, town.Name);
                if (cold.InWhat is { Length: > 0 } cageId && rec.CageId != cageId) rec.CageId = cageId;
                ClearSlaveJobs(world, slot, cold);
                rec.WorkSite = "";
                _slaveUnwatchedSince.Remove(id);
                continue;
            }

            EnsureSlaveSquadAndPackage(world, slot, c, cold, town.Name);

            // If an uncaged, uncarried slave somehow gets outside the town perimeter (e.g. fleeing), tag them escaped so guards pursue them.
            if (cold.CarriedBy.IsNone && cold.Medical is { Incapacitated: false })
            {
                var pos = table.Next[slot].Position;
                var centre = Centre(town);
                float fleeR = town.Radius + SlaveFleeMargin;
                if (Vector2.DistanceSquared(new(pos.X, pos.Z), centre) > fleeR * fleeR)
                {
                    string? workSiteId = rec.WorkSite.Length > 0 ? rec.WorkSite
                        : !string.IsNullOrEmpty(cold.OperateSite) ? cold.OperateSite
                        : !string.IsNullOrEmpty(cold.Running?.Site) ? cold.Running.Site
                        : null;
                    bool workingOutThere = workSiteId is not null
                        && world.Buildings.Find(workSiteId) is { } ws
                        && ws.Owner == town.Owner && TownOf(world, ws) == town.Number;
                    if (!workingOutThere)
                    {
                        ClearSlaveJobs(world, slot, cold);
                        rec.WorkSite = "";
                        _slaveUnwatchedSince.Remove(id);
                        FixtureRegistry.TagEscaped(world, cold);
                        RestoreReleasedSlaveAi(world, cold);
                        TownOf(rec.Town).Tell(world.GameHours, $"{cold.Name} tried to flee the town");
                        Log($"{town.Name}: slave {cold.Name} fled past the town edge (tagged escaped)");
                        _dirty = true;
                        continue;
                    }
                }
            }

            // Outside their cage: require a conscious jailor on duty, and keep SlaveMaster pointing at an active jailor squad.
            int jailorSquad = ActiveJailorSquad(world, rec.Town);
            if (jailorSquad < 0)
            {
                if (!_slaveUnwatchedSince.TryGetValue(id, out long since))
                {
                    _slaveUnwatchedSince[id] = world.Tick;
                }
                else if (world.Tick - since >= UnwatchedEscapeTicks && cold.Medical is not { Incapacitated: true } && cold.CarriedBy.IsNone)
                {
                    ClearSlaveJobs(world, slot, cold);
                    rec.WorkSite = "";
                    _slaveUnwatchedSince.Remove(id);
                    FixtureRegistry.TagEscaped(world, cold);
                    RestoreReleasedSlaveAi(world, cold);
                    TownOf(rec.Town).Tell(world.GameHours, $"{cold.Name} saw no jailor on watch and made a break for it");
                    Log($"{town.Name}: slave {cold.Name} escaped (no jailor on duty)");
                    _dirty = true;
                }
                continue;
            }

            _slaveUnwatchedSince.Remove(id);
            if (cold.SlaveMaster != jailorSquad)
                cold.SlaveMaster = jailorSquad;

            var state = TownOf(rec.Town);
            bool daytime = OnShift(Shift.Day, world.GameHours);
            bool able = cold.Medical is { Incapacitated: false } && cold.CarriedBy.IsNone && (IsRobot(cold) || cold.Medical.Hunger >= Hungry);
            bool wantWork = SlaveryAllowed(state) && daytime && able;

            if (wantWork)
            {
                string? buildSite = FindTownConstructionSite(world, town, table.Next[slot].Position, cold);
                string? site = KeepOrPickSlaveMachine(world, town.Number, id, rec.WorkSite);
                if (buildSite is not null || site is not null)
                {
                    string nextSite = site ?? "";
                    if (rec.WorkSite != nextSite)
                    {
                        rec.WorkSite = nextSite;
                        if (nextSite.Length > 0)
                            Log($"{town.Name}: slave {cold.Name} assigned to work {NameOfSite(world, nextSite)}");
                        else
                            Log($"{town.Name}: slave {cold.Name} assigned to help build in town");
                        _dirty = true;
                    }
                    DriveSlaveWorkOrder(world, slot, c, cold, site, buildSite);
                    continue;
                }
            }

            // Off work (nighttime, policy off, hungry, or no open machine): walk back into a town cage.
            if (rec.WorkSite.Length > 0)
            {
                rec.WorkSite = "";
                _dirty = true;
            }
            DriveSlaveReturnToCage(world, town, id, c, slot, cold, rec);
        }
    }

    /// <summary>
    /// Keeps <paramref name="currentSite"/> when it is still a valid, non-full machine post in <paramref name="town"/>; otherwise picks the first
    /// open <see cref="PostKind.Machine"/> post with a free slot.
    /// </summary>
    string? KeepOrPickSlaveMachine(World world, int town, ulong slaveId, string currentSite)
    {
        var posts = PostsOf(world, town);
        if (currentSite.Length > 0)
        {
            foreach (var post in posts)
            {
                if (post.Kind != PostKind.Machine || post.Site.Id != currentSite) continue;
                if (world.Machines.Find(post.Site.Id) is { Output.Full: true }) break;
                if (SlaveFits(world, town, posts, post, slaveId)) return currentSite;
                break;
            }
        }

        string? fallbackFull = null;
        foreach (var post in posts)
        {
            if (post.Kind != PostKind.Machine) continue;
            if (!SlaveFits(world, town, posts, post, slaveId)) continue;
            if (world.Machines.Find(post.Site.Id) is { Output.Full: true })
            {
                fallbackFull ??= post.Site.Id;
                continue;
            }
            return post.Site.Id;
        }
        return fallbackFull;
    }

    /// <summary>
    /// Whether slave <paramref name="slaveId"/> may work <paramref name="post"/>: a place free on it, and its line neither closed nor at the
    /// number of places the player left it (slaves and daytime workers on the line counted together).
    /// </summary>
    bool SlaveFits(World world, int town, IEnumerable<WorkPost> posts, WorkPost post, ulong slaveId)
    {
        if (SlaveAndResidentCountOn(post, slaveId) >= post.Places) return false;
        if (_linePlaces.Count == 0 || world.Buildings.FindTown(town) is not { } t || KeyOf(t) is not { } key) return true;
        string line = LineOf(post);
        if (PlacesLimit(key, line) is not { } n) return true;
        if (n == 0) return false;
        int count = HoldersOnLine(world, key, line, Shift.Day);
        foreach (var (sid, srec) in _slaves)
        {
            if (sid == slaveId || srec.WorkSite.Length == 0) continue;
            foreach (var p in posts)
                if (p.Site.Id == srec.WorkSite && LineOf(p) == line) { count++; break; }
        }
        return count < n;
    }

    /// <summary>
    /// Counts daytime residents and other enslaved workers assigned to <paramref name="post"/>.
    /// </summary>
    int SlaveAndResidentCountOn(WorkPost post, ulong exceptSlave)
    {
        int count = HoldersOn(post, Shift.Day);
        foreach (var (sid, srec) in _slaves)
            if (sid != exceptSlave && srec.WorkSite == post.Site.Id) count++;
        return count;
    }

    /// <summary>
    /// Whether <paramref name="site"/> can actually be worked right now by a town slave without failing with "not enough resources":
    /// repairs on complete damaged buildings, unfinished sites with already-delivered materials waiting to be built (<c>!site.Stalled</c>),
    /// or stalled blueprints whose missing materials are carried by <paramref name="slaveCold"/> or available in the town's Town Stock / machine
    /// outputs (with room in the slave's pack when checked).
    /// </summary>
    bool CanSlaveBuildSite(World world, PlayerTown town, BuildSite site, CharacterCold? slaveCold)
    {
        if (site.Complete) return site.NeedsWork;
        if (!site.Stalled) return true;

        var inv = slaveCold?.Inventory;
        foreach (var mat in site.Materials)
        {
            if (mat.Delivered >= mat.Required || string.IsNullOrEmpty(mat.Item)) continue;
            if (inv is not null && CarriesRecordAnywhere(inv, mat.Item)) return true;

            bool hasRoom = inv is null || (_data.Items.Create(mat.Item, 1) is { } unit && inv.HasRoomFor(unit));
            if (!hasRoom) continue;

            foreach (var m in world.Machines.All)
            {
                if (world.Buildings.Find(m.Site) is not { Complete: true, Destroyed: false } b
                    || b.Owner != town.Owner || TownOf(world, b) != town.Number)
                    continue;
                if (m.Data.IsStorage)
                {
                    if (m.Closed || m.Storage is not { } st || !IsTownStock(b) || IsArmory(b)) continue;
                    foreach (var it in st.Items)
                        if (it.Section == Carried && it.Contents is null && it.Quantity > 0 && it.Record == mat.Item)
                            return true;
                }
                else if (m.Output is { Count: > 0 } output && output.Recipe.Item == mat.Item)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Nearest incomplete or damaged player-owned building in <paramref name="town"/> that a slave can actually build or repair right now
    /// (skipping stalled blueprints with no available materials so slaves never spam "not enough resources"), or null when none.
    /// </summary>
    string? FindTownConstructionSite(World world, PlayerTown town, Vector3 near, CharacterCold? slaveCold = null)
    {
        string? best = null;
        float bestD2 = float.MaxValue;
        foreach (var site in world.Buildings.All)
        {
            if (site.Owner != town.Owner || site.Destroyed || TownOf(world, site) != town.Number) continue;
            if (site.Complete && !site.NeedsWork) continue;
            if (!CanSlaveBuildSite(world, town, site, slaveCold)) continue;
            float d2 = Vector3.DistanceSquared(site.Position, near);
            if (d2 < bestD2) { bestD2 = d2; best = site.Id; }
        }
        return best;
    }

    /// <summary>
    /// Whether <paramref name="town"/> currently has any workable incomplete or damaged player-owned building that slaves can help construct or repair.
    /// </summary>
    bool HasTownConstruction(World world, PlayerTown town) => FindTownConstructionSite(world, town, Vector3.Zero) is not null;

    /// <summary>
    /// Drives an enslaved non-player worker using a Priority-1 order (<see cref="World.GiveOrder"/>) so <c>OrderStep</c> suppresses their original
    /// faction's Priority-4 bandit/patrol AI (which otherwise overrides Priority-5 perma-jobs and makes them run off or fight each other).
    /// Prioritizes town construction (<see cref="TaskType.Build"/>) when available, else operates their assigned machine.
    /// </summary>
    static void DriveSlaveWorkOrder(World world, int slot, CharacterId c, CharacterCold cold, string? machineSite, string? buildSite)
    {
        if (cold.Running is { Row: (TaskType)SlaveCageRow })
            TaskStart.End(world, slot, TaskEnd.Stopped);

        var front = cold.OrderQueue.Front;
        if (buildSite is not null)
        {
            if (front is { Row: TaskType.Build } && front.Site == buildSite) return;
            var check = world.GiveOrder(c, TaskType.Build, site: buildSite);
            if (check.Verdict == OrderVerdict.Run) return;
        }

        if (machineSite is not null)
        {
            if (front is { Row: TaskType.OperateMachinery } && front.Site == machineSite) return;
            world.GiveOrder(c, TaskType.OperateMachinery, site: machineSite);
        }
    }

    /// <summary>
    /// Sends an enslaved worker back into their home cage (or any free player-owned cage in town) via <see cref="SlaveCageRow"/>.
    /// </summary>
    void DriveSlaveReturnToCage(World world, PlayerTown town, ulong id, CharacterId c, int slot, CharacterCold cold, SlaveRecord rec)
    {
        var table = world.Characters;
        Fixture? cage = rec.CageId.Length > 0 ? world.Fixtures.Find(rec.CageId) : null;
        if (cage is null || cage.Kind != FixtureKind.Cage || !FixtureRegistry.IsFree(table, cage)
            || !CageAllowed(world, cage.Id)
            || world.Buildings.Find(cage.Id) is not { Complete: true } csite || csite.Owner != town.Owner || TownOf(world, csite) != town.Number)
        {
            cage = FreeTownCage(world, town.Number);
            if (cage is not null) rec.CageId = cage.Id;
        }

        if (cage is null)
        {
            ClearSlaveJobs(world, slot, cold);
            return;
        }

        if (cold.InCombat || cold.Medical is { Incapacitated: true } || !cold.CarriedBy.IsNone)
            return;

        var pos = table.Next[slot].Position;
        float d = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(cage.Position.X, cage.Position.Z));
        if (d <= 25f)
        {
            ClearSlaveJobs(world, slot, cold);
            TaskStart.Stand(table, slot);
            if (world.Fixtures.Imprison(world, c, cage, prisonTime: 100f))
            {
                Log($"{town.Name}: slave {cold.Name} returned to cage {cage.Id}");
                _dirty = true;
            }
            return;
        }

        // Priority-1 move order beats the slave's original faction AI on the walk back to their cage.
        if (cold.OrderQueue.Front is not { IsMove: true } || table.Next[slot].Task != (byte)CharacterTask.GoTo)
            world.GiveOrder(c, TaskType.MoveCusOrdered, point: cage.Position);
    }

    /// <summary>
    /// Starts a proper <see cref="CharacterTask.GoTo"/> task under the character's existing <paramref name="row"/> job so
    /// <see cref="DecisionSystem"/> keeps the job running while walking.
    /// </summary>
    static void WalkForJob(World world, int slot, CharacterCold cold, TaskType row, Vector3 point)
    {
        int jobIdx = cold.Jobs.FindIndex(j => j.Type == row);
        if (jobIdx < 0) return;
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, row, TaskSource.Job)
        {
            Job = jobIdx,
            Point = point,
            Mode = (byte)SpeedMode.Walk,
        });
    }

    /// <summary>
    /// Removes Fiefdom's slave work and cage-return jobs from <paramref name="cold"/>.
    /// </summary>
    static void ClearSlaveJobs(World world, int slot, CharacterCold cold)
    {
        if (cold.OrderQueue.Count > 0) cold.OrderQueue.Clear();
        if (cold.Running is { Row: (TaskType)SlaveCageRow or TaskType.OperateMachinery or TaskType.JobBuilder or TaskType.Build })
            TaskStart.End(world, slot, TaskEnd.Stopped);
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
            if (cold.Jobs[i].Type is (TaskType)SlaveCageRow or TaskType.OperateMachinery or TaskType.JobBuilder)
                cold.Jobs.RemoveAt(i);
    }

    /// <summary>
    /// Finds a free player-owned cage inside <paramref name="town"/>.
    /// </summary>
    Fixture? FreeTownCage(World world, int town)
    {
        var table = world.Characters;
        foreach (var site in world.Buildings.All)
        {
            if (!site.Complete || !IsHumanFaction(world, site.Owner) || TownOf(world, site) != town) continue;
            if (world.Fixtures.Find(site.Id) is { Kind: FixtureKind.Cage } cage && FixtureRegistry.IsFree(table, cage) && CageAllowed(world, site.Id) && !CageClaimedByGuard(site.Id) && !CageGivenUp(site.Id))
                return cage;
        }
        return null;
    }

    /// <summary>
    /// Finds a downed hostile or downed escaped player-owned slave inside <paramref name="town"/> that can be carried into a cage.
    /// </summary>
    CharacterId FindDownedHostile(World world, PlayerTown town, TownState state)
    {
        var centre = Centre(town);
        float r2 = town.Radius * town.Radius;
        var table = world.Characters;
        int playerFaction = town.Owner;
        CharacterId best = CharacterId.None;
        float bestD2 = float.MaxValue;

        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: false, IsImprisoned: false } cold) continue;
            if (!cold.CarriedBy.IsNone || cold.Race is not { Carriable: true }) continue;
            if (cold.Medical is not { Dead: false, Incapacitated: true }) continue;
            if (SquadRegistry.IsAnimal(cold)) continue;
            if (cold.SlaveState == 1 && cold.SlaveOwner == playerFaction) continue;   // the town's own enslaved workers

            var pos = table.Next[s].Position;
            float d2 = (pos.X - centre.X) * (pos.X - centre.X) + (pos.Z - centre.Y) * (pos.Z - centre.Y);
            if (d2 > r2) continue;

            bool escapedSlave = cold.SlaveState == 2 && cold.SlaveOwner == playerFaction;
            bool hostile = escapedSlave
                || AggroSystem.IsEnemy(_data.Relations, playerFaction, cold.Faction)
                || MarkedOnSight(state, cold);
            if (!hostile || ExecutedWhenDown(state, cold)) continue;

            var cid = table.IdOf(s);
            if (IsClaimedByOtherJailor(cid) || ReachGivenUp(cid, pos)) continue;
            if (d2 < bestD2) { best = cid; bestD2 = d2; }
        }
        return best;
    }

    /// <summary>
    /// Finds a caged non-player prisoner in <paramref name="town"/> sentenced to slavery (by the player or the steward) who is not yet enslaved
    /// under the player's faction (or not yet tracked in <see cref="_slaves"/>).
    /// </summary>
    (CharacterId Prisoner, string CageId)? FindPrisonerToEnslave(World world, int town)
    {
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: false, IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (cold.Medical is { Dead: true } || SquadRegistry.IsAnimal(cold)) continue;
            if (world.Buildings.Find(cageId) is not { Complete: true } site || !IsHumanFaction(world, site.Owner) || TownOf(world, site) != town || !CageAllowed(world, cageId))
                continue;
            bool alreadyTracked = cold.SlaveState == 1 && cold.SlaveOwner == site.Owner
                && !cold.LastingId.IsNone && _slaves.ContainsKey(cold.LastingId.Value);
            if (alreadyTracked || !SentencedToSlavery(cold)) continue;

            var cid = table.IdOf(s);
            if (IsClaimedByOtherJailor(cid)) continue;
            return (cid, cageId);
        }
        return null;
    }

    /// <summary>
    /// Finds a conscious, fed enslaved prisoner in a town cage who can be let out to work an open town machine during daytime.
    /// </summary>
    (CharacterId Slave, string CageId)? FindSlaveToRelease(World world, PlayerTown town, TownState state)
    {
        if (!SlaveryAllowed(state) || !OnShift(Shift.Day, world.GameHours)) return null;
        if (KeepOrPickSlaveMachine(world, town.Number, 0, "") is null && !HasTownConstruction(world, town)) return null;

        var table = world.Characters;
        foreach (var (id, rec) in _slaves)
        {
            if (rec.Town != state.Key) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int s) || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (cold.SlaveState != 1 || cold.SlaveOwner != TownOwnerIndex(world, state.Key)) continue;
            if (!CageAllowed(world, cageId) || world.Buildings.Find(cageId) is not { Complete: true } cageSite
                || cageSite.Owner != town.Owner || TownOf(world, cageSite) != town.Number) continue;
            if (cold.Medical is not { Dead: false, Incapacitated: false } med || (!IsRobot(cold) && med.Hunger < Hungry)) continue;
            if (IsClaimedByOtherJailor(c)) continue;
            return (c, cageId);
        }
        return null;
    }

    /// <summary>
    /// Finds a hungry caged prisoner or hungry enslaved town worker in <paramref name="town"/> who carries no food.
    /// </summary>
    (CharacterId Prisoner, string? CageId)? FindHungryPrisoner(World world, int town, string townKey, ulong jailorId = 0)
    {
        bool asked = jailorId != 0 && FiefdomApi.DecisionHooks.Length > 0;
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (IsRobot(cold) || cold.Medical is not { Dead: false } med || med.Fed > 0) continue;
            float hungerLimit = asked && !cold.LastingId.IsNone ? DecidePrisonerCare(world, townKey, jailorId, cold.LastingId.Value, BringFoodBelow) : BringFoodBelow;
            if (med.Hunger >= hungerLimit) continue;
            if (world.Buildings.Find(cageId) is not { Complete: true } site || !IsHumanFaction(world, site.Owner) || TownOf(world, site) != town || !CageAllowed(world, cageId))
                continue;
            if (cold.Inventory is null || HasFoodAnywhere(cold.Inventory)) continue;

            var cid = table.IdOf(s);
            if (IsClaimedByOtherJailor(cid)) continue;
            return (cid, cageId);
        }

        // Also feed hungry town slaves who are out working.
        foreach (var (id, rec) in _slaves)
        {
            if (rec.Town != townKey) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int s) || table.Cold(s) is not { IsImprisoned: false, SlaveState: 1 } cold) continue;
            if (IsRobot(cold) || cold.Medical is not { Dead: false } med || med.Fed > 0) continue;
            float slaveLimit = asked ? DecidePrisonerCare(world, townKey, jailorId, id, BringFoodBelow) : BringFoodBelow;
            if (med.Hunger >= slaveLimit) continue;
            if (cold.Inventory is null || HasFoodAnywhere(cold.Inventory)) continue;
            if (IsClaimedByOtherJailor(c)) continue;
            return (c, null);
        }
        return null;
    }

    bool IsClaimedByOtherJailor(CharacterId target)
    {
        foreach (var r in _jailorRounds.Values)
            if (r.Target == target) return true;
        return CaptiveClaimed(target);
    }

    /// <summary>
    /// Plans the next jailor errand: (1) cage downed hostiles / escaped slaves, (2) enslave caged prisoners if policy is on, (3) release enslaved
    /// workers to open machines by day, (4) feed hungry prisoners and slaves.
    /// </summary>
    JailorRound? PlanJailorRound(World world, PlayerTown town, TownState state, ulong jailorId = 0)
    {
        if (AutoCagingAllowed(state) && FreeTownCage(world, town.Number) is { } freeCage)
        {
            var hostile = FindDownedHostile(world, town, state);
            if (!hostile.IsNone)
            {
                return new JailorRound { Task = JailorTask.CageHostile, Target = hostile, CageId = freeCage.Id };
            }
        }

        if (SlaveryAllowed(state) && FindPrisonerToEnslave(world, town.Number) is { } toEnslave)
            return new JailorRound { Task = JailorTask.EnslavePrisoner, Target = toEnslave.Prisoner, CageId = toEnslave.CageId };

        if (FindSlaveToRelease(world, town, state) is { } toRelease)
            return new JailorRound { Task = JailorTask.ReleaseSlaveToWork, Target = toRelease.Slave, CageId = toRelease.CageId };

        if (FindHungryPrisoner(world, town.Number, state.Key, jailorId) is { } hungry && FindFoodStockBox(world, town.Number) is { } foodBox)
            return new JailorRound { Task = JailorTask.FeedPrisoner, Target = hungry.Prisoner, CageId = hungry.CageId, FoodBox = foodBox };

        return null;
    }

    string? FindFoodStockBox(World world, int town)
    {
        foreach (var (site, stock) in TownStock(world, town))
            foreach (var item in stock.Items)
                if (item.IsFood) return site.Id;
        return null;
    }

    void DriveJailorRound(World world, PlayerTown town, TownState state, ulong id, CharacterId c, int slot, CharacterCold cold, JailorRound round)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(round.Target, out int ts) || table.Cold(ts) is not { Medical.Dead: false } targetCold)
        {
            FinishJailorRound(world, id, slot);
            return;
        }

        switch (round.Task)
        {
            case JailorTask.CageHostile:
                if (targetCold.IsImprisoned)
                {
                    state.Tell(world.GameHours, $"{cold.Name} locked {targetCold.Name} in a cage");
                    Log($"{town.Name}: jailor {cold.Name} caged {targetCold.Name}");
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (cold.Carrying == round.Target)
                {
                    var cage = round.CageId is not null ? world.Fixtures.Find(round.CageId) : null;
                    if (cage is null || !FixtureRegistry.IsFree(table, cage))
                    {
                        cage = FreeTownCage(world, town.Number);
                        if (cage is null) { FinishJailorRound(world, id, slot); return; }
                        round.CageId = cage.Id;
                        round.CagingSent = false;
                    }
                    if (!round.CagingSent)
                    {
                        world.Defer(new PutInCageOrder([c]) { Tick = world.Tick + 1, Cage = cage.Id });
                        round.CagingSent = true;
                        round.WalkStarted = world.Tick;
                        round.WalkLimit = world.Tick + 1800;
                    }
                    else if (world.Tick > round.WalkLimit)
                    {
                        if (round.CageId is { } failedCage) NoteCageFailure(world.Tick, failedCage, cold.Name);
                        FinishJailorRound(world, id, slot);
                        // Set the captive down: nothing else would take them out of the jailor's arms.
                        if (world.GiveOrder(c, TaskType.PutDownObject, point: table.Next[slot].Position).Verdict != OrderVerdict.Run) _carry?.LetGo(world, slot);
                    }
                    return;
                }

                if (!targetCold.CarriedBy.IsNone || !targetCold.Medical.Incapacitated)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (!round.Walking)
                {
                    world.Defer(new PickUpOrder([c], round.Target) { Tick = world.Tick + 1 });
                    round.Walking = true;
                    round.WalkStarted = world.Tick;
                    round.WalkLimit = world.Tick + 1800;
                }
                else if (world.Tick > round.WalkLimit)
                {
                    NoteReachFailure(world.Tick, round.Target, table.Next[ts].Position, cold.Name, targetCold.Name);
                    FinishJailorRound(world, id, slot);
                }
                break;

            case JailorTask.EnslavePrisoner:
                if (!SlaveryAllowed(state) || !targetCold.IsImprisoned || !SentencedToSlavery(targetCold) || round.CageId is null
                    || !CageAllowed(world, round.CageId)
                    || world.Buildings.Find(round.CageId) is not { Complete: true } cageSite)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }

                var pos = table.Next[slot].Position;
                float d = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(cageSite.Position.X, cageSite.Position.Z));
                if (d <= 28f)
                {
                    string beforeName = targetCold.Name;
                    bool changed = EnslaveCharacter(world, town.Number, ts, round.Target, targetCold, cold.SquadId, state.Key, round.CageId, out int strippedCount);
                    if (changed)
                    {
                        string whoText = !string.Equals(beforeName, targetCold.Name, StringComparison.Ordinal)
                            ? $"{targetCold.Name} ({beforeName})"
                            : targetCold.Name;
                        state.Tell(world.GameHours, $"{cold.Name} enslaved {whoText}");
                        Log($"{town.Name}: jailor {cold.Name} enslaved {whoText} (stripped {strippedCount} item(s), shaved={targetCold.Shaved})");
                    }
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkForJob(world, slot, cold, (TaskType)JailorRow, cageSite.Position);
                    round.Walking = true;
                    if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                }
                if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                break;

            case JailorTask.ReleaseSlaveToWork:
                if (!SlaveryAllowed(state) || !OnShift(Shift.Day, world.GameHours)
                    || !targetCold.IsImprisoned || targetCold.SlaveState != 1 || targetCold.SlaveOwner != town.Owner
                    || round.CageId is null || !CageAllowed(world, round.CageId) || world.Buildings.Find(round.CageId) is not { Complete: true } relCage)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }

                var rpos = table.Next[slot].Position;
                float rd = Vector2.Distance(new Vector2(rpos.X, rpos.Z), new Vector2(relCage.Position.X, relCage.Position.Z));
                if (rd <= 28f)
                {
                    if (world.Fixtures.Release(world, round.Target, town.Owner, jailer: true))
                    {
                        if (cold.SquadId >= 0) targetCold.SlaveMaster = cold.SquadId;
                        if (!targetCold.LastingId.IsNone && _slaves.TryGetValue(targetCold.LastingId.Value, out var srec)
                            && table.TryResolveNext(round.Target, out int relSlot))
                        {
                            string? bSite = FindTownConstructionSite(world, town, table.Next[relSlot].Position, targetCold);
                            string? mSite = KeepOrPickSlaveMachine(world, town.Number, targetCold.LastingId.Value, srec.WorkSite);
                            srec.WorkSite = mSite ?? "";
                            DriveSlaveWorkOrder(world, relSlot, round.Target, targetCold, mSite, bSite);
                        }
                        state.Tell(world.GameHours, $"{cold.Name} let {targetCold.Name} out to work");
                        Log($"{town.Name}: jailor {cold.Name} released slave {targetCold.Name} for daytime work");
                        _dirty = true;
                    }
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkForJob(world, slot, cold, (TaskType)JailorRow, relCage.Position);
                    round.Walking = true;
                    if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                }
                if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                break;

            case JailorTask.FeedPrisoner:
                if (targetCold.Inventory is null)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }
                Vector3 feedTarget;
                if (targetCold.IsImprisoned)
                {
                    if (round.CageId is null || world.Buildings.Find(round.CageId) is not { Complete: true } feedCage)
                    {
                        FinishJailorRound(world, id, slot);
                        return;
                    }
                    feedTarget = feedCage.Position;
                }
                else
                {
                    if (targetCold.SlaveState != 1 || targetCold.SlaveOwner != town.Owner)
                    {
                        FinishJailorRound(world, id, slot);
                        return;
                    }
                    feedTarget = table.Next[ts].Position;
                }

                var jInv = cold.Inventory;
                if (jInv is null) { FinishJailorRound(world, id, slot); return; }

                // Step A: fetch 1 meal from town stock if not carrying food yet.
                if (!HasFoodAnywhere(jInv))
                {
                    if (round.FoodBox is null || world.Buildings.Find(round.FoodBox) is not { Complete: true } boxSite
                        || world.Machines.Find(round.FoodBox)?.Storage is not { } boxStock)
                    {
                        FinishJailorRound(world, id, slot);
                        return;
                    }
                    var jPos = table.Next[slot].Position;
                    float bd = Vector2.Distance(new Vector2(jPos.X, jPos.Z), new Vector2(boxSite.Position.X, boxSite.Position.Z));
                    if (bd <= 28f)
                    {
                        var food = boxStock.Items.FirstOrDefault(i => i.IsFood);
                        if (food is null || ItemMoves.Move(boxStock, food, 1, jInv, null) == 0)
                        {
                            FinishJailorRound(world, id, slot);
                            return;
                        }
                        world.Machines.Touch();
                        round.Walking = false;
                        return;
                    }
                    if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        WalkForJob(world, slot, cold, (TaskType)JailorRow, boxSite.Position);
                        round.Walking = true;
                        if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                    }
                    if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                    return;
                }

                // Step B: deliver the meal to the prisoner or slave.
                var pPos = table.Next[slot].Position;
                float cd = Vector2.Distance(new Vector2(pPos.X, pPos.Z), new Vector2(feedTarget.X, feedTarget.Z));
                if (cd <= 28f)
                {
                    var (mealInv, meal) = CarriedItems(jInv).FirstOrDefault(p => p.Item.IsFood && p.Item.Quantity > 0);
                    if (meal is not null && mealInv is not null)
                    {
                        int moved = ItemMoves.Move(mealInv, meal, 1, targetCold.Inventory, null);
                        if (moved > 0)
                            Log($"{town.Name}: jailor {cold.Name} fed {(targetCold.IsImprisoned ? "prisoner" : "slave")} {targetCold.Name}");
                        else
                            TryFeedDirectly(world, id, cold.Name, mealInv, meal, ts, targetCold);
                    }
                    FinishJailorRound(world, id, slot);
                    return;
                }
                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkForJob(world, slot, cold, (TaskType)JailorRow, feedTarget);
                    round.Walking = true;
                    if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                }
                if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                break;
        }
    }

    /// <summary>
    /// Sets slave state, owner, and master squad on <paramref name="target"/>, disarms equipped weapons into town stock when room exists, equips
    /// locked slave shackles, and registers the slave in <see cref="_slaves"/>. Returns true if the character's slave state or tracking changed.
    /// </summary>
    bool EnslaveCharacter(World world, int town, int slot, CharacterId cid, CharacterCold target, int masterSquad, string townKey, string cageId, out int strippedCount)
    {
        strippedCount = 0;
        ulong lid = world.LastingIds.GetOrGive(cid).Value;
        int slaveOwner = TownOwnerIndex(world, townKey);
        bool changed = target.SlaveState != 1 || target.SlaveOwner != slaveOwner || !_slaves.ContainsKey(lid);

        FixtureRegistry.Enslave(world, target, slaveOwner, masterSquad >= 0 ? masterSquad : -1);
        EnsureSlaveSquadAndPackage(world, slot, cid, target, FindTown(world, townKey)?.Name ?? townKey);
        if (changed && GiveSlaveDynamicName(world, cid, target) is { } prevName)
            Log($"{FindTown(world, townKey)?.Name ?? townKey}: named newly enslaved captive {prevName} -> {target.Name}");
        _slaves[lid] = new SlaveRecord { Town = townKey, Name = target.Name, CageId = cageId, WorkSite = "" };
        _slaveUnwatchedSince.Remove(lid);
        _dirty = true;

        if (target.Inventory is not { } inv)
        {
            if (target.Fighter is not { IsAnimal: true }) target.Shaved = true;
            return changed;
        }

        // Strip worn gear (weapons, armor, clothing, backpack; never locked shackles or prosthetic limbs) into matching non-armory town stock.
        var wornGear = inv.Items.Where(i => InventoryCommands.IsEquipmentSection(i.Section) && !i.LockedOn && !LockSystem.IsShackles(i)).ToList();
        foreach (var item in wornGear)
        {
            bool moved = false;
            if (FindTidyBox(world, town, item) is { } destId && world.Machines.Find(destId)?.Storage is { } stock)
            {
                if (item.Quantity <= 1)
                {
                    if (ItemMoves.Move(inv, item, item.Quantity, stock, null) > 0)
                    {
                        world.Machines.Touch();
                        moved = true;
                        strippedCount++;
                    }
                }
                else
                {
                    // Move stackable worn items 1 unit at a time while room exists so a partial move never attempts to put remainder back into an equipment slot.
                    int movedUnits = 0;
                    while (item.Quantity > 0 && stock.HasRoomIn("main", item))
                    {
                        int n = ItemMoves.Move(inv, item, 1, stock, null);
                        if (n <= 0) break;
                        movedUnits += n;
                    }
                    if (movedUnits > 0)
                    {
                        world.Machines.Touch();
                        moved = item.Quantity <= 0;
                        strippedCount++;
                    }
                }
            }
            if (!moved && inv.Items.Contains(item))
            {
                var (sec, wx, wy) = (item.Section, item.X, item.Y);
                inv.Items.Remove(item);
                item.Section = "main";
                if (!inv.Add(item))
                {
                    (item.Section, item.X, item.Y) = (sec, wx, wy);
                    inv.Items.Add(item);
                }
                else
                {
                    strippedCount++;
                }
            }
        }

        // Shave their head as regular Kenshi slavers do (Task_ProcessNewSlave).
        if (target.Fighter is not { IsAnimal: true }) target.Shaved = true;

        if (LockSystem.WornShackles(target) is null && _data.Items.Create(CaptiveSystem.ShacklesRecord, 1) is { } shackles)
        {
            if (inv.Items.FirstOrDefault(i => i.Section == shackles.EquipmentSection) is { } worn && !worn.LockedOn)
            {
                var (section, x, y) = (worn.Section, worn.X, worn.Y);
                inv.Items.Remove(worn);
                worn.Section = "main";
                if (!inv.Add(worn))
                {
                    (worn.Section, worn.X, worn.Y) = (section, x, y);
                    inv.Items.Add(worn);
                }
            }
            InventoryCommands.TryEquip(inv, shackles);
        }

        // Dress the new slave in any configured slave uniform pieces available in town stock (e.g., slave rags).
        if (lid != 0) DressSlaveInUniform(world, town, TownOf(townKey), lid, target);
        RefreshCharacterEquipment(target);
        return changed;
    }

    /// <summary>
    /// Ensures an enslaved town worker (<c>SlaveState == 1</c>) is detached from any campaign platoon (such as an Elite Assault whose retreat or
    /// assault phase would otherwise pull the slave out of town or launch dialogue attacks), isolated into their own 1-member squad, and running
    /// Kenshi's <see cref="SlaveOnlyPackage"/>. Fast no-op once already detached and on <see cref="SlaveOnlyPackage"/>.
    /// </summary>
    void EnsureSlaveSquadAndPackage(World world, int slot, CharacterId cid, CharacterCold target, string townName)
    {
        if (target.IsPlayer || target.SlaveState != 1) return;
        if (world.Squads.Find(target.SquadId) is not { } squad) return;

        var platoon = squad.PlatoonId >= 0 ? world.Platoons.Find(squad.PlatoonId) : null;
        string? slavePkg = _data.Db.Find(TownSlavePackage) is not null ? TownSlavePackage
            : _data.Db.Find(VanillaSlavePackage) is not null ? VanillaSlavePackage
            : null;
        bool hasPkg = slavePkg is not null;
        bool multiMember = squad.Members.Count > 1;
        bool inCampaign = platoon?.Campaign is not null || platoon?.CampaignGoal is not null;
        bool separated = platoon is { SeparatedFrom: >= 0 } or { SeparatedFromSquad: >= 0 };
        bool wrongFlags = platoon is { CanRegenerate: true } or { Persistent: false }
            || squad.War != WarTargets.None
            || target.PaceCap is not null
            || squad.Ai?.Contract is not null;
        bool wrongPkg = hasPkg && squad.Ai?.Current?.Id != slavePkg;

        // Clear any leftover assault attack order from a raid dialogue while enslaved.
        if (target.OrderQueue.Front is { Row: TaskType.AttackEnemies or TaskType.DefeatSquad or TaskType.FocusedMeleeAttack })
            target.OrderQueue.Clear();

        if (!multiMember && !inCampaign && !separated && !wrongFlags && !wrongPkg) return;

        if (multiMember)
        {
            var at = world.Characters.Next[slot].Position;
            var np = new Platoon
            {
                Id = world.Platoons.NextId(),
                Origin = platoon?.Origin ?? squad.Town,
                TemplateId = platoon?.TemplateId ?? squad.TemplateId,
                Faction = squad.Faction,
                Key = (platoon?.Key ?? (ulong)squad.Id) ^ ((ulong)(squad.Members.Count + 1) * 0x9E3779B97F4A7C15UL),
                Size = 1,
                Position = new Vector2(at.X, at.Z),
                State = PlatoonState.Loaded,
                Persistent = true,
                CanRegenerate = false,
                Package = hasPkg ? slavePkg : platoon?.Package,
            };
            var made = new Squad
            {
                Id = world.Squads.NextId(),
                TemplateId = squad.TemplateId,
                Name = squad.Name,
                Faction = squad.Faction,
                Town = squad.Town,
                PlatoonId = np.Id,
                Position = at,
                HomeCentre = new Vector2(at.X, at.Z),
                HomeRadius = squad.HomeRadius,
                SpawnSize = 1,
            };
            world.Saved?.Leave(target);
            squad.Members.Remove(cid);
            if (squad.Leader == cid)
            {
                CharacterId nextLeader = CharacterId.None;
                foreach (var m in squad.Members)
                    if (world.Characters.IsAlive(m)) { nextLeader = m; break; }
                squad.Leader = nextLeader;
            }
            target.SquadId = made.Id;
            target.Role = (int)SquadRole.Leader;
            target.PaceCap = null;
            target.Ai = null;
            made.Members.Add(cid);
            made.Leader = cid;
            np.SquadId = made.Id;
            world.Squads.Add(made);
            world.Platoons.Add(np);
            if (hasPkg && _ai is not null)
                _ai.Inputs(world, [new ChangeAi(made.Id, slavePkg!) { Tick = world.Tick }]);
            Log($"{townName}: detached slave {target.Name} from shared squad {squad.Id} into slave squad {made.Id}");
            return;
        }

        if (platoon is not null)
        {
            if (platoon.Campaign is { } campaign)
            {
                campaign.Platoons.Remove(platoon.Id);
                if (campaign.Leader == platoon.Id)
                    campaign.Leader = campaign.Platoons.Count > 0 ? campaign.Platoons[0] : -1;
                platoon.Campaign = null;
                Log($"{townName}: detached slave {target.Name} from campaign {campaign.CampaignId}");
            }
            platoon.CampaignGoal = null;
            platoon.Persistent = true;
            platoon.CanRegenerate = false;
            if (separated)
            {
                platoon.SeparatedFrom = -1;
                platoon.SeparatedFromSquad = -1;
            }
            if (hasPkg) platoon.Package = slavePkg;
        }
        squad.War = WarTargets.None;
        target.PaceCap = null;
        if (squad.Ai?.Contract is not null) squad.Ai.EndContract();

        if (wrongPkg && _ai is not null)
        {
            _ai.Inputs(world, [new ChangeAi(squad.Id, slavePkg!) { Tick = world.Tick }]);
            Log($"{townName}: switched slave {target.Name} (squad {squad.Id}) to town slave AI ({slavePkg})");
        }
    }

    /// <summary>
    /// When a town slave is freed or escapes, switches their squad off <see cref="TownSlavePackage"/> (empty AI) onto
    /// <see cref="VanillaSlavePackage"/> so they flee or leave town normally instead of standing idle.
    /// </summary>
    void RestoreReleasedSlaveAi(World world, CharacterCold cold)
    {
        if (cold.IsPlayer || _ai is null || world.Squads.Find(cold.SquadId) is not { } squad) return;
        if (squad.Ai?.Current?.Id != TownSlavePackage) return;
        if (_data.Db.Find(VanillaSlavePackage) is null) return;
        if (squad.PlatoonId >= 0 && world.Platoons.Find(squad.PlatoonId) is { } platoon)
            platoon.Package = VanillaSlavePackage;
        _ai.Inputs(world, [new ChangeAi(squad.Id, VanillaSlavePackage) { Tick = world.Tick }]);
    }

    void FinishJailorRound(World world, ulong id, int slot)
    {
        _jailorRounds.Remove(id);
        if (world.Characters.Cold(slot) is { Running.Row: (TaskType)JailorRow })
            TaskStart.End(world, slot, TaskEnd.Stopped);
    }

    void StartJailor(World world, int slot, int jobIndex)
    {
        if (world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold) return;
        ulong id = cold.LastingId.Value;
        if ((!_jailors.ContainsKey(id) && !HasCustomDuty(id, CustomDutyKind.Jailor)) || !_jailorRounds.TryGetValue(id, out var round)) return;

        Vector3? point = null;
        if (round.Task is JailorTask.EnslavePrisoner or JailorTask.ReleaseSlaveToWork && round.CageId is not null
            && world.Buildings.Find(round.CageId) is { Complete: true } cageSite)
            point = cageSite.Position;
        else if (round.Task == JailorTask.FeedPrisoner)
        {
            if (cold.Inventory is not null && !HasFoodAnywhere(cold.Inventory) && round.FoodBox is not null
                && world.Buildings.Find(round.FoodBox) is { Complete: true } boxSite)
                point = boxSite.Position;
            else if (round.CageId is not null && world.Buildings.Find(round.CageId) is { Complete: true } feedCage)
                point = feedCage.Position;
            else if (world.Characters.TryResolveNext(round.Target, out int ts))
                point = world.Characters.Next[ts].Position;
        }

        if (point is { } dest)
        {
            round.Walking = true;
            if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)JailorRow, TaskSource.Job)
            {
                Job = jobIndex,
                Point = dest,
                Mode = (byte)SpeedMode.Walk,
            });
            return;
        }

        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)JailorRow, TaskSource.Job)
        {
            Job = jobIndex,
            Mode = (byte)SpeedMode.Walk,
        });
    }

    void StartSlaveCage(World world, int slot, int jobIndex)
    {
        if (world.Characters.Cold(slot) is not { LastingId.IsNone: false, SlaveState: 1, IsImprisoned: false } cold) return;
        if (!_slaves.TryGetValue(cold.LastingId.Value, out var rec)) return;

        string cageId = jobIndex >= 0 && jobIndex < cold.Jobs.Count && cold.Jobs[jobIndex].Site is { Length: > 0 } jobSite
            ? jobSite : rec.CageId;
        if (cageId.Length > 0 && world.Fixtures.Find(cageId) is { } cage)
        {
            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)SlaveCageRow, TaskSource.Job)
            {
                Job = jobIndex,
                Point = cage.Position,
                Mode = (byte)SpeedMode.Walk,
            });
            return;
        }

        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)SlaveCageRow, TaskSource.Job)
        {
            Job = jobIndex,
            Mode = (byte)SpeedMode.Walk,
        });
    }

    sealed class JailorJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false, LastingId.IsNone: false } cold)
                return DecisionCheck.No("unavailable");
            ulong id = cold.LastingId.Value;
            if (!system._jailors.ContainsKey(id) && !system.HasCustomDuty(id, CustomDutyKind.Jailor))
                return DecisionCheck.No("not a jailor");
            if (cold.Running is { Row: (TaskType)JailorRow, Source: TaskSource.Job } run && run.Job == jobIndex && system._jailorRounds.ContainsKey(id))
                return DecisionCheck.Runs;
            return system._jailorRounds.ContainsKey(id)
                ? DecisionCheck.Run : DecisionCheck.No("nothing to tend");
        }

        public void Start(World world, int slot, int jobIndex) => system.StartJailor(world, slot, jobIndex);
    }

    sealed class SlaveCageJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false, SlaveState: 1, LastingId.IsNone: false } cold)
                return DecisionCheck.No("unavailable");
            if (!system._slaves.ContainsKey(cold.LastingId.Value))
                return DecisionCheck.No("not a town slave");
            if (cold.Running is { Row: (TaskType)SlaveCageRow, Source: TaskSource.Job } run && run.Job == jobIndex)
                return DecisionCheck.Runs;
            return DecisionCheck.Run;
        }

        public void Start(World world, int slot, int jobIndex) => system.StartSlaveCage(world, slot, jobIndex);
    }

    #endregion
}
