using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>
/// Settler and visitor groups spawned so the call holds across game releases: <see cref="PopulationSystem.SpawnPlatoon"/> gains optional
/// parameters between releases (MeitouClient 0.22.2-nightly.20261124.2 added a member cap, and PR #2711 added unified <c>SpawnOptions</c> with
/// <c>AllowedRaces</c>), and a mod compiled against an older release calls a method the newer game no longer has, which stops the mod
/// (<c>MissingMethodException</c>). So the spawn goes through whichever overload the running game has: the <c>SpawnOptions</c> overload when
/// available (so <paramref name="allowedRaces"/> filters mixed-race squads at spawn time), else the widest legacy overload with parameters matched
/// by name. Compiled once at mod load; runs once per group sent.
/// </summary>
static class Spawns
{
    delegate int OptionsPlatoonInvoker(
        PopulationSystem population, World world, int faction, string templateId, int homeSite,
        Vector2 around, float minRadius, float maxRadius, long money, IReadOnlySet<string>? allowedRaces, bool? female);

    /// <summary>
    /// Compiled invoker for <c>PopulationSystem.SpawnPlatoon(..., SpawnOptions)</c> when the running MeitouClient provides
    /// <c>SpawnOptions.AllowedRaces</c> (PR #2711+); null on older builds.
    /// </summary>
    static readonly OptionsPlatoonInvoker? OptionsInvoker = BuildOptionsInvoker();

    /// <summary>
    /// The running game's widest legacy <see cref="PopulationSystem.SpawnPlatoon"/> overload (taking <c>long money</c>) and its parameters.
    /// </summary>
    static readonly (MethodInfo Method, ParameterInfo[] Parameters) Widest = FindLegacy();

    /// <summary>
    /// True when the running MeitouClient supports <c>SpawnOptions.AllowedRaces</c> on <see cref="PopulationSystem.SpawnPlatoon"/>.
    /// </summary>
    public static bool SupportsAllowedRaces => OptionsInvoker is not null;

    /// <summary>
    /// Spawns a platoon of <paramref name="templateId"/> for <paramref name="faction"/> between <paramref name="minRadius"/> and
    /// <paramref name="maxRadius"/> of <paramref name="around"/>, carrying <paramref name="money"/>; when <paramref name="allowedRaces"/> is
    /// non-empty and the running game supports <c>SpawnOptions.AllowedRaces</c>, narrows each member's race pool to those races at spawn time.
    /// Returns its platoon id, or -1 when no place was found.
    /// </summary>
    public static int Platoon(PopulationSystem population, World world, int faction, string templateId, int homeSite, Vector2 around,
        float minRadius, float maxRadius, long money, IReadOnlySet<string>? allowedRaces = null, bool? female = null)
    {
        if (OptionsInvoker is { } invoke)
        {
            var filter = allowedRaces is { Count: > 0 } ? allowedRaces : null;
            return invoke(population, world, faction, templateId, homeSite, around, minRadius, maxRadius, money, filter, female);
        }

        var args = new object?[Widest.Parameters.Length];
        for (int i = 0; i < args.Length; i++)
        {
            var p = Widest.Parameters[i];
            args[i] = p.Name switch
            {
                "world" => world,
                "faction" => faction,
                "templateId" => templateId,
                "homeSite" => homeSite,
                "around" => around,
                "minRadius" => minRadius,
                "maxRadius" => maxRadius,
                "money" => money,
                _ => Default(p),
            };
        }

        return (int)Widest.Method.Invoke(population, args)!;
    }

    /// <summary>
    /// Compiles a zero-reflection invoker for <c>PopulationSystem.SpawnPlatoon(World, int, string, int, Vector2, float, float, SpawnOptions)</c>
    /// when the running game defines <c>SpawnOptions.Money</c> and <c>SpawnOptions.AllowedRaces</c>; returns null on older builds.
    /// </summary>
    static OptionsPlatoonInvoker? BuildOptionsInvoker()
    {
        try
        {
            var optionsType = typeof(PopulationSystem).Assembly.GetType("Meitou.Simulation.Population.SpawnOptions");
            if (optionsType is null) return null;

            var moneyProp = optionsType.GetProperty("Money", BindingFlags.Public | BindingFlags.Instance);
            var racesProp = optionsType.GetProperty("AllowedRaces", BindingFlags.Public | BindingFlags.Instance);
            var femaleProp = optionsType.GetProperty("Female", BindingFlags.Public | BindingFlags.Instance);
            if (moneyProp is null || moneyProp.PropertyType != typeof(long) || !moneyProp.CanWrite) return null;
            if (racesProp is null || racesProp.PropertyType != typeof(IReadOnlySet<string>) || !racesProp.CanWrite) return null;
            if (femaleProp is not null && (femaleProp.PropertyType != typeof(bool?) || !femaleProp.CanWrite)) femaleProp = null;

            var ctor = optionsType.GetConstructor([typeof(float), typeof(bool)]);
            if (ctor is null) return null;

            var method = typeof(PopulationSystem).GetMethod(
                nameof(PopulationSystem.SpawnPlatoon),
                BindingFlags.Public | BindingFlags.Instance,
                [typeof(World), typeof(int), typeof(string), typeof(int), typeof(Vector2), typeof(float), typeof(float), optionsType]);
            if (method is null || method.ReturnType != typeof(int)) return null;

            var popParam = Expression.Parameter(typeof(PopulationSystem), "population");
            var worldParam = Expression.Parameter(typeof(World), "world");
            var factionParam = Expression.Parameter(typeof(int), "faction");
            var templateParam = Expression.Parameter(typeof(string), "templateId");
            var homeParam = Expression.Parameter(typeof(int), "homeSite");
            var aroundParam = Expression.Parameter(typeof(Vector2), "around");
            var minParam = Expression.Parameter(typeof(float), "minRadius");
            var maxParam = Expression.Parameter(typeof(float), "maxRadius");
            var moneyParam = Expression.Parameter(typeof(long), "money");
            var racesParam = Expression.Parameter(typeof(IReadOnlySet<string>), "allowedRaces");
            var femaleParam = Expression.Parameter(typeof(bool?), "female");

            var bindings = new List<MemberBinding>(3)
            {
                Expression.Bind(moneyProp, moneyParam),
                Expression.Bind(racesProp, racesParam),
            };
            if (femaleProp is not null) bindings.Add(Expression.Bind(femaleProp, femaleParam));

            var newOptions = Expression.MemberInit(
                Expression.New(ctor, Expression.Constant(1f), Expression.Constant(false)),
                bindings);

            var call = Expression.Call(popParam, method, worldParam, factionParam, templateParam, homeParam, aroundParam, minParam, maxParam, newOptions);
            return Expression.Lambda<OptionsPlatoonInvoker>(
                call, popParam, worldParam, factionParam, templateParam, homeParam, aroundParam, minParam, maxParam, moneyParam, racesParam, femaleParam).Compile();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The public legacy overload (taking a <c>money</c> parameter) with the most parameters.
    /// </summary>
    static (MethodInfo, ParameterInfo[]) FindLegacy()
    {
        var method = typeof(PopulationSystem).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name == nameof(PopulationSystem.SpawnPlatoon)
                && m.GetParameters().Any(p => p.Name == "money"))
            .OrderByDescending(m => m.GetParameters().Length)
            .First();
        return (method, method.GetParameters());
    }

    /// <summary>
    /// A parameter's default: its declared default, else its type's.
    /// </summary>
    static object? Default(ParameterInfo p)
    {
        if (p.HasDefaultValue) return p.DefaultValue;
        return p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null;
    }
}
