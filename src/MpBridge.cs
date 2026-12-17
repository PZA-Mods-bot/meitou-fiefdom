using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using Meitou.Data;
using Meitou.Data.Gameplay;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Factions;

namespace Fiefdom;

/// <summary>
/// Runtime bridge to MeitouClient 0.27.1+ multiplayer APIs (<c>World.Players</c>, <c>PlayerFaction</c>, <c>PlayerSeat</c>, <c>FactionRoles</c>,
/// <c>WorldSnapshot.Viewer</c>, <c>WorldSnapshot.Players</c>, <c>WorldSnapshot.ModExtras</c>, <c>ModContext.RegisterCommand</c>, and
/// <c>ModContext.RegisterSnapshotExtra</c>). Keeps Fiefdom compiled against stable MeitouClient 0.27.0 so one DLL runs cleanly on both stable
/// single-player releases and multiplayer nightlies. All reflection binds once at startup.
/// </summary>
public static class MpBridge
{
    public readonly record struct SeatInfo(
        int Id,
        int FactionIndex,
        bool FactionExists,
        int Squad,
        string MemberKey,
        string Name,
        bool Leads,
        Func<int, bool> MayControl);

    static readonly bool s_available;
    static readonly PropertyInfo? s_worldPlayers;
    static readonly MethodInfo? s_rosterOf;
    static readonly MethodInfo? s_rosterSeatOf;
    static readonly PropertyInfo? s_rosterSeats;
    static readonly PropertyInfo? s_pfIndex;
    static readonly PropertyInfo? s_pfExists;
    static readonly PropertyInfo? s_pfMoney;
    static readonly PropertyInfo? s_pfRoles;
    static readonly MethodInfo? s_rolesLeads;
    static readonly MethodInfo? s_rolesMayControl;
    static readonly PropertyInfo? s_seatId;
    static readonly PropertyInfo? s_seatFaction;
    static readonly PropertyInfo? s_seatSquad;
    static readonly PropertyInfo? s_seatSelection;
    static readonly PropertyInfo? s_seatMemberKey;
    static readonly PropertyInfo? s_seatName;
    static readonly PropertyInfo? s_cmdSeat;
    static readonly MethodInfo? s_worldPostFaction;
    static readonly MethodInfo? s_sqNew;
    static readonly MethodInfo? s_sqCappedHeads;
    static readonly MethodInfo? s_sqHeadCap;
    static readonly MethodInfo? s_sqLedSquads;
    static readonly MethodInfo? s_dialogueJoin;
    static readonly PropertyInfo? s_bodyOptMaxFaction;
    static readonly PropertyInfo? s_bodyOptMaxSquad;
    static readonly PropertyInfo? s_snapViewer;
    static readonly PropertyInfo? s_snapPlayers;
    static readonly PropertyInfo? s_snapModExtras;
    static readonly PropertyInfo? s_viewerSeatId;
    static readonly PropertyInfo? s_viewerFaction;
    static readonly PropertyInfo? s_viewerMode;
    static readonly PropertyInfo? s_listingSeat;
    static readonly PropertyInfo? s_listingAway;
    static readonly PropertyInfo? s_listingRole;
    static readonly PropertyInfo? s_blobKey;
    static readonly PropertyInfo? s_blobPayload;

    static readonly object s_emitLock = new();
    static ModuleBuilder? s_dynMod;
    static int s_proxySerial;

    public static bool Available => s_available;

    static MpBridge()
    {
        var sim = typeof(World).Assembly;
        var bodyOptType = sim.GetType("Meitou.Simulation.Bodies.BodyOptions");
        s_bodyOptMaxFaction = bodyOptType?.GetProperty("MaxFactionSize", BindingFlags.Public | BindingFlags.Instance);
        s_bodyOptMaxSquad = bodyOptType?.GetProperty("MaxSquadSize", BindingFlags.Public | BindingFlags.Instance);

        s_worldPlayers = typeof(World).GetProperty("Players", BindingFlags.Public | BindingFlags.Instance);
        var pfType = sim.GetType("Meitou.Simulation.Player.PlayerFaction");
        var seatType = sim.GetType("Meitou.Simulation.Player.PlayerSeat");
        var rolesType = sim.GetType("Meitou.Simulation.Player.FactionRoles");
        var rosterType = s_worldPlayers?.PropertyType;

        if (s_worldPlayers is null || pfType is null || seatType is null || rolesType is null || rosterType is null)
        {
            s_available = false;
            return;
        }

        s_rosterOf = rosterType.GetMethod("Of", [typeof(int)]);
        s_rosterSeatOf = rosterType.GetMethod("SeatOf", [typeof(SimCommand)]);
        s_rosterSeats = rosterType.GetProperty("Seats");
        s_pfIndex = pfType.GetProperty("Index");
        s_pfExists = pfType.GetProperty("Exists");
        s_pfMoney = pfType.GetProperty("Money");
        s_pfRoles = pfType.GetProperty("Roles");
        s_rolesLeads = rolesType.GetMethod("Leads", [typeof(string)]);
        s_rolesMayControl = rolesType.GetMethod("MayControl", [typeof(int), typeof(string)]);
        s_seatId = seatType.GetProperty("Id");
        s_seatFaction = seatType.GetProperty("Faction");
        s_seatSquad = seatType.GetProperty("Squad");
        s_seatSelection = seatType.GetProperty("Selection");
        s_seatMemberKey = seatType.GetProperty("MemberKey");
        s_seatName = seatType.GetProperty("Name");
        s_cmdSeat = typeof(SimCommand).GetProperty("Seat");
        s_worldPostFaction = typeof(World).GetMethod("Post", [pfType, typeof(string)]);
        s_sqNew = typeof(SquadManagement).GetMethod("NewSquad", [typeof(World), pfType, typeof(GameDatabase), typeof(Vector3), typeof(string), typeof(string)]);
        s_sqCappedHeads = typeof(SquadManagement).GetMethod("CappedHeads", [typeof(World), pfType]);
        s_sqHeadCap = typeof(SquadManagement).GetMethod("HeadCap", [typeof(World), pfType, typeof(int)]);
        s_sqLedSquads = typeof(SquadManagement).GetMethod("LedSquads", [typeof(World), pfType]);
        var dialogueType = sim.GetType("Meitou.Simulation.Dialogue.DialogueSystem");
        s_dialogueJoin = dialogueType?.GetMethod("Join", BindingFlags.NonPublic | BindingFlags.Static,
            [typeof(World), typeof(Meitou.Simulation.Population.PopulationData), typeof(int), typeof(Squad), typeof(int)]);

        s_snapViewer = typeof(WorldSnapshot).GetProperty("Viewer");
        s_snapPlayers = typeof(WorldSnapshot).GetProperty("Players");
        s_snapModExtras = typeof(WorldSnapshot).GetProperty("ModExtras");
        if (s_snapViewer is not null)
        {
            var vt = s_snapViewer.PropertyType;
            s_viewerSeatId = vt.GetProperty("SeatId");
            s_viewerFaction = vt.GetProperty("Faction");
            s_viewerMode = vt.GetProperty("Mode");
        }
        var listingType = sim.GetType("Meitou.Simulation.Factions.SeatListing");
        if (listingType is not null)
        {
            s_listingSeat = listingType.GetProperty("Seat");
            s_listingAway = listingType.GetProperty("Away");
            s_listingRole = listingType.GetProperty("Role");
        }
        var blobType = sim.GetType("Meitou.Simulation.Network.ModExtraBlob");
        if (blobType is not null)
        {
            s_blobKey = blobType.GetProperty("Key");
            s_blobPayload = blobType.GetProperty("Payload");
        }

        s_available = s_rosterOf is not null && s_rosterSeatOf is not null && s_pfMoney is not null && s_rolesLeads is not null;
    }

    static object? Roster(World world) => s_available ? s_worldPlayers!.GetValue(world) : null;

    static object? FindFaction(World world, int factionIndex)
    {
        if (!s_available || factionIndex < 0) return null;
        var roster = Roster(world);
        if (roster is null) return null;
        var pf = s_rosterOf!.Invoke(roster, [factionIndex]);
        if (pf is null || s_pfExists?.GetValue(pf) is not true) return null;
        return pf;
    }

    public static bool IsHumanFaction(World world, int factionIndex)
    {
        if (!s_available) return factionIndex == world.Player.Faction;
        return FindFaction(world, factionIndex) is not null;
    }

    public static int CommandSeat(SimCommand command) =>
        s_cmdSeat is not null ? (int)s_cmdSeat.GetValue(command)! : 0;

    /// <summary>
    /// Stamps <see cref="SimCommand.Seat"/> on a command (a no-op on MeitouClient 0.27.0 where <c>Seat</c> does not exist).
    /// </summary>
    public static void SetCommandSeat(SimCommand command, int seatId)
    {
        if (s_cmdSeat is not null && s_cmdSeat.CanWrite && seatId > 0)
            s_cmdSeat.SetValue(command, seatId);
    }

    /// <summary>
    /// Picks a seat id belonging to <paramref name="factionIndex"/> that may control <paramref name="squadA"/> and
    /// <paramref name="squadB"/> (when non-negative), preferring <paramref name="preferredSeat"/> and then a faction leader.
    /// Returns 0 on single-player 0.27.0 or if no seat exists for that faction.
    /// </summary>
    public static int SeatIdForFaction(World world, int factionIndex, int squadA = -1, int squadB = -1, int preferredSeat = -1)
    {
        if (!s_available || Roster(world) is not { } roster || s_rosterSeats?.GetValue(roster) is not IEnumerable seats)
            return 0;

        int fallbackAny = -1;
        int fallbackLeader = -1;
        int controlAny = -1;
        int controlLeader = -1;

        foreach (var raw in seats)
        {
            if (raw is null) continue;
            var info = WrapSeat(raw);
            if (!info.FactionExists || info.FactionIndex != factionIndex) continue;

            bool controls = (squadA < 0 || info.MayControl(squadA)) && (squadB < 0 || info.MayControl(squadB));
            if (preferredSeat >= 0 && info.Id == preferredSeat && controls)
                return info.Id;

            if (controls)
            {
                if (info.Leads && controlLeader < 0) controlLeader = info.Id;
                else if (controlAny < 0) controlAny = info.Id;
            }
            else
            {
                if (info.Leads && fallbackLeader < 0) fallbackLeader = info.Id;
                else if (fallbackAny < 0) fallbackAny = info.Id;
            }
        }

        if (controlLeader >= 0) return controlLeader;
        if (controlAny >= 0) return controlAny;
        if (fallbackLeader >= 0) return fallbackLeader;
        if (fallbackAny >= 0) return fallbackAny;
        return 0;
    }

    public static int SeatCount(World world)
    {
        if (!s_available || Roster(world) is not { } roster) return 1;
        return (s_rosterSeats?.GetValue(roster) as ICollection)?.Count ?? 1;
    }

    public static SeatInfo? TrySeatOf(World world, SimCommand command)
    {
        if (!s_available)
            return new SeatInfo(0, world.Player.Faction, true, world.Player.Squad, "seat:0", "Player", true, static _ => true);

        var roster = Roster(world);
        if (roster is null) return null;
        var seat = s_rosterSeatOf!.Invoke(roster, [command]);
        return seat is null ? null : WrapSeat(seat);
    }

    public static SeatInfo SeatOfOrHost(World world, SimCommand? command)
    {
        if (!s_available)
            return new SeatInfo(0, world.Player.Faction, true, world.Player.Squad, "seat:0", "Player", true, static _ => true);

        if (command is not null && TrySeatOf(world, command) is { } found) return found;
        var roster = Roster(world);
        if (roster is not null && s_rosterSeats?.GetValue(roster) is IList seats && seats.Count > 0 && seats[0] is { } host)
            return WrapSeat(host);
        return new SeatInfo(0, world.Player.Faction, true, world.Player.Squad, "seat:0", "Player", true, static _ => true);
    }

    static SeatInfo WrapSeat(object seat)
    {
        int id = (int)s_seatId!.GetValue(seat)!;
        var pf = s_seatFaction!.GetValue(seat)!;
        int fIdx = (int)s_pfIndex!.GetValue(pf)!;
        bool exists = (bool)s_pfExists!.GetValue(pf)!;
        int squad = (int)s_seatSquad!.GetValue(seat)!;
        string key = (string)s_seatMemberKey!.GetValue(seat)!;
        string name = (string)s_seatName!.GetValue(seat)!;
        var roles = s_pfRoles!.GetValue(pf)!;
        bool leads = id == 0 || (bool)s_rolesLeads!.Invoke(roles, [key])!;
        Func<int, bool> mayControl = id == 0
            ? static _ => true
            : sqId => (bool)s_rolesMayControl!.Invoke(roles, [sqId, key])!;
        return new SeatInfo(id, fIdx, exists, squad, key, name, leads, mayControl);
    }

    public static long GetMoney(World world, int factionIndex)
    {
        if (!s_available) return world.Player.Money;
        return FindFaction(world, factionIndex) is { } pf ? (long)s_pfMoney!.GetValue(pf)! : 0;
    }

    public static void AddMoney(World world, int factionIndex, long delta)
    {
        if (delta == 0) return;
        if (!s_available) { world.Player.Money += delta; return; }
        if (FindFaction(world, factionIndex) is { } pf)
            s_pfMoney!.SetValue(pf, (long)s_pfMoney.GetValue(pf)! + delta);
    }

    public static bool TrySpendMoney(World world, int factionIndex, long amount)
    {
        if (amount <= 0) return true;
        if (!s_available)
        {
            if (world.Player.Money < amount) return false;
            world.Player.Money -= amount;
            return true;
        }
        if (FindFaction(world, factionIndex) is not { } pf) return false;
        long cur = (long)s_pfMoney!.GetValue(pf)!;
        if (cur < amount) return false;
        s_pfMoney.SetValue(pf, cur - amount);
        return true;
    }

    public static void PostMessage(World world, int factionIndex, string message)
    {
        if (s_available && s_worldPostFaction is not null && FindFaction(world, factionIndex) is { } pf)
            s_worldPostFaction.Invoke(world, [pf, message]);
        else
            world.Post(message);
    }

    public static Squad? NewSquad(World world, int factionIndex, GameDatabase db, Vector3 at, string factionName)
    {
        if (!s_available || s_sqNew is null)
            return SquadManagement.NewSquad(world, db, at, factionName);
        if (FindFaction(world, factionIndex) is not { } pf) return null;
        return (Squad?)s_sqNew.Invoke(null, [world, pf, db, at, factionName, null]);
    }

    public static int CappedHeads(World world, int factionIndex)
    {
        if (!s_available || s_sqCappedHeads is null) return SquadManagement.CappedHeads(world);
        if (FindFaction(world, factionIndex) is not { } pf) return 0;
        return (int)s_sqCappedHeads.Invoke(null, [world, pf])!;
    }

    /// <summary>
    /// The effective maximum faction size for <paramref name="factionIndex"/>: MeitouClient's Advanced Settings override
    /// (<c>BodyOptions.MaxFactionSize</c>) when set, else <c>GameConstants.MaxFactionSize</c>, further passed through
    /// <c>SquadManagement.HeadCap</c> on multiplayer servers.
    /// </summary>
    public static int MaxFactionSize(World world, int factionIndex, Meitou.Simulation.Population.PopulationData data)
    {
        int cap = s_bodyOptMaxFaction?.GetValue(data.BodyOptions) as int?
            ?? Meitou.Data.Gameplay.GameConstants.FromDatabase(data.Db).MaxFactionSize;
        if (s_available && s_sqHeadCap is not null && FindFaction(world, factionIndex) is { } pf)
            return (int)s_sqHeadCap.Invoke(null, [world, pf, cap])!;
        return cap;
    }

    /// <summary>
    /// The effective maximum squad size: MeitouClient's Advanced Settings override (<c>BodyOptions.MaxSquadSize</c>) when set,
    /// else <c>GameConstants.MaxSquadSize</c>.
    /// </summary>
    public static int MaxSquadSize(Meitou.Simulation.Population.PopulationData data) =>
        s_bodyOptMaxSquad?.GetValue(data.BodyOptions) as int?
            ?? Meitou.Data.Gameplay.GameConstants.FromDatabase(data.Db).MaxSquadSize;

    public static List<Squad> LedSquads(World world, int factionIndex)
    {
        if (!s_available || s_sqLedSquads is null) return SquadManagement.LedSquads(world);
        if (FindFaction(world, factionIndex) is not { } pf) return [];
        return (List<Squad>)s_sqLedSquads.Invoke(null, [world, pf])!;
    }

    /// <summary>
    /// Recruits a living free NPC into <paramref name="squad"/>. Tries <see cref="Meitou.Simulation.Population.PopulationSystem.JoinPlayerSquad"/>
    /// first; on MeitouClient builds where <c>JoinPlayerSquad</c> still checks only faction 0's squads, falls back to the engine's internal
    /// <c>DialogueSystem.Join</c> for multiplayer clan squads with the exact same safety and cap checks.
    /// </summary>
    public static bool JoinPlayerSquad(
        World world,
        Meitou.Simulation.Population.PopulationSystem population,
        Meitou.Simulation.Population.PopulationData data,
        CharacterId character,
        Squad squad)
    {
        if (population.JoinPlayerSquad(world, character, squad.Id)) return true;
        if (!s_available || s_dialogueJoin is null) return false;
        if (world.Characters.Phase == TablePhase.Parallel) return false;
        if (squad.Dead || squad.PlatoonId >= 0 || !IsHumanFaction(world, squad.Faction)) return false;

        var table = world.Characters;
        if (!table.TryResolveNext(character, out int slot)
            || table.Cold(slot) is not { IsPlayer: false, DiedTick: < 0, IsImprisoned: false })
            return false;
        if (squad.Members.Count >= MaxSquadSize(data)) return false;
        if (!squad.Uncounted && CappedHeads(world, squad.Faction) >= MaxFactionSize(world, squad.Faction, data))
            return false;

        s_dialogueJoin.Invoke(null, [world, data, slot, squad, squad.Faction]);
        return table.Cold(slot) is { IsPlayer: true } joined && joined.SquadId == squad.Id;
    }

    public static void RemoveFromSelections(World world, int factionIndex, CharacterId character)
    {
        if (!s_available || Roster(world) is not { } roster || s_rosterSeats?.GetValue(roster) is not IEnumerable seats)
        {
            world.Player.Selection.Remove(character);
            return;
        }
        foreach (var seat in seats)
        {
            var pf = s_seatFaction!.GetValue(seat)!;
            if ((int)s_pfIndex!.GetValue(pf)! == factionIndex && s_seatSelection?.GetValue(seat) is List<CharacterId> sel)
                sel.Remove(character);
        }
    }

    public static CharacterId FirstSelectedForSeat(World world, SimCommand? command)
    {
        if (!s_available || command is null || Roster(world) is not { } roster)
            return world.Player.Selection.Count > 0 ? world.Player.Selection[0] : CharacterId.None;
        var seat = s_rosterSeatOf!.Invoke(roster, [command]);
        if (seat is not null && s_seatSelection?.GetValue(seat) is List<CharacterId> sel && sel.Count > 0)
            return sel[0];
        return world.Player.Selection.Count > 0 ? world.Player.Selection[0] : CharacterId.None;
    }

    public static ViewerStanding ReadViewer(WorldSnapshot snapshot)
    {
        if (!s_available || s_snapViewer is null || s_viewerSeatId is null || s_viewerFaction is null)
            return ViewerStanding.SinglePlayer;

        var viewer = s_snapViewer.GetValue(snapshot);
        if (viewer is null) return ViewerStanding.SinglePlayer;
        int seatId = (int)s_viewerSeatId.GetValue(viewer)!;
        int faction = (int)s_viewerFaction.GetValue(viewer)!;
        byte mode = s_viewerMode is not null ? Convert.ToByte(s_viewerMode.GetValue(viewer)) : (byte)0;
        byte role = seatId == 0 ? (byte)2 : (byte)0; // 2 = Owner, 1 = Leader, 0 = Member
        int present = 0;
        if (s_snapPlayers?.GetValue(snapshot) is IEnumerable players && s_listingSeat is not null && s_listingAway is not null && s_listingRole is not null)
        {
            foreach (var p in players)
            {
                if (!(bool)s_listingAway.GetValue(p)!) present++;
                if ((int)s_listingSeat.GetValue(p)! == seatId) role = Convert.ToByte(s_listingRole.GetValue(p));
            }
        }
        if (present == 0) present = 1;
        return new ViewerStanding(seatId, faction, mode, role, present);
    }

    public static byte[]? FindModExtraPayload(WorldSnapshot snapshot, string key)
    {
        if (!s_available || s_snapModExtras is null || s_blobKey is null || s_blobPayload is null) return null;
        if (s_snapModExtras.GetValue(snapshot) is not IEnumerable blobs) return null;
        foreach (var b in blobs)
        {
            if ((string)s_blobKey.GetValue(b)! == key)
                return (byte[])s_blobPayload.GetValue(b)!;
        }
        return null;
    }

    #region Dynamic codec registration for 0.27.1+ (zero-cost no-op on 0.27.0)

    static ModuleBuilder GetDynModule()
    {
        if (s_dynMod is not null) return s_dynMod;
        var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Fiefdom.MpCodecs.Dynamic"), AssemblyBuilderAccess.Run);
        s_dynMod = ab.DefineDynamicModule("Main");
        return s_dynMod;
    }

    /// <summary>
    /// Registers <paramref name="codec"/> with <c>ModContext.RegisterSnapshotExtra</c> when running on MeitouClient 0.27.1+.
    /// </summary>
    public static bool TryRegisterSnapshotExtra(ModContext context, string name, FiefdomViewCodec codec)
    {
        var sim = typeof(World).Assembly;
        var ifaceOpen = sim.GetType("Meitou.Simulation.Network.ISnapshotExtraCodec`1");
        var regOpen = typeof(ModContext).GetMethod("RegisterSnapshotExtra");
        if (ifaceOpen is null || regOpen is null) return false;

        lock (s_emitLock)
        {
            var iface = ifaceOpen.MakeGenericType(typeof(FiefdomView));
            var mod = GetDynModule();
            var tb = mod.DefineType($"Fiefdom.ViewCodecProxy_{++s_proxySerial}", TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), [iface]);
            var fCodec = tb.DefineField("_c", typeof(FiefdomViewCodec), FieldAttributes.Private | FieldAttributes.InitOnly);

            var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, [typeof(FiefdomViewCodec)]);
            var cil = ctor.GetILGenerator();
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Ldarg_1);
            cil.Emit(OpCodes.Stfld, fCodec);
            cil.Emit(OpCodes.Ret);

            var mWrite = tb.DefineMethod("Write", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
                typeof(void), [typeof(BinaryWriter), typeof(FiefdomView)]);
            var wil = mWrite.GetILGenerator();
            wil.Emit(OpCodes.Ldarg_0);
            wil.Emit(OpCodes.Ldfld, fCodec);
            wil.Emit(OpCodes.Ldarg_1);
            wil.Emit(OpCodes.Ldarg_2);
            wil.Emit(OpCodes.Callvirt, typeof(FiefdomViewCodec).GetMethod(nameof(FiefdomViewCodec.Write))!);
            wil.Emit(OpCodes.Ret);
            tb.DefineMethodOverride(mWrite, iface.GetMethod("Write")!);

            var mRead = tb.DefineMethod("Read", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
                typeof(FiefdomView), [typeof(BinaryReader)]);
            var ril = mRead.GetILGenerator();
            ril.Emit(OpCodes.Ldarg_0);
            ril.Emit(OpCodes.Ldfld, fCodec);
            ril.Emit(OpCodes.Ldarg_1);
            ril.Emit(OpCodes.Callvirt, typeof(FiefdomViewCodec).GetMethod(nameof(FiefdomViewCodec.Read))!);
            ril.Emit(OpCodes.Ret);
            tb.DefineMethodOverride(mRead, iface.GetMethod("Read")!);

            var proxy = Activator.CreateInstance(tb.CreateType()!, codec)!;
            regOpen.MakeGenericMethod(typeof(FiefdomView)).Invoke(context, [name, proxy]);
            return true;
        }
    }

    /// <summary>
    /// Registers a networked command <typeparamref name="T"/> with <c>ModContext.RegisterCommand</c> when running on MeitouClient 0.27.1+.
    /// </summary>
    public static bool TryRegisterCommand<T>(ModContext context, string name, Action<BinaryWriter, T> write, Func<BinaryReader, long, T> read,
        Func<World, T, bool> allow) where T : SimCommand
    {
        var sim = typeof(World).Assembly;
        var ifaceOpen = sim.GetType("Meitou.Simulation.Network.ICommandCodec`1");
        var regOpen = typeof(ModContext).GetMethod("RegisterCommand");
        if (ifaceOpen is null || regOpen is null) return false;

        lock (s_emitLock)
        {
            var iface = ifaceOpen.MakeGenericType(typeof(T));
            var mod = GetDynModule();
            var tb = mod.DefineType($"Fiefdom.CmdCodecProxy_{++s_proxySerial}", TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), [iface]);
            var fWrite = tb.DefineField("_w", typeof(Action<BinaryWriter, T>), FieldAttributes.Private | FieldAttributes.InitOnly);
            var fRead = tb.DefineField("_r", typeof(Func<BinaryReader, long, T>), FieldAttributes.Private | FieldAttributes.InitOnly);

            var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, [typeof(Action<BinaryWriter, T>), typeof(Func<BinaryReader, long, T>)]);
            var cil = ctor.GetILGenerator();
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Ldarg_1);
            cil.Emit(OpCodes.Stfld, fWrite);
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Ldarg_2);
            cil.Emit(OpCodes.Stfld, fRead);
            cil.Emit(OpCodes.Ret);

            var mWrite = tb.DefineMethod("Write", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
                typeof(void), [typeof(BinaryWriter), typeof(T)]);
            var wil = mWrite.GetILGenerator();
            wil.Emit(OpCodes.Ldarg_0);
            wil.Emit(OpCodes.Ldfld, fWrite);
            wil.Emit(OpCodes.Ldarg_1);
            wil.Emit(OpCodes.Ldarg_2);
            wil.Emit(OpCodes.Callvirt, typeof(Action<BinaryWriter, T>).GetMethod("Invoke")!);
            wil.Emit(OpCodes.Ret);
            tb.DefineMethodOverride(mWrite, iface.GetMethod("Write")!);

            var mRead = tb.DefineMethod("Read", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
                typeof(T), [typeof(BinaryReader), typeof(long)]);
            var ril = mRead.GetILGenerator();
            ril.Emit(OpCodes.Ldarg_0);
            ril.Emit(OpCodes.Ldfld, fRead);
            ril.Emit(OpCodes.Ldarg_1);
            ril.Emit(OpCodes.Ldarg_2);
            ril.Emit(OpCodes.Callvirt, typeof(Func<BinaryReader, long, T>).GetMethod("Invoke")!);
            ril.Emit(OpCodes.Ret);
            tb.DefineMethodOverride(mRead, iface.GetMethod("Read")!);

            var proxy = Activator.CreateInstance(tb.CreateType()!, write, read)!;
            regOpen.MakeGenericMethod(typeof(T)).Invoke(context, [name, proxy, allow]);
            return true;
        }
    }

    #endregion
}
