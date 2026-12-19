using System.IO;
using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    #region Custom jobs state

    /// <summary>
    /// Work-line, title, and uniform key prefix for player-defined custom jobs.
    /// </summary>
    public const string CustomJobLine = "customjob|";

    /// <summary>
    /// Player-defined custom jobs by stable job ID (e.g. "cj1"), persisted in save format 32.
    /// </summary>
    readonly SortedDictionary<string, CustomJobDef> _customJobs = new(StringComparer.Ordinal);

    /// <summary>
    /// Residents assigned to a custom job: resident lasting ID -&gt; custom job ID.
    /// </summary>
    readonly SortedDictionary<ulong, string> _customJobHolders = [];

    /// <summary>
    /// Scratch lists for custom job stepping and pruning without tick-path allocations.
    /// </summary>
    readonly List<int> _customDutyPruneScratch = [];
    readonly List<ulong> _customStaleScratch = [];
    readonly HashSet<ulong> _customOnShift = [];
    readonly Dictionary<string, List<Meitou.Simulation.Locks.Fixture>> _customBedCache = new(StringComparer.Ordinal);

    #endregion

    #region Custom job queries

    /// <summary>
    /// The custom job definition held by resident <paramref name="id"/>, or null.
    /// </summary>
    CustomJobDef? CustomJobOf(ulong id)
        => _customJobHolders.TryGetValue(id, out var jobId) && _customJobs.TryGetValue(jobId, out var def) ? def : null;

    /// <summary>
    /// Whether resident <paramref name="id"/> holds a Guard-class custom job.
    /// </summary>
    bool IsGuardClassCustomHolder(ulong id) => CustomJobOf(id) is { EffectiveGuardClass: true };

    /// <summary>
    /// Whether resident <paramref name="id"/> is a guard or holds a Guard-class custom job.
    /// </summary>
    bool IsGuardOrCustomGuard(ulong id) => IsGuard(id) || IsGuardClassCustomHolder(id);

    /// <summary>
    /// Whether resident <paramref name="id"/> holds a custom job containing <paramref name="kind"/> (and optional <paramref name="site"/>).
    /// </summary>
    bool HasCustomDuty(ulong id, CustomDutyKind kind, string? site = null)
    {
        if (CustomJobOf(id) is not { } def) return false;
        foreach (var d in def.Duties)
            if (d.Kind == kind && (site is null || d.Site == site)) return true;
        return false;
    }

    /// <summary>
    /// Whether resident <paramref name="id"/> holds a custom job containing <paramref name="kind"/> and is currently on shift and paid.
    /// </summary>
    bool CustomDutyActive(World world, ulong id, CustomDutyKind kind, string? site = null)
    {
        if (CustomJobOf(id) is not { } def) return false;
        if (!HasCustomDuty(id, kind, site)) return false;
        if (StoppedUnpaid(id, PayOf(id).Unpaid)) return false;
        return OnShiftFor(world, id, CustomJobShiftOf(def, id), world.GameHours, healthyAndFed: true);
    }

    /// <summary>
    /// The shift for custom job holder <paramref name="id"/> under <paramref name="def"/>'s configured line hours.
    /// </summary>
    Shift CustomJobShiftOf(CustomJobDef def, ulong id)
    {
        var hours = HoursOf(def.Town, CustomJobLine + def.Id);
        if (hours == Hours.Day) return Shift.Day;
        if (hours == Hours.Night) return Shift.Night;
        if (hours != Hours.TwoShifts) return Shift.Always;
        int idx = 0;
        foreach (var (rid, jid) in _customJobHolders)
        {
            if (jid != def.Id) continue;
            if (rid == id) return idx % 2 == 0 ? Shift.Day : Shift.Night;
            idx++;
        }
        return Shift.Day;
    }

    /// <summary>
    /// Automatic fair daily wage for a custom job (never player-editable): Guard wage if Guard-class, else worker wage per shift worked
    /// (taking the highest wage if the job includes a mod-offered custom job kind).
    /// </summary>
    long CustomJobDailyWage(CustomJobDef def)
    {
        if (def.EffectiveGuardClass)
            return FiefdomSettings.Current.GuardWagePerDay;
        int defaultShift = FiefdomSettings.Current.WagePerShift;
        var hours = HoursOf(def.Town, CustomJobLine + def.Id);
        int shifts = hours is Hours.Day or Hours.Night or Hours.TwoShifts ? 1 : 2;
        return (long)defaultShift * shifts;
    }

    /// <summary>
    /// Automatic fair per-shift wage for a non-guard custom job.
    /// </summary>
    long CustomJobShiftWage(CustomJobDef def) => FiefdomSettings.Current.WagePerShift;

    /// <summary>
    /// Number of residents currently assigned to custom job <paramref name="jobId"/>.
    /// </summary>
    int CustomJobHolderCount(string jobId)
    {
        int n = 0;
        foreach (var jid in _customJobHolders.Values)
            if (jid == jobId) n++;
        return n;
    }

    /// <summary>
    /// Human-readable label for a custom duty in <paramref name="world"/>.
    /// </summary>
    string DutyLabel(World world, CustomDuty d)
    {
        if (!d.NeedsSite) return CustomDuty.TownWideLabel(d.Kind);
        string siteName = world.Buildings.Find(d.Site) is { } s
            ? EngineHooks.SiteDisplayName(s)
            : ProductionSystem.IsNatural(d.Site) && ProductionSystem.NaturalRecord(d.Site) is { } rec
                ? (_data.Db.Find(rec)?.Name ?? "Resource")
                : "missing building";
        if (d.Kind == CustomDutyKind.HaulStorage
            && world.Machines.Find(d.Site) is { } m && m.Data.IsAutomatic && (m.Data.IsProducer || m.Data.IsFuelGenerator))
            return $"Fill: {siteName}";
        return d.Kind switch
        {
            CustomDutyKind.OperateMachine => $"Operate: {siteName}",
            CustomDutyKind.ManTurret => $"Turret: {siteName}",
            CustomDutyKind.GuardGate => $"Guard gate: {siteName}",
            CustomDutyKind.StandPost => $"Post: {siteName}",
            CustomDutyKind.HaulStorage => $"Haul: {siteName}",
            CustomDutyKind.ModOffer => $"{siteName}: {CaptionOf(d.Offer)}",
            _ => siteName,
        };
    }

    #endregion

    #region Custom job commands

    bool ApplyCustomJobCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case CreateCustomJob c:
                ApplyCreateCustomJob(world, c);
                return true;
            case RenameCustomJob r:
                ApplyRenameCustomJob(world, r);
                return true;
            case SetCustomJobCapacity cap:
                ApplySetCustomJobCapacity(world, cap);
                return true;
            case SetCustomJobGuardClass gc:
                ApplySetCustomJobGuardClass(world, gc);
                return true;
            case SetCustomJobStewardFills sf:
                ApplySetCustomJobStewardFills(world, sf);
                return true;
            case AddCustomJobDuty ad:
                ApplyAddCustomJobDuty(world, ad);
                return true;
            case RemoveCustomJobDuty rd:
                ApplyRemoveCustomJobDuty(world, rd);
                return true;
            case MoveCustomJobDuty md:
                ApplyMoveCustomJobDuty(world, md);
                return true;
            case DeleteCustomJob del:
                ApplyDeleteCustomJob(world, del);
                return true;
            case AddCustomJobWorker aw:
                ApplyAddCustomJobWorker(world, aw);
                return true;
            case RemoveCustomJobWorker rw:
                ApplyRemoveCustomJobWorker(world, rw);
                return true;
            default:
                return false;
        }
    }

    void ApplyCreateCustomJob(World world, CreateCustomJob cmd)
    {
        if (world.Buildings.FindTown(cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;

        string id = $"cj{++_serial}";
        string name = string.IsNullOrWhiteSpace(cmd.Name) ? $"Custom job {_customJobs.Count + 1}" : cmd.Name.Trim();
        var def = new CustomJobDef { Id = id, Town = key, Name = name };
        PopulateBaselineDuties(world, town, def, cmd.BaselineKey);

        _customJobs[id] = def;
        _dirty = true;
        TownOf(key).Tell(world.GameHours, $"Created custom job: {def.Name}");
        Log($"{town.Name}: created custom job {def.Id} ({def.Name}) with {def.Duties.Count} duties (baseline '{cmd.BaselineKey}')");
    }

    void PopulateBaselineDuties(World world, PlayerTown town, CustomJobDef def, string baselineKey)
    {
        if (string.IsNullOrEmpty(baselineKey)) return;

        switch (baselineKey)
        {
            case "porter":
                def.Duties.Add(new CustomDuty(CustomDutyKind.DeliverMeals));
                def.Duties.Add(new CustomDuty(CustomDutyKind.TidyItems));
                return;
            case "jailor":
                def.Duties.Add(new CustomDuty(CustomDutyKind.Jailor));
                def.Duties.Add(new CustomDuty(CustomDutyKind.CorpseDisposal));
                return;
            case "patrol":
                def.GuardClass = true;
                def.Duties.Add(new CustomDuty(CustomDutyKind.TownPatrol));
                def.Duties.Add(new CustomDuty(CustomDutyKind.FirstAid));
                def.Duties.Add(new CustomDuty(CustomDutyKind.CorpseDisposal));
                return;
            case "captain":
                def.GuardClass = true;
                def.Duties.Add(new CustomDuty(CustomDutyKind.GuardCaptain));
                def.Duties.Add(new CustomDuty(CustomDutyKind.TownPatrol));
                def.Duties.Add(new CustomDuty(CustomDutyKind.FirstAid));
                return;
            case "warden":
                def.GuardClass = true;
                def.Duties.Add(new CustomDuty(CustomDutyKind.GuardCaptain));
                def.Duties.Add(new CustomDuty(CustomDutyKind.Jailor));
                def.Duties.Add(new CustomDuty(CustomDutyKind.TownPatrol));
                def.Duties.Add(new CustomDuty(CustomDutyKind.CorpseDisposal));
                return;
            case "handler":
                def.Duties.Add(new CustomDuty(CustomDutyKind.BeastHandler));
                return;
            case "steward":
                def.Capacity = 1;
                def.Duties.Add(new CustomDuty(CustomDutyKind.StewardDuties));
                return;
            case "medic":
                def.Duties.Add(new CustomDuty(CustomDutyKind.FirstAid));
                def.Duties.Add(new CustomDuty(CustomDutyKind.Robotics));
                def.Duties.Add(new CustomDuty(CustomDutyKind.Rescue));
                return;
            case "engineer":
                def.Duties.Add(new CustomDuty(CustomDutyKind.Engineer));
                def.Duties.Add(new CustomDuty(CustomDutyKind.TidyItems));
                return;
        }

        if (baselineKey.StartsWith("gate:", StringComparison.Ordinal))
        {
            string gateSite = baselineKey[5..];
            if (world.Buildings.Find(gateSite) is { Complete: true, Destroyed: false })
            {
                def.GuardClass = true;
                def.Capacity = GuardsPerGate;
                def.Duties.Add(new CustomDuty(CustomDutyKind.GuardGate, gateSite));
                def.Duties.Add(new CustomDuty(CustomDutyKind.FirstAid));
            }
            return;
        }

        if (baselineKey.StartsWith("post:", StringComparison.Ordinal))
        {
            string postSite = baselineKey[5..];
            foreach (var p in PostsOf(world, town.Number))
            {
                if (p.Site.Id != postSite) continue;
                if (p.Kind == PostKind.Machine) def.Duties.Add(new CustomDuty(CustomDutyKind.OperateMachine, postSite));
                else if (p.Kind == PostKind.Turret) def.Duties.Add(new CustomDuty(CustomDutyKind.ManTurret, postSite));
                else if (p.Kind == PostKind.Cosmetic) def.Duties.Add(new CustomDuty(CustomDutyKind.StandPost, postSite));
                else if (p.Kind == PostKind.Offer) def.Duties.Add(new CustomDuty(CustomDutyKind.ModOffer, postSite, p.Offer));
                return;
            }
            return;
        }

        if (baselineKey.StartsWith("copy:", StringComparison.Ordinal)
            && _customJobs.TryGetValue(baselineKey[5..], out var src))
        {
            def.Capacity = src.Capacity;
            def.GuardClass = src.GuardClass;
            def.StewardFills = src.StewardFills;
            foreach (var d in src.Duties)
            {
                // Keep town-wide duties always; keep building duties only if copying within the same town.
                if (!d.NeedsSite || src.Town == def.Town)
                    def.Duties.Add(d);
            }
        }
    }

    void ApplyRenameCustomJob(World world, RenameCustomJob cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        string trimmed = cmd.Name.Trim();
        if (trimmed.Length == 0 || trimmed == def.Name) return;
        def.Name = trimmed.Length > 36 ? trimmed[..36] : trimmed;
        _dirty = true;
        Log($"custom job {def.Id}: renamed to {def.Name}");
    }

    void ApplySetCustomJobCapacity(World world, SetCustomJobCapacity cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        def.Capacity = Math.Max(0, cmd.Capacity);
        _dirty = true;
        Log($"custom job {def.Id} ({def.Name}): capacity set to {(def.Capacity == 0 ? "unlimited" : def.Capacity)}");
    }

    void ApplySetCustomJobGuardClass(World world, SetCustomJobGuardClass cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        bool wasGuard = def.EffectiveGuardClass;
        def.GuardClass = cmd.GuardClass;
        bool nowGuard = def.EffectiveGuardClass;
        _dirty = true;
        if (wasGuard != nowGuard) SyncCustomJobGuardSquads(world, def, nowGuard);
        Log($"custom job {def.Id} ({def.Name}): GuardClass={def.GuardClass} (effective={nowGuard})");
    }

    void ApplySetCustomJobStewardFills(World world, SetCustomJobStewardFills cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        def.StewardFills = cmd.StewardFills;
        _dirty = true;
    }

    void ApplyAddCustomJobDuty(World world, AddCustomJobDuty cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        var duty = new CustomDuty(cmd.Kind, cmd.Site ?? "", cmd.Offer);
        if (def.Duties.Contains(duty)) return;

        bool wasGuard = def.EffectiveGuardClass;
        def.Duties.Add(duty);
        bool nowGuard = def.EffectiveGuardClass;
        _dirty = true;
        if (wasGuard != nowGuard) SyncCustomJobGuardSquads(world, def, nowGuard);
        Log($"custom job {def.Id} ({def.Name}): added duty {DutyLabel(world, duty)}");
    }

    void ApplyRemoveCustomJobDuty(World world, RemoveCustomJobDuty cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        if (cmd.Index < 0 || cmd.Index >= def.Duties.Count) return;

        bool wasGuard = def.EffectiveGuardClass;
        var removed = def.Duties[cmd.Index];
        def.Duties.RemoveAt(cmd.Index);
        CleanupRemovedDuty(world, def, removed);
        bool nowGuard = def.EffectiveGuardClass;
        _dirty = true;
        if (wasGuard != nowGuard) SyncCustomJobGuardSquads(world, def, nowGuard);
        Log($"custom job {def.Id} ({def.Name}): removed duty {DutyLabel(world, removed)}");
    }

    void CleanupRemovedDuty(World world, CustomJobDef def, CustomDuty removed)
    {
        if (def.Duties.Any(d => d.Kind == removed.Kind)) return;
        // Meals and Tidy share the porter's row: it goes only once neither is left.
        if (removed.Kind is CustomDutyKind.DeliverMeals or CustomDutyKind.TidyItems
            && def.Duties.Any(d => d.Kind is CustomDutyKind.DeliverMeals or CustomDutyKind.TidyItems)) return;
        foreach (var (rid, jid) in _customJobHolders)
            if (jid == def.Id) EndDutyFor(world, rid, removed.Kind);
    }

    /// <summary>
    /// The custom duties Fiefdom's own systems run with a row of their own or a round in progress, ended by <see cref="EndDutyFor"/>.
    /// </summary>
    static readonly CustomDutyKind[] s_rowDuties =
    [
        CustomDutyKind.BeastHandler, CustomDutyKind.DeliverMeals, CustomDutyKind.Jailor, CustomDutyKind.GuardGate,
        CustomDutyKind.StewardDuties, CustomDutyKind.StandPost,
    ];

    /// <summary>
    /// The one way a custom job holder stops one duty Fiefdom's own systems run (<see cref="s_rowDuties"/>): its round ends and its row comes off
    /// their list. Used when the duty leaves the job and, for every such duty, when the holder leaves the job; never drop these rows piecemeal.
    /// </summary>
    void EndDutyFor(World world, ulong rid, CustomDutyKind kind)
    {
        var table = world.Characters;
        var c = world.LastingIds.Find(new LastingId(rid));
        int slot = -1;
        var cold = !c.IsNone && table.TryResolveNext(c, out slot) ? table.Cold(slot) : null;
        switch (kind)
        {
            case CustomDutyKind.BeastHandler:
                if (cold is not null && _handlerRounds.ContainsKey(rid)) EndHandlerRound(world, rid, slot, cold);
                _handlerRounds.Remove(rid);
                if (cold is not null) DropRow(world, slot, cold, BeastHandlerRow);
                break;
            case CustomDutyKind.DeliverMeals or CustomDutyKind.TidyItems:
                _rounds.Remove(rid);
                if (cold is not null) DropRunnerJob(world, c, slot, cold);
                break;
            case CustomDutyKind.Jailor:
                _jailorRounds.Remove(rid);
                if (cold is not null) DropRow(world, slot, cold, JailorRow);
                break;
            case CustomDutyKind.GuardGate:
                _gatePostActive.Remove(rid);
                if (cold is not null) DropGateGuardJob(world, slot, cold);
                break;
            case CustomDutyKind.StewardDuties:
                _stewardDuty.Remove(rid);
                if (cold is not null) DropStewardJob(world, slot, cold);
                break;
            case CustomDutyKind.StandPost:
                _cosmeticWalking.Remove(rid);
                break;
        }
    }

    void ApplyMoveCustomJobDuty(World world, MoveCustomJobDuty cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        int next = cmd.Index + cmd.Delta;
        if (cmd.Index < 0 || cmd.Index >= def.Duties.Count || next < 0 || next >= def.Duties.Count) return;
        (def.Duties[cmd.Index], def.Duties[next]) = (def.Duties[next], def.Duties[cmd.Index]);
        _dirty = true;
    }

    void ApplyDeleteCustomJob(World world, DeleteCustomJob cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;

        var holders = new List<ulong>();
        foreach (var (rid, jid) in _customJobHolders)
            if (jid == cmd.JobId) holders.Add(rid);
        foreach (ulong rid in holders)
            StopCustomJob(world, rid);

        _customJobs.Remove(cmd.JobId);
        _lineHours.Remove(def.Town + "#" + CustomJobLine + def.Id);
        if (_towns.TryGetValue(def.Town, out var state))
            state.JobUniforms.Remove(CustomJobLine + def.Id);
        _lineSexRules.Remove(def.Town + "#" + CustomJobLine + def.Id);
        _dirty = true;
        TownOf(def.Town).Tell(world.GameHours, $"Deleted custom job: {def.Name}");
        Log($"custom job {def.Id} ({def.Name}): deleted ({holders.Count} worker(s) returned to idle)");
    }

    void ApplyAddCustomJobWorker(World world, AddCustomJobWorker cmd)
    {
        if (world.Buildings.FindTown(cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        if (!_customJobs.TryGetValue(cmd.JobId, out var def) || def.Town != key) return;
        if (def.Capacity > 0 && CustomJobHolderCount(def.Id) >= def.Capacity) return;

        string lineKey = CustomJobLine + def.Id;
        ulong id = cmd.Character.IsNone ? FirstEligibleIdle(world, key, lineKey) : ResidentLasting(world, cmd.Character);
        if (id == 0 || !_residents.TryGetValue(id, out var res) || res.Town != key || IsGuard(id) || !EligibleForLine(world, key, lineKey, id)) return;

        AssignToCustomJob(world, town, def, id);
    }

    void ApplyRemoveCustomJobWorker(World world, RemoveCustomJobWorker cmd)
    {
        if (world.Buildings.FindTown(cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        if (!_customJobs.TryGetValue(cmd.JobId, out var def) || def.Town != key) return;

        ulong id = cmd.Character.IsNone
            ? _customJobHolders.Where(p => p.Value == def.Id).Select(p => p.Key).DefaultIfEmpty(0UL).Last()
            : ResidentLasting(world, cmd.Character);
        if (id == 0 || !_customJobHolders.TryGetValue(id, out var cur) || cur != def.Id) return;

        StopCustomJob(world, id);
        TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} left {def.Name}");
    }

    bool AssignToCustomJob(World world, PlayerTown town, CustomJobDef def, ulong id)
    {
        if (!_residents.TryGetValue(id, out var res) || res.Town != def.Town) return false;
        if (!EligibleForLine(world, def.Town, CustomJobLine + def.Id, id)) return false;
        if (def.Capacity > 0 && CustomJobHolderCount(def.Id) >= def.Capacity) return false;

        string? oldJobKey = JobUniformKeyOf(world, id);
        if (_holders.Remove(id)) DropGiven(world, id);
        StopRoles(world, id);

        _customJobHolders[id] = def.Id;
        if (oldJobKey is not null && oldJobKey != CustomJobLine + def.Id)
            HandInCurrentJobUniform(world, id, oldJobKey);

        if (def.EffectiveGuardClass)
            MoveCustomWorkerToGuardSquad(world, town, id);

        TownOf(def.Town).Tell(world.GameHours, $"{res.Name} started as {def.Name}");
        _dirty = true;
        return true;
    }

    void StopCustomJob(World world, ulong id)
    {
        if (!_customJobHolders.TryGetValue(id, out var jobId)) return;
        string? oldJobKey = JobUniformKeyOf(world, id);
        bool wasGuardClass = _customJobs.TryGetValue(jobId, out var def) && def.EffectiveGuardClass;

        _customJobHolders.Remove(id);
        _customOnShift.Remove(id);
        DropGiven(world, id);
        ClearCustomDutyTracking(world, id);
        if (oldJobKey is not null) HandInCurrentJobUniform(world, id, oldJobKey);

        if (wasGuardClass && _residents.TryGetValue(id, out var res))
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
                HandInGuardUniform(world, cold, res.Home, res.Town);
            if (FindTown(world, res.Town) is { } town)
                MoveCustomWorkerToHomeSquad(world, town, id);
        }

        _dirty = true;
    }

    /// <summary>
    /// Ends every duty Fiefdom's own systems ran for a holder leaving their custom job, rows included: a porter's, jailor's, beast handler's,
    /// steward's or gate guard's row left behind kept them at that work for good.
    /// </summary>
    void ClearCustomDutyTracking(World world, ulong id)
    {
        foreach (var kind in s_rowDuties) EndDutyFor(world, id, kind);
        _patrolWalks.Remove(id);
    }

    void SyncCustomJobGuardSquads(World world, CustomJobDef def, bool nowGuard)
    {
        if (FindTown(world, def.Town) is not { } town) return;
        foreach (var (rid, jid) in _customJobHolders)
        {
            if (jid != def.Id) continue;
            if (nowGuard) MoveCustomWorkerToGuardSquad(world, town, rid);
            else
            {
                if (_residents.TryGetValue(rid, out var res))
                {
                    var c = world.LastingIds.Find(new LastingId(rid));
                    if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
                        HandInGuardUniform(world, cold, res.Home, res.Town);
                }
                MoveCustomWorkerToHomeSquad(world, town, rid);
            }
        }
    }

    void MoveCustomWorkerToGuardSquad(World world, PlayerTown town, ulong id)
    {
        if (!_residents.TryGetValue(id, out var res)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold) return;

        bool robot = IsRobot(cold);
        BuildSite? targetSite = null;
        if (!robot)
        {
            var barracks = Guardhouses(world, town).FirstOrDefault(g => g.Free > 0);
            if (barracks is not null) targetSite = barracks.Site;
        }
        targetSite ??= world.Buildings.Find(res.Home);
        if (targetSite is null) return;

        if (GuardSquad(world, town, targetSite) is { } gsq && gsq.Id != cold.SquadId)
            MoveResidentToSquad(world, id, c, gsq, res, targetSite.Id);
    }

    void MoveCustomWorkerToHomeSquad(World world, PlayerTown town, ulong id)
    {
        if (!_residents.TryGetValue(id, out var res)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold) return;

        var homes = Homes(world, town);
        var home = homes.Find(h => h.Site.Id == res.Home) ?? homes.FirstOrDefault(h => h.Free > 0);
        if (home is null) return;
        if (HomeSquad(world, town, home) is { } hsq && hsq.Id != cold.SquadId)
            MoveResidentToSquad(world, id, c, hsq, res, home.Site.Id);
    }

    void MoveResidentToSquad(World world, ulong id, CharacterId c, Squad targetSquad, Resident res, string newHomeSiteId)
    {
        if (!MoveTo(world, c, targetSquad)) return;
        _residents[id] = res with { Home = newHomeSiteId };
    }

    #endregion

    #region Custom job execution & wages

    /// <summary>
    /// Runs every second in <see cref="SlowWorld"/>: prunes dismantled building duties and syncs native Kenshi perma-jobs for all custom job
    /// holders in exact priority order while on shift.
    /// </summary>
    void StepCustomJobs(World world)
    {
        if (_customJobs.Count == 0 && _customJobHolders.Count == 0) return;

        var table = world.Characters;
        double now = world.GameHours;

        // Clean up holders whose resident record or custom job disappeared (zero-allocation when none stale).
        _customStaleScratch.Clear();
        foreach (var (rid, jid) in _customJobHolders)
            if (!_residents.ContainsKey(rid) || !_customJobs.ContainsKey(jid)) _customStaleScratch.Add(rid);
        foreach (ulong rid in _customStaleScratch) _customJobHolders.Remove(rid);
        _customBedCache.Clear();
        var (townMinePicks, townMines) = PlanTownMining(world, table, now);

        foreach (var (id, jobId) in _customJobHolders)
        {
            if (!_customJobs.TryGetValue(jobId, out var def) || !_residents.TryGetValue(id, out var res)) continue;
            if (FindTown(world, res.Town) is not { } town) continue;

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold) continue;

            var shift = CustomJobShiftOf(def, id);
            var pay = PayOf(id);
            bool healthyAndFed = cold.Medical is not { Incapacitated: true } && !TooHungry(cold, pay, res.Name);
            bool on = !StoppedUnpaid(id, pay.Unpaid) && OnShiftFor(world, id, shift, now, healthyAndFed);
            if (on)
                pay.Worked |= ShiftWorkedBit(shift, now);

            // Build ordered native Kenshi perma-job list from the custom job's priority list.
            _wanted.Clear();
            _rowRanks.Clear();
            bool hasPatrolDuty = false;
            bool becameOnShift = false;
            if (on && !_mustered.ContainsKey(res.Town))
            {
                becameOnShift = _customOnShift.Add(id);
                for (int di = 0; di < def.Duties.Count; di++)
                {
                    var d = def.Duties[di];
                    if (d.Kind == CustomDutyKind.TownPatrol) hasPatrolDuty = true;
                    if (DutyRowOf(d.Kind) is int row and not 0) RankRow(row, di);
                    if (!d.IsNativePermaJob) continue;
                    switch (d.Kind)
                    {
                        case CustomDutyKind.FirstAid:
                            _wanted.Add((new GivenJob(TaskType.JobMedic, ""), TaskType.JobMedic));
                            break;
                        case CustomDutyKind.Robotics:
                            _wanted.Add((new GivenJob(TaskType.JobRepairRobot, ""), TaskType.JobRepairRobot));
                            break;
                        case CustomDutyKind.Rescue:
                            _wanted.Add((new GivenJob(TaskType.FindAndRescueIfTheresBeds, ""), TaskType.FindAndRescueIfTheresBeds));
                            break;
                        case CustomDutyKind.Engineer:
                            _wanted.Add((new GivenJob(TaskType.JobBuilder, ""), TaskType.JobBuilder));
                            break;
                        case CustomDutyKind.OperateMachine:
                            if (world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false }
                                || (ProductionSystem.IsNatural(d.Site) && world.Machines.Find(d.Site) is not null))
                                _wanted.Add((new GivenJob(TaskType.OperateMachinery, d.Site), TaskType.OperateMachinery));
                            break;
                        case CustomDutyKind.ManTurret:
                            if (world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob(TaskType.ManATurretPlayerJob, d.Site), TaskType.UseTurret));
                            break;
                        case CustomDutyKind.HaulStorage:
                            if (world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob(TaskType.OperateStorage, d.Site), TaskType.OperateStorage));
                            break;
                        case CustomDutyKind.StandPost:
                            if (world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob((TaskType)StandPostRow, d.Site), (TaskType)StandPostRow));
                            break;
                        case CustomDutyKind.ModOffer:
                            if (d.Offer != 0 && world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob((TaskType)d.Offer, d.Site), (TaskType)d.Offer));
                            break;
                        case CustomDutyKind.HaulAllStorage:
                            AppendTownHaulStorage(world, town);
                            break;
                        case CustomDutyKind.FillWorkstations:
                            AppendTownFillWorkstations(world, town);
                            break;
                        case CustomDutyKind.TownResearch:
                            AppendTownResearch(world, town);
                            break;
                        case CustomDutyKind.TownMining:
                            AppendTownMining(town, id, townMinePicks, townMines);
                            break;
                    }
                }
            }
            else
            {
                _customOnShift.Remove(id);
            }
            KeepJobs(world, id, c, cold, keepOrder: false);
            if (on && !_mustered.ContainsKey(res.Town)
                && (becameOnShift || ((def.EffectiveGuardClass || !InCivilianBedHours(world)) && cold.OrderQueue.Front is { Row: TaskType.UseBed })))
            {
                WakeForDuty(world, c, slot, cold, id, clearPatrolWalk: !hasPatrolDuty);
            }
            StepCustomGuardDuties(world, town, res, def, id, c, slot, cold, on);
            KeepOrder(world, c, cold, _given.GetValueOrDefault(id));
            _rowRanks.Clear();
        }
    }

    /// <summary>
    /// The row Fiefdom's own systems put on a custom job holder's list for a duty (0 for a duty given as an ordinary job, or run with no row).
    /// </summary>
    static int DutyRowOf(CustomDutyKind kind) => kind switch
    {
        CustomDutyKind.DeliverMeals or CustomDutyKind.TidyItems => RunnerRow,
        CustomDutyKind.Jailor => JailorRow,
        CustomDutyKind.BeastHandler => BeastHandlerRow,
        CustomDutyKind.StewardDuties => StewardRow,
        CustomDutyKind.GuardGate => GateGuardRow,
        _ => 0,
    };

    /// <summary>
    /// Ranks a duty's row (<see cref="DutyRowOf"/>) for <see cref="KeepOrder"/>: after every job the duties above it want, before every job those
    /// below want, and after the rows of duties above it. The first duty sharing a row (Meals and Tidy) places it.
    /// </summary>
    void RankRow(int row, int duty)
    {
        foreach (var (r, _) in _rowRanks)
            if (r == row) return;
        _rowRanks.Add((row, _wanted.Count * 64 + Math.Min(duty, 62)));
    }

    /// <summary>
    /// Appends a job to <see cref="_wanted"/> if not already present (preserving priority order).
    /// </summary>
    void AddWantedUnique(GivenJob job, TaskType order)
    {
        for (int i = 0; i < _wanted.Count; i++)
            if (_wanted[i].Job == job) return;
        _wanted.Add((job, order));
    }

    /// <summary>
    /// Dynamically adds <see cref="TaskType.OperateStorage"/> for every completed town-stock storage building and item furnace in
    /// <paramref name="town"/> (works for both vanilla and modded storage buildings while leaving the player's kept chests private).
    /// </summary>
    void AppendTownHaulStorage(World world, PlayerTown town)
    {
        var sites = new List<string>();
        foreach (var site in world.Buildings.All)
        {
            if (site.Owner != town.Owner || !site.Complete || site.Destroyed || TownOf(world, site) != town.Number) continue;
            if (world.Machines.Find(site.Id) is not { } m) continue;
            if (m.Storage is null) continue;
            if (m.Data.IsFurnace || (m.Data.IsStorageBuilding && IsTownStock(site)))
                sites.Add(site.Id);
        }
        sites.Sort(StringComparer.Ordinal);
        foreach (string siteId in sites)
            AddWantedUnique(new GivenJob(TaskType.OperateStorage, siteId), TaskType.OperateStorage);
    }

    /// <summary>
    /// Dynamically adds <see cref="TaskType.OperateStorage"/> for every completed automatic machine and fuel generator in <paramref name="town"/>.
    /// </summary>
    void AppendTownFillWorkstations(World world, PlayerTown town)
    {
        var sites = new List<string>();
        foreach (var site in world.Buildings.All)
        {
            if (site.Owner != town.Owner || !site.Complete || site.Destroyed || TownOf(world, site) != town.Number) continue;
            if (world.Machines.Find(site.Id) is not { } m) continue;
            if (m.Data.IsAutomatic && (m.Data.IsProducer || m.Data.IsFuelGenerator))
                sites.Add(site.Id);
        }
        sites.Sort(StringComparer.Ordinal);
        foreach (string siteId in sites)
            AddWantedUnique(new GivenJob(TaskType.OperateStorage, siteId), TaskType.OperateStorage);
    }

    /// <summary>
    /// Dynamically adds <see cref="TaskType.OperateMachinery"/> for every completed research bench in <paramref name="town"/> (highest tech level first).
    /// </summary>
    void AppendTownResearch(World world, PlayerTown town)
    {
        var benches = new List<(string SiteId, int TechLevel)>();
        foreach (var post in PostsOf(world, town.Number))
        {
            if (post.Kind != PostKind.Machine) continue;
            if (world.Machines.Find(post.Site.Id) is not { Data.IsResearch: true } m) continue;
            benches.Add((post.Site.Id, m.Data.TechLevel));
        }
        benches.Sort(static (a, b) =>
        {
            int cmp = b.TechLevel.CompareTo(a.TechLevel);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.SiteId, b.SiteId);
        });
        foreach (var (siteId, _) in benches)
            AddWantedUnique(new GivenJob(TaskType.OperateMachinery, siteId), TaskType.OperateMachinery);
    }

    /// <summary>
    /// Matches on-shift <see cref="CustomDutyKind.TownMining"/> workers in each town to mines (both built mines and worked natural resource nodes),
    /// assigning the highest-skilled Labouring worker to the highest-efficiency (<see cref="Machine.Yield"/>) mine with a free slot on the current shift first.
    /// </summary>
    (Dictionary<ulong, string> Picks, Dictionary<int, List<string>> MinesByTown) PlanTownMining(World world, CharacterTable table, double now)
    {
        var assigned = new Dictionary<ulong, string>();
        var minesByTown = new Dictionary<int, List<string>>();
        Dictionary<string, List<(ulong Id, float Skill)>>? byTown = null;

        foreach (var (id, jobId) in _customJobHolders)
        {
            if (!_customJobs.TryGetValue(jobId, out var def) || !_residents.TryGetValue(id, out var res)) continue;
            if (!def.Duties.Any(static d => d.Kind == CustomDutyKind.TownMining)) continue;
            if (_mustered.ContainsKey(res.Town)) continue;

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold) continue;

            var shift = CustomJobShiftOf(def, id);
            var pay = PayOf(id);
            bool healthyAndFed = cold.Medical is not { Incapacitated: true } && !TooHungry(cold, pay, res.Name);
            if (StoppedUnpaid(id, pay.Unpaid) || !OnShiftFor(world, id, shift, now, healthyAndFed)) continue;

            float skill = cold.Stats?[StatsEnumerated.Labouring] ?? 0f;
            byTown ??= new Dictionary<string, List<(ulong Id, float Skill)>>(StringComparer.Ordinal);
            if (!byTown.TryGetValue(res.Town, out var list)) byTown[res.Town] = list = [];
            list.Add((id, skill));
        }

        if (byTown is null) return (assigned, minesByTown);

        var currentShift = OnShift(Shift.Day, now) ? Shift.Day : Shift.Night;
        foreach (var (townKey, miners) in byTown)
        {
            if (FindTown(world, townKey) is not { } town) continue;
            var mines = TownMinesByYield(world, town.Number, townKey, currentShift);
            if (mines.Count == 0) continue;

            var orderedIds = new List<string>(mines.Count);
            // Fallback mines leave out lines the player limited, so only the planned picks below ever work them.
            for (int i = 0; i < mines.Count; i++) if (mines[i].Line is null) orderedIds.Add(mines[i].SiteId);
            minesByTown[town.Number] = orderedIds;

            // Highest Labouring skill gets first pick of the highest efficiency (%) mine with a free slot.
            miners.Sort(static (a, b) =>
            {
                int cmp = b.Skill.CompareTo(a.Skill);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });

            var remaining = new int[mines.Count];
            for (int i = 0; i < mines.Count; i++) remaining[i] = mines[i].FreeSlots;
            // A line the player limited takes no more miners than its places left after its post holders, shared by all its mines.
            Dictionary<string, int>? lineLeft = null;
            for (int i = 0; i < mines.Count; i++)
                if (mines[i].Line is { } limited && PlacesLimit(townKey, limited) is { } n && (lineLeft ??= new(StringComparer.Ordinal)).TryAdd(limited, 0))
                    lineLeft[limited] = Math.Max(0, n - HoldersOnLine(world, townKey, limited, currentShift));

            foreach (var (minerId, _) in miners)
            {
                for (int i = 0; i < mines.Count; i++)
                {
                    if (remaining[i] <= 0) continue;
                    if (mines[i].Line is { } limited && lineLeft is not null && lineLeft.TryGetValue(limited, out int left))
                    {
                        if (left <= 0) continue;
                        lineLeft[limited] = left - 1;
                    }
                    assigned[minerId] = mines[i].SiteId;
                    remaining[i]--;
                    break;
                }
            }
        }
        return (assigned, minesByTown);
    }

    /// <summary>
    /// The town's worked mines by yield with their free places this shift, leaving out lines the player closed; <c>Line</c> is the mine's line
    /// when the player limited it, else null.
    /// </summary>
    List<(string SiteId, float Yield, int FreeSlots, string? Line)> TownMinesByYield(World world, int townNumber, string townKey, Shift currentShift)
    {
        var list = new List<(string SiteId, float Yield, int FreeSlots, string? Line)>();
        foreach (var post in PostsOf(world, townNumber))
        {
            if (post.Kind != PostKind.Machine) continue;
            if (world.Machines.Find(post.Site.Id) is not { } m) continue;
            if (m.Data.IsAutomatic || m.Data.Function is not (MachineData.MineFunction or MachineData.NaturalMineFunction)) continue;
            string? line = null;
            if (_linePlaces.Count > 0 && PlacesLimit(townKey, LineOf(post)) is { } limit)
            {
                if (limit == 0) continue;
                line = LineOf(post);
            }
            int free = Math.Max(0, post.Places - HoldersOn(post, currentShift));
            list.Add((post.Site.Id, m.Yield, free, line));
        }
        list.Sort(static (a, b) =>
        {
            int cmp = b.Yield.CompareTo(a.Yield);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.SiteId, b.SiteId);
        });
        return list;
    }

    void AppendTownMining(PlayerTown town, ulong workerId, Dictionary<ulong, string> picks, Dictionary<int, List<string>> minesByTown)
    {
        if (picks.TryGetValue(workerId, out string? primary))
            AddWantedUnique(new GivenJob(TaskType.OperateMachinery, primary), TaskType.OperateMachinery);

        // Append remaining mines in descending efficiency order as fallbacks if the primary node's output fills up.
        if (minesByTown.TryGetValue(town.Number, out var ordered))
            foreach (string siteId in ordered)
                AddWantedUnique(new GivenJob(TaskType.OperateMachinery, siteId), TaskType.OperateMachinery);
    }

    void StepCustomGuardDuties(World world, PlayerTown town, Resident res, CustomJobDef def, ulong id, CharacterId c, int slot, CharacterCold cold, bool on)
    {
        bool hasGate = false;
        string gateSiteId = "";
        bool hasPatrol = false;
        foreach (var d in def.Duties)
        {
            if (d.Kind == CustomDutyKind.GuardGate && !string.IsNullOrEmpty(d.Site) && !hasGate)
            {
                hasGate = true;
                gateSiteId = d.Site;
            }
            else if (d.Kind == CustomDutyKind.TownPatrol) hasPatrol = true;
        }
        if (!hasGate && !hasPatrol && !def.EffectiveGuardClass) return;

        bool busy = cold.InCombat || cold.Medical is { Incapacitated: true } || cold.IsImprisoned || _mustered.ContainsKey(res.Town)
            || _jailorRounds.ContainsKey(id) || _rounds.ContainsKey(id) || _handlerRounds.ContainsKey(id)
            || _corpseJobs.ContainsKey(id) || _captiveJobs.ContainsKey(id) || _executions.ContainsKey(id) || _treating.ContainsKey(id)
            || _kitTrips.ContainsKey(id) || _bedHealing.ContainsKey(id);

        if (!on && def.EffectiveGuardClass)
        {
            if (_gatePostActive.Remove(id)) DropGateGuardJob(world, slot, cold);
            if (!busy && world.Tick % 120 == 0)
                SendGuardOffShift(world, c, slot, id, cold, res.Home, _customBedCache);
            return;
        }

        if (hasGate)
        {
            if (!on || busy || world.Buildings.Find(gateSiteId) is not { Complete: true, Destroyed: false } gateSite)
            {
                if (_gatePostActive.Remove(id)) DropGateGuardJob(world, slot, cold);
                return;
            }

            // Honor the 4-guard inside flanking cap per gate (counting dedicated gate guards + custom gate guards).
            int rank = 0;
            foreach (var (gid, gg) in _gateGuards)
                if (gg.Gate == gateSiteId) rank++;
            foreach (var (cid, _) in _customJobHolders)
            {
                if (cid == id) break;
                if (HasCustomDuty(cid, CustomDutyKind.GuardGate, gateSiteId)) rank++;
            }
            if (rank < GuardsPerGate)
            {
                if (world.Tick % 150 == 0 || !_gatePostActive.ContainsKey(id))
                {
                    var (spots, outDir) = GateFlankSpots(world, town, gateSite);
                    float facingYaw = MathF.Atan2(outDir.X, outDir.Y);
                    _gatePostActive[id] = (spots[rank], facingYaw);
                }
                if (!cold.Jobs.Any(j => j.Type == (TaskType)GateGuardRow))
                {
                    cold.Jobs.Add(new PermaJob((TaskType)GateGuardRow, ""));
                    cold.Orders |= CharacterOrders.Jobs;
                    DecisionSystem.Request(cold);
                }
                if (cold.Running is { Row: (TaskType)GateGuardRow } && _gatePostActive.TryGetValue(id, out var post))
                {
                    var pos = world.Characters.Next[slot].Position;
                    float dist = Vector2.Distance(new(pos.X, pos.Z), new(post.Spot.X, post.Spot.Z));
                    if (dist <= 12f) world.Characters.Next[slot].Yaw = post.OutYaw;
                }
                return;
            }
            if (_gatePostActive.Remove(id)) DropGateGuardJob(world, slot, cold);
        }

        if (hasPatrol && on && !busy && world.Tick % 120 == 0
            && world.Characters.Next[slot].Task == (byte)CharacterTask.Idle && !PlayerOrders.Holds(world, slot))
        {
            var stops = new List<Vector3>();
            foreach (var site in world.Buildings.All)
                if (site.Owner == town.Owner && site.Complete && !site.Destroyed && TownOf(world, site) == town.Number
                    && (RuleRecords.Contains(site.Record) || GateRecords.Contains(site.Record)))
                    stops.Add(site.Position);
            if (stops.Count > 0)
            {
                int idx = (int)((world.Tick / 120 + (long)(id % 97)) % stops.Count);
                var goal = stops[idx];
                _patrolWalks[id] = goal;
                world.GiveOrder(c, TaskType.MoveCusOrdered, point: goal);
            }
        }
    }

    /// <summary>
    /// Pays all custom job holders at day change through <see cref="TryPayRoleWage"/>.
    /// </summary>
    void PayCustomJobs(World world)
    {
        if (_customJobHolders.Count == 0) return;

        foreach (var (id, jobId) in _customJobHolders.ToList())
        {
            if (!_customJobs.TryGetValue(jobId, out var def) || !_residents.TryGetValue(id, out var res)) continue;
            if (!ShouldFiefdomPay(world, id)) continue;

            if (!_pay.TryGetValue(id, out var pay)) _pay[id] = pay = new PayState();
            long baseWage;
            if (def.EffectiveGuardClass)
            {
                baseWage = FiefdomSettings.Current.GuardWagePerDay;
            }
            else
            {
                int shifts = (pay.Worked & 1) + ((pay.Worked >> 1) & 1);
                if (shifts == 0)
                {
                    if (pay.Unpaid == 0) continue;
                    shifts = 1;
                }
                baseWage = CustomJobShiftWage(def) * shifts;
            }
            pay.Worked = 0;

            var c = world.LastingIds.Find(new LastingId(id));
            Squad? sq = !c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold
                && world.Squads.Find(cold.SquadId) is { OwnPurse: true } ownSq ? ownSq : null;
            bool paid = TryPayRoleWage(world, id, res.Town, baseWage, pay, sq, out long amount, out bool leave);
            var b = _lastBill.GetValueOrDefault(res.Town);
            if (paid) _lastBill[res.Town] = (b.Paid + amount, b.Unpaid);
            else _lastBill[res.Town] = (b.Paid, b.Unpaid + 1);

            if (leave)
            {
                TownOf(res.Town).Tell(world.GameHours, $"{res.Name} left town after going unpaid ({def.Name})");
                StopCustomJob(world, id);
                if (!c.IsNone) Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
        }
    }

    /// <summary>
    /// Prunes dismantled or destroyed building duties from custom jobs (with a town news line) without deleting the custom job itself.
    /// </summary>
    void PruneCustomJobs(World world)
    {
        foreach (var def in _customJobs.Values)
        {
            _customDutyPruneScratch.Clear();
            for (int i = 0; i < def.Duties.Count; i++)
            {
                var d = def.Duties[i];
                if (!d.NeedsSite) continue;
                bool missing = d.Kind == CustomDutyKind.OperateMachine && ProductionSystem.IsNatural(d.Site)
                    ? world.Machines.Find(d.Site) is null
                    : world.Buildings.Find(d.Site) is null;
                if (missing)
                    _customDutyPruneScratch.Add(i);
            }
            if (_customDutyPruneScratch.Count == 0) continue;

            bool wasGuard = def.EffectiveGuardClass;
            for (int k = _customDutyPruneScratch.Count - 1; k >= 0; k--)
            {
                var removed = def.Duties[_customDutyPruneScratch[k]];
                def.Duties.RemoveAt(_customDutyPruneScratch[k]);
                CleanupRemovedDuty(world, def, removed);
            }
            TownOf(def.Town).Tell(world.GameHours, $"{def.Name}: removed {_customDutyPruneScratch.Count} dismantled building duty");
            if (wasGuard != def.EffectiveGuardClass) SyncCustomJobGuardSquads(world, def, def.EffectiveGuardClass);
            _dirty = true;
        }
    }

    #endregion

    #region Custom jobs persistence & hash

    void ClearCustomJobState()
    {
        _customJobs.Clear();
        _customJobHolders.Clear();
        _customOnShift.Clear();
    }

    void WriteCustomJobs(BinaryWriter w)
    {
        w.Write(_customJobs.Count);
        foreach (var def in _customJobs.Values) def.Write(w);

        w.Write(_customJobHolders.Count);
        foreach (var (rid, jid) in _customJobHolders)
        {
            w.Write(rid);
            w.Write(jid);
        }
    }

    void ReadCustomJobs(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            var def = CustomJobDef.Read(r);
            _customJobs[def.Id] = def;
        }
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong rid = r.ReadUInt64();
            string jid = r.ReadString();
            _customJobHolders[rid] = jid;
        }
    }

    void HashCustomJobs(ref StateHasher hasher)
    {
        foreach (var def in _customJobs.Values) def.Hash(ref hasher);
        foreach (var (rid, jid) in _customJobHolders)
        {
            hasher.Add(rid);
            hasher.Add(Rng.StableHash(jid) + 1250);
        }
    }

    #endregion
}
