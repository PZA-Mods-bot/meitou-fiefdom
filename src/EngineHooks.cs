using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Fiefdom;

/// <summary>
/// Engine UI and building bindings: direct MeitouClient 0.27.0+ calls for <see cref="BuildSite.CustomName"/> and
/// <see cref="UiRegistration.AddMapMarkerFilter"/>, plus a load-time expression binding for <c>UiRegistration.AddNameTagOverrides</c> on builds
/// that include PR #2761.
/// </summary>
public static class EngineHooks
{
    static readonly Vector4 SlaveSubtitleColour = new(0.86f, 0.72f, 0.42f, 1f);

    /// <summary>
    /// The player-given custom name on <paramref name="site"/>, or null when unnamed.
    /// </summary>
    public static string? CustomSiteName(BuildSite site) => site.CustomName;

    /// <summary>
    /// Display name for <paramref name="site"/>: its player-given <see cref="BuildSite.CustomName"/> when set, else its default <see cref="BuildSite.Name"/>.
    /// </summary>
    public static string SiteDisplayName(BuildSite site) =>
        site.CustomName is { Length: > 0 } custom ? custom : site.Name;

    /// <summary>
    /// Location phrase for a workstation or guardhouse inside <paramref name="outer"/>: <c>"in &lt;CustomName&gt;"</c> when the building has a
    /// custom name, else <c>"in the &lt;Name&gt;"</c>.
    /// </summary>
    public static string InBuildingPhrase(BuildSite outer) =>
        outer.CustomName is { Length: > 0 } custom ? $"in {custom}" : $"in the {outer.Name}";

    /// <summary>
    /// Town-slave inventory access is implemented directly on <see cref="FiefdomSystem"/> (<see cref="Meitou.Simulation.Carrying.IInventoryAccessFilter"/>).
    /// </summary>
    public static void RegisterSlaveInventoryAccess(ModContext context)
    {
        context.Log("town slave inventory access hook active (faction-scoped Inventory row, no theft)");
    }

    /// <summary>
    /// Registers the world map marker filter hiding unselected Fiefdom town residents, animals, and town slaves when enabled in settings.
    /// </summary>
    public static void RegisterMapMarkerFilter(UiRegistration registration)
    {
        registration.AddMapMarkerFilter(static ask =>
            FilterMapMarker(ask.Kind == UiMapMarkerKind.Character, ask.Selected, ask.Character, ask.Colour));
        FiefdomSystem.Context?.Log("world map marker filter active (hide town residents setting)");
    }

    /// <summary>
    /// Host-thread map marker filter callback: hides unselected Fiefdom town residents, animals, and town slaves when the setting is on.
    /// Reads only settings and a volatile snapshot; never touches <see cref="World"/>.
    /// </summary>
    public static Vector4? FilterMapMarker(bool isCharacter, bool selected, CharacterId character, Vector4 colour)
    {
        if (isCharacter && !selected && FiefdomSettings.Current.HideSettlersOnMap)
        {
            var hidden = FiefdomSystem.MapHiddenCharacters;
            if (hidden.Count > 0 && hidden.Contains(character)) return null;
        }
        return colour;
    }

    /// <summary>
    /// Localized "Slave" subtitle for managed town slaves' overhead name tags.
    /// </summary>
    public static string SlaveSubtitle() => FiefdomText.T("Slave");

    /// <summary>
    /// Registers the overhead name-tag override when the running MeitouClient supplies <c>UiRegistration.AddNameTagOverrides</c> (PR #2761),
    /// forcing overhead names and a localized "Slave" subtitle on for managed town slaves belonging to the viewer's own faction. Compiled once
    /// at load time with zero boxing on the fast path.
    /// </summary>
    public static void RegisterNameTagOverrides(UiRegistration registration)
    {
        try
        {
            var addMethod = typeof(UiRegistration).GetMethod("AddNameTagOverrides", BindingFlags.Public | BindingFlags.Instance);
            if (addMethod is null)
            {
                FiefdomSystem.Context?.Log("town slave overhead name hook inactive (waiting for MeitouClient with AddNameTagOverrides)");
                return;
            }

            var funcType = addMethod.GetParameters()[0].ParameterType;
            var genArgs = funcType.GetGenericArguments();
            if (genArgs.Length != 2) return;
            var ctxType = genArgs[0];
            var retType = genArgs[1];
            var overType = Nullable.GetUnderlyingType(retType);
            if (overType is null) return;

            var charProp = ctxType.GetProperty("Character", BindingFlags.Public | BindingFlags.Instance);
            var showNamesProp = ctxType.GetProperty("ShowNames", BindingFlags.Public | BindingFlags.Instance);
            var idProp = charProp?.PropertyType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            if (charProp is null || showNamesProp is null || idProp is null) return;

            var visibleProp = overType.GetProperty("Visible", BindingFlags.Public | BindingFlags.Instance);
            var subtitleProp = overType.GetProperty("Subtitle", BindingFlags.Public | BindingFlags.Instance);
            var colourProp = overType.GetProperty("SubtitleColour", BindingFlags.Public | BindingFlags.Instance);
            var nullableCtor = retType.GetConstructor([overType]);

            Expression whenTrue;
            if (nullableCtor is not null && visibleProp is { CanWrite: true } && visibleProp.PropertyType == typeof(bool?) && subtitleProp is { CanWrite: true } && subtitleProp.PropertyType == typeof(string) && colourProp is { CanWrite: true } && colourProp.PropertyType == typeof(Vector4?))
            {
                var subtitleCall = Expression.Call(typeof(EngineHooks).GetMethod(nameof(SlaveSubtitle), BindingFlags.Public | BindingFlags.Static)!);
                var init = Expression.MemberInit(
                    Expression.New(overType),
                    Expression.Bind(visibleProp, Expression.Constant((bool?)true, typeof(bool?))),
                    Expression.Bind(subtitleProp, subtitleCall),
                    Expression.Bind(colourProp, Expression.Constant((Vector4?)SlaveSubtitleColour, typeof(Vector4?))));
                whenTrue = Expression.New(nullableCtor, init);
            }
            else
            {
                object overValue = Activator.CreateInstance(overType)!;
                visibleProp?.SetValue(overValue, (bool?)true);
                subtitleProp?.SetValue(overValue, SlaveSubtitle());
                colourProp?.SetValue(overValue, (Vector4?)SlaveSubtitleColour);
                object nullableOver = Activator.CreateInstance(retType, overValue)!;
                whenTrue = Expression.Constant(nullableOver, retType);
            }

            var ctxParam = Expression.Parameter(ctxType, "ctx");
            var charIdExpr = Expression.Property(Expression.Property(ctxParam, charProp), idProp);
            var showNamesExpr = Expression.Property(ctxParam, showNamesProp);
            var helper = typeof(EngineHooks).GetMethod(nameof(ShouldShowSlaveNameTag), BindingFlags.Public | BindingFlags.Static)!;
            var body = Expression.Condition(
                Expression.Call(helper, charIdExpr, showNamesExpr),
                whenTrue,
                Expression.Default(retType));

            var compiled = Expression.Lambda(funcType, body, ctxParam).Compile();
            addMethod.Invoke(registration, [compiled]);
            FiefdomSystem.Context?.Log("town slave overhead name hook active (AddNameTagOverrides)");
        }
        catch (Exception e)
        {
            FiefdomSystem.Context?.Log($"could not bind town slave overhead name hook: {e.Message}");
        }
    }

    /// <summary>
    /// Host-thread name-tag check: true when <paramref name="character"/> is a managed town slave owned by the local viewer's faction and
    /// overhead names are turned on. Reads only the published <see cref="FiefdomView"/>; zero allocations.
    /// </summary>
    public static bool ShouldShowSlaveNameTag(CharacterId character, bool showNames)
    {
        if (!showNames) return false;
        var view = FiefdomSystem.View;
        if (view.Slaves.Count == 0 || !view.Slaves.TryGetValue(character, out int town)) return false;
        if (view.TownOwners.TryGetValue(town, out int owner) && !FiefdomSystem.LocalViewer.OwnsFaction(owner)) return false;
        return true;
    }
}
