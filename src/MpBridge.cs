using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using Meitou.Data;
using Meitou.Data.Gameplay;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>
/// Runtime bridge to MeitouClient 0.27.1+ multiplayer APIs (<c>World.Players</c>, <c>PlayerFaction</c>, <c>PlayerSeat</c>, <c>FactionRoles</c>,
/// <c>WorldSnapshot.Viewer</c>, <c>WorldSnapshot.Players</c>, <c>WorldSnapshot.ModExtras</c>, <c>ModContext.RegisterCommand</c>, and
/// <c>ModContext.RegisterSnapshotExtra</c>). Keeps Fiefdom compiled against stable MeitouClient 0.27.0 so one DLL runs cleanly on both stable
/// single-player releases and multiplayer releases up to 0.44+. All reflection compiles into typed zero-allocation delegates once at startup.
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
    static readonly Func<World, int, bool>? s_isHumanFaction;
    static readonly Func<SimCommand, int>? s_getCmdSeat;
    static readonly Action<SimCommand, int>? s_setCmdSeat;
    static readonly Func<World, int>? s_seatCount;
    static readonly Func<World, IReadOnlyList<object>?>? s_getSeats;
    static readonly Func<World, SimCommand, object?>? s_getSeatOfCmd;
    static readonly Func<object, SeatInfo>? s_wrapSeat;
    static readonly Func<World, int, long>? s_getMoney;
    static readonly Action<World, int, long>? s_addMoney;
    static readonly Func<World, int, long, bool>? s_trySpendMoney;
    static readonly Action<World, int, string>? s_postFaction;
    static readonly Func<World, int, GameDatabase, Vector3, string, Squad?>? s_newSquad;
    static readonly Func<World, int, int>? s_cappedHeads;
    static readonly Func<World, int, int, int>? s_headCap;
    static readonly Func<World, int, int>? s_squadSizeCap;
    static readonly Func<World, int, List<Squad>>? s_ledSquads;
    static readonly Action<World, PopulationData, int, Squad, int>? s_dialogueJoin;
    static readonly Action<World, int, CharacterId>? s_removeFromSelections;
    static readonly Func<World, SimCommand, CharacterId>? s_firstSelectedForSeat;
    static readonly Func<WorldSnapshot, ViewerStanding>? s_readViewer;
    static readonly Func<WorldSnapshot, string, byte[]?>? s_findModExtra;

    static readonly object s_emitLock = new();
    static ModuleBuilder? s_dynMod;
    static int s_proxySerial;

    public static bool Available => s_available;

    static MpBridge()
    {
        var sim = typeof(World).Assembly;

        s_squadSizeCap = BuildStaticFunc<Func<World, int, int>>(
            typeof(SquadManagement).GetMethod("SquadSizeCap", BindingFlags.Public | BindingFlags.Static, [typeof(World), typeof(int)]));

        var cmdSeatProp = typeof(SimCommand).GetProperty("Seat", BindingFlags.Public | BindingFlags.Instance);
        if (cmdSeatProp is not null && cmdSeatProp.PropertyType == typeof(int))
        {
            if (cmdSeatProp.GetMethod is { } getter)
                s_getCmdSeat = (Func<SimCommand, int>)Delegate.CreateDelegate(typeof(Func<SimCommand, int>), getter);
            if (cmdSeatProp.SetMethod is { } setter)
                s_setCmdSeat = (Action<SimCommand, int>)Delegate.CreateDelegate(typeof(Action<SimCommand, int>), setter);
        }

        var dialogueType = sim.GetType("Meitou.Simulation.Dialogue.DialogueSystem");
        var joinMethod = dialogueType?.GetMethod("Join", BindingFlags.NonPublic | BindingFlags.Static,
            [typeof(World), typeof(PopulationData), typeof(int), typeof(Squad), typeof(int)]);
        s_dialogueJoin = BuildStaticFunc<Action<World, PopulationData, int, Squad, int>>(joinMethod);

        var worldPlayers = typeof(World).GetProperty("Players", BindingFlags.Public | BindingFlags.Instance);
        var pfType = sim.GetType("Meitou.Simulation.Player.PlayerFaction");
        var seatType = sim.GetType("Meitou.Simulation.Player.PlayerSeat");
        var rolesType = sim.GetType("Meitou.Simulation.Player.FactionRoles");
        var rosterType = worldPlayers?.PropertyType;

        if (worldPlayers is null || pfType is null || seatType is null || rolesType is null || rosterType is null || pfType.IsValueType || seatType.IsValueType)
        {
            s_available = false;
            return;
        }

        var rosterOf = rosterType.GetMethod("Of", [typeof(int)]);
        var rosterSeatOf = rosterType.GetMethod("SeatOf", [typeof(SimCommand)]);
        var rosterSeats = rosterType.GetProperty("Seats");
        var pfIndex = pfType.GetProperty("Index");
        var pfExists = pfType.GetProperty("Exists");
        var pfMoney = pfType.GetProperty("Money");
        var pfRoles = pfType.GetProperty("Roles");
        var rolesLeads = rolesType.GetMethod("Leads", [typeof(string)]);
        var rolesMayControl = rolesType.GetMethod("MayControl", [typeof(int), typeof(string)]);
        var seatId = seatType.GetProperty("Id");
        var seatFaction = seatType.GetProperty("Faction");
        var seatSquad = seatType.GetProperty("Squad");
        var seatSelection = seatType.GetProperty("Selection");
        var seatMemberKey = seatType.GetProperty("MemberKey");
        var seatName = seatType.GetProperty("Name");

        if (rosterOf is null || rosterSeatOf is null || pfIndex is null || pfExists is null || pfMoney is null || !pfMoney.CanWrite
            || pfRoles is null || rolesLeads is null || rolesMayControl is null
            || seatId is null || seatFaction is null || seatSquad is null || seatMemberKey is null || seatName is null)
        {
            s_available = false;
            return;
        }

        try
        {
            // Helper building an expression that resolves a live PlayerFaction (or null) from (worldParam, factionParam).
            Expression ResolveLivePf(ParameterExpression worldParam, ParameterExpression factionParam, ParameterExpression rosterVar, ParameterExpression pfVar)
            {
                var nullRoster = Expression.Constant(null, rosterType);
                var nullPf = Expression.Constant(null, pfType);
                return Expression.Block(
                    Expression.Assign(pfVar, nullPf),
                    Expression.IfThen(
                        Expression.GreaterThanOrEqual(factionParam, Expression.Constant(0)),
                        Expression.Block(
                            Expression.Assign(rosterVar, Expression.Property(worldParam, worldPlayers)),
                            Expression.IfThen(
                                Expression.NotEqual(rosterVar, nullRoster),
                                Expression.Block(
                                    Expression.Assign(pfVar, Expression.Call(rosterVar, rosterOf, factionParam)),
                                    Expression.IfThen(
                                        Expression.AndAlso(
                                            Expression.NotEqual(pfVar, nullPf),
                                            Expression.Not(Expression.Property(pfVar, pfExists))),
                                        Expression.Assign(pfVar, nullPf))))))
                );
            }

            // IsHumanFaction
            {
                var w = Expression.Parameter(typeof(World), "w");
                var f = Expression.Parameter(typeof(int), "f");
                var rVar = Expression.Variable(rosterType, "r");
                var pfVar = Expression.Variable(pfType, "pf");
                var body = Expression.Block([rVar, pfVar],
                    ResolveLivePf(w, f, rVar, pfVar),
                    Expression.NotEqual(pfVar, Expression.Constant(null, pfType)));
                s_isHumanFaction = Expression.Lambda<Func<World, int, bool>>(body, w, f).Compile();
            }

            // GetMoney
            {
                var w = Expression.Parameter(typeof(World), "w");
                var f = Expression.Parameter(typeof(int), "f");
                var rVar = Expression.Variable(rosterType, "r");
                var pfVar = Expression.Variable(pfType, "pf");
                var body = Expression.Block([rVar, pfVar],
                    ResolveLivePf(w, f, rVar, pfVar),
                    Expression.Condition(
                        Expression.NotEqual(pfVar, Expression.Constant(null, pfType)),
                        Expression.Property(pfVar, pfMoney),
                        Expression.Constant(0L)));
                s_getMoney = Expression.Lambda<Func<World, int, long>>(body, w, f).Compile();
            }

            // AddMoney
            {
                var w = Expression.Parameter(typeof(World), "w");
                var f = Expression.Parameter(typeof(int), "f");
                var d = Expression.Parameter(typeof(long), "d");
                var rVar = Expression.Variable(rosterType, "r");
                var pfVar = Expression.Variable(pfType, "pf");
                var body = Expression.Block([rVar, pfVar],
                    ResolveLivePf(w, f, rVar, pfVar),
                    Expression.IfThen(
                        Expression.NotEqual(pfVar, Expression.Constant(null, pfType)),
                        Expression.Assign(
                            Expression.Property(pfVar, pfMoney),
                            Expression.Add(Expression.Property(pfVar, pfMoney), d))));
                s_addMoney = Expression.Lambda<Action<World, int, long>>(body, w, f, d).Compile();
            }

            // TrySpendMoney
            {
                var w = Expression.Parameter(typeof(World), "w");
                var f = Expression.Parameter(typeof(int), "f");
                var amt = Expression.Parameter(typeof(long), "amt");
                var rVar = Expression.Variable(rosterType, "r");
                var pfVar = Expression.Variable(pfType, "pf");
                var curVar = Expression.Variable(typeof(long), "cur");
                var ret = Expression.Label(typeof(bool));
                var body = Expression.Block([rVar, pfVar, curVar],
                    ResolveLivePf(w, f, rVar, pfVar),
                    Expression.IfThen(
                        Expression.Equal(pfVar, Expression.Constant(null, pfType)),
                        Expression.Return(ret, Expression.Constant(false))),
                    Expression.Assign(curVar, Expression.Property(pfVar, pfMoney)),
                    Expression.IfThen(
                        Expression.LessThan(curVar, amt),
                        Expression.Return(ret, Expression.Constant(false))),
                    Expression.Assign(Expression.Property(pfVar, pfMoney), Expression.Subtract(curVar, amt)),
                    Expression.Label(ret, Expression.Constant(true)));
                s_trySpendMoney = Expression.Lambda<Func<World, int, long, bool>>(body, w, f, amt).Compile();
            }

            // PostMessage
            if (typeof(World).GetMethod("Post", [pfType, typeof(string)]) is { } worldPost)
            {
                var w = Expression.Parameter(typeof(World), "w");
                var f = Expression.Parameter(typeof(int), "f");
                var msg = Expression.Parameter(typeof(string), "msg");
                var rVar = Expression.Variable(rosterType, "r");
                var pfVar = Expression.Variable(pfType, "pf");
                var body = Expression.Block([rVar, pfVar],
                    ResolveLivePf(w, f, rVar, pfVar),
                    Expression.IfThenElse(
                        Expression.NotEqual(pfVar, Expression.Constant(null, pfType)),
                        Expression.Call(w, worldPost, pfVar, msg),
                        Expression.Call(w, typeof(World).GetMethod(nameof(World.Post), [typeof(string)])!, msg)));
                s_postFaction = Expression.Lambda<Action<World, int, string>>(body, w, f, msg).Compile();
            }

            // SquadManagement overloads taking PlayerFaction
            if (typeof(SquadManagement).GetMethod("NewSquad", [typeof(World), pfType, typeof(GameDatabase), typeof(Vector3), typeof(string), typeof(string)]) is { } sqNew)
            {
                var w = Expression.Parameter(typeof(World), "w");
                var f = Expression.Parameter(typeof(int), "f");
                var db = Expression.Parameter(typeof(GameDatabase), "db");
                var at = Expression.Parameter(typeof(Vector3), "at");
                var fn = Expression.Parameter(typeof(string), "fn");
                var rVar = Expression.Variable(rosterType, "r");
                var pfVar = Expression.Variable(pfType, "pf");
                var body = Expression.Block([rVar, pfVar],
                    ResolveLivePf(w, f, rVar, pfVar),
                    Expression.Condition(
                        Expression.NotEqual(pfVar, Expression.Constant(null, pfType)),
                        Expression.Call(sqNew, w, pfVar, db, at, fn, Expression.Constant(null, typeof(string))),
                        Expression.Constant(null, typeof(Squad))));
                s_newSquad = Expression.Lambda<Func<World, int, GameDatabase, Vector3, string, Squad?>>(body, w, f, db, at, fn).Compile();
            }

            if (typeof(SquadManagement).GetMethod("CappedHeads", [typeof(World), pfType]) is { } sqCapped)
            {
                var w = Expression.Parameter(typeof(World), "w");
                var f = Expression.Parameter(typeof(int), "f");
                var rVar = Expression.Variable(rosterType, "r");
                var pfVar = Expression.Variable(pfType, "pf");
                var body = Expression.Block([rVar, pfVar],
                    ResolveLivePf(w, f, rVar, pfVar),
                    Expression.Condition(
                        Expression.NotEqual(pfVar, Expression.Constant(null, pfType)),
                        Expression.Call(sqCapped, w, pfVar),
                        Expression.Constant(0)));
                s_cappedHeads = Expression.Lambda<Func<World, int, int>>(body, w, f).Compile();
            }

            if (typeof(SquadManagement).GetMethod("HeadCap", [typeof(World), pfType, typeof(int)]) is { } sqHeadCap)
            {
                var w = Expression.Parameter(typeof(World), "w");
                var f = Expression.Parameter(typeof(int), "f");
                var cap = Expression.Parameter(typeof(int), "cap");
                var rVar = Expression.Variable(rosterType, "r");
                var pfVar = Expression.Variable(pfType, "pf");
                var body = Expression.Block([rVar, pfVar],
                    ResolveLivePf(w, f, rVar, pfVar),
                    Expression.Condition(
                        Expression.NotEqual(pfVar, Expression.Constant(null, pfType)),
                        Expression.Call(sqHeadCap, w, pfVar, cap),
                        cap));
                s_headCap = Expression.Lambda<Func<World, int, int, int>>(body, w, f, cap).Compile();
            }

            if (typeof(SquadManagement).GetMethod("LedSquads", [typeof(World), pfType]) is { } sqLed)
            {
                var w = Expression.Parameter(typeof(World), "w");
                var f = Expression.Parameter(typeof(int), "f");
                var rVar = Expression.Variable(rosterType, "r");
                var pfVar = Expression.Variable(pfType, "pf");
                var emptyCtor = typeof(List<Squad>).GetConstructor(Type.EmptyTypes)!;
                var body = Expression.Block([rVar, pfVar],
                    ResolveLivePf(w, f, rVar, pfVar),
                    Expression.Condition(
                        Expression.NotEqual(pfVar, Expression.Constant(null, pfType)),
                        Expression.Call(sqLed, w, pfVar),
                        Expression.New(emptyCtor)));
                s_ledSquads = Expression.Lambda<Func<World, int, List<Squad>>>(body, w, f).Compile();
            }

            // Seats accessors & WrapSeat
            if (rosterSeats is not null && typeof(IReadOnlyList<object>).IsAssignableFrom(rosterSeats.PropertyType))
            {
                var w = Expression.Parameter(typeof(World), "w");
                var rVar = Expression.Variable(rosterType, "r");
                s_getSeats = Expression.Lambda<Func<World, IReadOnlyList<object>?>>(
                    Expression.Block([rVar],
                        Expression.Assign(rVar, Expression.Property(w, worldPlayers)),
                        Expression.Condition(
                            Expression.NotEqual(rVar, Expression.Constant(null, rosterType)),
                            Expression.Convert(Expression.Property(rVar, rosterSeats), typeof(IReadOnlyList<object>)),
                            Expression.Constant(null, typeof(IReadOnlyList<object>)))),
                    w).Compile();

                var countProp = typeof(IReadOnlyCollection<object>).GetProperty(nameof(IReadOnlyCollection<object>.Count))!;
                var seatsVar = Expression.Variable(typeof(IReadOnlyList<object>), "seats");
                s_seatCount = Expression.Lambda<Func<World, int>>(
                    Expression.Block([rVar, seatsVar],
                        Expression.Assign(rVar, Expression.Property(w, worldPlayers)),
                        Expression.Condition(
                            Expression.AndAlso(
                                Expression.NotEqual(rVar, Expression.Constant(null, rosterType)),
                                Expression.NotEqual(
                                    Expression.Assign(seatsVar, Expression.Convert(Expression.Property(rVar, rosterSeats), typeof(IReadOnlyList<object>))),
                                    Expression.Constant(null, typeof(IReadOnlyList<object>)))),
                            Expression.Property(seatsVar, countProp),
                            Expression.Constant(1))),
                    w).Compile();
            }

            // SeatOf(command)
            {
                var w = Expression.Parameter(typeof(World), "w");
                var c = Expression.Parameter(typeof(SimCommand), "c");
                var rVar = Expression.Variable(rosterType, "r");
                s_getSeatOfCmd = Expression.Lambda<Func<World, SimCommand, object?>>(
                    Expression.Block([rVar],
                        Expression.Assign(rVar, Expression.Property(w, worldPlayers)),
                        Expression.Condition(
                            Expression.NotEqual(rVar, Expression.Constant(null, rosterType)),
                            Expression.Convert(Expression.Call(rVar, rosterSeatOf, c), typeof(object)),
                            Expression.Constant(null, typeof(object)))),
                    w, c).Compile();
            }

            // MayControl helper for non-host seats + WrapSeat
            {
                var pfObjParam = Expression.Parameter(typeof(object), "pfObj");
                var sqParam = Expression.Parameter(typeof(int), "sq");
                var keyParam = Expression.Parameter(typeof(string), "key");
                var pfCastVar = Expression.Variable(pfType, "pfc");
                var rolesVar = Expression.Variable(rolesType, "rl");
                var mayControlFn = Expression.Lambda<Func<object?, int, string, bool>>(
                    Expression.Block([pfCastVar, rolesVar],
                        Expression.Condition(
                            Expression.OrElse(
                                Expression.Equal(pfObjParam, Expression.Constant(null, typeof(object))),
                                Expression.Equal(keyParam, Expression.Constant("", typeof(string)))),
                            Expression.Constant(false),
                            Expression.Block(
                                Expression.Assign(pfCastVar, Expression.Convert(pfObjParam, pfType)),
                                Expression.Assign(rolesVar, Expression.Property(pfCastVar, pfRoles)),
                                Expression.Condition(
                                    Expression.NotEqual(rolesVar, Expression.Constant(null, rolesType)),
                                    Expression.Call(rolesVar, rolesMayControl, sqParam, keyParam),
                                    Expression.Constant(false))))),
                    pfObjParam, sqParam, keyParam).Compile();

                var seatObjParam = Expression.Parameter(typeof(object), "seatObj");
                var sVar = Expression.Variable(seatType, "s");
                var pfVar = Expression.Variable(pfType, "pf");
                var sRolesVar = Expression.Variable(rolesType, "srl");
                var idVar = Expression.Variable(typeof(int), "id");
                var keyVar = Expression.Variable(typeof(string), "key");
                var nameVar = Expression.Variable(typeof(string), "nm");
                var leadsVar = Expression.Variable(typeof(bool), "leads");
                var makeInfo = typeof(MpBridge).GetMethod(nameof(MakeSeatInfo), BindingFlags.NonPublic | BindingFlags.Static)!;
                var emptyStr = Expression.Constant("", typeof(string));

                var wrapBody = Expression.Block([sVar, pfVar, sRolesVar, idVar, keyVar, nameVar, leadsVar],
                    Expression.Assign(sVar, Expression.Convert(seatObjParam, seatType)),
                    Expression.Assign(pfVar, Expression.Property(sVar, seatFaction)),
                    Expression.Assign(idVar, Expression.Property(sVar, seatId)),
                    Expression.Assign(keyVar, Expression.Coalesce(Expression.Property(sVar, seatMemberKey), emptyStr)),
                    Expression.Assign(nameVar, Expression.Coalesce(Expression.Property(sVar, seatName), emptyStr)),
                    Expression.IfThenElse(
                        Expression.Equal(pfVar, Expression.Constant(null, pfType)),
                        Expression.Assign(leadsVar, Expression.Constant(false)),
                        Expression.Block(
                            Expression.Assign(sRolesVar, Expression.Property(pfVar, pfRoles)),
                            Expression.Assign(leadsVar,
                                Expression.OrElse(
                                    Expression.Equal(idVar, Expression.Constant(0)),
                                    Expression.AndAlso(
                                        Expression.NotEqual(sRolesVar, Expression.Constant(null, rolesType)),
                                        Expression.AndAlso(
                                            Expression.NotEqual(keyVar, emptyStr),
                                            Expression.Call(sRolesVar, rolesLeads, keyVar))))))),
                    Expression.Call(makeInfo,
                        idVar,
                        Expression.Condition(Expression.NotEqual(pfVar, Expression.Constant(null, pfType)), Expression.Property(pfVar, pfIndex), Expression.Constant(-1)),
                        Expression.Condition(Expression.NotEqual(pfVar, Expression.Constant(null, pfType)), Expression.Property(pfVar, pfExists), Expression.Constant(false)),
                        Expression.Property(sVar, seatSquad),
                        keyVar,
                        nameVar,
                        leadsVar,
                        Expression.Convert(pfVar, typeof(object)),
                        Expression.Constant(mayControlFn)));
                s_wrapSeat = Expression.Lambda<Func<object, SeatInfo>>(wrapBody, seatObjParam).Compile();
            }

            // Selection helpers
            if (seatSelection is not null && seatSelection.PropertyType == typeof(List<CharacterId>))
            {
                // FirstSelectedForSeat
                var w = Expression.Parameter(typeof(World), "w");
                var c = Expression.Parameter(typeof(SimCommand), "c");
                var rVar = Expression.Variable(rosterType, "r");
                var sVar = Expression.Variable(seatType, "s");
                var selVar = Expression.Variable(typeof(List<CharacterId>), "sel");
                var ret = Expression.Label(typeof(CharacterId));
                var countProp = typeof(List<CharacterId>).GetProperty(nameof(List<CharacterId>.Count))!;
                var itemMethod = typeof(List<CharacterId>).GetMethod("get_Item", [typeof(int)])!;

                s_firstSelectedForSeat = Expression.Lambda<Func<World, SimCommand, CharacterId>>(
                    Expression.Block([rVar, sVar, selVar],
                        Expression.Assign(rVar, Expression.Property(w, worldPlayers)),
                        Expression.IfThen(
                            Expression.NotEqual(rVar, Expression.Constant(null, rosterType)),
                            Expression.Block(
                                Expression.Assign(sVar, Expression.Call(rVar, rosterSeatOf, c)),
                                Expression.IfThen(
                                    Expression.NotEqual(sVar, Expression.Constant(null, seatType)),
                                    Expression.Block(
                                        Expression.Assign(selVar, Expression.Property(sVar, seatSelection)),
                                        Expression.IfThen(
                                            Expression.AndAlso(
                                                Expression.NotEqual(selVar, Expression.Constant(null, typeof(List<CharacterId>))),
                                                Expression.GreaterThan(Expression.Property(selVar, countProp), Expression.Constant(0))),
                                            Expression.Return(ret, Expression.Call(selVar, itemMethod, Expression.Constant(0)))))))),
                        Expression.Label(ret, Expression.Constant(CharacterId.None))),
                    w, c).Compile();

                // RemoveFromSelections
                if (s_getSeats is not null)
                {
                    var f = Expression.Parameter(typeof(int), "f");
                    var ch = Expression.Parameter(typeof(CharacterId), "ch");
                    var seatsVar = Expression.Variable(typeof(IReadOnlyList<object>), "seats");
                    var iVar = Expression.Variable(typeof(int), "i");
                    var nVar = Expression.Variable(typeof(int), "n");
                    var removeMethod = typeof(List<CharacterId>).GetMethod(nameof(List<CharacterId>.Remove), [typeof(CharacterId)])!;
                    var seatsCount = typeof(IReadOnlyCollection<object>).GetProperty(nameof(IReadOnlyCollection<object>.Count))!;
                    var seatsItem = typeof(IReadOnlyList<object>).GetMethod("get_Item", [typeof(int)])!;
                    var brk = Expression.Label("brk");

                    s_removeFromSelections = Expression.Lambda<Action<World, int, CharacterId>>(
                        Expression.Block([seatsVar, iVar, nVar, sVar, selVar],
                            Expression.Assign(seatsVar, Expression.Invoke(Expression.Constant(s_getSeats), w)),
                            Expression.IfThenElse(
                                Expression.Equal(seatsVar, Expression.Constant(null, typeof(IReadOnlyList<object>))),
                                Expression.Call(
                                    Expression.Property(Expression.Property(w, nameof(World.Player)), nameof(Meitou.Simulation.Player.PlayerState.Selection)),
                                    removeMethod, ch),
                                Expression.Block(
                                    Expression.Assign(iVar, Expression.Constant(0)),
                                    Expression.Assign(nVar, Expression.Property(seatsVar, seatsCount)),
                                    Expression.Loop(
                                        Expression.IfThenElse(
                                            Expression.LessThan(iVar, nVar),
                                            Expression.Block(
                                                Expression.Assign(sVar, Expression.Convert(Expression.Call(seatsVar, seatsItem, iVar), seatType)),
                                                Expression.IfThen(
                                                    Expression.AndAlso(
                                                        Expression.NotEqual(sVar, Expression.Constant(null, seatType)),
                                                        Expression.Equal(Expression.Property(Expression.Property(sVar, seatFaction), pfIndex), f)),
                                                    Expression.Block(
                                                        Expression.Assign(selVar, Expression.Property(sVar, seatSelection)),
                                                        Expression.IfThen(
                                                            Expression.NotEqual(selVar, Expression.Constant(null, typeof(List<CharacterId>))),
                                                            Expression.Call(selVar, removeMethod, ch)))),
                                                Expression.PostIncrementAssign(iVar)),
                                            Expression.Break(brk)),
                                        brk)))),
                        w, f, ch).Compile();
                }
            }

            s_readViewer = BuildReadViewer(sim);
            s_findModExtra = BuildFindModExtra(sim);
            s_available = s_isHumanFaction is not null && s_getMoney is not null && s_trySpendMoney is not null && s_wrapSeat is not null;
        }
        catch
        {
            s_available = false;
        }
    }

    static TDelegate? BuildStaticFunc<TDelegate>(MethodInfo? method) where TDelegate : class, Delegate
    {
        if (method is null) return null;
        try { return (TDelegate)Delegate.CreateDelegate(typeof(TDelegate), method); }
        catch { return null; }
    }

    static SeatInfo MakeSeatInfo(int id, int fIdx, bool exists, int squad, string key, string name, bool leads,
        object? pf, Func<object?, int, string, bool> mayControlFn)
    {
        Func<int, bool> mayControl = pf is null
            ? static _ => false
            : id == 0
                ? static _ => true
                : sqId => mayControlFn(pf, sqId, key);
        return new SeatInfo(id, fIdx, exists, squad, key, name, leads, mayControl);
    }

    /// <summary>
    /// Compiles a zero-boxing, zero-reflection per-frame reader for <see cref="WorldSnapshot.Viewer"/> and <see cref="WorldSnapshot.Players"/>.
    /// Indexes <c>IReadOnlyList&lt;SeatListing&gt;</c> directly so <c>SeatListing</c> structs are never boxed.
    /// </summary>
    static Func<WorldSnapshot, ViewerStanding>? BuildReadViewer(Assembly sim)
    {
        try
        {
            var snapViewer = typeof(WorldSnapshot).GetProperty("Viewer", BindingFlags.Public | BindingFlags.Instance);
            if (snapViewer is null || snapViewer.PropertyType.IsValueType) return null;
            var vt = snapViewer.PropertyType;
            var viewerSeatId = vt.GetProperty("SeatId", BindingFlags.Public | BindingFlags.Instance);
            var viewerFaction = vt.GetProperty("Faction", BindingFlags.Public | BindingFlags.Instance);
            var viewerMode = vt.GetProperty("Mode", BindingFlags.Public | BindingFlags.Instance);
            if (viewerSeatId is null || viewerFaction is null) return null;

            var snapParam = Expression.Parameter(typeof(WorldSnapshot), "snap");
            var viewerVar = Expression.Variable(vt, "viewer");
            var seatIdVar = Expression.Variable(typeof(int), "seatId");
            var factionVar = Expression.Variable(typeof(int), "faction");
            var modeVar = Expression.Variable(typeof(byte), "mode");
            var roleVar = Expression.Variable(typeof(byte), "role");
            var presentVar = Expression.Variable(typeof(int), "present");
            var ret = Expression.Label(typeof(ViewerStanding));

            var vars = new List<ParameterExpression> { viewerVar, seatIdVar, factionVar, modeVar, roleVar, presentVar };
            var stmts = new List<Expression>
            {
                Expression.Assign(viewerVar, Expression.Property(snapParam, snapViewer)),
                Expression.IfThen(
                    Expression.Equal(viewerVar, Expression.Constant(null, vt)),
                    Expression.Return(ret, Expression.Constant(ViewerStanding.SinglePlayer))),
                Expression.Assign(seatIdVar, Expression.Property(viewerVar, viewerSeatId)),
                Expression.Assign(factionVar, Expression.Property(viewerVar, viewerFaction)),
                Expression.Assign(modeVar, viewerMode is not null
                    ? Expression.Convert(Expression.Property(viewerVar, viewerMode), typeof(byte))
                    : Expression.Constant((byte)0)),
                Expression.Assign(roleVar, Expression.Condition(
                    Expression.Equal(seatIdVar, Expression.Constant(0)),
                    Expression.Constant((byte)2),
                    Expression.Constant((byte)0))),
                Expression.Assign(presentVar, Expression.Constant(0)),
            };

            var snapPlayers = typeof(WorldSnapshot).GetProperty("Players", BindingFlags.Public | BindingFlags.Instance);
            var listingType = sim.GetType("Meitou.Simulation.Factions.SeatListing");
            if (snapPlayers is not null && listingType is not null)
            {
                var roListType = typeof(IReadOnlyList<>).MakeGenericType(listingType);
                var roCollType = typeof(IReadOnlyCollection<>).MakeGenericType(listingType);
                var listingSeat = listingType.GetProperty("Seat", BindingFlags.Public | BindingFlags.Instance);
                var listingAway = listingType.GetProperty("Away", BindingFlags.Public | BindingFlags.Instance);
                var listingRole = listingType.GetProperty("Role", BindingFlags.Public | BindingFlags.Instance);
                if (roListType.IsAssignableFrom(snapPlayers.PropertyType)
                    && listingSeat is not null && listingAway is not null && listingRole is not null)
                {
                    var playersVar = Expression.Variable(roListType, "players");
                    var iVar = Expression.Variable(typeof(int), "i");
                    var nVar = Expression.Variable(typeof(int), "n");
                    var itemVar = Expression.Variable(listingType, "item");
                    var brk = Expression.Label("brkPlayers");
                    vars.AddRange([playersVar, iVar, nVar, itemVar]);

                    var countProp = roCollType.GetProperty("Count")!;
                    var itemGetter = roListType.GetMethod("get_Item", [typeof(int)])!;

                    stmts.Add(Expression.Assign(playersVar, Expression.Convert(Expression.Property(snapParam, snapPlayers), roListType)));
                    stmts.Add(Expression.IfThen(
                        Expression.NotEqual(playersVar, Expression.Constant(null, roListType)),
                        Expression.Block(
                            Expression.Assign(iVar, Expression.Constant(0)),
                            Expression.Assign(nVar, Expression.Property(Expression.Convert(playersVar, roCollType), countProp)),
                            Expression.Loop(
                                Expression.IfThenElse(
                                    Expression.LessThan(iVar, nVar),
                                    Expression.Block(
                                        Expression.Assign(itemVar, Expression.Call(playersVar, itemGetter, iVar)),
                                        Expression.IfThen(
                                            Expression.Not(Expression.Property(itemVar, listingAway)),
                                            Expression.PostIncrementAssign(presentVar)),
                                        Expression.IfThen(
                                            Expression.Equal(Expression.Property(itemVar, listingSeat), seatIdVar),
                                            Expression.Assign(roleVar, Expression.Convert(Expression.Property(itemVar, listingRole), typeof(byte)))),
                                        Expression.PostIncrementAssign(iVar)),
                                    Expression.Break(brk)),
                                brk))));
                }
            }

            var ctor = typeof(ViewerStanding).GetConstructor([typeof(int), typeof(int), typeof(byte), typeof(byte), typeof(int)])!;
            stmts.Add(Expression.IfThen(
                Expression.Equal(presentVar, Expression.Constant(0)),
                Expression.Assign(presentVar, Expression.Constant(1))));
            stmts.Add(Expression.Label(ret, Expression.New(ctor, seatIdVar, factionVar, modeVar, roleVar, presentVar)));

            return Expression.Lambda<Func<WorldSnapshot, ViewerStanding>>(Expression.Block(vars, stmts), snapParam).Compile();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Compiles a zero-allocation per-frame lookup for <see cref="WorldSnapshot.ModExtras"/>.
    /// </summary>
    static Func<WorldSnapshot, string, byte[]?>? BuildFindModExtra(Assembly sim)
    {
        try
        {
            var snapExtras = typeof(WorldSnapshot).GetProperty("ModExtras", BindingFlags.Public | BindingFlags.Instance);
            var blobType = sim.GetType("Meitou.Simulation.Network.ModExtraBlob");
            if (snapExtras is null || blobType is null) return null;
            var roListType = typeof(IReadOnlyList<>).MakeGenericType(blobType);
            var roCollType = typeof(IReadOnlyCollection<>).MakeGenericType(blobType);
            var blobKey = blobType.GetProperty("Key", BindingFlags.Public | BindingFlags.Instance);
            var blobPayload = blobType.GetProperty("Payload", BindingFlags.Public | BindingFlags.Instance);
            if (!roListType.IsAssignableFrom(snapExtras.PropertyType) || blobKey is null || blobPayload is null) return null;

            var snapParam = Expression.Parameter(typeof(WorldSnapshot), "snap");
            var keyParam = Expression.Parameter(typeof(string), "key");
            var listVar = Expression.Variable(roListType, "list");
            var iVar = Expression.Variable(typeof(int), "i");
            var nVar = Expression.Variable(typeof(int), "n");
            var blobVar = Expression.Variable(blobType, "blob");
            var ret = Expression.Label(typeof(byte[]));
            var brk = Expression.Label("brkBlobs");
            var countProp = roCollType.GetProperty("Count")!;
            var itemGetter = roListType.GetMethod("get_Item", [typeof(int)])!;
            var strEquals = typeof(string).GetMethod(nameof(string.Equals), [typeof(string), typeof(string), typeof(StringComparison)])!;

            Expression itemMatches = blobType.IsValueType
                ? Expression.Call(strEquals, Expression.Property(blobVar, blobKey), keyParam, Expression.Constant(StringComparison.Ordinal))
                : Expression.AndAlso(
                    Expression.NotEqual(blobVar, Expression.Constant(null, blobType)),
                    Expression.Call(strEquals, Expression.Property(blobVar, blobKey), keyParam, Expression.Constant(StringComparison.Ordinal)));

            var body = Expression.Block([listVar, iVar, nVar, blobVar],
                Expression.Assign(listVar, Expression.Convert(Expression.Property(snapParam, snapExtras), roListType)),
                Expression.IfThen(
                    Expression.NotEqual(listVar, Expression.Constant(null, roListType)),
                    Expression.Block(
                        Expression.Assign(iVar, Expression.Constant(0)),
                        Expression.Assign(nVar, Expression.Property(Expression.Convert(listVar, roCollType), countProp)),
                        Expression.Loop(
                            Expression.IfThenElse(
                                Expression.LessThan(iVar, nVar),
                                Expression.Block(
                                    Expression.Assign(blobVar, Expression.Call(listVar, itemGetter, iVar)),
                                    Expression.IfThen(
                                        itemMatches,
                                        Expression.Return(ret, Expression.Property(blobVar, blobPayload))),
                                    Expression.PostIncrementAssign(iVar)),
                                Expression.Break(brk)),
                            brk))),
                Expression.Label(ret, Expression.Constant(null, typeof(byte[]))));

            return Expression.Lambda<Func<WorldSnapshot, string, byte[]?>>(body, snapParam, keyParam).Compile();
        }
        catch
        {
            return null;
        }
    }

    public static bool IsHumanFaction(World world, int factionIndex) =>
        s_available ? s_isHumanFaction!(world, factionIndex) : factionIndex == world.Player.Faction;

    public static int CommandSeat(SimCommand command) =>
        s_getCmdSeat is not null ? s_getCmdSeat(command) : 0;

    /// <summary>
    /// Stamps <see cref="SimCommand.Seat"/> on a command (a no-op on MeitouClient 0.27.0 where <c>Seat</c> does not exist).
    /// </summary>
    public static void SetCommandSeat(SimCommand command, int seatId)
    {
        if (s_setCmdSeat is not null && seatId > 0)
            s_setCmdSeat(command, seatId);
    }

    /// <summary>
    /// Picks a seat id belonging to <paramref name="factionIndex"/> that may control <paramref name="squadA"/> and
    /// <paramref name="squadB"/> (when non-negative), preferring <paramref name="preferredSeat"/> and then a faction leader.
    /// Returns 0 on single-player 0.27.0 or if no seat exists for that faction.
    /// </summary>
    public static int SeatIdForFaction(World world, int factionIndex, int squadA = -1, int squadB = -1, int preferredSeat = -1)
    {
        if (!s_available || s_getSeats is null || s_getSeats(world) is not { } seats)
            return 0;

        int fallbackAny = -1;
        int fallbackLeader = -1;
        int controlAny = -1;
        int controlLeader = -1;

        for (int i = 0, n = seats.Count; i < n; i++)
        {
            var raw = seats[i];
            if (raw is null) continue;
            var info = s_wrapSeat!(raw);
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

    public static int SeatCount(World world) =>
        s_available && s_seatCount is not null ? s_seatCount(world) : 1;

    public static SeatInfo? TrySeatOf(World world, SimCommand command)
    {
        if (!s_available)
            return new SeatInfo(0, world.Player.Faction, true, world.Player.Squad, "seat:0", "Player", true, static _ => true);

        var seat = s_getSeatOfCmd?.Invoke(world, command);
        return seat is null ? null : s_wrapSeat!(seat);
    }

    public static SeatInfo SeatOfOrHost(World world, SimCommand? command)
    {
        if (!s_available)
            return new SeatInfo(0, world.Player.Faction, true, world.Player.Squad, "seat:0", "Player", true, static _ => true);

        if (command is not null && TrySeatOf(world, command) is { } found) return found;
        if (s_getSeats?.Invoke(world) is { Count: > 0 } seats && seats[0] is { } host)
            return s_wrapSeat!(host);
        return new SeatInfo(0, world.Player.Faction, true, world.Player.Squad, "seat:0", "Player", true, static _ => true);
    }

    public static long GetMoney(World world, int factionIndex) =>
        s_available ? s_getMoney!(world, factionIndex) : world.Player.Money;

    public static void AddMoney(World world, int factionIndex, long delta)
    {
        if (delta == 0) return;
        if (!s_available) { world.Player.Money += delta; return; }
        s_addMoney!(world, factionIndex, delta);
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
        return s_trySpendMoney!(world, factionIndex, amount);
    }

    public static void PostMessage(World world, int factionIndex, string message)
    {
        if (s_available && s_postFaction is not null)
            s_postFaction(world, factionIndex, message);
        else
            world.Post(message);
    }

    public static Squad? NewSquad(World world, int factionIndex, GameDatabase db, Vector3 at, string factionName) =>
        s_available && s_newSquad is not null
            ? s_newSquad(world, factionIndex, db, at, factionName)
            : SquadManagement.NewSquad(world, db, at, factionName);

    public static int CappedHeads(World world, int factionIndex) =>
        s_available && s_cappedHeads is not null
            ? s_cappedHeads(world, factionIndex)
            : SquadManagement.CappedHeads(world);

    /// <summary>
    /// The effective maximum faction size for <paramref name="factionIndex"/>: MeitouClient's Advanced Settings override
    /// (<c>BodyOptions.MaxFactionSize</c>) when set, else <c>GameConstants.MaxFactionSize</c>, further passed through
    /// <c>SquadManagement.HeadCap</c> on multiplayer servers.
    /// </summary>
    public static int MaxFactionSize(World world, int factionIndex, PopulationData data)
    {
        int cap = data.BodyOptions.MaxFactionSize
            ?? GameConstants.FromDatabase(data.Db).MaxFactionSize;
        return s_available && s_headCap is not null ? s_headCap(world, factionIndex, cap) : cap;
    }

    /// <summary>
    /// The base maximum squad size: MeitouClient's Advanced Settings override (<c>BodyOptions.MaxSquadSize</c>) when set,
    /// else <c>GameConstants.MaxSquadSize</c>.
    /// </summary>
    public static int MaxSquadSize(PopulationData data) =>
        data.BodyOptions.MaxSquadSize
            ?? GameConstants.FromDatabase(data.Db).MaxSquadSize;

    /// <summary>
    /// The effective maximum squad size in <paramref name="world"/>, applying <c>SquadManagement.SquadSizeCap</c> server scaling when present.
    /// </summary>
    public static int MaxSquadSize(World world, PopulationData data)
    {
        int cap = MaxSquadSize(data);
        return s_squadSizeCap is not null ? s_squadSizeCap(world, cap) : cap;
    }

    public static List<Squad> LedSquads(World world, int factionIndex) =>
        s_available && s_ledSquads is not null
            ? s_ledSquads(world, factionIndex)
            : SquadManagement.LedSquads(world);

    /// <summary>
    /// Recruits a living free NPC into <paramref name="squad"/>. Tries <see cref="PopulationSystem.JoinPlayerSquad"/> first; on MeitouClient
    /// builds where <c>JoinPlayerSquad</c> still checks only faction 0's squads, falls back to the engine's internal <c>DialogueSystem.Join</c>
    /// for multiplayer clan squads with the exact same safety and cap checks.
    /// </summary>
    public static bool JoinPlayerSquad(
        World world,
        PopulationSystem population,
        PopulationData data,
        CharacterId character,
        Squad squad)
    {
        if (population.JoinPlayerSquad(world, character, squad.Id)) return true;
        if (!s_available || s_dialogueJoin is null) return false;
        if (world.Characters.Phase == TablePhase.Parallel) return false;
        if (squad.Dead || squad.PlatoonId >= 0 || !IsHumanFaction(world, squad.Faction)) return false;

        var table = world.Characters;
        if (!table.TryResolveNext(character, out int slot)
            || table.Cold(slot) is not { IsPlayer: false, DiedTick: < 0, IsImprisoned: false } pre
            || IsHumanFaction(world, pre.Faction))
            return false;
        if (squad.Members.Count >= MaxSquadSize(world, data)) return false;
        if (!squad.Uncounted && CappedHeads(world, squad.Faction) >= MaxFactionSize(world, squad.Faction, data))
            return false;

        s_dialogueJoin(world, data, slot, squad, squad.Faction);
        return table.Cold(slot) is { } joined && joined.Faction == squad.Faction && joined.SquadId == squad.Id;
    }

    public static void RemoveFromSelections(World world, int factionIndex, CharacterId character)
    {
        if (s_available && s_removeFromSelections is not null)
            s_removeFromSelections(world, factionIndex, character);
        else
            world.Player.Selection.Remove(character);
    }

    public static CharacterId FirstSelectedForSeat(World world, SimCommand? command)
    {
        if (s_available && command is not null && s_firstSelectedForSeat is not null)
        {
            var found = s_firstSelectedForSeat(world, command);
            if (!found.IsNone) return found;
            if (CommandSeat(command) > 0) return CharacterId.None;
        }
        else if (command is not null && CommandSeat(command) > 0)
        {
            return CharacterId.None;
        }
        return world.Player.Selection.Count > 0 ? world.Player.Selection[0] : CharacterId.None;
    }

    public static ViewerStanding ReadViewer(WorldSnapshot snapshot) =>
        s_available && s_readViewer is not null ? s_readViewer(snapshot) : ViewerStanding.SinglePlayer;

    public static byte[]? FindModExtraPayload(WorldSnapshot snapshot, string key) =>
        s_available && s_findModExtra is not null ? s_findModExtra(snapshot, key) : null;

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
