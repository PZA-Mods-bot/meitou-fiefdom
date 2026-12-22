using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using Meitou.Simulation.Construction;

namespace Fiefdom;

/// <summary>
/// Building plans made so they hold across game releases: <see cref="PlannedBuilding"/> gains optional constructor parameters between releases,
/// and a mod compiled against an older release could call a constructor signature a newer game replaced. Compiles a zero-allocation invoker for
/// the running game's widest <see cref="PlannedBuilding"/> constructor once at startup, matching parameters by name and filling unknowns with defaults.
/// </summary>
static class Plans
{
    delegate PlannedBuilding PlanFactory(string record, Vector3 position, Quaternion rotation, int floor, string? parent);

    static readonly PlanFactory Factory = BuildFactory();

    /// <summary>
    /// A plan for <paramref name="record"/> at <paramref name="position"/>, turned by <paramref name="rotation"/>, on <paramref name="floor"/>,
    /// inside the building <paramref name="parent"/> (null outdoors).
    /// </summary>
    public static PlannedBuilding Make(string record, Vector3 position, Quaternion rotation, int floor = 0, string? parent = null) =>
        Factory(record, position, rotation, floor, parent);

    static PlanFactory BuildFactory()
    {
        var ctor = typeof(PlannedBuilding).GetConstructors()
            .OrderByDescending(c => c.GetParameters().Length)
            .FirstOrDefault()
            ?? throw new MissingMethodException(nameof(PlannedBuilding), ".ctor");

        var recParam = Expression.Parameter(typeof(string), "record");
        var posParam = Expression.Parameter(typeof(Vector3), "position");
        var rotParam = Expression.Parameter(typeof(Quaternion), "rotation");
        var floorParam = Expression.Parameter(typeof(int), "floor");
        var parentParam = Expression.Parameter(typeof(string), "parent");

        var parameters = ctor.GetParameters();
        var args = new Expression[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            args[i] = p.Name?.ToLowerInvariant() switch
            {
                "record" when p.ParameterType == typeof(string) => recParam,
                "position" when p.ParameterType == typeof(Vector3) => posParam,
                "rotation" when p.ParameterType == typeof(Quaternion) => rotParam,
                "floor" when p.ParameterType == typeof(int) => floorParam,
                "parent" when p.ParameterType == typeof(string) => parentParam,
                _ => DefaultExpr(p),
            };
        }

        return Expression.Lambda<PlanFactory>(Expression.New(ctor, args), recParam, posParam, rotParam, floorParam, parentParam).Compile();
    }

    static Expression DefaultExpr(ParameterInfo p)
    {
        if (p.HasDefaultValue)
        {
            object? val = p.DefaultValue;
            if (val is null or DBNull) return Expression.Default(p.ParameterType);
            return Expression.Convert(Expression.Constant(val), p.ParameterType);
        }
        return Expression.Default(p.ParameterType);
    }
}
