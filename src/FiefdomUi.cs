using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// Fiefdom's interface. One line on the outpost panel: "Make a town" on an outpost that is not one, "Town window" on one that is, which opens the
/// Fiefdom window with five tabs: Overview, Work, Residents, Settlers (including allowed races), and Policies. On the panel of a selected building
/// in a Fiefdom town, two buttons switch its rules (residents live here; every box inside is town stock); on a storage box's panel, one button
/// switches it between town stock and the player's own. A notice at the top of the screen asks about a group waiting at a town while the window is
/// closed. Right-clicking one of the player's characters in a town offers Make steward (or Stop being steward), and a resident offers Evict, which
/// asks first. Everything here runs on the interface's thread: it reads only <see cref="FiefdomSystem.View"/> and the contexts it is given, and
/// changes the world only by queueing commands. Other code mods may reshape the window (its tabs and any of its nodes) and the building buttons
/// through <see cref="FiefdomWindow"/>; with no hook registered, all of it is built exactly as described here.
/// </summary>
sealed class FiefdomUi : IUiExtension
{
    #region Interface scale

    /// <summary>
    /// The game's interface scale (the screen's height over 1080, times the player's Interface scale setting), read once a frame. The game
    /// draws a mod's text at least this many times its 1080-line size, but places the mod's controls in plain screen pixels, so Fiefdom's
    /// window, laid out for a 1080-line screen at 100%, multiplies its own sizes by it to keep every box as large as its text.
    /// </summary>
    internal static float UiScale { get; set; } = 1f;

    /// <summary>
    /// The scale Fiefdom's layout is drawn at: the interface scale, never below 1 (below 1 the game's text does not shrink with it).
    /// </summary>
    internal static float G => float.IsFinite(UiScale) ? Math.Max(1f, UiScale) : 1f;

    /// <summary>
    /// A length laid out for a 1080-line screen, at the drawn scale: its pixels scaled, its share of the parent kept.
    /// </summary>
    static UiLength Sc(UiLength length) => new(length.Pixels * G, length.Fraction);

    /// <summary>
    /// <paramref name="pixels"/> laid out for a 1080-line screen, at the drawn scale.
    /// </summary>
    internal static float Px(float pixels) => pixels * G;

    /// <summary>
    /// A placement laid out for a 1080-line screen (the same arguments as <see cref="UiPlacement"/>'s), at the drawn scale.
    /// </summary>
    internal static UiPlacement P(UiLength Width, UiLength Height, UiLength Left = default, UiLength Top = default, UiLength? Right = null,
        UiLength? Bottom = null) => new(Sc(Width), Sc(Height), Sc(Left), Sc(Top), Right is { } r ? Sc(r) : null, Bottom is { } b ? Sc(b) : null);

    /// <summary>
    /// The screen in layout units (pixels of a 1080-line screen at 100%).
    /// </summary>
    static UiRect LayoutView(UiFrameContext frame) => new(0, 0, frame.Viewport.Width / G, frame.Viewport.Height / G);

    #endregion

    #region Open windows

    /// <summary>
    /// The open Fiefdom window: the town it shows.
    /// </summary>
    sealed record Window(int Town);

    /// <summary>
    /// The eviction waiting for the player's yes: the resident, their name, their town's name, and optional lasting id fallback.
    /// </summary>
    sealed record Confirm(CharacterId Character, string Name, string Town, ulong LastingId = 0);

    /// <summary>
    /// The open window and its tab (by tab id, so it holds when the window hooks reorder the tabs), and the eviction asked about; null when closed.
    /// Set and read on the interface's thread.
    /// </summary>
    static Window? s_openWindow;
    static Window? s_window
    {
        get => s_openWindow;
        set
        {
            bool opening = value is not null && s_openWindow is null;
            s_openWindow = value;
            if (opening) FiefdomSystem.RequestViewRefresh();
        }
    }
    internal static bool IsWindowOpen => s_openWindow is not null;
    static string s_tabId = FiefdomWindow.OverviewTab;
    static Confirm? s_confirm;

    /// <summary>
    /// The five top-level tabs' names, and their ids in the same order.
    /// </summary>
    static readonly string[] Tabs = ["Overview", "Work", "Residents", "Settlers", "Policies"];
    static readonly string[] TabIds =
        [FiefdomWindow.OverviewTab, FiefdomWindow.WorkTab, FiefdomWindow.ResidentsTab, FiefdomWindow.SettlersTab, FiefdomWindow.PoliciesTab];

    /// <summary>
    /// Work tab state: search query, occupancy filter (0 All, 1 Open, 2 Assigned), sort mode (0 By Type, 1 Alphabetical, 2 By Building),
    /// category filter (0 All, 1 Production, 2 Shops, 3 Defense, 4 Town Roles, 5 Animals), selected work line key, and whether the inline
    /// "Assign by name" picker is expanded.
    /// </summary>
    static string s_workSearch = "";
    static int s_workFilter;
    static int s_workSort;
    static int s_workCat;
    static string? s_line;
    static bool s_picking;
    static bool s_creatingCustomJob;
    static string s_newCustomName = "";
    static string s_newCustomBaseline = "";
    static bool s_cjAddingDuty;

    /// <summary>
    /// Residents tab state: sub-tab (0 People, 1 Homes, 2 Animals, 3 Slaves, 4 Prisoners), search query, and status filter (0 All, 1 Working,
    /// 2 Idle).
    /// </summary>
    static int s_resSubTab;
    static string s_resSearch = "";
    static int s_resFilter;
    static string? s_bedPickSite;

    /// <summary>
    /// Policies tab state: search query for the races or factions seen near town, and which of the two lists shows.
    /// </summary>
    static string s_policySearch = "";
    static bool s_policyFactions;

    /// <summary>
    /// Live text-box drafts for job title editors (keyed by title key), so typing is responsive even while paused and spaces are preserved mid-word.
    /// </summary>
    static readonly Dictionary<string, JobTitle> s_titleDrafts = new(StringComparer.Ordinal);
    static int s_titleEditGen;
    static bool s_editCaptainTitle;
    static string? s_titlePlacesKey;

    static readonly string[] WorkCategoryNames = ["All", "Production", "Shops", "Defense", "Town Roles", "Animals", "Custom"];
    static readonly string[] WorkSortLabels = ["Sort: By Type", "Sort: A to Z", "Sort: By Building"];

    /// <summary>
    /// The extension's id (its registrations' prefix).
    /// </summary>
    public string Id => FiefdomSystem.ModId;

    #endregion

    #region Registration

    /// <summary>
    /// The text colours: the game's panel ink, a dimmer one for notes, the lit button's gold, and subtle status colours.
    /// </summary>
    const float SmallButtonScale = 0.78f;
    static readonly Vector4 Ink = new(0.86f, 0.82f, 0.71f, 1),
        Dim = new(0.62f, 0.59f, 0.52f, 1),
        Lit = new(1f, 0.85f, 0.45f, 1),
        Good = new(0.56f, 0.79f, 0.48f, 1),
        Bad = new(0.88f, 0.51f, 0.46f, 1);

    const string HexInk = "#DBD1B5", HexBright = "#F2E6C8", HexDim = "#9C937E", HexGold = "#FFD973", HexGood = "#8EC97A", HexBad = "#E08275";

    /// <summary>
    /// The style and action keys, and the node ids.
    /// </summary>
    sealed record Keys(
        string Panel, string Card, string HeaderBar, string Pill, string GroupHead, string NoticeBar,
        string RowEven, string RowOdd, string RowSelected, string RowBtn, string RowBtnSelected,
        string Title, string TitleLeft, string CardTitle, string Text, string RightText, string LitText, string CenterText, string Note,
        string Button, string Chosen, string Small, string SmallChosen, string Danger,
        string Input, string Backdrop, string GoldAccent,
        string Do, string TextAction, Func<string, string> Node);

    /// <summary>
    /// Registers the panel line, the building buttons, the right-click rows, the display-only title hook, the styles, the actions and the overlay's windows.
    /// </summary>
    public void Register(UiRegistration registration)
    {
        registration.AddTownPanelLines(TownLines);
        registration.AddBuildingActions(BuildingButtons);
        registration.AddCharacterMenuVerbs(MenuRows);
        registration.AddText(FiefdomSystem.FormatShownText);
        FiefdomSystem.BindTextRefresh(registration.RefreshText);
        EngineHooks.RegisterMapMarkerFilter(registration);
        EngineHooks.RegisterNameTagOverrides(registration);
        registration.AddMapMarkers(PatrolMapMarkers);

        string RegStyle(string name, UiStyle style) => FiefdomText.NoteStyle(registration.RegisterStyle(name, style), style);
        var buttonStyle = new UiStyle { Skin = "Kenshi_Button1Skin", Text = Ink, TextAlign = "Center", FontName = "Kenshi_PaintedTextFont_Medium" };
        var smallBtn = buttonStyle with { FontName = "Kenshi_StandardFont_Medium", TextScale = SmallButtonScale };
        var keys = new Keys(
            Panel: RegStyle("panel", new UiStyle { Skin = "Kenshi_FloatingPanelSkin", Background = new(0.10f, 0.09f, 0.08f, 0.96f), Text = Ink }),
            Card: RegStyle("card", new UiStyle { Background = new(0.08f, 0.07f, 0.06f, 0.92f), Text = Ink }),
            HeaderBar: RegStyle("header-bar", new UiStyle { Background = new(0.14f, 0.12f, 0.10f, 0.96f), Text = Ink }),
            Pill: RegStyle("pill", new UiStyle { Background = new(0.08f, 0.07f, 0.06f, 0.92f), Text = Ink, TextAlign = "Center", TextScale = 0.85f }),
            GroupHead: RegStyle("group-head", new UiStyle { Background = new(0.15f, 0.13f, 0.10f, 0.95f), Text = new(0.76f, 0.68f, 0.48f, 1), TextScale = 0.82f, TextPadding = new(8, 0, 8, 0) }),
            NoticeBar: RegStyle("notice-bar", new UiStyle { Background = new(0.19f, 0.14f, 0.09f, 0.96f), Text = Ink }),
            RowEven: RegStyle("row-even", new UiStyle { Background = new(0.10f, 0.09f, 0.07f, 0.85f), Text = Ink }),
            RowOdd: RegStyle("row-odd", new UiStyle { Background = new(0.12f, 0.10f, 0.08f, 0.85f), Text = Ink }),
            RowSelected: RegStyle("row-selected", new UiStyle { Background = new(0.20f, 0.16f, 0.11f, 0.96f), Text = Lit }),
            RowBtn: RegStyle("row-btn", new UiStyle
            {
                Background = new(0, 0, 0, 0), Hover = new(0.22f, 0.18f, 0.14f, 0.55f), Active = new(0.26f, 0.21f, 0.15f, 0.70f),
                Text = Ink, TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.90f, TextPadding = new(8, 0, 4, 0),
            }),
            RowBtnSelected: RegStyle("row-btn-sel", new UiStyle
            {
                Background = new(0, 0, 0, 0), Hover = new(0.24f, 0.19f, 0.13f, 0.55f), Active = new(0.28f, 0.22f, 0.15f, 0.70f),
                Text = Lit, TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.90f, TextPadding = new(8, 0, 4, 0),
            }),
            Title: RegStyle("title", new UiStyle { Text = Ink, TextAlign = "Center", FontName = "Kenshi_StandardFont_Medium" }),
            TitleLeft: RegStyle("title-left", new UiStyle { Text = new(0.95f, 0.89f, 0.75f, 1), TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 1.08f }),
            CardTitle: RegStyle("card-title", new UiStyle { Text = new(0.76f, 0.70f, 0.57f, 1), TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.85f }),
            Text: RegStyle("text", new UiStyle { Text = Ink, TextScale = 0.90f }),
            RightText: RegStyle("right-text", new UiStyle { Text = Ink, TextAlign = "Right VCenter", TextScale = 0.90f }),
            LitText: RegStyle("lit-text", new UiStyle { Text = Lit, FontName = "Kenshi_StandardFont_Medium", TextScale = 0.90f }),
            CenterText: RegStyle("center-text", new UiStyle { Text = Ink, TextAlign = "Center", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.88f }),
            Note: RegStyle("note", new UiStyle { Text = Dim, TextScale = 0.85f }),
            Button: RegStyle("button", buttonStyle),
            Chosen: RegStyle("chosen", buttonStyle with { Text = Lit }),
            Small: RegStyle("small", smallBtn),
            SmallChosen: RegStyle("small-chosen", smallBtn with { Text = Lit }),
            Danger: RegStyle("danger", smallBtn with { Text = Bad }),
            Input: RegStyle("input", new UiStyle { Skin = "Kenshi_EditBox", Background = new(0.05f, 0.045f, 0.04f, 0.95f), Text = Ink, FontName = "Kenshi_StandardFont_Medium", TextScale = 0.88f }),
            Backdrop: RegStyle("backdrop", new UiStyle()),
            GoldAccent: RegStyle("gold-accent", new UiStyle { Background = Lit }),
            Do: registration.RegisterAction("do", c => Do(c.Argument)),
            TextAction: registration.RegisterAction("text", c => OnText(c.Argument, c.Text)),
            Node: registration.Key);
        FiefdomWindow.Styles = new FiefdomStyles
        {
            Panel = keys.Panel, Card = keys.Card, HeaderBar = keys.HeaderBar, Pill = keys.Pill, GroupHead = keys.GroupHead, NoticeBar = keys.NoticeBar,
            RowEven = keys.RowEven, RowOdd = keys.RowOdd, RowSelected = keys.RowSelected, RowButton = keys.RowBtn, RowButtonSelected = keys.RowBtnSelected,
            Title = keys.Title, TitleLeft = keys.TitleLeft, CardTitle = keys.CardTitle, Text = keys.Text, RightText = keys.RightText,
            LitText = keys.LitText, CenterText = keys.CenterText, Note = keys.Note, Button = keys.Button, Chosen = keys.Chosen, Small = keys.Small,
            SmallChosen = keys.SmallChosen, Danger = keys.Danger, Input = keys.Input, Backdrop = keys.Backdrop, GoldAccent = keys.GoldAccent,
        };

        registration.Contribute(UiSlots.Overlay, frame => FiefdomText.Localize(BuildConfirm(frame, keys)), order: 1003);
        registration.Contribute(UiSlots.Overlay, frame => FiefdomText.Localize(BuildHireTalk(frame, keys)), order: 1002);
        registration.Contribute(UiSlots.Overlay, frame => FiefdomText.Localize(BuildWindow(frame, keys)), order: 1000);
        registration.Contribute(UiSlots.Overlay, frame => FiefdomText.Localize(BuildNotice(frame, keys)), order: 999);
    }

    /// <summary>
    /// Queues a command for the world at the tick now.
    /// </summary>
    static void Send(SimCommand command)
    {
        if (FiefdomSystem.Context is { } context) context.Enqueue(command with { Tick = context.Tick });
    }

    /// <summary>
    /// Escapes literal hash characters so dynamic names never accidentally start a MyGUI inline colour tag.
    /// </summary>
    static string Esc(string text) => text.IndexOf('#') >= 0 ? text.Replace("#", "##") : text;

    #endregion

    #region The outpost panel line

    /// <summary>
    /// The outpost panel's line: one line for every outpost of the player's, always the same shape.
    /// </summary>
    static IEnumerable<UiTownLine> TownLines(UiTownContext context)
    {
        if (!context.Owned) return [];

        int town = context.Town.Number;
        if (!FiefdomSystem.View.Towns.Contains(town))
        {
            if (!FiefdomSystem.LocalViewer.LeadsFaction) return [];
            const string makeTip = "Turn this outpost into a Fiefdom town. Nothing changes until you let residents live in a building and open it to settlers.";
            return [new UiTownLine(FiefdomText.T("Fiefdom"), FiefdomText.T("Make a town"), FiefdomText.T(makeTip), () => context.Enqueue(new SetTown(town, true) { Tick = context.Tick }))];
        }

        const string openTip = "Open the Fiefdom window: overview, work posts, residents, settlers and policies.";
        return [new UiTownLine(FiefdomText.T("Fiefdom"), FiefdomText.T("Town window"), FiefdomText.T(openTip), () => Open(town))];
    }

    /// <summary>
    /// Opens the window on a town, on its Overview tab.
    /// </summary>
    static void ClearTitleUiState()
    {
        s_editCaptainTitle = false;
        s_titlePlacesKey = null;
        s_titleDrafts.Clear();
    }

    static void Open(int town)
    {
        s_window = new Window(town);
        s_tabId = FiefdomWindow.OverviewTab;
        ClearTitleUiState();
    }

    #endregion

    #region The building buttons

    /// <summary>
    /// The selected building's buttons as the panel shows them: Fiefdom's own, shaped by the window hooks when any is registered.
    /// </summary>
    static IEnumerable<UiBuildingAction> BuildingButtons(UiBuildingContext context)
    {
        var own = OwnBuildingButtons(context);
        return FiefdomWindow.HasHooks ? FiefdomWindow.ShapeBuildingButtons(context, own) : own;
    }

    /// <summary>
    /// The selected building's own Fiefdom buttons: its two rules for a building that can take rules, the storage mark for a storage box; nothing
    /// for anything else or anything outside a Fiefdom town.
    /// </summary>
    static IEnumerable<UiBuildingAction> OwnBuildingButtons(UiBuildingContext context)
    {
        var building = context.Building;
        var view = FiefdomSystem.View;
        if (!building.Owned || building.SiteId is not { } site || !view.SiteTown.TryGetValue(site, out int townNum)) return [];
        if (view.Details.TryGetValue(townNum, out var townDetail)
            && (!FiefdomSystem.LocalViewer.OwnsFaction(townDetail.OwnerFaction) || !FiefdomSystem.LocalViewer.CanManage(townDetail)))
            return [];

        if (view.Shops.TryGetValue(site, out var shop)) return [ShopButton(shop)];
        if (view.Beds.TryGetValue(site, out var bed)) return BedButtons(context, bed);
        if (view.Marks.TryGetValue(site, out var mark)) return [MarkButton(context, site, mark)];
        if (view.CosmeticEligible.Contains(site))
        {
            bool marked = view.CosmeticPosts.Contains(site);
            return
            [
                new UiBuildingAction(marked ? "Work post: Yes" : "Work post: No",
                    marked ? "This cosmetic furniture is a Fiefdom work post (staff it on the Work tab). Press to unmark it."
                        : "Mark this cosmetic furniture as a Fiefdom work post so a resident can be assigned to staff it.",
                    () => context.Enqueue(new SetCosmeticPost(site, !marked) { Tick = context.Tick })),
            ];
        }
        if (building.Record is not { } record || !FiefdomSystem.RuleRecords.Contains(record)) return [];

        var rules = view.Rules.GetValueOrDefault(site);
        bool home = (rules & BuildingRule.Residents) != 0, guards = (rules & BuildingRule.Guards) != 0,
            guests = (rules & BuildingRule.Guests) != 0, stock = (rules & BuildingRule.TownStock) != 0;
        var living = guests ? Living.Guests : guards ? Living.Guards : home ? Living.Residents : Living.Nobody;
        var next = (Living)(((int)living + 1) % 4);
        string tip = living switch
        {
            Living.Residents => "Settlers live here, one per bed (robots need no bed). Press to switch to Guards (residents automatically move to other homes with room).",
            Living.Guards => "The town's guards live here, one per bed. Press to make it a guest inn (guards automatically move to another guardhouse or home with room).",
            Living.Guests => "Visiting travellers rent beds here for the night when the building is open to the public. Press to house nobody.",
            _ => "Nobody the town places lives here. Press to let settlers move in, one per bed.",
        };
        string livingLabel = living switch
        {
            Living.Residents => "Residents",
            Living.Guards => "Guards",
            Living.Guests => "Guests",
            _ => "Nobody",
        };
        return
        [
            new UiBuildingAction(FiefdomText.T($"Lives here: {livingLabel}"), tip,
                () => context.Enqueue(new SetLiving(site, next) { Tick = context.Tick })),
            new UiBuildingAction(stock ? "Boxes inside: All town stock" : "Boxes inside: As marked",
                stock ? "Every storage box inside is town stock, whatever its own mark. Press to go by each box's own mark."
                    : "Each storage box inside keeps its own mark. Press to make every box inside town stock.",
                () => context.Enqueue(new SetRule(site, BuildingRule.TownStock, !stock) { Tick = context.Tick })),
        ];
    }

    /// <summary>
    /// The shop counter button: shows what this counter sells and who runs it, and opens the Fiefdom window straight to this counter on the Work tab.
    /// </summary>
    static UiBuildingAction ShopButton(CounterShopView shop)
    {
        string who = shop.MerchantName is { } name ? FiefdomText.T($"{name}, {FiefdomView.FormatNum(shop.Purse)} cats") : "no merchant";
        string caption = FiefdomText.T($"Shop: {FiefdomSystem.GoodsSummary(shop.Sells)} ({who})");
        const string tip = "Open this shop counter's settings: choose what it sells, whether it buys town surplus, and assign its merchant.";
        return new UiBuildingAction(caption, tip, () =>
        {
            s_window = new Window(shop.Town);
            s_tabId = FiefdomWindow.WorkTab;
            s_workSearch = "";
            s_workFilter = 0;
            s_workCat = 0;
            s_line = FiefdomSystem.ShopLine + shop.Site;
            s_picking = false;
            ClearTitleUiState();
        });
    }

    /// <summary>
    /// The bed buttons: forbid or allow Fiefdom use on any bed, and open Residents -&gt; Homes focused on a regular bed to assign owners.
    /// </summary>
    static IEnumerable<UiBuildingAction> BedButtons(UiBuildingContext context, BedView bed)
    {
        var actions = new List<UiBuildingAction>(2)
        {
            new UiBuildingAction(
                bed.Forbidden ? "Bed: Forbidden" : "Bed: Allowed",
                bed.Forbidden
                    ? "Forbidden for Fiefdom use: excluded from town bed counts and blocked for townsfolk, guards, visitors, and town healing (your own squad can still use it). Any assignment pauses until allowed again. Press to allow."
                    : "Townsfolk, guards, visitors, and town healing may use this bed. Press to forbid Fiefdom use (your own squad can still use it).",
                () => context.Enqueue(new SetBedForbidden(bed.Site, !bed.Forbidden) { Tick = context.Tick })),
        };
        if (!bed.IsRepairBed)
        {
            string paused = bed.Forbidden ? " (paused)" : "";
            string ownerLabel = bed.Owners.Count == 0
                ? "Bed owner: Anyone"
                : bed.Owners.Count == 1
                    ? FiefdomText.T($"Bed owner: {bed.Owners[0].Name}{paused}")
                    : FiefdomText.T($"Bed owner: {bed.Owners[0].Name} +{bed.Owners.Count - 1}{paused}");
            actions.Add(new UiBuildingAction(
                ownerLabel,
                "Choose which town residents may use this bed (opens Residents -> Homes). Robots and animals cannot be assigned to regular beds.",
                () =>
                {
                    s_window = new Window(bed.Town);
                    s_tabId = FiefdomWindow.ResidentsTab;
                    s_resSubTab = 1; // Homes sub-tab
                    s_bedPickSite = bed.Site;
                    ClearTitleUiState();
                }));
        }
        return actions;
    }

    /// <summary>
    /// The storage button: shows the box's mark and switches it, unless it stands in a building whose boxes are all town stock.
    /// </summary>
    static UiBuildingAction MarkButton(UiBuildingContext context, string site, StorageMark mark)
    {
        if (FiefdomSystem.View.InStorehouse.Contains(site))
            return new UiBuildingAction("Storage: Town stock (building)", "Every box in this building is town stock: change it on the building's own panel.", static () => { });

        var next = mark == StorageMark.TownStock ? StorageMark.KeepForMe : StorageMark.TownStock;
        string tip = mark == StorageMark.TownStock
            ? "Town stock: townspeople eat from it, fetch their machines' goods from it and put what they make in it; merchants stock their counters from it. Press to keep it for yourself."
            : "Kept for you: townspeople and guards never take from it or put anything in it. Press to make it town stock.";
        return new UiBuildingAction(FiefdomText.T($"Storage: {Names.Of(mark)}"), tip, () => context.Enqueue(new SetMark(site, next) { Tick = context.Tick }));
    }

    #endregion

    #region Right-click rows

    /// <summary>
    /// The rows on one of the player's characters: Evict on a resident; on anyone standing in a Fiefdom town, Make steward, or Stop being steward
    /// on the town's steward.
    /// </summary>
    static IEnumerable<UiMenuVerb> MenuRows(UiMenuContext context)
    {
        var target = context.Target;
        var view = FiefdomSystem.View;
        var viewer = FiefdomSystem.LocalViewer;
        bool CanManageTownNumber(int townNum) =>
            view.Details.TryGetValue(townNum, out var tv) && viewer.OwnsFaction(tv.OwnerFaction) && viewer.CanManage(tv);
        bool OwnsTownNumber(int townNum) =>
            !view.Details.TryGetValue(townNum, out var tv) || viewer.OwnsFaction(tv.OwnerFaction);

        if (view.Slaves.TryGetValue(target.Id, out int slaveTown))
        {
            if (!OwnsTownNumber(slaveTown)) return [];
            var sid = target.Id;
            var srows = new List<UiMenuVerb> { new("Manage inventory", () => Send(new Meitou.Simulation.Carrying.OpenLootOrder([], sid) { Tick = 0 })) };
            if (CanManageTownNumber(slaveTown))
                srows.Add(new UiMenuVerb("Free slave", () => Send(new FreeTownSlave(slaveTown, sid) { Tick = 0 })));
            return srows;
        }
        if (!target.IsPlayer
            && !view.Animals.ContainsKey(target.Id)
            && !view.Residents.ContainsKey(target.Id)
            && !view.Settleable.Contains(target.Id))
        {
            return [];
        }

        var rows = new List<UiMenuVerb>();
        if (view.Animals.TryGetValue(target.Id, out var animalInfo))
        {
            if (!OwnsTownNumber(animalInfo.Town)) return rows;
            var aid = target.Id;
            rows.Add(new UiMenuVerb("Manage inventory", () => Send(new Meitou.Simulation.Carrying.OpenLootOrder([], aid) { Tick = 0 })));
            if (CanManageTownNumber(animalInfo.Town))
            {
                if (animalInfo.FromPlayer)
                    rows.Add(new UiMenuVerb("Rejoin squad", () => Send(new ReclaimAnimal(aid) { Tick = 0 })));
                rows.Add(new UiMenuVerb("Evict from town", () => Send(new EvictAnimal(aid) { Tick = 0 })));
            }
            return rows;
        }
        if (view.Residents.TryGetValue(target.Id, out int home) && view.Details.TryGetValue(home, out var homeTown))
        {
            if (!viewer.OwnsFaction(homeTown.OwnerFaction)) return rows;
            var tid = target.Id;
            rows.Add(new UiMenuVerb("Manage inventory", () => Send(new Meitou.Simulation.Carrying.OpenLootOrder([], tid) { Tick = 0 })));
            bool canManageHome = viewer.CanManage(homeTown);
            if (canManageHome)
            {
                var who = new Confirm(target.Id, target.Name, homeTown.Name);
                rows.Add(new UiMenuVerb("Evict from town", () => s_confirm = who));
            }
            if (view.Reclaimable.Contains(target.Id))
            {
                if (canManageHome)
                {
                    var rid = target.Id;
                    rows.Add(new UiMenuVerb("Rejoin squad", () => Send(new ReclaimResident(rid) { Tick = 0 })));
                }
            }
            else
            {
                var hid = target.Id;
                rows.Add(new UiMenuVerb("Talk / Hire into squad", () => Send(new StartHireTalk(CharacterId.None, hid) { Tick = 0 })));
            }
        }

        var at = new Vector2(target.Position.X, target.Position.Z);
        foreach (var area in view.Areas)
        {
            if (Vector2.Distance(at, area.Centre) > area.Radius) continue;
            if (!CanManageTownNumber(area.Town)) continue;

            int town = area.Town;
            var id = target.Id;
            if (view.Settleable.Contains(id))
                rows.Add(new UiMenuVerb("Settle in town", () => Send(new SettleMember(town, id) { Tick = 0 })));
            bool steward = view.Details.TryGetValue(town, out var detail) && detail.StewardId == id;
            if (steward)
                rows.Add(new UiMenuVerb("Stop being steward", () => Send(new AppointSteward(town, CharacterId.None) { Tick = 0 })));
            else if (!target.Animal && view.Residents.TryGetValue(id, out int livesIn) && livesIn == town)
                rows.Add(new UiMenuVerb("Make town steward", () => Send(new AppointSteward(town, id) { Tick = 0 })));
            bool captain = detail is not null && detail.CaptainId == id;
            if (captain)
                rows.Add(new UiMenuVerb("Stop being guard captain", () => Send(new AppointCaptain(town, CharacterId.None) { Tick = 0 })));
            else if (!target.Animal)
                rows.Add(new UiMenuVerb("Make guard captain", () => Send(new AppointCaptain(town, id) { Tick = 0 })));
            if (!target.Animal)
                rows.Add(new UiMenuVerb("Set as guard uniform", () => Send(new SetUniform(town, id) { Tick = 0 })));
            if (detail is { Uniform.Length: > 0 })
                rows.Add(new UiMenuVerb("Clear guard uniform", () => Send(new SetUniform(town, CharacterId.None) { Tick = 0 })));
            break;
        }
        return rows;
    }

    /// <summary>
    /// The eviction question: the resident's name, Evict and Cancel, over a clear backdrop that cancels it.
    /// </summary>
    static UiNode BuildConfirm(UiFrameContext frame, Keys keys)
    {
        if (s_confirm is not { } confirm) return new UiNode(keys.Node("confirm-backdrop")) { Visible = false };

        var sheet = new Sheet(keys, 460);
        sheet.Title("confirm-title", FiefdomText.T($"Evict {confirm.Name}?"));
        sheet.Line("confirm-text", FiefdomText.T($"They leave {confirm.Town} and your faction for good, as a dismissed character does."), note: true);
        sheet.Buttons(("confirm-yes", "Evict", "evict", false), ("confirm-no", "Cancel", "cancel-evict", false));
        return sheet.Centred(LayoutView(frame), "confirm", keys.Do, "cancel-evict");
    }

    /// <summary>
    /// The townsperson hiring conversation panel: their spoken line, stat summary, and choices to hire or leave.
    /// </summary>
    static UiNode BuildHireTalk(UiFrameContext frame, Keys keys)
    {
        var viewer = FiefdomSystem.LocalViewer;
        var view = FiefdomSystem.View;
        if (view.HireTalkFor(viewer.SeatId) is not { } talk) return new UiNode(keys.Node("hire-backdrop")) { Visible = false };

        bool canManage = !view.Residents.TryGetValue(talk.Resident, out int rTown)
            || !view.Details.TryGetValue(rTown, out var tv)
            || viewer.CanManage(tv);
        bool canHire = canManage && talk.CanAfford;

        var sheet = new Sheet(keys, 560);
        sheet.Title("hire-title", $"{talk.Name} ({talk.Role})");
        sheet.Line("hire-line", $"\"{talk.Line}\"");
        if (talk.StatsSummary.Length > 0) sheet.Line("hire-stats", FiefdomText.T($"Skills: {talk.StatsSummary}"), note: true);
        sheet.Line("hire-money", FiefdomText.T($"Faction money: {FiefdomView.FormatNum(talk.PlayerMoney)} cats"), note: true);
        string acceptLabel = !canManage
            ? "1. Leader permission needed to hire"
            : talk.Fee > 0
                ? (talk.CanAfford ? FiefdomText.T($"1. Here is {FiefdomView.FormatNum(talk.Fee)} cats. Welcome to the squad.") : FiefdomText.T($"1. Need {FiefdomView.FormatNum(talk.Fee)} cats to hire"))
                : "1. Welcome to the squad.";
        sheet.Buttons(("hire-accept", acceptLabel, "hire-accept", canHire));
        sheet.Buttons(("hire-close", "2. Maybe another time.", "hire-close", false));
        return sheet.Centred(LayoutView(frame), "hire", keys.Do, "hire-close");
    }

    #endregion

    #region Actions

    /// <summary>
    /// Chooses the window's tab <paramref name="tabId"/> (a click on a tab button, or <see cref="FiefdomWindow.SelectTab"/>), closing the Work tab's
    /// name picker and title editors.
    /// </summary>
    internal static void SelectTab(string tabId)
    {
        s_tabId = tabId;
        s_picking = false;
        ClearTitleUiState();
    }

    /// <summary>
    /// The window's, the notice's and the question's buttons, by their argument.
    /// </summary>
    static void Do(string argument)
    {
        int colon = argument.IndexOf(':');
        string verb = colon < 0 ? argument : argument[..colon], value = colon < 0 ? "" : argument[(colon + 1)..];
        var window = s_window;
        var town = window is null ? null : FiefdomSystem.View.Details.GetValueOrDefault(window.Town);
        switch (verb)
        {
            case "tab":
                SelectTab(TabIds[Math.Clamp(Number(value), 0, Tabs.Length - 1)]);
                break;
            case "tab-id":
                SelectTab(value);
                break;
            case "group" when town is not null:
                var members = town.Races.Where(r => r.Group == value).ToList();
                bool hasTwo = members.Any(r => r.TwoSexes);
                if (!hasTwo)
                {
                    var nextMask = members.Any(r => r.BlockedMask == SexMask.None) ? SexMask.Both : SexMask.None;
                    foreach (var r in members)
                        if (r.BlockedMask != nextMask) Send(new SetTownPolicy(town.Number, PolicyKind.SettlerRaceSex, r.Id, (byte)nextMask) { Tick = 0 });
                }
                else
                {
                    bool allNone = members.All(r => r.BlockedMask == SexMask.None);
                    bool menOnly = members.All(r => r.TwoSexes ? r.BlockedMask == SexMask.Female : r.BlockedMask == SexMask.Both);
                    bool womenOnly = members.All(r => r.TwoSexes ? r.BlockedMask == SexMask.Male : r.BlockedMask == SexMask.Both);
                    foreach (var r in members)
                    {
                        var target = allNone ? (r.TwoSexes ? SexMask.Female : SexMask.Both)
                            : menOnly ? (r.TwoSexes ? SexMask.Male : SexMask.Both)
                            : womenOnly ? SexMask.Both
                            : SexMask.None;
                        if (r.BlockedMask != target) Send(new SetTownPolicy(town.Number, PolicyKind.SettlerRaceSex, r.Id, (byte)target) { Tick = 0 });
                    }
                }
                break;
            case "close":
                s_window = null;
                ClearTitleUiState();
                break;
            case "stop" when window is not null:
                s_window = null;
                ClearTitleUiState();
                Send(new SetTown(window.Town, false) { Tick = 0 });
                break;
            case "open" when town is not null:
                Send(new SetOpen(town.Number, !town.Open) { Tick = 0 });
                break;
            case "cap" when town is not null:
                Send(new SetCap(town.Number, town.Cap + Number(value)) { Tick = 0 });
                break;
            case "animal-cap" when town is not null:
                Send(new SetAnimalCap(town.Number, town.AnimalCap + Number(value)) { Tick = 0 });
                break;
            case "reclaim-animal" when town is not null && Pick(town.Animals, Number(value)) is { FromPlayer: true } settledAnimal:
                Send(new ReclaimAnimal(settledAnimal.Id) { Tick = 0 });
                break;
            case "add-animal" when town is not null && ActiveLine(town) is { } aLine && Pick(town.FreeAnimals, Number(value)) is { } pickAnimal:
                Send(new AddWorker(town.Number, aLine.Key, pickAnimal.Id) { Tick = 0 });
                s_picking = false;
                break;
            case "animal-off" when town is not null && ActiveLine(town) is { } aOffLine && Pick(aOffLine.Holders, Number(value)) is { } offAnimal:
                Send(new SetAnimalRole(town.Number, offAnimal.Id, AnimalRole.Free) { Tick = 0 });
                break;
            case "pace" when town is not null:
                Send(new SetPace(town.Number, (ArrivalPace)(((int)town.Pace + 1) % 3)) { Tick = 0 });
                break;
            case "harmed" when town is not null:
                Send(new SetAllowHarmed(town.Number, !town.AllowHarmed) { Tick = 0 });
                break;
            case "race" when town is not null && town.Races.FirstOrDefault(r => r.Id == value) is { } race:
                {
                    var nextMask = !race.TwoSexes
                        ? (race.BlockedMask == SexMask.None ? SexMask.Both : SexMask.None)
                        : race.BlockedMask switch
                        {
                            SexMask.None => SexMask.Female,  // Men only
                            SexMask.Female => SexMask.Male,  // Women only
                            SexMask.Male => SexMask.Both,    // Kept out
                            _ => SexMask.None,               // All welcome
                        };
                    Send(new SetTownPolicy(town.Number, PolicyKind.SettlerRaceSex, race.Id, (byte)nextMask) { Tick = 0 });
                }
                break;
            case "steward-clear" when town is not null:
                Send(new AppointSteward(town.Number, CharacterId.None) { Tick = 0 });
                break;
            case "accept":
                Send(new AnswerGroup(Number(value), true) { Tick = 0 });
                break;
            case "refuse":
                Send(new AnswerGroup(Number(value), false) { Tick = 0 });
                break;
            case "show":
                Open(Number(value));
                s_tabId = FiefdomWindow.OverviewTab; // Overview pins waiting groups at the top
                break;
            case "evict" when s_confirm is { } confirm:
                s_confirm = null;
                Send(new EvictResident(confirm.Character) { Tick = 0, LastingId = confirm.LastingId });
                break;
            case "cancel-evict":
                s_confirm = null;
                break;
            case "work-filter":
                s_workFilter = Math.Clamp(Number(value), 0, 2);
                break;
            case "work-sort":
                s_workSort = (s_workSort + 1) % 3;
                break;
            case "work-cat":
                s_workCat = Math.Clamp(Number(value), 0, WorkCategoryNames.Length - 1);
                break;
            case "clear-search":
                if (value == "work") s_workSearch = "";
                else if (value == "res") s_resSearch = "";
                else if (value == "policy") s_policySearch = "";
                break;
            case "res-sub":
                s_resSubTab = Math.Clamp(Number(value), 0, 5);
                break;
            case "policy-kind":
                s_policyFactions = value == "1";
                break;
            case "res-filter":
                s_resFilter = Math.Clamp(Number(value), 0, 3);
                break;
            case "jump-missing":
                s_tabId = FiefdomWindow.ResidentsTab;
                s_resSubTab = 0;
                s_resFilter = 3;
                break;
            case "work-idle" when town is not null:
                Send(new PutIdleToWork(town.Number) { Tick = 0 });
                break;
            case "econ" when town is not null:
            {
                var ec = town.Economy;
                switch (value)
                {
                    case "worker-minus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.WorkerWage, Math.Max(FiefdomSystem.MinWorkerWage, ec.EffectiveWorkerWage - FiefdomSystem.WorkerWageStep)) { Tick = 0 });
                        break;
                    case "worker-plus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.WorkerWage, Math.Min(FiefdomSystem.MaxWorkerWage, ec.EffectiveWorkerWage + FiefdomSystem.WorkerWageStep)) { Tick = 0 });
                        break;
                    case "worker-default":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.WorkerWage, null) { Tick = 0 });
                        break;
                    case "guard-minus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.GuardWage, Math.Max(FiefdomSystem.MinGuardWage, ec.EffectiveGuardWage - FiefdomSystem.GuardWageStep)) { Tick = 0 });
                        break;
                    case "guard-plus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.GuardWage, Math.Min(FiefdomSystem.MaxGuardWage, ec.EffectiveGuardWage + FiefdomSystem.GuardWageStep)) { Tick = 0 });
                        break;
                    case "guard-default":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.GuardWage, null) { Tick = 0 });
                        break;
                    case "inn-minus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.InnPrice, Math.Max(FiefdomSystem.MinInnPrice, ec.EffectiveInnPrice - FiefdomSystem.InnPriceStep)) { Tick = 0 });
                        break;
                    case "inn-plus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.InnPrice, Math.Min(FiefdomSystem.MaxInnPrice, ec.EffectiveInnPrice + FiefdomSystem.InnPriceStep)) { Tick = 0 });
                        break;
                    case "inn-default":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.InnPrice, null) { Tick = 0 });
                        break;
                }
                break;
            }
            case "hours" when town is not null && Pick(town.Lines, Number(value)) is { } cycled:
                Send(new SetLineHours(town.Number, cycled.Key, (Hours)(((int)cycled.Hours + 1) % 4)) { Tick = 0 });
                break;
            case "set-hours" when town is not null && ActiveLine(town) is { } shown:
                Send(new SetLineHours(town.Number, shown.Key, (Hours)Number(value)) { Tick = 0 });
                break;
            case "set-places" when town is not null && ActiveLine(town) is { AllPlaces: >= 0 } limited:
            {
                // "all" takes the limit off; a number at or past the furniture's places does too.
                int want = value == "all" ? -1 : Number(value);
                Send(new SetLinePlaces(town.Number, limited.Key, want < 0 || want >= limited.AllPlaces ? -1 : want) { Tick = 0 });
                break;
            }
            case "set-sex-rule" when town is not null && ActiveLine(town) is { } srLine
                && srLine.Kind is not (PostKind.AnimalRole or PostKind.AnimalOffer):
            {
                byte rule = (byte)Math.Clamp(Number(value), 0, 2);
                Send(new SetTownPolicy(town.Number, PolicyKind.LineSexRule, srLine.Key, rule) { Tick = 0 });
                break;
            }
            case "plus" when town is not null && Pick(town.Lines, Number(value)) is { } more:
                Send(new AddWorker(town.Number, more.Key, CharacterId.None) { Tick = 0 });
                break;
            case "minus" when town is not null && Pick(town.Lines, Number(value)) is { } fewer:
                Send(new RemoveWorker(town.Number, fewer.Key) { Tick = 0 });
                break;
            case "people" when town is not null && Pick(town.Lines, Number(value)) is { } opened:
                s_line = opened.Key;
                s_picking = false;
                s_creatingCustomJob = false;
                s_cjAddingDuty = false;
                ClearTitleUiState();
                break;
            case "cj-open-new":
                s_creatingCustomJob = !s_creatingCustomJob;
                if (s_creatingCustomJob)
                {
                    s_newCustomName = "";
                    s_newCustomBaseline = "";
                }
                break;
            case "cj-base":
                s_newCustomBaseline = value;
                if (string.IsNullOrWhiteSpace(s_newCustomName) && town is not null)
                {
                    var match = town.CustomJobBaselines.FirstOrDefault(b => b.Key == value);
                    if (match is not null && !string.IsNullOrEmpty(match.Key))
                    {
                        string lbl = match.Label.StartsWith("Copy: ", StringComparison.Ordinal) ? match.Label[6..]
                            : match.Label.StartsWith("Copy custom: ", StringComparison.Ordinal) ? match.Label[13..]
                            : match.Label;
                        int paren = lbl.IndexOf(" (", StringComparison.Ordinal);
                        s_newCustomName = paren > 0 ? lbl[..paren] : lbl;
                    }
                }
                break;
            case "cj-create" when town is not null:
                Send(new CreateCustomJob(town.Number, s_newCustomName, s_newCustomBaseline) { Tick = 0 });
                s_creatingCustomJob = false;
                s_newCustomName = "";
                s_newCustomBaseline = "";
                break;
            case "cj-cap" when town is not null && ActiveLine(town)?.CustomJob is { } cjCap:
                int nextCap = cjCap.Capacity switch { 0 => 1, 1 => 2, 2 => 4, 4 => 8, _ => 0 };
                Send(new SetCustomJobCapacity(cjCap.Id, nextCap) { Tick = 0 });
                break;
            case "cj-guard" when town is not null && ActiveLine(town)?.CustomJob is { } cjGuard:
                Send(new SetCustomJobGuardClass(cjGuard.Id, !cjGuard.GuardClass) { Tick = 0 });
                break;
            case "cj-steward" when town is not null && ActiveLine(town)?.CustomJob is { } cjStew:
                Send(new SetCustomJobStewardFills(cjStew.Id, !cjStew.StewardFills) { Tick = 0 });
                break;
            case "cj-delete" when town is not null && ActiveLine(town)?.CustomJob is { } cjDel:
                Send(new DeleteCustomJob(cjDel.Id) { Tick = 0 });
                s_line = null;
                s_cjAddingDuty = false;
                break;
            case "cj-toggle-add":
                s_cjAddingDuty = !s_cjAddingDuty;
                break;
            case "cj-add-tw" when town is not null && ActiveLine(town)?.CustomJob is { } cjTw:
                Send(new AddCustomJobDuty(cjTw.Id, (CustomDutyKind)Number(value)) { Tick = 0 });
                break;
            case "cj-add-opt" when town is not null && ActiveLine(town)?.CustomJob is { } cjOpt:
                int oi = Number(value);
                if (oi >= 0 && oi < town.CustomDutyOptions.Count)
                {
                    var opt = town.CustomDutyOptions[oi];
                    Send(new AddCustomJobDuty(cjOpt.Id, opt.Kind, opt.Site, opt.Offer) { Tick = 0 });
                }
                break;
            case "cj-rem-duty" when town is not null && ActiveLine(town)?.CustomJob is { } cjRem:
                Send(new RemoveCustomJobDuty(cjRem.Id, Number(value)) { Tick = 0 });
                break;
            case "cj-up" when town is not null && ActiveLine(town)?.CustomJob is { } cjUp:
                Send(new MoveCustomJobDuty(cjUp.Id, Number(value), -1) { Tick = 0 });
                break;
            case "cj-down" when town is not null && ActiveLine(town)?.CustomJob is { } cjDown:
                Send(new MoveCustomJobDuty(cjDown.Id, Number(value), 1) { Tick = 0 });
                break;
            case "title-clear" when value.Length > 0:
                s_titleDrafts[value] = JobTitle.Empty;
                s_titleEditGen++;
                Send(new SetJobTitle(value, "", "", "", JobTitleDialogueMode.Full, JobTitlePlaces.All) { Tick = 0 });
                break;
            case "title-dlg" when value.Length > 0:
            {
                int dlgSep = value.IndexOf(':');
                if (dlgSep > 0 && dlgSep + 1 < value.Length)
                {
                    var mode = JobTitle.CleanDialogue((JobTitleDialogueMode)Number(value[..dlgSep]));
                    string key = value[(dlgSep + 1)..];
                    var cur = CurrentTitle(key);
                    var next = cur with { Dialogue = mode };
                    s_titleDrafts[key] = next;
                    if (!next.IsEmpty || FiefdomSystem.View.Titles.ContainsKey(key))
                        Send(new SetJobTitle(key, next.Before, next.After, next.Replace, next.Dialogue, next.Places) { Tick = 0 });
                }
                break;
            }
            case "title-places-toggle" when value.Length > 0:
                s_titlePlacesKey = s_titlePlacesKey == value ? null : value;
                break;
            case "title-place" when value.Length > 0:
            {
                int plSep = value.IndexOf(':');
                if (plSep > 0 && plSep + 1 < value.Length)
                {
                    var flag = JobTitle.CleanPlaces((JobTitlePlaces)Number(value[..plSep]));
                    string key = value[(plSep + 1)..];
                    var cur = CurrentTitle(key);
                    var next = cur with { Places = JobTitle.CleanPlaces(cur.Places ^ flag) };
                    s_titleDrafts[key] = next;
                    if (!next.IsEmpty || FiefdomSystem.View.Titles.ContainsKey(key))
                        Send(new SetJobTitle(key, next.Before, next.After, next.Replace, next.Dialogue, next.Places) { Tick = 0 });
                }
                break;
            }
            case "title-places-all" when value.Length > 0:
            {
                var cur = CurrentTitle(value);
                var next = cur with { Places = JobTitlePlaces.All };
                s_titleDrafts[value] = next;
                if (!next.IsEmpty || FiefdomSystem.View.Titles.ContainsKey(value))
                    Send(new SetJobTitle(value, next.Before, next.After, next.Replace, next.Dialogue, next.Places) { Tick = 0 });
                break;
            }
            case "title-places-none" when value.Length > 0:
            {
                var cur = CurrentTitle(value);
                var next = cur with { Places = JobTitlePlaces.None };
                s_titleDrafts[value] = next;
                if (!next.IsEmpty || FiefdomSystem.View.Titles.ContainsKey(value))
                    Send(new SetJobTitle(value, next.Before, next.After, next.Replace, next.Dialogue, next.Places) { Tick = 0 });
                break;
            }
            case "toggle-captain-title":
                s_editCaptainTitle = !s_editCaptainTitle;
                if (!s_editCaptainTitle && s_titlePlacesKey == FiefdomSystem.CaptainTitleKey) s_titlePlacesKey = null;
                break;
            case "pick":
                s_picking = !s_picking;
                break;
            case "add-name" when town is not null && ActiveLine(town) is { } into && Pick(town.Unposted, Number(value)) is { } person:
                s_picking = false;
                Send(new AddWorker(town.Number, into.Key, person.Id) { Tick = 0 });
                break;
            case "swap" when town is not null && ActiveLine(town) is { } swapped && Pick(swapped.Holders, Number(value)) is { } mover:
                Send(new SetShift(mover.Id, mover.Shift == Shift.Day ? Shift.Night : Shift.Day) { Tick = 0 });
                break;
            case "take-off" when town is not null && ActiveLine(town) is { } from && Pick(from.Holders, Number(value)) is { } leaver:
                Send(new ClearPost(leaver.Id) { Tick = 0, LastingId = leaver.LastingId });
                break;
            case "attack" when town is not null && town.Policies.FirstOrDefault(p => !p.Faction && p.Id == value) is { } race:
                {
                    var nextMask = !race.TwoSexes
                        ? (race.AttackMask == SexMask.None ? SexMask.Both : SexMask.None)
                        : race.AttackMask switch
                        {
                            SexMask.None => SexMask.Male,
                            SexMask.Male => SexMask.Female,
                            SexMask.Female => SexMask.Both,
                            _ => SexMask.None,
                        };
                    Send(new SetTownPolicy(town.Number, PolicyKind.AttackRaceSex, race.Id, (byte)nextMask) { Tick = 0 });
                }
                break;
            case "attack-faction" when town is not null && town.Policies.FirstOrDefault(p => p.Faction && p.Id == value) is { } faction:
                Send(new SetFactionAttack(town.Number, faction.Id, !faction.Attack) { Tick = 0 });
                break;
            case "duty" when town is not null && Pick(town.Lines, Number(value)) is { } guarded:
                Send(new SetDuty(guarded.Sites[0], !guarded.Gate) { Tick = 0 });
                break;
            case "set-duty" when town is not null && ActiveLine(town) is { Sites.Count: > 0 } duty:
                Send(new SetDuty(duty.Sites[0], value == "1") { Tick = 0 });
                break;
            case "guard-off" when town is not null && ActiveLine(town) is { } house && Pick(house.Holders, Number(value)) is { } guard:
                Send(new ReleaseGuard(guard.Id) { Tick = 0, LastingId = guard.LastingId });
                break;
            case "sells" when town is not null && ActiveLine(town) is { } counters:
                foreach (var site in counters.Sites) Send(new SetSells(site, counters.Sells ^ (Goods)Number(value)) { Tick = 0 });
                break;
            case "buy-surplus" when town is not null && ActiveLine(town) is { } shopLine && shopLine.Sites.Count > 0:
                Send(new SetBuySurplus(shopLine.Sites[0], !shopLine.BuySurplus) { Tick = 0 });
                break;
            case "reclaim" when town is not null && Pick(town.People, Number(value)) is { FromPlayer: true, Status: ResidentStatus.Normal } settled:
                Send(new ReclaimResident(settled.Id) { Tick = 0 });
                break;
            case "res-unassign" when town is not null && Pick(town.People, Number(value)) is { Post.Length: > 0 } unassigning:
                Send(new ClearPost(unassigning.Id) { Tick = 0, LastingId = unassigning.LastingId });
                break;
            case "res-evict" when town is not null && Pick(town.People, Number(value)) is { } evicting:
                s_confirm = new Confirm(evicting.Id, evicting.Name, town.Name, evicting.LastingId);
                break;
            case "char-title" when town is not null && Pick(town.People, Number(value)) is { } person:
                if (!person.Id.IsNone) FiefdomSystem.OpenCustomTitleEditor(person.Id);
                break;
            case "enslave" when town is not null:
                Send(new SetEnslavePolicy(town.Number, !town.EnslavePrisoners) { Tick = 0 });
                break;
            case "law" when town is not null:
                Send(new SetLawPolicy(town.Number, (LawPolicy)Math.Clamp(Number(value), 0, 4)) { Tick = 0 });
                break;
            case "crime" when town is not null:
            {
                string[] parts = value.Split(':');
                if (parts.Length == 2 && int.TryParse(parts[0], out int serial) && int.TryParse(parts[1], out int act))
                    Send(new ResolveCrime(town.Number, serial, (CrimeAction)act) { Tick = 0 });
                break;
            }
            case "set-uniform" when town is not null && value.Length > 0:
                Send(new SetJobUniform(town.Number, value, CharacterId.None, Clear: false) { Tick = 0 });
                break;
            case "clear-uniform" when town is not null && value.Length > 0:
                Send(new SetJobUniform(town.Number, value, CharacterId.None, Clear: true) { Tick = 0 });
                break;
            case "free-slave" when town is not null && town.Slaves.FirstOrDefault(s => IdText(s.Id) == value) is { } freedSlave:
                Send(new FreeTownSlave(town.Number, freedSlave.Id) { Tick = 0 });
                break;
            case "sentence" when town is not null && town.Prisoners.FirstOrDefault(p => IdText(p.Id) == value) is { } sentenced:
                Send(new SetSentence(town.Number, sentenced.Id, NextSentence(sentenced)) { Tick = 0 });
                break;
            case "let-go" when town is not null && town.Prisoners.FirstOrDefault(p => IdText(p.Id) == value) is { } freed:
                Send(new SetSentence(town.Number, freed.Id, Sentence.Free) { Tick = 0 });
                break;
            case "caravan-approve" when town is not null && ActiveLine(town) is { } tline && Pick(tline.Holders, Number(value)) is { Group: > 0 } leader:
                Send(new SetCaravanApproved(town.Number, leader.Group, !leader.Approved) { Tick = 0 });
                break;
            case "caravan-cycle" when town is not null && ActiveLine(town) is { } gline && Pick(gline.Holders, Number(value)) is { } cguard:
                Send(new SetGuardCaravan(town.Number, cguard.Id, NextCaravan(gline.Caravans, cguard.Group)) { Tick = 0 });
                break;
            case "animal-caravan-cycle" when town is not null && ActiveLine(town) is { } aline && Pick(aline.Holders, Number(value)) is { } canimal:
                Send(new SetAnimalCaravan(town.Number, canimal.Id, NextCaravan(aline.Caravans, canimal.Group)) { Tick = 0 });
                break;
            case "caravan-arrange" when town is not null:
                Send(new ArrangeCaravans(town.Number) { Tick = 0 });
                break;
            case "patrol-road" when town is not null && ActiveLine(town) is { } pline && Pick(pline.Holders, Number(value)) is { Group: > 0 } pleader:
                Send(new SetPatrolRoad(town.Number, pleader.Group, NextPatrolRoad(town, pline.Patrols.FirstOrDefault(pt => pt.Number == pleader.Group)?.Road ?? "")) { Tick = 0 });
                break;
            case "patrol-cycle" when town is not null && ActiveLine(town) is { } rline && Pick(rline.Holders, Number(value)) is { } rguard:
                Send(new SetRoadGuardPatrol(town.Number, rguard.Id, NextPatrol(rline.Patrols, rguard.Group)) { Tick = 0 });
                break;
            case "patrol-arrange" when town is not null:
                Send(new ArrangePatrols(town.Number) { Tick = 0 });
                break;
            case "patrol-defend" when town is not null && ActiveLine(town) is { } dline:
                Send(new SetPatrolsDefend(town.Number, !dline.PatrolsDefend) { Tick = 0 });
                break;
            case "trader-dest" when town is not null:
                string nextDest = NextTradeDestination(town);
                Send(new SetTraderDestination(town.Number, nextDest) { Tick = 0 });
                break;
            case "trader-goods" when town is not null:
                var kind = (Goods)Number(value);
                bool on = (town.TraderGoods & kind) == 0;
                Send(new SetTraderGoods(town.Number, kind, on) { Tick = 0 });
                break;
            case "allow-members" when town is not null && FiefdomSystem.LocalViewer.LeadsFaction:
                Send(new SetAllowMembersManage(town.Number, !town.AllowMembersManage) { Tick = 0 });
                break;
            case "fate" when town is not null && town.Policies.FirstOrDefault(p => !p.Faction && p.Id == value) is { } fr:
                Send(new SetTownPolicy(town.Number, PolicyKind.RaceFate, fr.Id, (byte)NextFate(fr.Fate)) { Tick = 0 });
                break;
            case "fate-faction" when town is not null && town.Policies.FirstOrDefault(p => p.Faction && p.Id == value) is { } ff:
                Send(new SetTownPolicy(town.Number, PolicyKind.FactionFate, ff.Id, (byte)NextFate(ff.Fate)) { Tick = 0 });
                break;
            case "no-steward" when town is not null:
                Send(new SetTownPolicy(town.Number, PolicyKind.NoStewardSentence, "", (byte)(town.NoStewardSentence switch
                {
                    Sentence.Keep => Sentence.Free,
                    Sentence.Free => Sentence.Enslave,
                    Sentence.Enslave => Sentence.Execute,
                    _ => Sentence.Keep,
                })) { Tick = 0 });
                break;
            case "runaways" when town is not null:
                Send(new SetTownPolicy(town.Number, PolicyKind.Runaways, "", (byte)(((int)town.Runaways + 1) % 3)) { Tick = 0 });
                break;
            case "free-after" when town is not null:
                Send(new SetTownPolicy(town.Number, PolicyKind.FreeAfterDays, "", (byte)(town.FreeAfterDays switch { 0 => 15, 15 => 30, _ => 0 })) { Tick = 0 });
                break;
            case "loot" when town is not null:
                Send(new SetTownPolicy(town.Number, PolicyKind.Loot, "", (byte)(((int)town.Loot + 1) % 3)) { Tick = 0 });
                break;
            case "auto-cage" when town is not null:
                Send(new SetAutoCageHostiles(town.Number, !town.AutoCageHostiles) { Tick = 0 });
                break;
            case "civ-fights" when town is not null:
                Send(new SetCiviliansJoinFights(town.Number, !town.CiviliansJoinFights) { Tick = 0 });
                break;
            case "toggle-map-hide":
                FiefdomSettings.SetHideSettlersOnMap(!FiefdomSettings.Current.HideSettlersOnMap);
                break;
            case "toggle-name-hide":
                FiefdomSettings.SetHideResidentNames(!FiefdomSettings.Current.HideResidentNames);
                break;
            case "hire-accept":
                if (FiefdomSystem.View.HireTalkFor(FiefdomSystem.LocalViewer.SeatId) is { CanAfford: true } openHire)
                    Send(new HireResident(openHire.Resident) { Tick = 0 });
                break;
            case "hire-close":
                Send(new CloseHireTalk { Tick = 0 });
                break;
            case "bed-forbid" when town is not null:
                if (int.TryParse(value, out int bfi) && bfi >= 0 && bfi < town.TownBeds.Count)
                {
                    var b = town.TownBeds[bfi];
                    Send(new SetBedForbidden(b.Site, !b.Forbidden) { Tick = 0 });
                }
                break;
            case "bed-assign" when town is not null:
                if (int.TryParse(value, out int bai) && bai >= 0 && bai < town.TownBeds.Count)
                {
                    string bSite = town.TownBeds[bai].Site;
                    s_bedPickSite = s_bedPickSite == bSite ? null : bSite;
                }
                break;
            case "bed-clear" when town is not null:
                if (int.TryParse(value, out int bci) && bci >= 0 && bci < town.TownBeds.Count)
                    Send(new ClearBedOwners(town.TownBeds[bci].Site) { Tick = 0 });
                break;
            case "bed-toggle" when town is not null:
                int sep = value.IndexOf(',');
                if (sep > 0
                    && int.TryParse(value[..sep], out int bti) && bti >= 0 && bti < town.TownBeds.Count
                    && ulong.TryParse(value[(sep + 1)..], out ulong rid))
                {
                    Send(new ToggleBedOwner(town.TownBeds[bti].Site, rid) { Tick = 0 });
                }
                break;
        }
    }

    /// <summary>
    /// The pack animals and caravan guard animals lines, whose animals each go with one caravan.
    /// </summary>
    static bool IsCaravanAnimalLine(WorkLine line) => line.Kind == PostKind.AnimalRole
        && (line.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal) || line.Key.StartsWith(FiefdomSystem.CaravanAnimalLine, StringComparison.Ordinal));

    /// <summary>
    /// "2 guards, 1 pack animal": a caravan's guards, then its animals of each kind when it has any.
    /// </summary>
    static string CaravanCounts(CaravanLine cv)
    {
        string text = FiefdomText.Plural("{1} guard", "{1} guards", cv.Guards, cv.Guards);
        if (cv.PackAnimals > 0) text += ", " + FiefdomText.Plural("{1} pack animal", "{1} pack animals", cv.PackAnimals, cv.PackAnimals);
        if (cv.GuardAnimals > 0) text += ", " + FiefdomText.Plural("{1} guard animal", "{1} guard animals", cv.GuardAnimals, cv.GuardAnimals);
        return text;
    }

    /// <summary>
    /// The caravan after <paramref name="current"/> in number order, then none (0), then the first again.
    /// </summary>
    static int NextCaravan(IReadOnlyList<CaravanLine> caravans, int current)
    {
        // The caravans at home after the current one in number order, then none (0), then round again; those out are skipped, as a move into
        // one is refused.
        int start = 0;
        for (int i = 0; i < caravans.Count; i++)
            if (caravans[i].Number == current) start = i + 1;
        for (int i = start; i < caravans.Count; i++)
            if (!caravans[i].Away) return caravans[i].Number;
        if (current != 0) return 0;
        for (int i = 0; i < caravans.Count; i++)
            if (!caravans[i].Away) return caravans[i].Number;
        // Every caravan is out: name the first, so the move is refused with the reason rather than keeping the guard out of every caravan.
        return caravans.Count > 0 ? caravans[0].Number : 0;
    }

    /// <summary>
    /// The Road patrol after <paramref name="current"/> in number order, then none (0), then the first again.
    /// </summary>
    static int NextPatrol(IReadOnlyList<PatrolLine> patrols, int current)
    {
        // The patrols at home after the current one in number order, then none (0), then round again; those out are skipped, as a move into one
        // is refused.
        int start = 0;
        for (int i = 0; i < patrols.Count; i++)
            if (patrols[i].Number == current) start = i + 1;
        for (int i = start; i < patrols.Count; i++)
            if (!patrols[i].Away) return patrols[i].Number;
        if (current != 0) return 0;
        for (int i = 0; i < patrols.Count; i++)
            if (!patrols[i].Away) return patrols[i].Number;
        // Every patrol is out: name the first, so the move is refused with the reason rather than keeping the guard out of every patrol.
        return patrols.Count > 0 ? patrols[0].Number : 0;
    }

    /// <summary>
    /// The town after <paramref name="current"/> among the towns a patrol may walk to (nearest first), then no road, then the nearest again.
    /// </summary>
    static string NextPatrolRoad(TownView town, string current)
    {
        if (town.TradeTowns.Count == 0) return "";
        if (current.Length == 0) return town.TradeTowns[0].Id;
        for (int i = 0; i < town.TradeTowns.Count; i++)
            if (town.TradeTowns[i].Id == current) return i + 1 < town.TradeTowns.Count ? town.TradeTowns[i + 1].Id : "";
        return "";
    }

    static string NextTradeDestination(TownView town)
    {
        if (town.TradeTowns.Count == 0) return "";
        if (string.IsNullOrEmpty(town.TraderDestination)) return town.TradeTowns[0].Id;
        for (int i = 0; i < town.TradeTowns.Count; i++)
            if (town.TradeTowns[i].Id == town.TraderDestination)
                return i + 1 < town.TradeTowns.Count ? town.TradeTowns[i + 1].Id : "";
        return "";
    }

    /// <summary>
    /// Conservative character capacity for one line of text inside <paramref name="widthPx"/> layout pixels at <paramref name="scale"/>
    /// (MeitouClient draws UiNode labels without clipping or auto-wrapping).
    /// </summary>
    /// <summary>
    /// A small button's width: <paramref name="width"/>, sized for the English, or wider when <paramref name="english"/>'s translation needs it.
    /// </summary>
    static float ButtonW(string english, float width) => Math.Max(width, FiefdomText.ShownWidth(FiefdomText.T(english), SmallButtonScale) + 14f);

    static int CharsFor(float widthPx, float scale = 0.90f) =>
        Math.Max(6, (int)MathF.Floor(Math.Max(0f, widthPx) / (7.6f * FiefdomText.Widen * scale)));

    /// <summary>
    /// Truncates plain <paramref name="text"/> to fit within <paramref name="widthPx"/> layout pixels at <paramref name="scale"/>, appending "..."
    /// when shortened. Never breaks inline colour tags (always call before <see cref="Esc"/> and before prepending colour codes).
    /// </summary>
    static string FitText(string text, float widthPx, float scale = 0.90f)
    {
        text = FiefdomText.T(text);
        int max = CharsFor(widthPx, scale);
        if (ColumnsOf(text) <= max) return text;
        return max <= 3 ? Columns(text, 0, max) : string.Concat(Columns(text, 0, max - 3).TrimEnd(), "...");
    }

    /// <summary>
    /// How many character widths a character takes: 2 for Chinese, Japanese and Korean characters and full-width forms, 1 for the rest.
    /// </summary>
    static int ColumnsOf(char c) => c >= '\u2E80' ? 2 : 1;

    /// <summary>
    /// Whether a line may break before <paramref name="at"/> without a space: next to a Chinese, Japanese or Korean character, which run
    /// without spaces, but never before closing punctuation or after an opening bracket.
    /// </summary>
    static bool CanBreakBefore(string text, int at) =>
        (ColumnsOf(text[at]) == 2 || ColumnsOf(text[at - 1]) == 2)
        && "\uFF0C\u3002\uFF1A\uFF1B\u3001\uFF09\uFF01\uFF1F\u300D\u300F".IndexOf(text[at]) < 0 && "\uFF08\u300C\u300E".IndexOf(text[at - 1]) < 0;

    static int ColumnsOf(string text)
    {
        int n = 0;
        foreach (char c in text) n += ColumnsOf(c);
        return n;
    }

    /// <summary>The longest part of <paramref name="text"/> from <paramref name="start"/> within <paramref name="columns"/> widths.</summary>
    static string Columns(string text, int start, int columns) => text[start..ColumnsEnd(text, start, columns)];

    static int ColumnsEnd(string text, int start, int columns)
    {
        int end = start, n = 0;
        while (end < text.Length && n + ColumnsOf(text[end]) <= columns) n += ColumnsOf(text[end++]);
        return end;
    }

    /// <summary>
    /// Appends one or more wrapped labels into a column-flow container so prose never overflows <paramref name="widthPx"/>.
    /// </summary>
    static void AddWrappedLines(UiNode into, Keys keys, string idPrefix, string text, float widthPx, string style, float scale = 0.85f,
        float lineH = 18f, string linePrefix = "")
    {
        int max = Math.Max(12, CharsFor(widthPx, scale) - linePrefix.Length);
        int n = 0;
        foreach (string chunk in WrapText(text, max))
        {
            into.Children.Add(new UiNode(keys.Node(n == 0 ? idPrefix : $"{idPrefix}-{n}"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, lineH), Style = style, Text = linePrefix + Esc(chunk),
            });
            n++;
        }
    }

    /// <summary>
    /// <paramref name="text"/> (translated first) in lines of at most <paramref name="maxChars"/> character widths, broken at spaces where
    /// there are any (Chinese has none, so it breaks anywhere).
    /// </summary>
    static IEnumerable<string> WrapText(string text, int maxChars)
    {
        text = FiefdomText.T(text);
        if (ColumnsOf(text) <= maxChars) { yield return text; yield break; }
        int start = 0;
        while (start < text.Length)
        {
            int end = ColumnsEnd(text, start, maxChars);
            if (end <= start) end = start + 1;
            if (end >= text.Length) { yield return text[start..]; yield break; }
            int cut = start;
            for (int k = end; k > start; k--)
                if (text[k] == ' ' || CanBreakBefore(text, k)) { cut = k; break; }
            if (cut <= start) cut = end;
            yield return text[start..cut];
            start = cut + (cut < text.Length && text[cut] == ' ' ? 1 : 0);
        }
    }

    /// <summary>
    /// Returns the live draft for <paramref name="titleKey"/> when being edited, else the saved title from <see cref="FiefdomSystem.View"/>.
    /// </summary>
    static JobTitle CurrentTitle(string titleKey) =>
        s_titleDrafts.TryGetValue(titleKey, out var draft) ? draft : FiefdomSystem.View.Titles.GetValueOrDefault(titleKey, JobTitle.Empty);

    /// <summary>
    /// Handles text changes from search boxes and Before / After title edit boxes.
    /// </summary>
    static void OnText(string argument, string text)
    {
        int colon = argument.IndexOf(':');
        if (colon < 0) return;
        string kind = argument[..colon], target = argument[(colon + 1)..];
        string raw = text.Replace("\r", "").Replace("\n", "");
        if (kind == "search")
        {
            if (raw.Length > 40) raw = raw[..40];
            if (target == "work") s_workSearch = raw;
            else if (target == "res") s_resSearch = raw;
            else if (target == "policy") s_policySearch = raw;
            return;
        }
        if (kind == "cj-new-name")
        {
            s_newCustomName = raw.Length > 36 ? raw[..36] : raw;
            return;
        }
        if (kind == "cj-rename" && target.Length > 0)
        {
            string trimmed = raw.Length > 36 ? raw[..36] : raw;
            if (trimmed.Trim().Length > 0) Send(new RenameCustomJob(target, trimmed) { Tick = 0 });
            return;
        }
        if (target.Length == 0) return;
        var cur = CurrentTitle(target);
        JobTitle next;
        if (kind == "before")
        {
            if (raw.Length > JobTitle.MaxPartLength) raw = raw[..JobTitle.MaxPartLength];
            next = cur with { Before = raw };
        }
        else if (kind == "after")
        {
            if (raw.Length > JobTitle.MaxPartLength) raw = raw[..JobTitle.MaxPartLength];
            next = cur with { After = raw };
        }
        else if (kind == "replace")
        {
            if (raw.Length > JobTitle.MaxReplaceLength) raw = raw[..JobTitle.MaxReplaceLength];
            next = cur with { Replace = raw };
        }
        else return;
        s_titleDrafts[target] = next;
        Send(new SetJobTitle(target, next.Before, next.After, next.Replace, next.Dialogue, next.Places) { Tick = 0 });
    }

    /// <summary>
    /// A whole number from an argument (0 when it is not one).
    /// </summary>
    /// <summary>
    /// A character's id as a button's argument, so a list that changes before the click acts on no one rather than on whoever took the row.
    /// </summary>
    static string IdText(CharacterId id) => string.Create(CultureInfo.InvariantCulture, $"{id.Slot}.{id.Generation}");

    static int Number(string text) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) ? n : 0;

    /// <summary>
    /// The item at <paramref name="index"/>, or null.
    /// </summary>
    static T? Pick<T>(IReadOnlyList<T> list, int index) where T : class => index >= 0 && index < list.Count ? list[index] : null;

    /// <summary>
    /// The next fate a race or faction row's button gives: cage, enslave, execute, then round again.
    /// </summary>
    static DownedFate NextFate(DownedFate fate) => fate switch
    {
        DownedFate.Cage => DownedFate.Enslave,
        DownedFate.Enslave => DownedFate.Execute,
        _ => DownedFate.Cage,
    };

    /// <summary>
    /// The player's next sentence for a prisoner: the town decides (steward or policy), then hold, enslave, execute, then round again.
    /// </summary>
    static Sentence NextSentence(PrisonerLine prisoner) =>
        !prisoner.ByPlayer ? Sentence.Keep
        : prisoner.Sentence switch { Sentence.Keep => Sentence.Enslave, Sentence.Enslave => Sentence.Execute, _ => Sentence.None };

    /// <summary>
    /// The Prisoners list's sentence button.
    /// </summary>
    static string SentenceButton(PrisonerLine prisoner) =>
        !prisoner.ByPlayer ? "Town decides"
        : prisoner.Sentence switch { Sentence.Enslave => "Enslave", Sentence.Execute => "Execute", _ => "Hold" };

    /// <summary>
    /// A prisoner's sentence as the Prisoners list shows it.
    /// </summary>
    static string SentenceText(PrisonerLine prisoner, TownView town)
    {
        string by = prisoner.ByPlayer ? "by you" : prisoner.ByPolicy ? "by town policy" : "by the steward";
        return prisoner.Sentence switch
        {
            Sentence.Keep => FiefdomText.T($"held indefinitely ({by})"),
            Sentence.Execute => FiefdomText.T($"to be executed ({by})"),
            Sentence.Enslave when !town.EnslavePrisoners => FiefdomText.T($"to be enslaved ({by}); slavery is off in Policies"),
            Sentence.Enslave => FiefdomText.T($"to be enslaved ({by})"),
            _ when town.StewardId.IsNone && town.NoStewardSentence == Sentence.Keep => "no sentence: held until you or a steward give one",
            _ => "awaiting the steward's sentence",
        };
    }

    /// <summary>
    /// The selected work line in <paramref name="town"/>, or null when none is selected or it no longer exists.
    /// </summary>
    static WorkLine? ActiveLine(TownView town) =>
        s_line is { } key ? town.Lines.FirstOrDefault(l => l.Key == key) : null;

    /// <summary>
    /// Work category index (1 Production, 2 Shops, 3 Defense, 4 Town Roles, 5 Animals).
    /// </summary>
    static int WorkCategoryOf(WorkLine line) => line.Kind switch
    {
        PostKind.Counter => 2,
        PostKind.Guard or PostKind.GateGuard or PostKind.Turret or PostKind.PatrolLeader or PostKind.RoadGuard => 3,
        PostKind.Runner or PostKind.Jailor or PostKind.Trader or PostKind.CaravanGuard or PostKind.BeastHandler => 4,
        PostKind.AnimalRole or PostKind.AnimalOffer => 5,
        PostKind.CustomJob => 6,
        _ => 1,
    };

    #endregion

    #region The Fiefdom window

    /// <summary>
    /// The five-tab Fiefdom window (up to 1140 by 720 at 1080 lines and 100%, scaled with the interface and clamped cleanly inside smaller
    /// viewports) over a clear backdrop that closes it on a click outside.
    /// </summary>
    static UiNode BuildWindow(UiFrameContext frame, Keys keys)
    {
        var hidden = new UiNode(keys.Node("window-backdrop")) { Visible = false };
        if (s_window is not { } window) return hidden;

        var fiefdom = FiefdomSystem.View;
        if (!fiefdom.Towns.Contains(window.Town) || !fiefdom.Details.TryGetValue(window.Town, out var town)
            || !FiefdomSystem.LocalViewer.OwnsFaction(town.OwnerFaction))
        {
            s_window = null;
            ClearTitleUiState();
            return hidden;
        }

        // Laid out in pixels of a 1080-line screen at 100% and drawn at the interface scale, so on a large screen or a raised Interface
        // scale the window grows with its text; it never outgrows the screen.
        var view = LayoutView(frame);
        float winW = Math.Min(Math.Clamp(view.Width - 40f, 700f, 1140f), Math.Max(320f, view.Width - 16f));
        float winH = Math.Min(Math.Clamp(view.Height - 40f, 500f, 720f), Math.Max(240f, view.Height - 16f));
        float winX = Math.Max(8f, (view.Width - winW) / 2f);
        float winY = Math.Max(8f, (view.Height - winH) / 2f);

        var panel = new UiNode(keys.Node("window")) { Placement = P(winW, winH, winX, winY), Style = keys.Panel };

        // Header strip (title, live status pills, close button)
        const float pad = 10f, headerH = 36f;
        float headerW = winW - pad * 2;
        var header = new UiNode(keys.Node("win-header")) { Placement = P(headerW, headerH, pad, 8f), Style = keys.HeaderBar };

        long net = town.Budget.NetPerDay;
        string netHex = net >= 0 ? HexGood : HexBad;
        string netSign = net >= 0 ? "+" : "";
        string openHex = town.Open ? HexGood : HexBad;
        string idleHex = town.Unposted.Count > 0 ? HexGold : HexDim;
        (string Id, string Text, float W, bool Essential)[] pills =
        [
            ("pill-res", FiefdomText.T($"Residents {HexBright}{town.Residents}/{town.Cap}"), 112f, true),
            ("pill-beds", FiefdomText.T($"Beds {HexBright}{town.FreeBeds} free"), 92f, false),
            ("pill-idle", FiefdomText.T($"Idle {idleHex}{town.Unposted.Count}"), 62f, false),
            ("pill-net", FiefdomText.T($"Net {netHex}{netSign}{FiefdomView.FormatNum(net)}/d"), 124f, true),
            ("pill-open", FiefdomText.T($"Settlers {openHex}{(town.Open ? "Open" : "Closed")}"), 104f, true),
        ];
        bool compactHeader = headerW < 800f;
        float pillRight = 34f; // leave space for X close button
        for (int p = pills.Length - 1; p >= 0; p--)
        {
            var pill = pills[p];
            if (compactHeader && !pill.Essential) continue;
            float pillW = Math.Max(pill.W, FiefdomText.ShownWidth(pill.Text, 0.85f) + 12f);
            header.Children.Add(new UiNode(keys.Node(pill.Id), UiNodeKind.Label)
            {
                Placement = P(pillW, 24f, Right: pillRight, Top: 6f), Style = keys.Pill, Text = pill.Text,
            });
            pillRight += pillW + 5f;
        }

        float titleW = Math.Max(110f, headerW - pillRight - 16f);
        bool canManage = FiefdomSystem.LocalViewer.CanManage(town);
        string readOnly = FiefdomText.T("(Read-only)");
        string fullTitle = canManage ? FiefdomText.T($"Fiefdom: {town.Name}") : FiefdomText.T($"Fiefdom: {town.Name}") + " " + readOnly;
        string fitTitle = FitText(fullTitle, titleW, 1.08f);
        string titleText = !canManage && fitTitle.EndsWith(readOnly, StringComparison.Ordinal)
            ? $"{Esc(fitTitle[..^readOnly.Length])}{HexDim}{Esc(readOnly)}"
            : Esc(fitTitle);
        header.Children.Add(new UiNode(keys.Node("window-title"), UiNodeKind.Label)
        {
            Placement = P(titleW, headerH, 10f, 0f), Style = keys.TitleLeft, Text = titleText,
            Tooltip = fitTitle != fullTitle ? fullTitle : "",
        });

        header.Children.Add(new UiNode(keys.Node("window-close"), UiNodeKind.Button)
        {
            Placement = P(24f, 24f, Right: 5f, Top: 6f), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "close",
        });
        panel.Children.Add(header);

        // Body container (made before the tab buttons for the window hooks, which get it; it joins the panel after them either way)
        const float bodyY = TabY + TabH + 8f;
        float bodyW = winW - pad * 2;
        float bodyH = winH - bodyY - 10f;
        var body = new UiNode(keys.Node("win-body")) { Placement = P(bodyW, bodyH, pad, bodyY), Pickable = false };

        // With a window hook registered the tabs and the window are shaped by the hooks; a hook that fails is switched off and the window is
        // built again without it.
        if (FiefdomWindow.HasHooks) return BuildShapedWindow(frame, keys, fiefdom, window, town, panel, body, winW, bodyW, bodyH) ?? BuildWindow(frame, keys);

        // Five top-level tabs
        int tab = Array.IndexOf(TabIds, s_tabId);
        if (tab < 0)
        {
            tab = 0;
            s_tabId = TabIds[0];
        }
        for (int i = 0; i < Tabs.Length; i++) AddTabButton(panel, keys, winW, i, Tabs.Length, Tabs[i], i == tab, $"tab:{i}");

        BuildOwnTab(tab, body, bodyW, bodyH, keys, fiefdom, window, town);
        panel.Children.Add(body);
        return WindowRoot(keys, panel);
    }

    /// <summary>
    /// The tab bar's top and height and the gap between its buttons, in layout pixels.
    /// </summary>
    const float TabY = 48f, TabH = 28f, TabGap = 6f;

    /// <summary>
    /// Adds tab button <paramref name="i"/> of <paramref name="count"/> (node id <c>tab-</c>i) to <paramref name="panel"/>, a window
    /// <paramref name="winW"/> wide: <paramref name="caption"/>, lit when <paramref name="chosen"/>, running Fiefdom's action with
    /// <paramref name="argument"/>.
    /// </summary>
    static void AddTabButton(UiNode panel, Keys keys, float winW, int i, int count, string caption, bool chosen, string argument)
    {
        const float pad = 10f;
        float tabW = (winW - pad * 2 - TabGap * (count - 1)) / count;
        panel.Children.Add(new UiNode(keys.Node($"tab-{i}"), UiNodeKind.Button)
        {
            Placement = P(tabW, TabH, pad + i * (tabW + TabGap), TabY),
            Style = chosen ? keys.Chosen : keys.Button,
            Text = caption,
            Action = keys.Do,
            Argument = argument,
        });
    }

    /// <summary>
    /// Fills <paramref name="body"/> with Fiefdom's own tab number <paramref name="tab"/> (an index into <see cref="TabIds"/>).
    /// </summary>
    static void BuildOwnTab(int tab, UiNode body, float bodyW, float bodyH, Keys keys, FiefdomView fiefdom, Window window, TownView town)
    {
        switch (tab)
        {
            case 1:
                BuildWorkTab(body, bodyW, bodyH, keys, town);
                break;
            case 2:
                BuildResidentsTab(body, bodyW, bodyH, keys, town);
                break;
            case 3:
                BuildSettlersTab(body, bodyW, bodyH, keys, town);
                break;
            case 4:
                BuildPoliciesTab(body, bodyW, bodyH, keys, town);
                break;
            default:
                BuildOverviewTab(body, bodyW, bodyH, keys, fiefdom.Counts.GetValueOrDefault(window.Town), town);
                break;
        }
    }

    /// <summary>
    /// The window's root: the clear backdrop that closes the window on a click outside it, holding <paramref name="panel"/>.
    /// </summary>
    static UiNode WindowRoot(Keys keys, UiNode panel)
    {
        var root = new UiNode(keys.Node("window-backdrop")) { Style = keys.Backdrop, Action = keys.Do, Argument = "close" };
        root.Children.Add(panel);
        return root;
    }

    /// <summary>
    /// The rest of the window while window hooks are registered: the hooks shape the tab list, the chosen tab fills <paramref name="body"/> (its own
    /// builder, else Fiefdom's for one of Fiefdom's ids), and the hooks shape the finished window. Null when a hook failed: it is switched off by
    /// then, and the caller builds the window again without it.
    /// </summary>
    static UiNode? BuildShapedWindow(UiFrameContext frame, Keys keys, FiefdomView fiefdom, Window window, TownView town, UiNode panel, UiNode body,
        float winW, float bodyW, float bodyH)
    {
        var hooks = FiefdomWindow.Hooks;
        int shapeFrame = FiefdomWindow.NextFrame();
        var context = new FiefdomWindowContext(frame, town, body, bodyW, bodyH, s_tabId);
        var tabs = new List<FiefdomWindowTab>(Tabs.Length + 2);
        for (int i = 0; i < Tabs.Length; i++) tabs.Add(new FiefdomWindowTab(TabIds[i], Tabs[i]));

        foreach (var (id, hook) in hooks)
        {
            try
            {
                hook.ShapeTabs(context, tabs);
                if (tabs.Contains(null!)) throw new InvalidOperationException("The tab list holds a null tab.");
            }
            catch (Exception e)
            {
                FiefdomWindow.SwitchOff(id, hook, nameof(IFiefdomWindowHook.ShapeTabs), e);
                return null;
            }
            FiefdomWindow.ClaimBuilders(tabs, id, shapeFrame);
        }

        int chosen = tabs.FindIndex(t => t.Id == s_tabId);
        if (chosen < 0 && tabs.Count > 0)
        {
            chosen = 0;
            s_tabId = tabs[0].Id;
        }
        for (int i = 0; i < tabs.Count; i++) AddTabButton(panel, keys, winW, i, tabs.Count, tabs[i].Caption, i == chosen, $"tab-id:{tabs[i].Id}");

        context.SelectedTab = chosen >= 0 ? tabs[chosen].Id : "";
        if (chosen >= 0 && tabs[chosen] is { } shown)
        {
            if (shown.Build is { } build)
            {
                try
                {
                    build(context);
                }
                catch (Exception e)
                {
                    // Every builder in the list was claimed this frame by the hook that left it there, so the owner is one of these hooks.
                    var (owner, builder) = hooks.FirstOrDefault(h => h.Id == shown.BuildOwner);
                    if (builder is null)
                    {
                        body.Children.Clear();
                        FiefdomSystem.Log($"window tab {shown.Id}: its builder failed: {e}");
                    }
                    else
                    {
                        FiefdomWindow.SwitchOff(owner, builder, $"builder for tab {shown.Id}", e);
                        return null;
                    }
                }
            }
            else if (Array.IndexOf(TabIds, shown.Id) is var own and >= 0)
            {
                BuildOwnTab(own, body, bodyW, bodyH, keys, fiefdom, window, town);
            }
        }
        panel.Children.Add(body);

        var root = WindowRoot(keys, panel);
        foreach (var (id, hook) in hooks)
        {
            try
            {
                hook.ShapeWindow(context, root);
            }
            catch (Exception e)
            {
                FiefdomWindow.SwitchOff(id, hook, nameof(IFiefdomWindowHook.ShapeWindow), e);
                return null;
            }
        }
        return root;
    }

    #endregion

    #region Tab 0: Overview

    static void BuildOverviewTab(UiNode parent, float w, float h, Keys keys, TownCounts? counts, TownView town)
    {
        counts ??= new TownCounts(0, 0, 0, 0, 0);
        float y = 0f;

        // Loudly flag enslaved, captured, or missing residents at the top of Overview
        int awayCount = 0, enslavedCount = 0;
        foreach (var p in town.People)
        {
            if (p.Status == ResidentStatus.Normal) continue;
            awayCount++;
            if (p.Status == ResidentStatus.Enslaved) enslavedCount++;
        }
        if (awayCount > 0)
        {
            string alertTitle = enslavedCount > 0 ? "Enslaved / missing: " : "Missing residents: ";
            string alertMsg = FiefdomText.Plural("{1} townsperson cannot work right now. Job slots stay reserved until you unassign or evict them.",
                "{1} townspeople cannot work right now. Job slots stay reserved until you unassign or evict them.", awayCount, awayCount);
            var alertBar = new UiNode(keys.Node("ov-missing-alert")) { Placement = P(w, 32f, 0f, y), Style = keys.NoticeBar };
            alertBar.Children.Add(new UiNode(keys.Node("ov-missing-txt"), UiNodeKind.Label)
            {
                Placement = P(Math.Max(160f, w - 118f), 20f, 10f, 6f), Style = keys.Text,
                Text = $"{HexBad}{alertTitle}{HexInk}{Esc(FitText(alertMsg, Math.Max(160f, w - 118f) - 130f, 0.90f))}",
                Tooltip = alertTitle + alertMsg,
            });
            alertBar.Children.Add(new UiNode(keys.Node("ov-missing-btn"), UiNodeKind.Button)
            {
                Placement = P(100f, 22f, Right: 6f, Top: 5f), Style = keys.SmallChosen,
                Text = "View missing", Action = keys.Do, Argument = "jump-missing",
            });
            parent.Children.Add(alertBar);
            y += 38f;
        }

        // Pin waiting and incoming settler groups right at the top
        foreach (var group in town.Groups)
        {
            float btnArea = !group.Waiting ? 0f : group.CannotAccept is null ? 156f : 80f;
            float txtW = Math.Max(160f, w - btnArea - 20f);
            int maxChars = Math.Max(28, (int)(txtW / 7.2f));
            string prefix = group.Waiting ? "At the gate: " : "On their way: ";
            var lines = WrapText(prefix + group.Text, maxChars).ToList();
            var whyLines = group.Waiting && group.CannotAccept is { } why ? WrapText(FiefdomText.T($"Cannot accept: {why}."), maxChars).ToList() : [];
            float barH = Math.Max(32f, (lines.Count + whyLines.Count) * 18f + 12f);

            var bar = new UiNode(keys.Node($"ov-group-{group.Serial}")) { Placement = P(w, barH, 0f, y), Style = group.Waiting ? keys.NoticeBar : keys.RowOdd };
            float ly = 6f;
            for (int li = 0; li < lines.Count; li++)
            {
                string lineTxt = li == 0
                    ? $"{(group.Waiting ? HexGold : HexBright)}{prefix}{HexInk}{Esc(lines[li][prefix.Length..])}"
                    : $"{HexInk}{Esc(lines[li])}";
                bar.Children.Add(new UiNode(keys.Node($"ov-group-txt-{group.Serial}-{li}"), UiNodeKind.Label)
                {
                    Placement = P(txtW, 18f, 10f, ly), Style = keys.Text, Text = lineTxt,
                });
                ly += 18f;
            }
            for (int wi = 0; wi < whyLines.Count; wi++)
            {
                bar.Children.Add(new UiNode(keys.Node($"ov-group-why-{group.Serial}-{wi}"), UiNodeKind.Label)
                {
                    Placement = P(txtW, 18f, 10f, ly), Style = keys.Note, Text = $"{HexBad}{Esc(whyLines[wi])}",
                });
                ly += 18f;
            }
            if (group.Waiting)
            {
                if (group.CannotAccept is null)
                {
                    bar.Children.Add(new UiNode(keys.Node($"ov-accept-{group.Serial}"), UiNodeKind.Button)
                    {
                        Placement = P(70f, 24f, Right: 82f, Top: 4f), Style = keys.SmallChosen, Text = "Accept", Action = keys.Do, Argument = $"accept:{group.Serial}",
                    });
                }
                bar.Children.Add(new UiNode(keys.Node($"ov-refuse-{group.Serial}"), UiNodeKind.Button)
                {
                    Placement = P(70f, 24f, Right: 6f, Top: 4f), Style = keys.Small, Text = "Refuse", Action = keys.Do, Argument = $"refuse:{group.Serial}",
                });
            }
            parent.Children.Add(bar);
            y += barH + 6f;
        }

        float remH = h - y;
        const float colGap = 10f;
        float colW = (w - colGap) / 2f;

        // Left column: Town Summary card + scrollable Town News card
        string visNote = FiefdomText.T(town.VisitorDrawNote);
        int maxVisChars = Math.Max(24, (int)((colW - 110f) / 7.2f));
        var visLines = WrapText(visNote, maxVisChars).ToList();
        float summaryH = 128f + Math.Max(1, visLines.Count) * 18f;
        var summary = MakeCard(keys, "ov-summary", "TOWN SUMMARY", town.Region, 0f, y, colW, summaryH);
        int totalPlaces = town.Lines.Sum(l => l.Capacity == int.MaxValue || l.Kind is PostKind.CaravanGuard or PostKind.RoadGuard ? l.Holders.Count : l.Capacity);
        int filledPlaces = town.Lines.Sum(l => l.Holders.Count);
        float sy = 28f;
        float kvW = colW - 12f;
        sy = AddKvRow(summary, keys, "ov-s-bld", sy, 0, "Buildings", FiefdomText.T($"{counts.Buildings} ({counts.Homes} homes, {counts.Storehouses} storehouses)"), kvW);
        sy = AddKvRow(summary, keys, "ov-s-posts", sy, 1, "Work posts", FiefdomText.T($"{filledPlaces} of {totalPlaces} places filled"), kvW);
        sy = AddKvRow(summary, keys, "ov-s-boxes", sy, 2, "Storage boxes", FiefdomText.T($"{counts.TownStock} town stock, {counts.Boxes - counts.TownStock} kept for you"), kvW);
        var visRow = new UiNode(keys.Node("ov-s-vis"))
        {
            Placement = P(new UiLength(-12f, 1f), visLines.Count * 18f + 6f, 6f, sy), Style = keys.RowOdd, Pickable = false,
        };
        visRow.Children.Add(new UiNode(keys.Node("ov-s-vis-k"), UiNodeKind.Label)
        {
            Placement = P(96f, 18f, 6f, 3f), Style = keys.Text, Text = "Visitor draw",
        });
        for (int vi = 0; vi < visLines.Count; vi++)
        {
            visRow.Children.Add(new UiNode(keys.Node($"ov-s-vis-v-{vi}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-108f, 1f), 18f, Right: 6f, Top: 3f + vi * 18f), Style = keys.RightText, Text = Esc(visLines[vi]),
            });
        }
        summary.Children.Add(visRow);
        parent.Children.Add(summary);

        float newsY = y + summaryH + 8f;
        float newsH = Math.Max(80f, h - newsY);
        var newsCard = MakeCard(keys, "ov-news", "TOWN NEWS", "", 0f, newsY, colW, newsH);
        var newsScroll = new UiNode(keys.Node("ov-news-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(colW - 12f, newsH - 34f, 6f, 28f), Flow = UiFlow.Column, Gap = Px(2f), ScrollBar = true, ScrollStep = Px(24f),
        };
        if (town.News.Count == 0)
        {
            newsScroll.Children.Add(new UiNode(keys.Node("ov-news-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 22f), Style = keys.Note, Text = "Nothing yet.",
            });
        }
        else
        {
            int maxNewsChars = Math.Max(26, (int)((colW - 42f) / 7.2f));
            int idx = 0;
            for (int i = town.News.Count - 1; i >= 0; i--)
            {
                var wrapped = WrapText(FiefdomText.ShowNews(town.News[i]), maxNewsChars).ToList();
                var entry = new UiNode(keys.Node($"ov-news-{i}"))
                {
                    Placement = P(UiLength.Fill, wrapped.Count * 18f + 4f),
                    Style = idx % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    Pickable = false,
                };
                for (int wi = 0; wi < wrapped.Count; wi++)
                {
                    entry.Children.Add(new UiNode(keys.Node($"ov-news-{i}-{wi}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-12f, 1f), 18f, 6f, 2f + wi * 18f), Style = keys.Text, Text = Esc(wrapped[wi]),
                    });
                }
                newsScroll.Children.Add(entry);
                idx++;
            }
        }
        newsCard.Children.Add(newsScroll);
        parent.Children.Add(newsCard);

        // Right column: Daily Budget card + Town Economy card (scrollable if a waiting banner shrinks the area) + footer
        float rightX = colW + colGap;
        float rightAvailH = Math.Max(140f, remH - 34f);
        var b = town.Budget;
        bool hasLastDay = town.LastPaid > 0 || town.LastUnpaid > 0;
        float budgetCardH = 28f + (hasLastDay ? 10 : 9) * 25f + 12f + 6f;
        const float econCardH = 28f + 3 * 40f + 8f;
        bool rightNeedsScroll = rightAvailH < budgetCardH + 8f + econCardH;
        float cardW = rightNeedsScroll ? colW - 14f : colW;
        float cardKvW = cardW - 12f;

        string netSign = b.NetPerDay >= 0 ? "+" : "";
        string netStr = FiefdomText.T($"{(b.NetPerDay >= 0 ? HexGood : HexBad)}{netSign}{FiefdomView.FormatNum(b.NetPerDay)} cats/day");
        var budget = MakeCard(keys, "ov-budget", "DAILY BUDGET (ESTIMATE)", netStr, rightNeedsScroll ? 0f : rightX, rightNeedsScroll ? 0f : y, cardW, budgetCardH);
        float by = 28f;
        by = AddKvRow(budget, keys, "ov-b-w", by, 0, "Worker wages", FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.WorkerWagesPerDay)} cats"), cardKvW);
        by = AddKvRow(budget, keys, "ov-b-g", by, 1, "Guard wages", FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.GuardWagesPerDay)} cats"), cardKvW);
        by = AddKvRow(budget, keys, "ov-b-r", by, 2, "Town role wages", FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.RoleWagesPerDay)} cats"), cardKvW);
        by = AddKvRow(budget, keys, "ov-b-wt", by, 3, FiefdomText.T($"{HexBright}Total projected wages"), FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.TotalWagesPerDay)} cats/day"), cardKvW);
        by += 6f;
        by = AddKvRow(budget, keys, "ov-b-mc", by, 4, "Merchant cuts (yesterday)", FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayMerchantCut)} cats"), cardKvW);
        by = AddKvRow(budget, keys, "ov-b-ds", by, 5, "Direct sales & inn (yesterday)", FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayDirectSales)} cats"), cardKvW);
        by = AddKvRow(budget, keys, "ov-b-tr", by, 6, "Caravan profit (yesterday)", FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayTraderProfit)} cats"), cardKvW);
        by = AddKvRow(budget, keys, "ov-b-tt", by, 7, FiefdomText.T($"{HexBright}Yesterday's total takings"), FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayTakings)} cats"), cardKvW);
        by += 6f;
        by = AddKvRow(budget, keys, "ov-b-td", by, 8, "Today's takings so far", FiefdomText.T($"{HexGold}+{FiefdomView.FormatNum(b.TodayTakings)} cats"), cardKvW);
        if (hasLastDay)
        {
            string unpaidPart = town.LastUnpaid > 0 ? FiefdomText.T($", {HexBad}{town.LastUnpaid} unpaid") : "";
            AddKvRow(budget, keys, "ov-b-last", by, 9, "Last day change", FiefdomText.T($"{HexInk}{FiefdomView.FormatNum(town.LastPaid)} cats paid{unpaidPart}"), cardKvW);
        }

        bool canManage = FiefdomSystem.LocalViewer.CanManage(town);
        var econ = town.Economy;
        bool anyOverride = econ.WorkerWageOverride.HasValue || econ.GuardWageOverride.HasValue || econ.InnPriceOverride.HasValue;
        var econCard = MakeCard(keys, "ov-econ", "TOWN ECONOMY", anyOverride ? "Custom rates" : "Global defaults",
            rightNeedsScroll ? 0f : rightX, rightNeedsScroll ? 0f : y + budgetCardH + 8f, cardW, econCardH);
        float ey = 28f;
        ey = AddEconomyRow(econCard, keys, "ov-e-worker", ey, 0, cardKvW, canManage,
            "Worker wage", FiefdomText.T($"{econ.EffectiveWorkerWage}c/shift"), econ.WorkerWageOverride.HasValue,
            FiefdomText.T(econ.WorkerWageStatus), econ.WorkerWageTone, "worker",
            "Per-town shift wage for workstations, town roles, and non-guard custom jobs. Higher pay attracts skilled workers and raises pull; stingy pay risks quitting.");
        ey = AddEconomyRow(econCard, keys, "ov-e-guard", ey, 1, cardKvW, canManage,
            "Guard wage",
            econ.EffectivePatrolWage != econ.EffectiveGuardWage
                ? FiefdomText.T($"{econ.EffectiveGuardWage}c/day (road: {econ.EffectivePatrolWage}c)")
                : FiefdomText.T($"{econ.EffectiveGuardWage}c/day"),
            econ.GuardWageOverride.HasValue,
            FiefdomText.T(econ.GuardWageStatus), econ.GuardWageTone, "guard",
            "Per-town daily wage for town guards, gate guards, guard custom jobs, and road patrols. Higher pay attracts tougher recruits and raises pull; low pay causes resignations.");
        AddEconomyRow(econCard, keys, "ov-e-inn", ey, 2, cardKvW, canManage,
            "Inn bed price", econ.EffectiveInnPrice <= 0 ? "Free" : FiefdomText.T($"{econ.EffectiveInnPrice}c/night"), econ.InnPriceOverride.HasValue,
            FiefdomText.T(econ.InnPriceStatus), econ.InnPriceTone, "inn",
            "Nightly bed price for visiting guests. Fair ceiling rises as your town opens stocked shops; overpriced rooms turn frugal visitors away and hurt draw.");

        if (rightNeedsScroll)
        {
            var rightScroll = new UiNode(keys.Node("ov-right-scroll"), UiNodeKind.ScrollView)
            {
                Placement = P(colW, rightAvailH, rightX, y), Flow = UiFlow.Column, Gap = Px(8f), ScrollBar = true, ScrollStep = Px(28f),
            };
            rightScroll.Children.Add(budget);
            rightScroll.Children.Add(econCard);
            parent.Children.Add(rightScroll);
        }
        else
        {
            parent.Children.Add(budget);
            parent.Children.Add(econCard);
        }

        float footY = y + rightAvailH + 6f;
        bool mapHidden = FiefdomSettings.Current.HideSettlersOnMap;
        float stopBtnW = Math.Min(138f, MathF.Floor(Math.Max(92f, (colW - 8f) * 0.48f)));
        float mapBtnW = Math.Min(148f, MathF.Floor(Math.Max(96f, colW - stopBtnW - 6f)));
        string mapBtnText = mapHidden ? "Map pins: Hidden" : "Map pins: Shown";
        parent.Children.Add(new UiNode(keys.Node("ov-map-hide"), UiNodeKind.Button)
        {
            Placement = P(mapBtnW, 26f, rightX, footY),
            Style = mapHidden ? keys.SmallChosen : keys.Small,
            Text = FitText(mapBtnText, mapBtnW - 10f, SmallButtonScale),
            Tooltip = "Hide or show unselected Fiefdom town residents, animals, and town slaves on your world map (syncs with Settings -> Mods -> Fiefdom).",
            Action = keys.Do,
            Argument = "toggle-map-hide",
        });
        const string ovHint = "Select a building or box to set its rules.";
        float hintLeft = rightX + mapBtnW + 8f;
        float hintW = Math.Max(0f, colW - mapBtnW - stopBtnW - 16f);
        if (hintW >= 90f)
        {
            string fitHint = FitText(ovHint, hintW, 0.85f);
            parent.Children.Add(new UiNode(keys.Node("ov-hint"), UiNodeKind.Label)
            {
                Placement = P(hintW, 26f, hintLeft, footY), Style = keys.Note, Text = fitHint,
                Tooltip = fitHint != ovHint ? ovHint : "",
            });
        }
        parent.Children.Add(new UiNode(keys.Node("window-stop"), UiNodeKind.Button)
        {
            Placement = P(stopBtnW, 26f, rightX + colW - stopBtnW, footY), Style = keys.Danger,
            Text = FitText("Stop being a town", stopBtnW - 10f, SmallButtonScale),
            Tooltip = "Stop being a town", Action = keys.Do, Argument = "stop",
        });
    }

    static float AddEconomyRow(UiNode card, Keys keys, string id, float y, int rowIdx, float rowW, bool canManage,
        string label, string valueText, bool isCustom, string statusText, EconomyTone tone, string argPrefix, string tooltip)
    {
        var row = new UiNode(keys.Node(id))
        {
            Placement = P(new UiLength(-12f, 1f), 38f, 6f, y),
            Style = rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd,
            Tooltip = tooltip,
        };
        // The Default box is as wide as its shown word (54 in English); the value and its buttons move left by the difference.
        float defW = ButtonW("Default", 54f), shift = defW - 54f;
        row.Children.Add(new UiNode(keys.Node(id + "-lbl"), UiNodeKind.Label)
        {
            Placement = P(canManage ? new UiLength(-200f - shift, 1f) : new UiLength(-130f, 1f), 18f, 6f, 2f), Style = keys.Text, Text = label, Tooltip = tooltip,
        });
        if (canManage)
        {
            row.Children.Add(new UiNode(keys.Node(id + "-minus"), UiNodeKind.Button)
            {
                Placement = P(24f, 19f, Right: 168f + shift, Top: 1f), Style = keys.Small, Text = "-", Action = keys.Do, Argument = $"econ:{argPrefix}-minus",
            });
            row.Children.Add(new UiNode(keys.Node(id + "-val"), UiNodeKind.Label)
            {
                Placement = P(78f, 18f, Right: 88f + shift, Top: 2f), Style = keys.RightText, Text = $"{(isCustom ? HexGold : HexBright)}{Esc(valueText)}",
            });
            row.Children.Add(new UiNode(keys.Node(id + "-plus"), UiNodeKind.Button)
            {
                Placement = P(24f, 19f, Right: 62f + shift, Top: 1f), Style = keys.Small, Text = "+", Action = keys.Do, Argument = $"econ:{argPrefix}-plus",
            });
            if (isCustom)
            {
                row.Children.Add(new UiNode(keys.Node(id + "-def"), UiNodeKind.Button)
                {
                    Placement = P(defW, 19f, Right: 4f, Top: 1f), Style = keys.Small, Text = "Default", Action = keys.Do, Argument = $"econ:{argPrefix}-default",
                });
            }
            else
            {
                row.Children.Add(new UiNode(keys.Node(id + "-def-lbl"), UiNodeKind.Label)
                {
                    Placement = P(defW, 18f, Right: 4f, Top: 2f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}Default"),
                });
            }
        }
        else
        {
            row.Children.Add(new UiNode(keys.Node(id + "-val"), UiNodeKind.Label)
            {
                Placement = P(120f, 18f, Right: 6f, Top: 2f), Style = keys.RightText, Text = $"{(isCustom ? HexGold : HexBright)}{Esc(valueText)}",
            });
        }
        string toneHex = tone switch
        {
            EconomyTone.Positive => HexGood,
            EconomyTone.Warning => HexGold,
            EconomyTone.Bad => HexBad,
            _ => HexDim,
        };
        string fitStatus = FitText(statusText, Math.Max(80f, rowW - 14f), 0.85f);
        row.Children.Add(new UiNode(keys.Node(id + "-status"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-12f, 1f), 16f, 6f, 21f), Style = keys.Note,
            Text = $"{toneHex}{Esc(fitStatus)}",
            Tooltip = fitStatus != statusText ? statusText : tooltip,
        });
        card.Children.Add(row);
        return y + 40f;
    }

    #endregion

    #region Tab 1: Work

    static void BuildWorkTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        if (town.Lines.Count == 0)
        {
            var empty = MakeCard(keys, "work-empty", "WORK POSTS", "", 0f, 0f, w, h);
            empty.Children.Add(new UiNode(keys.Node("work-none"), UiNodeKind.Label)
            {
                Placement = P(w - 24f, 24f, 12f, 36f), Style = keys.Text, Text = "No work posts yet.",
            });
            empty.Children.Add(new UiNode(keys.Node("work-none-how"), UiNodeKind.Label)
            {
                Placement = P(w - 24f, 44f, 12f, 64f), Style = keys.Note,
                Text = "Build benches, farms, wells, mines, turrets or shop counters, or set a building's Lives here to Guards.",
            });
            parent.Children.Add(empty);
            return;
        }

        // Row 1: Toolbar (Search + Clear, All/Open/Assigned, Sort, + New custom job, Put idle to work)
        float x = 0f;
        const float barH = 26f;
        bool hasIdle = town.Unposted.Count > 0;
        bool narrowBar = w < 780f;
        float idleBtnW = hasIdle ? (narrowBar ? 132f : 162f) : 0f;
        float newCustomW = narrowBar ? 106f : 122f;
        float sortW = narrowBar ? 98f : 122f;
        float rightUsed = newCustomW + (hasIdle ? idleBtnW + 6f : 0f);
        float fixedLeft = 56f + 44f + 2f + 56f + 2f + 74f + 6f + sortW + 14f;
        float maxSearch = Math.Clamp(w - fixedLeft - rightUsed, 64f, 168f);
        float searchW = s_workSearch.Length > 0 ? Math.Max(46f, maxSearch - 24f) : maxSearch;

        parent.Children.Add(new UiNode(keys.Node("work-search-lbl"), UiNodeKind.Label)
        {
            Placement = P(54f, barH, x, 0f), Style = keys.Note, Text = "Search:",
        });
        x += 56f;
        parent.Children.Add(new UiNode(keys.Node("work-search"), UiNodeKind.TextBox)
        {
            Placement = P(searchW, barH, x, 0f), Style = keys.Input, Text = s_workSearch, Action = keys.TextAction, Argument = "search:work", MaxLength = 40,
        });
        x += searchW + 3f;
        if (s_workSearch.Length > 0)
        {
            parent.Children.Add(new UiNode(keys.Node("work-search-clr"), UiNodeKind.Button)
            {
                Placement = P(21f, barH, x, 0f), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "clear-search:work",
            });
            x += 24f;
        }
        x += 4f;

        (string Id, string Label, int Val, float W)[] filters =
        [
            ("work-all", "All", 0, ButtonW("All", 44f)),
            ("work-open", "Open", 1, ButtonW("Open", 56f)),
            ("work-assigned", "Assigned", 2, ButtonW("Assigned", 74f)),
        ];
        foreach (var f in filters)
        {
            parent.Children.Add(new UiNode(keys.Node(f.Id), UiNodeKind.Button)
            {
                Placement = P(f.W, barH, x, 0f), Style = s_workFilter == f.Val ? keys.SmallChosen : keys.Small,
                Text = f.Label, Action = keys.Do, Argument = $"work-filter:{f.Val}",
            });
            x += f.W + 2f;
        }
        x += 4f;

        string sortText = FitText(WorkSortLabels[s_workSort], sortW - 10f, SmallButtonScale);
        parent.Children.Add(new UiNode(keys.Node("work-sort"), UiNodeKind.Button)
        {
            Placement = P(sortW, barH, x, 0f), Style = keys.Small, Text = sortText,
            Tooltip = sortText != WorkSortLabels[s_workSort] ? WorkSortLabels[s_workSort] : "",
            Action = keys.Do, Argument = "work-sort",
        });

        string newCustomText = narrowBar ? "+ Custom job" : "+ New custom job";
        parent.Children.Add(new UiNode(keys.Node("work-new-custom"), UiNodeKind.Button)
        {
            Placement = P(newCustomW, barH, Right: hasIdle ? idleBtnW + 6f : 0f, Top: 0f),
            Style = s_creatingCustomJob ? keys.SmallChosen : keys.Small,
            Text = newCustomText, Tooltip = "Create a new custom town job", Action = keys.Do, Argument = "cj-open-new",
        });

        if (hasIdle)
        {
            string idleLabel = FiefdomText.T($"Put {town.Unposted.Count} idle to work");
            string fitIdle = FitText(idleLabel, idleBtnW - 10f, SmallButtonScale);
            parent.Children.Add(new UiNode(keys.Node("work-idle"), UiNodeKind.Button)
            {
                Placement = P(idleBtnW, barH, Right: 0f, Top: 0f), Style = keys.SmallChosen,
                Text = fitIdle, Tooltip = fitIdle != idleLabel ? idleLabel : "", Action = keys.Do, Argument = "work-idle",
            });
        }

        // Row 2: Category pills with counts (scaled cleanly to stay within w)
        int[] catCounts = new int[WorkCategoryNames.Length];
        catCounts[0] = town.Lines.Count;
        foreach (var line in town.Lines) catCounts[WorkCategoryOf(line)]++;
        if (s_workCat > 0 && catCounts[s_workCat] == 0) s_workCat = 0;
        var shownCats = new List<(int Idx, string Cap, float RawW)>(WorkCategoryNames.Length);
        float totalCatW = 0f;
        for (int c = 0; c < WorkCategoryNames.Length; c++)
        {
            if (c > 0 && catCounts[c] == 0) continue;
            string cap = $"{FiefdomText.T(WorkCategoryNames[c])} ({catCounts[c]})";
            float cw = Math.Max(60f, ColumnsOf(cap) * 7.2f + 16f);
            shownCats.Add((c, cap, cw));
            totalCatW += cw + 4f;
        }
        float catScale = totalCatW - 4f > w && totalCatW > 4f ? (w - 4f * (shownCats.Count - 1)) / Math.Max(1f, totalCatW - 4f * shownCats.Count) : 1f;
        float cx = 0f;
        const float catY = 30f, catH = 22f;
        foreach (var (c, cap, rawW) in shownCats)
        {
            float cw = MathF.Floor(rawW * catScale);
            string fitCap = FitText(cap, cw - 10f, SmallButtonScale);
            parent.Children.Add(new UiNode(keys.Node($"work-cat-{c}"), UiNodeKind.Button)
            {
                Placement = P(cw, catH, cx, catY), Style = s_workCat == c ? keys.SmallChosen : keys.Small,
                Text = fitCap, Tooltip = fitCap != cap ? cap : "", Action = keys.Do, Argument = $"work-cat:{c}",
            });
            cx += cw + 4f;
        }

        // Filter and sort work lines (retaining their original index in town.Lines for action arguments)
        string q = s_workSearch.Trim();
        var visible = new List<int>(town.Lines.Count);
        for (int i = 0; i < town.Lines.Count; i++)
        {
            var line = town.Lines[i];
            if (s_workCat > 0 && WorkCategoryOf(line) != s_workCat) continue;
            if (s_workFilter == 1 && line.Kind is not (PostKind.CaravanGuard or PostKind.RoadGuard) && line.Holders.Count >= line.Capacity) continue;
            if (s_workFilter == 2 && line.Holders.Count == 0) continue;
            if (q.Length > 0
                && !line.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !line.Where.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !WorkCategoryNames[WorkCategoryOf(line)].Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            visible.Add(i);
        }

        if (s_workSort == 0)
        {
            visible.Sort((a, b) =>
            {
                int cmp = WorkCategoryOf(town.Lines[a]).CompareTo(WorkCategoryOf(town.Lines[b]));
                if (cmp != 0) return cmp;
                cmp = StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Name, town.Lines[b].Name);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Where, town.Lines[b].Where);
            });
        }
        else if (s_workSort == 1)
        {
            visible.Sort((a, b) =>
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Name, town.Lines[b].Name);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Where, town.Lines[b].Where);
            });
        }
        else
        {
            visible.Sort((a, b) =>
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Where, town.Lines[b].Where);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Name, town.Lines[b].Name);
            });
        }

        // Ensure a valid selected line from the visible list for the right-hand inspector
        WorkLine? selected = s_line is { } selKey ? town.Lines.FirstOrDefault(l => l.Key == selKey) : null;
        if ((selected is null || (visible.Count > 0 && !visible.Any(vi => town.Lines[vi].Key == selected.Key))) && visible.Count > 0)
        {
            selected = town.Lines[visible[0]];
            s_line = selected.Key;
        }

        // Split panes: left scrollable list (57%), right scrollable inspector (43%)
        const float splitY = catY + catH + 8f, splitGap = 10f;
        float splitH = Math.Max(120f, h - splitY);
        float leftW = MathF.Floor((w - splitGap) * 0.57f);
        float rightW = w - splitGap - leftW;

        var leftCard = new UiNode(keys.Node("work-left")) { Placement = P(leftW, splitH, 0f, splitY), Style = keys.Card };
        var colHead = new UiNode(keys.Node("work-col-head")) { Placement = P(leftW - 4f, 22f, 2f, 2f), Style = keys.HeaderBar, Pickable = false };
        colHead.Children.Add(new UiNode(keys.Node("work-ch-name"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-182f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "WORKSTATION & LOCATION",
        });
        colHead.Children.Add(new UiNode(keys.Node("work-ch-hours"), UiNodeKind.Label)
        {
            Placement = P(78f, 20f, Right: 96f, Top: 1f), Style = keys.CardTitle, Text = "SHIFT",
        });
        colHead.Children.Add(new UiNode(keys.Node("work-ch-staff"), UiNodeKind.Label)
        {
            Placement = P(82f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}STAFF"),
        });
        leftCard.Children.Add(colHead);

        var leftScroll = new UiNode(keys.Node("work-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW - 4f, splitH - 28f, 2f, 26f), Flow = UiFlow.Column, Gap = Px(2f), ScrollBar = true, ScrollStep = Px(30f),
        };

        if (visible.Count == 0)
        {
            leftScroll.Children.Add(new UiNode(keys.Node("work-none-match"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 28f), Style = keys.Note, Text = "  No workstations match the current filter.",
            });
        }
        else
        {
            int lastCat = -1;
            int rowIdx = 0;
            foreach (int i in visible)
            {
                var line = town.Lines[i];
                int cat = WorkCategoryOf(line);
                if (s_workSort == 0 && s_workCat == 0 && cat != lastCat)
                {
                    lastCat = cat;
                    leftScroll.Children.Add(new UiNode(keys.Node($"work-gh-{cat}"), UiNodeKind.Label)
                    {
                        Placement = P(UiLength.Fill, 20f), Style = keys.GroupHead, Text = FiefdomText.T(WorkCategoryNames[cat]).ToUpperInvariant(),
                    });
                }

                bool isSel = selected is not null && selected.Key == line.Key;
                var row = new UiNode(keys.Node($"work-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 28f),
                    Style = isSel ? keys.RowSelected : (rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd),
                };
                if (isSel)
                {
                    row.Children.Add(new UiNode(keys.Node($"work-sel-bar-{i}"))
                    {
                        Placement = P(3f, 28f, 0f, 0f), Style = keys.GoldAccent, Pickable = false,
                    });
                }

                string shortWhere = FiefdomText.T(line.Where.StartsWith("in the ", StringComparison.OrdinalIgnoreCase) ? line.Where[7..] : line.Where);
                string wagePlain = line.CustomWage is { } cw ? FiefdomText.T($" ({cw}c)") : "";
                string sexPlain = line.SexRule switch { WorkSexRule.MenOnly => " · " + FiefdomText.T("men"), WorkSexRule.WomenOnly => " · " + FiefdomText.T("women"), _ => "" };
                int lineAway = 0, lineEnslaved = 0;
                foreach (var hh in line.Holders)
                {
                    if (hh.Status == ResidentStatus.Normal) continue;
                    lineAway++;
                    if (hh.Status == ResidentStatus.Enslaved) lineEnslaved++;
                }
                string awayTag = lineAway > 0
                    ? (lineEnslaved == lineAway ? FiefdomText.T($" · {lineAway} ENSLAVED") : FiefdomText.T($" · {lineAway} MISSING"))
                    : "";
                string fullRowPlain = $"{FiefdomText.T(line.Name)} · {shortWhere}{wagePlain}{sexPlain}{awayTag}";
                float rowLabelW = Math.Max(80f, leftW - 206f);
                string fitRowPlain = FitText(fullRowPlain, rowLabelW, 0.90f);
                string labelText;
                int awayIdx = awayTag.Length > 0 ? fitRowPlain.IndexOf(awayTag, StringComparison.Ordinal) : -1;
                string headPart = awayIdx >= 0 ? fitRowPlain[..awayIdx] : fitRowPlain;
                int dotIdx = headPart.IndexOf(" · ", StringComparison.Ordinal);
                if (dotIdx >= 0)
                    labelText = $"{(isSel ? HexGold : HexBright)}{Esc(headPart[..dotIdx])} {HexDim}{Esc(headPart[(dotIdx + 1)..])}";
                else
                    labelText = $"{(isSel ? HexGold : HexBright)}{Esc(headPart)}";
                if (awayIdx >= 0)
                    labelText += $"{HexBad}{Esc(fitRowPlain[awayIdx..])}";
                else if (lineAway > 0)
                    labelText += $" {HexBad}!";
                row.Children.Add(new UiNode(keys.Node($"work-people-{i}"), UiNodeKind.Button)
                {
                    Placement = P(new UiLength(-178f, 1f), 26f, 3f, 1f),
                    Style = isSel ? keys.RowBtnSelected : keys.RowBtn,
                    Text = labelText,
                    Tooltip = lineAway > 0 ? FiefdomText.T($"{fullRowPlain} (job slot reserved; open to Take off)") : (fitRowPlain != fullRowPlain ? fullRowPlain : ""),
                    Action = keys.Do,
                    Argument = $"people:{i}",
                });

                // Shift cell (keeps work-hours-{i} ID for test harness)
                bool fixedHours = line.Kind is PostKind.Runner or PostKind.Jailor or PostKind.Trader or PostKind.CaravanGuard or PostKind.BeastHandler or PostKind.AnimalRole or PostKind.AnimalOffer or PostKind.RoadGuard;
                if (fixedHours)
                {
                    row.Children.Add(new UiNode(keys.Node($"work-hours-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(78f, 22f, Right: 92f, Top: 3f), Style = keys.Note, Text = line.Kind == PostKind.RoadGuard ? "As patrol" : "All day",
                    });
                }
                else
                {
                    row.Children.Add(new UiNode(keys.Node($"work-hours-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(78f, 22f, Right: 92f, Top: 3f), Style = line.Hours != Hours.DayAndNight ? keys.SmallChosen : keys.Small,
                        Text = HoursShort(line.Hours), Action = keys.Do, Argument = $"hours:{i}",
                    });
                }

                // Minus, Count, Plus stepper (keeps work-minus-{i} / work-plus-{i} IDs)
                row.Children.Add(new UiNode(keys.Node($"work-minus-{i}"), UiNodeKind.Button)
                {
                    Placement = P(22f, 22f, Right: 66f, Top: 3f), Style = keys.Small, Text = "-", Action = keys.Do, Argument = $"minus:{i}",
                    Enabled = line.Holders.Count > 0,
                });

                bool unlimited = line.Kind is PostKind.Guard or PostKind.CaravanGuard or PostKind.RoadGuard
                    || (line.Kind == PostKind.CustomJob && line.Capacity == int.MaxValue);
                string countHex = line.Holders.Count == 0 ? HexDim : (!unlimited && line.Holders.Count >= line.Capacity ? HexGood : HexGold);
                string countText = unlimited ? $"{countHex}{line.Holders.Count}"
                    : line.Limited && line.Places == 0 && line.Holders.Count == 0 ? FiefdomText.T($"{HexDim}off")
                    : $"{countHex}{line.Holders.Count}/{line.Capacity}";
                row.Children.Add(new UiNode(keys.Node($"work-n-{i}"), UiNodeKind.Label)
                {
                    Placement = P(38f, 22f, Right: 26f, Top: 3f), Style = keys.CenterText, Text = countText,
                });

                bool canAdd = unlimited || line.Holders.Count < line.Capacity;
                row.Children.Add(new UiNode(keys.Node($"work-plus-{i}"), UiNodeKind.Button)
                {
                    Placement = P(22f, 22f, Right: 2f, Top: 3f), Style = keys.Small, Text = "+", Action = keys.Do, Argument = $"plus:{i}",
                    Enabled = canAdd,
                });

                leftScroll.Children.Add(row);
                rowIdx++;
            }
        }

        leftCard.Children.Add(leftScroll);
        parent.Children.Add(leftCard);

        // Right pane: Inspector for selected work line
        float inspW = Math.Max(180f, rightW - 32f);
        var rightCard = new UiNode(keys.Node("work-right")) { Placement = P(rightW, splitH, leftW + splitGap, splitY), Style = keys.Card };
        var detailScroll = new UiNode(keys.Node("work-detail-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rightW - 8f, splitH - 8f, 4f, 4f), Flow = UiFlow.Column, Gap = Px(5f), Padding = Px(4f), ScrollBar = true, ScrollStep = Px(26f),
        };
        if (s_creatingCustomJob)
            BuildNewCustomJobPanel(detailScroll, keys, town, inspW);
        else if (selected is not null)
            BuildWorkInspector(detailScroll, keys, town, selected, inspW);
        else
            detailScroll.Children.Add(new UiNode(keys.Node("work-det-empty"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 24f), Style = keys.Note, Text = "Select a workstation on the left.",
            });
        rightCard.Children.Add(detailScroll);
        parent.Children.Add(rightCard);
    }

    static void BuildNewCustomJobPanel(UiNode into, Keys keys, TownView town, float inspW)
    {
        into.Children.Add(new UiNode(keys.Node("cj-new-head"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 26f), Style = keys.GroupHead, Text = FiefdomText.T($"  {HexGold}New Custom Job"),
        });
        AddWrappedLines(into, keys, "cj-new-tip", "Name your job and optionally copy an existing job as a baseline.", inspW - 8f, keys.Note, 0.85f, 17f, "  ");

        var nameRow = new UiNode(keys.Node("cj-new-name-row")) { Placement = P(UiLength.Fill, 26f), Pickable = false };
        nameRow.Children.Add(new UiNode(keys.Node("cj-new-name-lbl"), UiNodeKind.Label)
        {
            Placement = P(56f, 22f, 4f, 2f), Style = keys.Note, Text = "Name:",
        });
        nameRow.Children.Add(new UiNode(keys.Node("cj-new-name-box"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-66f, 1f), 22f, 62f, 2f), Style = keys.Input,
            Text = s_newCustomName, Action = keys.TextAction, Argument = "cj-new-name:0", MaxLength = 36,
        });
        into.Children.Add(nameRow);

        var actRow = new UiNode(keys.Node("cj-new-act-row")) { Placement = P(UiLength.Fill, 26f), Pickable = false };
        actRow.Children.Add(new UiNode(keys.Node("cj-create-btn"), UiNodeKind.Button)
        {
            Placement = P(140f, 22f, 4f, 2f), Style = keys.SmallChosen,
            Text = "Create custom job", Action = keys.Do, Argument = "cj-create",
        });
        actRow.Children.Add(new UiNode(keys.Node("cj-cancel-btn"), UiNodeKind.Button)
        {
            Placement = P(72f, 22f, 150f, 2f), Style = keys.Small,
            Text = "Cancel", Action = keys.Do, Argument = "cj-open-new",
        });
        into.Children.Add(actRow);

        into.Children.Add(new UiNode(keys.Node("cj-base-hdr"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 22f), Style = keys.Text, Text = FiefdomText.T($"  {HexGold}Baseline (optional):"),
        });
        for (int i = 0; i < town.CustomJobBaselines.Count; i++)
        {
            var b = town.CustomJobBaselines[i];
            bool chosen = s_newCustomBaseline == b.Key;
            string fullCap = $"{(chosen ? "[x] " : "[ ] ")}{b.Label}";
            string fitCap = FitText(fullCap, inspW - 14f, SmallButtonScale);
            into.Children.Add(new UiNode(keys.Node($"cj-base-{i}"), UiNodeKind.Button)
            {
                Placement = P(UiLength.Fill, 22f), Style = chosen ? keys.SmallChosen : keys.Small,
                Text = Esc(fitCap), Tooltip = fitCap != fullCap ? b.Label : "", Action = keys.Do, Argument = $"cj-base:{b.Key}",
            });
        }
    }

    static void BuildCustomJobEditor(UiNode into, Keys keys, TownView town, CustomJobView cj, float inspW)
    {
        var nameRow = new UiNode(keys.Node("cj-edit-name-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        nameRow.Children.Add(new UiNode(keys.Node("cj-edit-name-lbl"), UiNodeKind.Label)
        {
            Placement = P(46f, 22f, 0f, 1f), Style = keys.Note, Text = "Name:",
        });
        nameRow.Children.Add(new UiNode(keys.Node($"cj-edit-name-box-{cj.Id}"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-126f, 1f), 22f, 48f, 1f), Style = keys.Input,
            Text = cj.Name, Action = keys.TextAction, Argument = $"cj-rename:{cj.Id}", MaxLength = 36,
        });
        nameRow.Children.Add(new UiNode(keys.Node("cj-delete-btn"), UiNodeKind.Button)
        {
            Placement = P(72f, 22f, Right: 0f, Top: 1f), Style = keys.Small,
            Text = "Delete", Action = keys.Do, Argument = "cj-delete",
        });
        into.Children.Add(nameRow);

        string capText = cj.Capacity == 0 ? "Limit: None" : FiefdomText.T($"Limit: {cj.Capacity}");
        string guardText = cj.EffectiveGuardClass && !cj.GuardClass ? "Guard: Duty"
            : cj.GuardClass ? "Guard: Yes" : "Guard: No";
        string stewardText = cj.StewardFills ? "Steward: Yes" : "Steward: No";
        into.Children.Add(MakeButtonRow(keys, "cj-opt-row", 22f, inspW,
            ("cj-cap-btn", capText, "cj-cap", false),
            ("cj-guard-btn", guardText, "cj-guard", cj.EffectiveGuardClass),
            ("cj-steward-btn", stewardText, "cj-steward", cj.StewardFills)));

        AddWrappedLines(into, keys, "cj-wage-note",
            FiefdomText.T($"Wage: {FiefdomView.FormatNum(cj.DailyWageEstimate)} cats/day (automatic from role and shift)"), inspW, keys.Note, 0.85f, 17f);

        var dutyHdr = new UiNode(keys.Node("cj-duty-hdr")) { Placement = P(UiLength.Fill, 22f), Pickable = false };
        dutyHdr.Children.Add(new UiNode(keys.Node("cj-duty-hdr-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-100f, 1f), 20f, 0f, 1f), Style = keys.Text,
            Text = $"{HexGold}{FitText("Duties (priority order):", inspW - 102f, 0.90f)}",
        });
        dutyHdr.Children.Add(new UiNode(keys.Node("cj-add-duty-btn"), UiNodeKind.Button)
        {
            Placement = P(94f, 20f, Right: 0f, Top: 1f), Style = s_cjAddingDuty ? keys.SmallChosen : keys.Small,
            Text = s_cjAddingDuty ? "Hide picker" : "+ Add duty", Action = keys.Do, Argument = "cj-toggle-add",
        });
        into.Children.Add(dutyHdr);

        if (cj.Duties.Count == 0)
        {
            into.Children.Add(new UiNode(keys.Node("cj-duty-empty"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = "  No duties yet. Press + Add duty.",
            });
        }
        else
        {
            float dutyLabelW = Math.Max(80f, inspW - 96f);
            for (int i = 0; i < cj.Duties.Count; i++)
            {
                var d = cj.Duties[i];
                var drow = new UiNode(keys.Node($"cj-duty-{i}"))
                {
                    Placement = P(UiLength.Fill, 24f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                string numPrefix = $"{i + 1}. ";
                string fitDuty = FitText(d.Label, dutyLabelW - numPrefix.Length * 7f, 0.90f);
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-lbl-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-86f, 1f), 22f, 6f, 1f), Style = keys.Text,
                    Text = $"{HexGold}{i + 1}.{HexBright} {Esc(fitDuty)}",
                    Tooltip = fitDuty != d.Label ? d.Label : "",
                });
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-up-{i}"), UiNodeKind.Button)
                {
                    Placement = P(24f, 20f, Right: 58f, Top: 2f), Style = keys.Small, Text = "^",
                    Enabled = i > 0, Action = keys.Do, Argument = $"cj-up:{i}",
                });
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-dn-{i}"), UiNodeKind.Button)
                {
                    Placement = P(24f, 20f, Right: 30f, Top: 2f), Style = keys.Small, Text = "v",
                    Enabled = i < cj.Duties.Count - 1, Action = keys.Do, Argument = $"cj-down:{i}",
                });
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-rm-{i}"), UiNodeKind.Button)
                {
                    Placement = P(24f, 20f, Right: 2f, Top: 2f), Style = keys.Small, Text = "x",
                    Action = keys.Do, Argument = $"cj-rem-duty:{i}",
                });
                into.Children.Add(drow);
            }
        }

        if (s_cjAddingDuty)
        {
            into.Children.Add(new UiNode(keys.Node("cj-pick-tw-hdr"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = "  Town-wide duties:",
            });
            for (int i = 0; i < CustomDuty.AllTownWide.Length; i++)
            {
                var k = CustomDuty.AllTownWide[i];
                bool has = cj.Duties.Any(d => d.Kind == k);
                string fullTw = $"{(has ? "[added] " : "+ ")}{CustomDuty.TownWideLabel(k)}";
                string fitTw = FitText(fullTw, inspW - 14f, SmallButtonScale);
                into.Children.Add(new UiNode(keys.Node($"cj-pick-tw-{i}"), UiNodeKind.Button)
                {
                    Placement = P(UiLength.Fill, 20f), Style = has ? keys.SmallChosen : keys.Small,
                    Text = Esc(fitTw), Tooltip = fitTw != fullTw ? fullTw : "",
                    Enabled = !has, Action = keys.Do, Argument = $"cj-add-tw:{(int)k}",
                });
            }
            if (town.CustomDutyOptions.Count > 0)
            {
                into.Children.Add(new UiNode(keys.Node("cj-pick-bld-hdr"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = "  Town buildings & posts:",
                });
                for (int i = 0; i < town.CustomDutyOptions.Count; i++)
                {
                    var opt = town.CustomDutyOptions[i];
                    bool has = cj.Duties.Any(d => d.Kind == opt.Kind && d.Site == opt.Site && d.Offer == opt.Offer);
                    string fullOpt = $"{(has ? "[added] " : "+ ")}{opt.Label}";
                    string fitOpt = FitText(fullOpt, inspW - 14f, SmallButtonScale);
                    into.Children.Add(new UiNode(keys.Node($"cj-pick-opt-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(UiLength.Fill, 20f), Style = has ? keys.SmallChosen : keys.Small,
                        Text = Esc(fitOpt), Tooltip = fitOpt != fullOpt ? opt.Label : "",
                        Enabled = !has, Action = keys.Do, Argument = $"cj-add-opt:{i}",
                    });
                }
            }
        }
    }

    static void BuildWorkInspector(UiNode into, Keys keys, TownView town, WorkLine line, float inspW)
    {
        bool unlimited = line.Kind is PostKind.Guard or PostKind.CaravanGuard or PostKind.RoadGuard
            || (line.Kind == PostKind.CustomJob && line.Capacity == int.MaxValue);
        bool isAnimal = line.Kind is PostKind.AnimalRole or PostKind.AnimalOffer;
        bool isGuard = line.Kind is PostKind.Guard or PostKind.GateGuard;

        // Inspector header row
        var head = new UiNode(keys.Node("insp-head")) { Placement = P(UiLength.Fill, 26f), Style = keys.GroupHead };
        string fullHeadPlain = $"{FiefdomText.T(line.Name)} · {FiefdomText.T(line.Where)}";
        string fitHeadPlain = FitText(fullHeadPlain, inspW - 92f, 0.90f);
        int headDot = fitHeadPlain.IndexOf(" · ", StringComparison.Ordinal);
        string headText = headDot >= 0
            ? $"{HexBright}{Esc(fitHeadPlain[..headDot])} {HexDim}{Esc(fitHeadPlain[(headDot + 1)..])}"
            : $"{HexBright}{Esc(fitHeadPlain)}";
        head.Children.Add(new UiNode(keys.Node("insp-title"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-84f, 1f), 24f, 4f, 1f), Style = keys.Text,
            Text = headText, Tooltip = fitHeadPlain != fullHeadPlain ? fullHeadPlain : "",
        });
        head.Children.Add(new UiNode(keys.Node("insp-cap"), UiNodeKind.Label)
        {
            Placement = P(78f, 24f, Right: 4f, Top: 1f), Style = keys.RightText,
            Text = unlimited ? FiefdomText.T($"{HexGold}{line.Holders.Count} assigned") : $"{HexGold}{line.Holders.Count} / {line.Capacity}",
        });
        into.Children.Add(head);

        // Station-specific controls
        if (isGuard)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours, inspW));
            string dutyHow = line.Kind == PostKind.GateGuard
                ? "Flanks the inside of the gate facing out; sleeps in barracks first, else resident beds."
                : "Patrols buildings on shift; sleeps in barracks first, else resident beds.";
            AddWrappedLines(into, keys, "people-duty-how", dutyHow, inspW, keys.Note, 0.85f, 17f);

            var capRow = new UiNode(keys.Node("insp-cap-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            string fullCapText = FiefdomText.T($"Captain: {town.Captain}");
            string fitCapText = FitText(fullCapText, inspW - 112f, 0.90f);
            capRow.Children.Add(new UiNode(keys.Node("people-captain"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-108f, 1f), 22f, 0f, 1f), Style = keys.Text,
                Text = Esc(fitCapText), Tooltip = fitCapText != fullCapText ? fullCapText : "",
            });
            capRow.Children.Add(new UiNode(keys.Node("people-captain-title-btn"), UiNodeKind.Button)
            {
                Placement = P(104f, 22f, Right: 0f, Top: 1f), Style = s_editCaptainTitle ? keys.SmallChosen : keys.Small,
                Text = s_editCaptainTitle ? "Hide title" : "Captain title", Action = keys.Do, Argument = "toggle-captain-title",
            });
            into.Children.Add(capRow);
            if (s_editCaptainTitle)
                AddCompactTitleEditor(into, keys, "people-captain-title", FiefdomSystem.CaptainTitleKey,
                    town.Captain is "none" or "away" ? "Steve" : town.Captain, "Captain title", inspW);
        }
        else if (line.Kind == PostKind.CustomJob && line.CustomJob is { } cj)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours, inspW));
            BuildCustomJobEditor(into, keys, town, cj, inspW);
        }
        else if (line.Kind == PostKind.Counter)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours, inspW));
            var tier = FiefdomSystem.ShopTierOf(line.Sells);
            string shopPlain = FiefdomText.T($"Purse: {FiefdomView.FormatNum(line.Purse)}c  |  Stock: {line.StockCount}  |  {tier.Label}");
            if (shopPlain.Length <= CharsFor(inspW, 0.85f))
            {
                into.Children.Add(new UiNode(keys.Node("people-shop-status"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 20f), Style = keys.Note,
                    Text = FiefdomText.T($"Purse: {HexBright}{FiefdomView.FormatNum(line.Purse)}c  {HexDim}|  Stock: {HexBright}{line.StockCount}  {HexDim}|  {HexGold}{tier.Label}"),
                });
            }
            else
            {
                AddWrappedLines(into, keys, "people-shop-status", shopPlain, inspW, keys.Note, 0.85f, 17f);
            }
            AddGoodsGrid(into, keys, "people-sells", "sells", line.Sells, inspW);
            var surp = new UiNode(keys.Node("insp-surplus")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            string surpFull = FiefdomText.T($"Buy town surplus ({FiefdomSettings.Current.MerchantWholesalePercent}% wholesale)");
            string surpFit = FitText(surpFull, inspW - 74f, 0.90f);
            surp.Children.Add(new UiNode(keys.Node("insp-surplus-lbl"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-72f, 1f), 22f, 0f, 1f), Style = keys.Text,
                Text = surpFit, Tooltip = surpFit != surpFull ? surpFull : "",
            });
            surp.Children.Add(new UiNode(keys.Node("people-buy-surplus"), UiNodeKind.Button)
            {
                Placement = P(66f, 22f, Right: 0f, Top: 1f), Style = line.BuySurplus ? keys.SmallChosen : keys.Small,
                Text = line.BuySurplus ? "On" : "Off", Action = keys.Do, Argument = "buy-surplus",
            });
            into.Children.Add(surp);
        }
        else if (line.Kind == PostKind.Trader)
        {
            string destName = "Nearest friendly town";
            if (!string.IsNullOrEmpty(town.TraderDestination))
                destName = town.TradeTowns.FirstOrDefault(t => t.Id == town.TraderDestination)?.Name ?? "Nearest friendly town";
            var destRow = new UiNode(keys.Node("insp-dest")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            destRow.Children.Add(new UiNode(keys.Node("insp-dest-lbl"), UiNodeKind.Label)
            {
                Placement = P(86f, 22f, 0f, 1f), Style = keys.Text, Text = "Destination:",
            });
            string fitDest = FitText(destName, inspW - 104f, SmallButtonScale);
            destRow.Children.Add(new UiNode(keys.Node("people-trader-dest"), UiNodeKind.Button)
            {
                Placement = P(new UiLength(-90f, 1f), 22f, 90f, 1f), Style = !string.IsNullOrEmpty(town.TraderDestination) ? keys.SmallChosen : keys.Small,
                Text = Esc(fitDest), Tooltip = fitDest != destName ? destName : "", Action = keys.Do, Argument = "trader-dest",
            });
            into.Children.Add(destRow);
            into.Children.Add(new UiNode(keys.Node("people-trader-goods"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 18f), Style = keys.Note, Text = "Surplus goods to export:",
            });
            AddGoodsGrid(into, keys, "people-tgoods", "trader-goods", town.TraderGoods, inspW);
            AddWrappedLines(into, keys, "people-trader-caravans",
                "Each trader leads a caravan of their own. A caravan waits at home until you press Send out; Hold keeps it home once its current run is over.",
                inspW, keys.Note, 0.85f, 17f);
            foreach (var cv in line.Caravans)
            {
                string where = cv.Stage.Length > 0 ? (cv.Approved ? cv.Stage : FiefdomText.T($"{cv.Stage}, then held")) : cv.Approved ? "at home" : "held at home";
                string leader = cv.Leader.Length > 0 ? cv.Leader : "no trader";
                AddWrappedLines(into, keys, $"insp-caravan-{cv.Number}",
                    FiefdomText.T($"Caravan {cv.Number}: {leader}, {CaravanCounts(cv)} · {where}"), inspW, keys.Text, 0.90f, 18f);
            }
        }
        else if (line.Kind is PostKind.Machine or PostKind.Turret or PostKind.Offer or PostKind.Custom or PostKind.Cosmetic)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours, inspW));
            if (line.AllPlaces >= 0) into.Children.Add(MakePlacesRow(keys, line, inspW));
        }
        else if (line.Kind == PostKind.PatrolLeader)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours, inspW));
            var defendRow = new UiNode(keys.Node("insp-patrol-defend")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            const string defFull = "Come home to defend the town in a raid";
            string defFit = FitText(defFull, inspW - 74f, 0.90f);
            defendRow.Children.Add(new UiNode(keys.Node("insp-patrol-defend-lbl"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-72f, 1f), 22f, 0f, 1f), Style = keys.Text,
                Text = defFit, Tooltip = defFit != defFull ? defFull : "",
            });
            defendRow.Children.Add(new UiNode(keys.Node("people-patrol-defend"), UiNodeKind.Button)
            {
                Placement = P(66f, 22f, Right: 0f, Top: 1f), Style = line.PatrolsDefend ? keys.SmallChosen : keys.Small,
                Text = line.PatrolsDefend ? "On" : "Off", Action = keys.Do, Argument = "patrol-defend",
            });
            into.Children.Add(defendRow);
            int patrolDayWage = town.Economy.EffectivePatrolWage;
            AddWrappedLines(into, keys, "people-patrol-note",
                FiefdomText.T($"Each leader takes a Road patrol along the road to the town you pick (click a leader's road to change it) and fights what it meets ({patrolDayWage}c/day). A short road is walked back and forth all shift; a long one once a shift, resting at the far end."),
                inspW, keys.Note, 0.85f, 17f);
            foreach (var pt in line.Patrols)
            {
                string leader = pt.Leader.Length > 0 ? pt.Leader : "no leader";
                string guards = pt.Guards == 1 ? "1 road patrol guard" : FiefdomText.T($"{pt.Guards} road patrol guards");
                string regionSuffix = pt.RoadRegion.Length > 0 ? $" ({pt.RoadRegion})" : "";
                string road = pt.RoadName.Length > 0 ? FiefdomText.T($"road to {pt.RoadName}{regionSuffix}") : "no road";
                AddWrappedLines(into, keys, $"insp-patrol-{pt.Number}",
                    FiefdomText.T($"Road patrol {pt.Number}: {leader}, {guards}, {road} · {pt.Stage}"), inspW, keys.Text, 0.90f, 18f);
            }
        }
        else
        {
            if (line.AllPlaces >= 0 && line.Kind is PostKind.Runner or PostKind.Jailor or PostKind.BeastHandler)
                into.Children.Add(MakePlacesRow(keys, line, inspW));
            int roleDayWage = town.Economy.EffectiveWorkerWage * 2;
            int roadGuardDayWage = town.Economy.EffectivePatrolWage;
            string roleNote = line.Kind switch
            {
                PostKind.Jailor => FiefdomText.T($"Cages hostiles and feeds prisoners ({roleDayWage}c/day)."),
                PostKind.CaravanGuard => FiefdomText.T($"Each walks with their own caravan and rescues its downed ({roleDayWage}c/day). Click a guard's caravan to move them (* = set by hand)."),
                PostKind.BeastHandler => FiefdomText.T($"Feeds, heals, repairs, trains town animals up to skill {FiefdomSettings.Current.BeastTrainingCap}, and butchers fallen wild animals ({roleDayWage}c/day)."),
                PostKind.Runner => FiefdomText.T($"Delivers food, tidies loose items (including near gates), fills workstations, and hauls to storage ({roleDayWage}c/day)."),
                PostKind.RoadGuard => FiefdomText.T($"Each walks the road with their own Road patrol, keeping its hours, and carries its downed home ({roadGuardDayWage}c/day). Click a guard's patrol to move them (* = set by hand)."),
                _ when line.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal) => "Pack animals wearing a backpack haul extra goods for their own caravan's trader. Click an animal's caravan to move it (* = set by hand).",
                _ when line.Key.StartsWith(FiefdomSystem.GuardAnimalLine, StringComparison.Ordinal) => "Guard animals patrol and muster with your town guards.",
                _ when line.Key.StartsWith(FiefdomSystem.CaravanAnimalLine, StringComparison.Ordinal) => "Caravan guard animals walk and fight alongside their own caravan's trader. Click an animal's caravan to move it (* = set by hand).",
                _ => "Town animals assigned to this building's job.",
            };
            AddWrappedLines(into, keys, "insp-role-note", roleNote, inspW, keys.Note, 0.85f, 17f);
            if (line.Kind == PostKind.CaravanGuard || IsCaravanAnimalLine(line))
            {
                string caravanSummary = line.Caravans.Count == 0 ? "No caravans yet: assign a caravan trader."
                    : string.Join("  ", line.Caravans.Select(cv => $"{cv.Number}: {(cv.Leader.Length > 0 ? cv.Leader : "no trader")} ({(line.Kind == PostKind.CaravanGuard ? cv.Guards : line.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal) ? cv.PackAnimals : cv.GuardAnimals)})"));
                AddWrappedLines(into, keys, "insp-caravan-summary", caravanSummary, inspW, keys.Note, 0.85f, 17f);
                var arrangeRow = new UiNode(keys.Node("insp-caravan-arrange")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
                arrangeRow.Children.Add(new UiNode(keys.Node("people-caravan-arrange"), UiNodeKind.Button)
                {
                    Placement = P(140f, 22f, Right: 0f, Top: 1f), Style = keys.Small,
                    Text = "Arrange evenly", Action = keys.Do, Argument = "caravan-arrange",
                });
                into.Children.Add(arrangeRow);
            }
            if (line.Kind == PostKind.RoadGuard)
            {
                string summary = line.Patrols.Count == 0 ? "No road patrols yet: assign a road patrol leader."
                    : string.Join("  ", line.Patrols.Select(pt => $"{pt.Number}: {(pt.Leader.Length > 0 ? pt.Leader : "no leader")} ({pt.Guards})"));
                AddWrappedLines(into, keys, "insp-patrol-summary", summary, inspW, keys.Note, 0.85f, 17f);
                var arrangeRow = new UiNode(keys.Node("insp-patrol-arrange")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
                arrangeRow.Children.Add(new UiNode(keys.Node("people-patrol-arrange"), UiNodeKind.Button)
                {
                    Placement = P(140f, 22f, Right: 0f, Top: 1f), Style = keys.Small,
                    Text = "Arrange evenly", Action = keys.Do, Argument = "patrol-arrange",
                });
                into.Children.Add(arrangeRow);
            }
        }

        if (!isAnimal)
            into.Children.Add(MakeSexRuleRow(keys, line.SexRule, inspW));

        // Assigned holders section
        into.Children.Add(new UiNode(keys.Node("insp-assigned-head"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 18f), Style = keys.CardTitle, Text = "ASSIGNED",
        });

        if (line.Holders.Count == 0)
        {
            into.Children.Add(new UiNode(keys.Node("insp-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = "Nobody assigned yet.",
            });
        }
        else
        {
            for (int j = 0; j < line.Holders.Count; j++)
            {
                var h = line.Holders[j];
                bool canSwap = line.Kind is PostKind.Machine or PostKind.Turret or PostKind.Counter or PostKind.Offer or PostKind.Custom or PostKind.Cosmetic
                    && line.Hours == Hours.TwoShifts;
                bool caravanBtn = line.Kind is PostKind.Trader or PostKind.CaravanGuard or PostKind.PatrolLeader or PostKind.RoadGuard || IsCaravanAnimalLine(line);
                string groupSuffix = line.Kind switch
                {
                    PostKind.Trader when h.Group > 0 => FiefdomText.T($" (Caravan {h.Group})"),
                    PostKind.PatrolLeader when h.Group > 0 => FiefdomText.T($" (Road patrol {h.Group})"),
                    _ => "",
                };
                string shiftPlain = isAnimal ? "" : $" · {Names.Of(h.Shift)}";
                string awayPlain = h.Status switch
                {
                    ResidentStatus.Enslaved => " [ENSLAVED]",
                    ResidentStatus.Captured => " [CAPTURED]",
                    ResidentStatus.Missing => " [MISSING]",
                    _ => "",
                };
                string statusPlain = awayPlain.Length > 0 ? awayPlain : (h.Unpaid ? " (unpaid)" : h.Eating ? " (eating)" : "");
                string fullHolderPlain = $"{h.Name}{groupSuffix}{shiftPlain}{statusPlain}";

                var wrow = new UiNode(keys.Node($"insp-wrow-{j}"))
                {
                    Placement = P(UiLength.Fill, 24f), Style = j % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                float btnsW = 68f + (canSwap ? 68f : 0f) + (caravanBtn ? 92f : 0f);
                float nameMaxW = Math.Max(60f, inspW - btnsW - 12f);
                string fitHolderPlain = FitText(fullHolderPlain, nameMaxW, 0.90f);
                string holderText;
                int awayPos = awayPlain.Length > 0 ? fitHolderPlain.IndexOf(awayPlain, StringComparison.Ordinal) : -1;
                string bodyPlain = awayPos >= 0 ? fitHolderPlain[..awayPos] : fitHolderPlain;
                int sep = bodyPlain.IndexOf(" · ", StringComparison.Ordinal);
                if (sep >= 0)
                    holderText = $"{(awayPlain.Length > 0 ? HexBad : HexBright)}{Esc(bodyPlain[..sep])} {HexDim}{Esc(bodyPlain[(sep + 1)..])}";
                else
                    holderText = $"{(awayPlain.Length > 0 ? HexBad : HexBright)}{Esc(bodyPlain)}";
                if (awayPos >= 0)
                    holderText += $"{HexBad}{Esc(fitHolderPlain[awayPos..])}";
                wrow.Children.Add(new UiNode(keys.Node($"people-name-{j}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-btnsW - 8f, 1f), 22f, 6f, 1f), Style = keys.Text,
                    // A trader's or patrol leader's group is shown beside their name here only, so the job title preview keeps the bare name.
                    Text = holderText,
                    Tooltip = awayPlain.Length > 0 ? FiefdomText.T($"{fullHolderPlain} - slot reserved until taken off or evicted") : (fitHolderPlain != fullHolderPlain ? fullHolderPlain : ""),
                });
                float btnRight = 2f;
                string offArg = isAnimal ? $"animal-off:{j}" : isGuard ? $"guard-off:{j}" : $"take-off:{j}";
                wrow.Children.Add(new UiNode(keys.Node($"people-off-{j}"), UiNodeKind.Button)
                {
                    Placement = P(64f, 20f, Right: btnRight, Top: 2f), Style = keys.Small,
                    Text = "Take off", Action = keys.Do, Argument = offArg,
                });
                btnRight += 68f;
                if (canSwap)
                {
                    wrow.Children.Add(new UiNode(keys.Node($"people-swap-{j}"), UiNodeKind.Button)
                    {
                        Placement = P(64f, 20f, Right: btnRight, Top: 2f), Style = keys.Small,
                        Text = h.Shift == Shift.Day ? "To night" : "To day", Action = keys.Do, Argument = $"swap:{j}",
                    });
                    btnRight += 68f;
                }
                if (caravanBtn)
                {
                    string caravanText = line.Kind switch
                    {
                        PostKind.Trader => h.Approved ? "Hold" : "Send out",
                        PostKind.PatrolLeader => line.Patrols.FirstOrDefault(pt => pt.Number == h.Group) is { RoadName.Length: > 0 } led ? led.RoadName : "No road",
                        PostKind.RoadGuard => (h.Group == 0 ? "No patrol" : FiefdomText.T($"Patrol {h.Group}")) + (h.Pinned ? "*" : ""),
                        _ => (h.Group == 0 ? "No caravan" : FiefdomText.T($"Caravan {h.Group}")) + (h.Pinned ? "*" : ""),
                    };
                    string fitCaravan = FitText(caravanText, 78f, SmallButtonScale);
                    wrow.Children.Add(new UiNode(keys.Node($"people-caravan-{j}"), UiNodeKind.Button)
                    {
                        Placement = P(88f, 20f, Right: btnRight, Top: 2f),
                        Style = line.Kind == PostKind.Trader && !h.Approved ? keys.SmallChosen : keys.Small,
                        Text = Esc(fitCaravan), Tooltip = fitCaravan != caravanText ? caravanText : "", Action = keys.Do,
                        Argument = line.Kind switch
                        {
                            PostKind.Trader => $"caravan-approve:{j}",
                            PostKind.PatrolLeader => $"patrol-road:{j}",
                            PostKind.RoadGuard => $"patrol-cycle:{j}",
                            _ => IsCaravanAnimalLine(line) ? $"animal-caravan-cycle:{j}" : $"caravan-cycle:{j}",
                        },
                    });
                }
                into.Children.Add(wrow);
            }
        }

        // Inline Assign by name picker
        if (unlimited || line.Holders.Count < line.Capacity)
        {
            List<(PersonLine Person, int Index)>? eligibleIdle = null;
            if (!isAnimal)
            {
                eligibleIdle = new List<(PersonLine, int)>(town.Unposted.Count);
                for (int idx = 0; idx < town.Unposted.Count; idx++)
                {
                    var p = town.Unposted[idx];
                    bool ok = line.SexRule switch
                    {
                        WorkSexRule.MenOnly => p.TwoSexes && !p.Female,
                        WorkSexRule.WomenOnly => p.TwoSexes && p.Female,
                        _ => true,
                    };
                    if (ok) eligibleIdle.Add((p, idx));
                }
            }
            int avail = isAnimal ? town.FreeAnimals.Count : eligibleIdle!.Count;
            string pickLabel = s_picking ? "Close picker"
                : isAnimal ? FiefdomText.T($"+ Assign town animal ({avail} free)")
                : line.SexRule != WorkSexRule.Anyone ? FiefdomText.T($"+ Assign by name ({avail} eligible)") : FiefdomText.T($"+ Assign by name ({avail} idle)");
            into.Children.Add(new UiNode(keys.Node("people-pick"), UiNodeKind.Button)
            {
                Placement = P(UiLength.Fill, 24f), Style = s_picking ? keys.SmallChosen : keys.Small,
                Text = FitText(pickLabel, inspW - 12f, SmallButtonScale), Action = keys.Do, Argument = "pick",
            });
            if (s_picking)
            {
                if (avail == 0)
                {
                    into.Children.Add(new UiNode(keys.Node("people-pick-none"), UiNodeKind.Label)
                    {
                        Placement = P(UiLength.Fill, 20f), Style = keys.Note,
                        Text = isAnimal ? "No free town animals."
                            : town.Unposted.Count == 0 ? "Every resident already has a post."
                            : "No idle residents match this job's rule.",
                    });
                }
                else if (isAnimal)
                {
                    bool packLine = line.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal);
                    for (int i = 0; i < Math.Min(town.FreeAnimals.Count, 24); i += 2)
                    {
                        var pair = town.FreeAnimals.Skip(i).Take(2)
                            .Select((a, k) => ($"people-person-{i + k}", packLine ? $"{a.Name}{(a.HasBackpack ? " [pack]" : "")}" : a.Name, $"add-animal:{i + k}", false))
                            .ToArray();
                        into.Children.Add(MakeButtonRow(keys, $"insp-apick-{i}", 22f, inspW, pair));
                    }
                }
                else
                {
                    for (int i = 0; i < Math.Min(eligibleIdle!.Count, 24); i++)
                    {
                        var item = eligibleIdle[i];
                        string btnLabel = item.Person.Tag.Length > 0 ? $"{item.Person.Name} ({item.Person.Tag})" : item.Person.Name;
                        string fitBtn = FitText(btnLabel, inspW - 24f, SmallButtonScale);
                        into.Children.Add(new UiNode(keys.Node($"people-person-{i}"), UiNodeKind.Button)
                        {
                            Placement = P(UiLength.Fill, 22f), Style = keys.Small,
                            Text = Esc(fitBtn), Tooltip = fitBtn != btnLabel ? btnLabel : "",
                            Action = keys.Do, Argument = $"add-name:{item.Index}",
                        });
                    }
                }
            }
        }
        else if (isGuard)
        {
            AddWrappedLines(into, keys, "people-full", "Every bed is taken: build more beds here for more guards.", inspW, keys.Note, 0.85f, 17f);
        }

        // Uniform section
        string uniKey = line.UniformKey.Length > 0 ? line.UniformKey : (isGuard ? FiefdomSystem.GuardUniformKey : "");
        string uniText = line.UniformKey.Length > 0 ? line.Uniform : (isGuard ? town.Uniform : "");
        if (!isAnimal && uniKey.Length > 0)
            AddCompactUniformRow(into, keys, "people-uniform", "Uniform", uniText, uniKey, inspW);

        // Job title editor
        if (!isAnimal && line.TitleKey.Length > 0)
            AddCompactTitleEditor(into, keys, "people-title-edit", line.TitleKey, line.Holders.Count > 0 ? line.Holders[0].Name : "Bob", "Job title", inspW);
    }

    /// <summary>
    /// The row that lowers how many may work a line on each shift: its count (or Closed), then fewer, more and all.
    /// </summary>
    static UiNode MakePlacesRow(Keys keys, WorkLine line, float rowWidthPx)
    {
        var row = new UiNode(keys.Node("insp-places")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        string text = !line.Limited ? FiefdomText.T($"Places a shift: all {line.AllPlaces}")
            : line.Places == 0 ? FiefdomText.T($"Places a shift: {HexBad}closed{HexDim} (of {line.AllPlaces})")
            : FiefdomText.T($"Places a shift: {HexGold}{line.Places}{HexDim} of {line.AllPlaces}");
        row.Children.Add(new UiNode(keys.Node("people-places"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-122f, 1f), 22f, 0f, 1f), Style = keys.Text, Text = text,
            Tooltip = "How many are sent to this work on each shift. Lower it to keep people off it; 0 closes it.",
        });
        row.Children.Add(new UiNode(keys.Node("people-places-minus"), UiNodeKind.Button)
        {
            Placement = P(26f, 22f, Right: 92f, Top: 1f), Style = keys.Small, Text = "-", Action = keys.Do,
            Argument = $"set-places:{Math.Max(0, line.Places - 1)}", Enabled = line.Places > 0,
        });
        row.Children.Add(new UiNode(keys.Node("people-places-plus"), UiNodeKind.Button)
        {
            Placement = P(26f, 22f, Right: 62f, Top: 1f), Style = keys.Small, Text = "+", Action = keys.Do,
            Argument = $"set-places:{line.Places + 1}", Enabled = line.Limited,
        });
        row.Children.Add(new UiNode(keys.Node("people-places-all"), UiNodeKind.Button)
        {
            Placement = P(58f, 22f, Right: 0f, Top: 1f), Style = line.Limited ? keys.Small : keys.SmallChosen, Text = "All", Action = keys.Do,
            Argument = "set-places:all", Enabled = line.Limited,
        });
        return row;
    }

    static UiNode MakeSexRuleRow(Keys keys, WorkSexRule current, float rowWidthPx)
    {
        var row = new UiNode(keys.Node("insp-sex-rule")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        row.Children.Add(new UiNode(keys.Node("people-sex-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-250f, 1f), 22f, 0f, 1f), Style = keys.Text, Text = "Allowed:",
            Tooltip = "Who can work this job (automatic and manual staffing). Single-sex races match Anyone.",
        });
        (string Id, string Label, WorkSexRule Val, float Right, float W)[] opts =
        [
            ("people-sex-0", "Anyone", WorkSexRule.Anyone, 182f, 64f),
            ("people-sex-1", "Men only", WorkSexRule.MenOnly, 100f, 78f),
            ("people-sex-2", "Women only", WorkSexRule.WomenOnly, 0f, 96f),
        ];
        foreach (var o in opts)
        {
            row.Children.Add(new UiNode(keys.Node(o.Id), UiNodeKind.Button)
            {
                Placement = P(o.W, 22f, Right: o.Right, Top: 1f),
                Style = current == o.Val ? keys.SmallChosen : keys.Small,
                Text = o.Label, Action = keys.Do, Argument = $"set-sex-rule:{(int)o.Val}",
            });
        }
        return row;
    }

    static UiNode MakeShiftRow(Keys keys, Hours current, float rowWidthPx)
    {
        Hours[] all = [Hours.DayAndNight, Hours.Day, Hours.Night, Hours.TwoShifts];
        return MakeButtonRow(keys, "insp-shifts", 22f, rowWidthPx,
            [.. all.Select(h => ($"people-hours-{(int)h}", HoursShort(h), $"set-hours:{(int)h}", current == h))]);
    }

    static void AddGoodsGrid(UiNode into, Keys keys, string idPrefix, string verb, Goods current, float rowWidthPx)
    {
        Goods[] kinds = [Goods.Food, Goods.Medicine, Goods.Drugs, Goods.Weapons, Goods.Armour, Goods.Bags, Goods.Robotics, Goods.Other];
        var row1 = kinds[..4].Select(k => ($"{idPrefix}-{(int)k}", GoodsName(k), $"{verb}:{(int)k}", (current & k) != 0)).ToArray();
        var row2 = kinds[4..].Select(k => ($"{idPrefix}-{(int)k}", GoodsName(k), $"{verb}:{(int)k}", (current & k) != 0)).ToArray();
        into.Children.Add(MakeButtonRow(keys, $"{idPrefix}-r1", 22f, rowWidthPx, row1));
        into.Children.Add(MakeButtonRow(keys, $"{idPrefix}-r2", 22f, rowWidthPx, row2));
    }

    static void AddCompactUniformRow(UiNode into, Keys keys, string prefix, string label, string uniformText, string uniformKey, float inspW)
    {
        var row = new UiNode(keys.Node(prefix + "-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        bool has = uniformText.Length > 0;
        float btnW = has ? 148f : 106f;
        row.Children.Add(new UiNode(keys.Node(prefix), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-btnW - 6f, 1f), 22f, 0f, 1f), Style = keys.Note,
            Text = has ? $"{label}:" : FiefdomText.T($"{label}: none"),
            Tooltip = has ? $"{label}: {uniformText}" : "",
        });
        row.Children.Add(new UiNode(keys.Node(prefix + "-set"), UiNodeKind.Button)
        {
            Placement = P(has ? 92f : 104f, 22f, Right: has ? 52f : 0f, Top: 1f), Style = keys.Small,
            Text = "Use selected", Action = keys.Do, Argument = $"set-uniform:{uniformKey}",
        });
        if (has)
        {
            row.Children.Add(new UiNode(keys.Node(prefix + "-clear"), UiNodeKind.Button)
            {
                Placement = P(48f, 22f, Right: 0f, Top: 1f), Style = keys.Small,
                Text = "Clear", Action = keys.Do, Argument = $"clear-uniform:{uniformKey}",
            });
        }
        into.Children.Add(row);
        if (has)
            AddWrappedLines(into, keys, prefix + "-items", uniformText, inspW - 6f, keys.Note, 0.85f, 17f, "  ");
    }

    static string TitleNodeTag(string titleKey)
    {
        Span<char> buf = titleKey.Length <= 48 ? stackalloc char[titleKey.Length] : new char[titleKey.Length];
        for (int i = 0; i < titleKey.Length; i++)
        {
            char ch = titleKey[i];
            buf[i] = char.IsLetterOrDigit(ch) || ch == '-' ? ch : '_';
        }
        return new string(buf);
    }

    static int CountTitlePlaces(JobTitlePlaces places)
    {
        int n = 0;
        foreach (var (flag, _, _) in JobTitle.AllPlaces)
            if ((places & flag) != 0) n++;
        return n;
    }

    static void AddCompactTitleEditor(UiNode into, Keys keys, string idPrefix, string titleKey, string sampleName, string heading, float inspW)
    {
        var cur = CurrentTitle(titleKey);
        string tag = $"{idPrefix}-{TitleNodeTag(titleKey)}-{s_titleEditGen}";
        string scope = titleKey.StartsWith(FiefdomSystem.CustomJobLine, StringComparison.Ordinal) ? "this custom job" : "all towns";
        bool placesOpen = s_titlePlacesKey == titleKey;
        int placeCount = CountTitlePlaces(cur.Places);

        var headRow = new UiNode(keys.Node(idPrefix + "-head-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        headRow.Children.Add(new UiNode(keys.Node(idPrefix + "-head"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-126f, 1f), 22f, 0f, 1f), Style = keys.Note,
            Text = FitText(FiefdomText.T($"{heading} ({scope}):"), Math.Max(80f, inspW - 128f), 0.85f),
        });
        headRow.Children.Add(new UiNode(keys.Node(idPrefix + "-places-btn"), UiNodeKind.Button)
        {
            Placement = P(74f, 22f, Right: 48f, Top: 1f),
            Style = placesOpen || cur.Places != JobTitlePlaces.All ? keys.SmallChosen : keys.Small,
            Text = cur.Places == JobTitlePlaces.All ? "Places" : FiefdomText.T($"Places {placeCount}/7"),
            Tooltip = "Choose which non-dialogue places show this job title",
            Action = keys.Do, Argument = $"title-places-toggle:{titleKey}",
        });
        headRow.Children.Add(new UiNode(keys.Node(idPrefix + "-clear"), UiNodeKind.Button)
        {
            Placement = P(44f, 22f, Right: 0f, Top: 1f), Style = keys.Small, Text = "Clear",
            Tooltip = "Clear this job title and reset dialogue and place options",
            Action = keys.Do, Argument = $"title-clear:{titleKey}",
        });
        into.Children.Add(headRow);

        string shownResult = cur.IsEmpty ? sampleName : cur.Format(sampleName);
        string previewPlain = cur.Places == JobTitlePlaces.None && !cur.IsEmpty
            ? FiefdomText.T($"Shown as: {sampleName} (hidden outside dialogue)")
            : FiefdomText.T($"Shown as: {shownResult}");
        string previewFit = FitText(previewPlain, inspW, 0.90f);
        into.Children.Add(new UiNode(keys.Node(idPrefix + "-preview"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 18f), Style = keys.Text,
            Text = cur.IsEmpty || cur.Places == JobTitlePlaces.None ? $"{HexDim}{Esc(previewFit)}" : $"{HexGold}{Esc(previewFit)}",
            Tooltip = previewFit != previewPlain ? previewPlain : "",
        });

        if (!cur.IsEmpty)
        {
            string dlgResult = cur.FormatDialogue(sampleName);
            bool dlgPlain = cur.Dialogue == JobTitleDialogueMode.None || string.Equals(dlgResult, sampleName, StringComparison.Ordinal);
            string dlgText = cur.Dialogue == JobTitleDialogueMode.None
                ? FiefdomText.T($"Dialogue: {sampleName} (no title)")
                : FiefdomText.T($"Dialogue: {dlgResult}");
            string dlgFit = FitText(dlgText, inspW, 0.85f);
            into.Children.Add(new UiNode(keys.Node(idPrefix + "-dlg-preview"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 17f), Style = keys.Note,
                Text = dlgPlain ? $"{HexDim}{Esc(dlgFit)}" : $"{HexInk}{Esc(dlgFit)}",
                Tooltip = dlgFit != dlgText ? dlgText : "",
            });
        }

        string ignoredTip = cur.HasReplace ? "Ignored while Replace is filled" : "";

        var row1 = new UiNode(keys.Node(idPrefix + "-inputs")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        row1.Children.Add(new UiNode(keys.Node(idPrefix + "-lbl1"), UiNodeKind.Label)
        {
            Placement = P(54f, 22f, 0f, 1f), Style = keys.Note, Text = "Prefix:", Tooltip = ignoredTip,
        });
        row1.Children.Add(new UiNode(keys.Node(tag + "-before"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-56f, 1f), 22f, 56f, 1f), Style = keys.Input, Text = cur.Before,
            Tooltip = ignoredTip, Action = keys.TextAction, Argument = $"before:{titleKey}", MaxLength = JobTitle.MaxPartLength,
        });
        into.Children.Add(row1);

        var row2 = new UiNode(keys.Node(idPrefix + "-inputs-2")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        row2.Children.Add(new UiNode(keys.Node(idPrefix + "-lbl2"), UiNodeKind.Label)
        {
            Placement = P(54f, 22f, 0f, 1f), Style = keys.Note, Text = "Suffix:", Tooltip = ignoredTip,
        });
        row2.Children.Add(new UiNode(keys.Node(tag + "-after"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-56f, 1f), 22f, 56f, 1f), Style = keys.Input, Text = cur.After,
            Tooltip = ignoredTip, Action = keys.TextAction, Argument = $"after:{titleKey}", MaxLength = JobTitle.MaxPartLength,
        });
        into.Children.Add(row2);

        const string replaceTip = "Fully re-titles the character (overrides Prefix and Suffix). Write {$n} where their regular name goes, or omit {$n} to replace their name completely.";
        var row3 = new UiNode(keys.Node(idPrefix + "-inputs-3")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        row3.Children.Add(new UiNode(keys.Node(idPrefix + "-lbl3"), UiNodeKind.Label)
        {
            Placement = P(54f, 22f, 0f, 1f), Style = keys.Note, Text = "Replace:", Tooltip = replaceTip,
        });
        row3.Children.Add(new UiNode(keys.Node(tag + "-replace"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-56f, 1f), 22f, 56f, 1f), Style = keys.Input, Text = cur.Replace,
            Tooltip = replaceTip, Action = keys.TextAction, Argument = $"replace:{titleKey}", MaxLength = JobTitle.MaxReplaceLength,
        });
        into.Children.Add(row3);

        var row4 = new UiNode(keys.Node(idPrefix + "-dlg-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        row4.Children.Add(new UiNode(keys.Node(idPrefix + "-dlg-lbl"), UiNodeKind.Label)
        {
            Placement = P(56f, 22f, 0f, 1f), Style = keys.Note, Text = "Dialogue:",
            Tooltip = "How this job title appears in dialogue, speech bubbles, and spoken names",
        });
        float segW = Math.Max(48f, (inspW - 64f) / 3f);
        (JobTitleDialogueMode Mode, string Label, string Tip)[] dlgModes =
        [
            (JobTitleDialogueMode.Full, "Full", "Show the full job title in dialogue"),
            (JobTitleDialogueMode.PrefixOnly, "Prefix only", "Show only the prefix (first part) in dialogue, dropping any suffix"),
            (JobTitleDialogueMode.None, "Name only", "Exclude this job title from dialogue, showing only their regular name"),
        ];
        for (int i = 0; i < dlgModes.Length; i++)
        {
            var m = dlgModes[i];
            row4.Children.Add(new UiNode(keys.Node($"{idPrefix}-dlg-{i}"), UiNodeKind.Button)
            {
                Placement = P(segW, 22f, 58f + i * (segW + 2f), 1f),
                Style = cur.Dialogue == m.Mode ? keys.SmallChosen : keys.Small,
                Text = FitText(m.Label, segW - 6f, SmallButtonScale),
                Tooltip = m.Tip,
                Action = keys.Do, Argument = $"title-dlg:{(int)m.Mode}:{titleKey}",
            });
        }
        into.Children.Add(row4);

        if (placesOpen)
        {
            float colW = Math.Max(80f, (inspW - 4f) * 0.5f);
            for (int rowIdx = 0; rowIdx < 4; rowIdx++)
            {
                var pr = new UiNode(keys.Node($"{idPrefix}-pl-row-{rowIdx}")) { Placement = P(UiLength.Fill, 22f), Pickable = false };
                int leftIdx = rowIdx;
                if (leftIdx < JobTitle.AllPlaces.Length)
                {
                    var pl = JobTitle.AllPlaces[leftIdx];
                    bool on = (cur.Places & pl.Flag) != 0;
                    pr.Children.Add(new UiNode(keys.Node($"{idPrefix}-pl-{(int)pl.Flag}"), UiNodeKind.Button)
                    {
                        Placement = P(colW, 20f, 0f, 1f),
                        Style = on ? keys.SmallChosen : keys.Small,
                        Text = FitText(on ? FiefdomText.T($"[X] {pl.Label}") : $"[ ] {pl.Label}", colW - 6f, SmallButtonScale),
                        Tooltip = pl.Description,
                        Action = keys.Do, Argument = $"title-place:{(int)pl.Flag}:{titleKey}",
                    });
                }
                int rightIdx = rowIdx + 4;
                if (rightIdx < JobTitle.AllPlaces.Length)
                {
                    var pl = JobTitle.AllPlaces[rightIdx];
                    bool on = (cur.Places & pl.Flag) != 0;
                    pr.Children.Add(new UiNode(keys.Node($"{idPrefix}-pl-{(int)pl.Flag}"), UiNodeKind.Button)
                    {
                        Placement = P(colW, 20f, colW + 4f, 1f),
                        Style = on ? keys.SmallChosen : keys.Small,
                        Text = FitText(on ? FiefdomText.T($"[X] {pl.Label}") : $"[ ] {pl.Label}", colW - 6f, SmallButtonScale),
                        Tooltip = pl.Description,
                        Action = keys.Do, Argument = $"title-place:{(int)pl.Flag}:{titleKey}",
                    });
                }
                else
                {
                    float halfW = Math.Max(36f, (colW - 2f) * 0.5f);
                    pr.Children.Add(new UiNode(keys.Node($"{idPrefix}-pl-all"), UiNodeKind.Button)
                    {
                        Placement = P(halfW, 20f, colW + 4f, 1f),
                        Style = cur.Places == JobTitlePlaces.All ? keys.SmallChosen : keys.Small,
                        Text = "All", Tooltip = "Show in all non-dialogue places",
                        Action = keys.Do, Argument = $"title-places-all:{titleKey}",
                    });
                    pr.Children.Add(new UiNode(keys.Node($"{idPrefix}-pl-none"), UiNodeKind.Button)
                    {
                        Placement = P(halfW, 20f, colW + 4f + halfW + 2f, 1f),
                        Style = cur.Places == JobTitlePlaces.None ? keys.SmallChosen : keys.Small,
                        Text = "None", Tooltip = "Hide in all non-dialogue places",
                        Action = keys.Do, Argument = $"title-places-none:{titleKey}",
                    });
                }
                into.Children.Add(pr);
            }
        }
    }

    #endregion

    #region Tab 2: Residents

    static void BuildResidentsTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        bool showSlaves = town.Slaves.Count > 0 || town.EnslavePrisoners;
        if (!showSlaves && s_resSubTab == 3) s_resSubTab = 0;
        bool showPrisoners = town.Prisoners.Count > 0;
        if (!showPrisoners && s_resSubTab == 4) s_resSubTab = 0;
        bool showLaw = town.Crimes.Count > 0;
        if (!showLaw && s_resSubTab == 5) s_resSubTab = 0;

        // Top sub-tabs + People search/filter (drops search/filter to row 2 whenever sub-tabs would collide with it)
        const float barH = 26f;
        (string Id, string Label, int Val, bool Show)[] subs =
        [
            ("res-sub-0", FiefdomText.T($"People ({town.People.Count})"), 0, true),
            ("res-sub-1", FiefdomText.T($"Homes ({town.Homes.Count})"), 1, true),
            ("res-sub-2", FiefdomText.T($"Animals ({town.Animals.Count}/{town.AnimalCap})"), 2, true),
            ("res-sub-3", FiefdomText.T($"Slaves ({town.Slaves.Count})"), 3, showSlaves),
            ("res-sub-4", FiefdomText.T($"Prisoners ({town.Prisoners.Count})"), 4, showPrisoners),
            ("res-sub-5", FiefdomText.T($"Law ({town.Crimes.Count})"), 5, showLaw),
        ];
        var shownSubs = new List<(string Id, string Label, int Val, float RawW)>(subs.Length);
        float totalSubW = 0f;
        foreach (var s in subs)
        {
            if (!s.Show) continue;
            float sw = Math.Max(74f, s.Label.Length * 7.4f + 16f);
            shownSubs.Add((s.Id, s.Label, s.Val, sw));
            totalSubW += sw + 4f;
        }
        float subScale = totalSubW - 4f > w && totalSubW > 4f
            ? (w - 4f * (shownSubs.Count - 1)) / Math.Max(1f, totalSubW - 4f * shownSubs.Count) : 1f;
        float x = 0f;
        foreach (var s in shownSubs)
        {
            float sw = MathF.Floor(s.RawW * subScale);
            string fitLbl = FitText(s.Label, sw - 10f, SmallButtonScale);
            parent.Children.Add(new UiNode(keys.Node(s.Id), UiNodeKind.Button)
            {
                Placement = P(sw, barH, x, 0f), Style = s_resSubTab == s.Val ? keys.SmallChosen : keys.Small,
                Text = fitLbl, Tooltip = fitLbl != s.Label ? s.Label : "", Action = keys.Do, Argument = $"res-sub:{s.Val}",
            });
            x += sw + 4f;
        }

        int missingPeople = 0;
        foreach (var pp in town.People) if (pp.Status != ResidentStatus.Normal) missingPeople++;
        float resFilterGrow = ButtonW("Missing", 62f) - 62f + ButtonW("Idle", 44f) - 44f + ButtonW("Working", 64f) - 64f + ButtonW("All", 38f) - 38f;
        bool resFilterSecondRow = s_resSubTab == 0 && (x + (missingPeople > 0 ? 488f : 464f) + resFilterGrow > w);
        float resFilterY = resFilterSecondRow ? barH + 4f : 0f;
        if (s_resSubTab == 0)
        {
            float right = 0f;
            string missLbl = missingPeople > 0 ? FiefdomText.T($"Missing ({missingPeople})") : "Missing";
            float missW = ButtonW(missLbl, missingPeople > 0 ? 84f : 62f);
            (string Id, string Label, int Val, float W, bool Alert)[] rfilt =
            [
                ("res-f-3", missLbl, 3, missW, missingPeople > 0),
                ("res-f-2", "Idle", 2, ButtonW("Idle", 44f), false),
                ("res-f-1", "Working", 1, ButtonW("Working", 64f), false),
                ("res-f-0", "All", 0, ButtonW("All", 38f), false),
            ];
            foreach (var rf in rfilt)
            {
                parent.Children.Add(new UiNode(keys.Node(rf.Id), UiNodeKind.Button)
                {
                    Placement = P(rf.W, barH, Right: right, Top: resFilterY), Style = s_resFilter == rf.Val ? keys.SmallChosen : keys.Small,
                    Text = rf.Alert && s_resFilter != rf.Val ? $"{HexBad}{rf.Label}" : rf.Label, Action = keys.Do, Argument = $"res-filter:{rf.Val}",
                });
                right += rf.W + 2f;
            }
            right += 6f;
            if (s_resSearch.Length > 0)
            {
                parent.Children.Add(new UiNode(keys.Node("res-search-clr"), UiNodeKind.Button)
                {
                    Placement = P(21f, barH, Right: right, Top: resFilterY), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "clear-search:res",
                });
                right += 24f;
            }
            float resSearchW = resFilterSecondRow ? Math.Clamp(w - right - 68f, 120f, 220f) : 156f;
            parent.Children.Add(new UiNode(keys.Node("res-search"), UiNodeKind.TextBox)
            {
                Placement = P(resSearchW, barH, Right: right, Top: resFilterY), Style = keys.Input, Text = s_resSearch,
                Action = keys.TextAction, Argument = "search:res", MaxLength = 40,
            });
            parent.Children.Add(new UiNode(keys.Node("res-search-lbl"), UiNodeKind.Label)
            {
                Placement = P(56f, barH, Right: right + resSearchW + 4f, Top: resFilterY), Style = keys.Note, Text = "Search:",
            });
        }

        float cardY = (resFilterSecondRow ? barH * 2f + 12f : barH + 8f);
        float cardH = Math.Max(100f, h - cardY);
        float rowW = Math.Max(200f, w - 26f);
        var card = new UiNode(keys.Node("res-card")) { Placement = P(w, cardH, 0f, cardY), Style = keys.Card };
        var rhead = new UiNode(keys.Node("res-col-head")) { Placement = P(w - 6f, 22f, 3f, 3f), Style = keys.HeaderBar, Pickable = false };
        if (s_resSubTab == 0)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(0f, 0.34f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "NAME" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(new UiLength(-166f, 0.66f), 20f, new UiLength(8f, 0.34f), 1f), Style = keys.CardTitle, Text = "ASSIGNED POST" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-3"), UiNodeKind.Label) { Placement = P(120f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}STATUS") });
        }
        else if (s_resSubTab == 1)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-220f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "BUILDING" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(210f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}BEDS OCCUPIED") });
        }
        else if (s_resSubTab == 2)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(0f, 0.44f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "ANIMAL" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(new UiLength(-104f, 0.56f), 20f, new UiLength(8f, 0.44f), 1f), Style = keys.CardTitle, Text = "ROLE" });
        }
        else if (s_resSubTab == 4)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-206f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "PRISONER & SENTENCE" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(196f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}SENTENCE") });
        }
        else if (s_resSubTab == 5)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-280f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "CAUGHT RESIDENT & OFFENSE" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(270f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}JUDGMENT") });
        }
        else
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-84f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "NAME & STATUS" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(76f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}ACTION") });
        }
        card.Children.Add(rhead);

        var scroll = new UiNode(keys.Node("res-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(w - 6f, cardH - 30f, 3f, 27f), Flow = UiFlow.Column, Gap = Px(1f), ScrollBar = true, ScrollStep = Px(28f),
        };

        if (s_resSubTab == 0)
        {
            if (missingPeople > 0)
            {
                var warnRow = new UiNode(keys.Node("res-missing-banner"))
                {
                    Placement = P(UiLength.Fill, 24f), Style = keys.NoticeBar, Pickable = false,
                };
                warnRow.Children.Add(new UiNode(keys.Node("res-missing-banner-txt"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-16f, 1f), 20f, 8f, 2f), Style = keys.Text,
                    Text = $"{HexBad}{Esc(FiefdomText.Plural("{1} resident enslaved or missing!", "{1} residents enslaved or missing!", missingPeople, missingPeople))} {HexInk}{Esc(FiefdomText.T("Job slots stay reserved until you click Unassign or Evict."))}",
                });
                scroll.Children.Add(warnRow);
            }
            string q = s_resSearch.Trim();
            int shown = 0;
            for (int i = 0; i < town.People.Count; i++)
            {
                var p = town.People[i];
                bool working = p.Post.Length > 0;
                bool away = p.Status != ResidentStatus.Normal;
                if (s_resFilter == 1 && (!working || away)) continue;
                if (s_resFilter == 2 && (working || away)) continue;
                if (s_resFilter == 3 && !away) continue;
                string statusWord = p.Status switch
                {
                    ResidentStatus.Enslaved => "enslaved",
                    ResidentStatus.Captured => "captured",
                    ResidentStatus.Missing => "missing",
                    _ => working ? "working" : "idle",
                };
                if (q.Length > 0 && !p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !p.Post.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !p.Tag.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !statusWord.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;

                var row = new UiNode(keys.Node($"res-person-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 26f), Style = shown % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                string nameFull = p.Tag.Length > 0 ? $"{p.Name} · {p.Tag}" : p.Name;
                string fitName = FitText(nameFull, rowW * 0.34f - 14f, 0.90f);
                int nameDot = fitName.IndexOf(" · ", StringComparison.Ordinal);
                string nameColour = away ? HexBad : HexBright;
                string nameStyled = nameDot >= 0
                    ? $"{nameColour}{Esc(fitName[..nameDot])} {HexDim}{Esc(fitName[(nameDot + 1)..])}"
                    : $"{nameColour}{Esc(fitName)}";
                row.Children.Add(new UiNode(keys.Node($"res-person-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(0f, 0.34f), 24f, 8f, 1f), Style = keys.Text, Text = nameStyled,
                    Tooltip = fitName != nameFull ? nameFull : "",
                });
                bool hasTitleHook = FiefdomSystem.HasCustomTitleEditor && !p.Id.IsNone;
                bool showReclaim = p.FromPlayer && !away;
                bool showUnassign = away && working;
                bool showEvict = away;
                float btnArea = (showEvict ? 54f : 0f) + (showUnassign ? 70f : 0f) + (showReclaim ? 84f : 0f) + (!away && hasTitleHook ? 52f : 0f);
                float rightOffset = 8f + btnArea;
                float statusW = away ? 76f : 68f;
                float postW = Math.Max(60f, rowW * 0.66f - rightOffset - statusW - 12f);
                string postPlain = working ? (away ? FiefdomText.T($"{p.Post} (reserved)") : p.Post) : "No post";
                string fitPost = FitText(postPlain, postW, 0.90f);
                row.Children.Add(new UiNode(keys.Node($"res-post-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-(rightOffset + statusW + 6f), 0.66f), 24f, new UiLength(8f, 0.34f), 1f), Style = keys.Text,
                    Text = working ? $"{(away ? HexDim : HexInk)}{Esc(fitPost)}" : FiefdomText.T($"{HexDim}No post"),
                    Tooltip = working && fitPost != postPlain ? postPlain : "",
                });
                string stateText = p.Status switch
                {
                    ResidentStatus.Enslaved => FiefdomText.T($"{HexBad}ENSLAVED"),
                    ResidentStatus.Captured => FiefdomText.T($"{HexBad}CAPTURED"),
                    ResidentStatus.Missing => FiefdomText.T($"{HexBad}MISSING"),
                    _ => working ? FiefdomText.T($"{HexGood}Working") : FiefdomText.T($"{HexGold}Idle"),
                };
                string stateTip = p.Status switch
                {
                    ResidentStatus.Enslaved => "Enslaved by outsiders. Wages paused; job slot stays reserved until unassigned or evicted.",
                    ResidentStatus.Captured => "Captured by outsiders. Wages paused; job slot stays reserved until unassigned or evicted.",
                    ResidentStatus.Missing => "Hauled off-screen / missing from town. Wages paused; job slot stays reserved until unassigned or evicted.",
                    _ => "",
                };
                row.Children.Add(new UiNode(keys.Node($"res-state-{i}"), UiNodeKind.Label)
                {
                    Placement = P(statusW, 24f, Right: rightOffset, Top: 1f), Style = keys.RightText,
                    Text = stateText,
                    Tooltip = stateTip,
                });
                float btnRight = 4f;
                if (showEvict)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-evict-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(50f, 20f, Right: btnRight, Top: 3f), Style = keys.Small, Text = "Evict",
                        Tooltip = "Remove from town and dismiss from your faction",
                        Action = keys.Do, Argument = $"res-evict:{i}",
                    });
                    btnRight += 54f;
                }
                if (showUnassign)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-unassign-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(66f, 20f, Right: btnRight, Top: 3f), Style = keys.Small, Text = "Unassign",
                        Tooltip = "Free their reserved job slot without evicting them from town",
                        Action = keys.Do, Argument = $"res-unassign:{i}",
                    });
                    btnRight += 70f;
                }
                if (showReclaim)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-reclaim-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(82f, 20f, Right: btnRight, Top: 3f), Style = keys.Small, Text = "Rejoin squad", Action = keys.Do, Argument = $"reclaim:{i}",
                    });
                    btnRight += 86f;
                }
                if (!away && hasTitleHook)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-title-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(48f, 20f, Right: btnRight, Top: 3f), Style = keys.Small, Text = "Title",
                        Tooltip = "Open Unintrusive Character Titles for this resident",
                        Action = keys.Do, Argument = $"char-title:{i}",
                    });
                }
                scroll.Children.Add(row);
                shown++;
            }
            if (shown == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-people-empty"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note,
                    Text = town.People.Count == 0 ? "  No residents yet." : "  No residents match the current filter.",
                });
            }
        }
        else if (s_resSubTab == 1)
        {
            if (town.Homes.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-nohome"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No homes yet: select a building with beds and let residents live there.",
                });
            }
            else
            {
                for (int i = 0; i < town.Homes.Count; i++)
                {
                    var hm = town.Homes[i];
                    int free = Math.Max(0, hm.Beds - hm.Residents);
                    var row = new UiNode(keys.Node($"res-home-{i}"))
                    {
                        Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    string fitHome = FitText(hm.Name, rowW - 224f, 0.90f);
                    row.Children.Add(new UiNode(keys.Node($"res-home-n-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-220f, 1f), 24f, 8f, 1f), Style = keys.Text, Text = $"{HexBright}{Esc(fitHome)}",
                        Tooltip = fitHome != hm.Name ? hm.Name : "",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-home-b-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(210f, 24f, Right: 8f, Top: 1f), Style = keys.RightText,
                        Text = FiefdomText.T($"{hm.Residents} / {hm.Beds} beds ({(free > 0 ? HexGood : HexDim)}{free} free{HexInk})"),
                    });
                    scroll.Children.Add(row);
                }
            }

            scroll.Children.Add(new UiNode(keys.Node("res-beds-hdr"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 24f, Top: 8f), Style = keys.Text, Text = FiefdomText.T($"  {HexGold}Town Beds"),
            });
            AddWrappedLines(scroll, keys, "res-beds-caveat",
                "Forbid beds to keep townsfolk out (assignments pause until allowed). Robots and animals cannot be assigned to regular beds.",
                rowW - 12f, keys.Note, 0.85f, 18f, "  ");

            if (town.TownBeds.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-beds-empty"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No built beds in this town yet.",
                });
            }
            else
            {
                if (s_bedPickSite is not null && !town.TownBeds.Any(b => b.Site == s_bedPickSite))
                    s_bedPickSite = null;

                for (int i = 0; i < town.TownBeds.Count; i++)
                {
                    var bed = town.TownBeds[i];
                    bool picking = s_bedPickSite == bed.Site;

                    string statusPlain;
                    string statusHex;
                    if (bed.IsRepairBed)
                    {
                        statusPlain = bed.Forbidden ? "Forbidden (repair bed)" : "Repair bed (forbid only)";
                        statusHex = bed.Forbidden ? HexBad : HexDim;
                    }
                    else if (bed.Owners.Count == 0)
                    {
                        statusPlain = bed.Forbidden ? "Forbidden" : "Anyone";
                        statusHex = bed.Forbidden ? HexBad : HexDim;
                    }
                    else
                    {
                        string names = string.Join(", ", bed.Owners.Select(o => o.Name));
                        statusPlain = bed.Forbidden ? FiefdomText.T($"Forbidden (paused: {names})") : names;
                        statusHex = bed.Forbidden ? HexBad : HexGood;
                    }

                    float bedBtnsW = 8f + 76f + (!bed.IsRepairBed ? 76f + (bed.Owners.Count > 0 ? 68f : 0f) : 0f);
                    string bedFullPlain = $"{bed.Name} ({bed.BuildingName})  {statusPlain}";
                    string bedFitPlain = FitText(bedFullPlain, Math.Max(80f, rowW - bedBtnsW - 16f), 0.90f);
                    string bedStyled;
                    int spIdx = bedFitPlain.IndexOf("  ", StringComparison.Ordinal);
                    int pIdx = bedFitPlain.IndexOf(" (", StringComparison.Ordinal);
                    if (spIdx >= 0 && pIdx >= 0 && pIdx < spIdx)
                        bedStyled = $"{HexBright}{Esc(bedFitPlain[..pIdx])}{HexDim}{Esc(bedFitPlain[pIdx..spIdx])}  {statusHex}{Esc(bedFitPlain[(spIdx + 2)..])}";
                    else if (pIdx >= 0)
                        bedStyled = $"{HexBright}{Esc(bedFitPlain[..pIdx])}{HexDim}{Esc(bedFitPlain[pIdx..])}";
                    else
                        bedStyled = $"{HexBright}{Esc(bedFitPlain)}";

                    var row = new UiNode(keys.Node($"res-bed-{i}"))
                    {
                        Placement = P(UiLength.Fill, 28f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    row.Children.Add(new UiNode(keys.Node($"res-bed-name-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-bedBtnsW - 8f, 1f), 24f, 8f, 2f), Style = keys.Text,
                        Text = bedStyled, Tooltip = bedFitPlain != bedFullPlain ? bedFullPlain : "",
                    });

                    float rightX = 8f;
                    row.Children.Add(new UiNode(keys.Node($"res-bed-forbid-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(70f, 22f, Right: rightX, Top: 3f),
                        Style = bed.Forbidden ? keys.SmallChosen : keys.Small,
                        Text = bed.Forbidden ? "Allow" : "Forbid",
                        Action = keys.Do,
                        Argument = $"bed-forbid:{i}",
                    });
                    rightX += 76f;

                    if (!bed.IsRepairBed)
                    {
                        row.Children.Add(new UiNode(keys.Node($"res-bed-assign-{i}"), UiNodeKind.Button)
                        {
                            Placement = P(70f, 22f, Right: rightX, Top: 3f),
                            Style = picking ? keys.SmallChosen : keys.Small,
                            Text = picking ? "Close" : "Assign",
                            Action = keys.Do,
                            Argument = $"bed-assign:{i}",
                        });
                        rightX += 76f;

                        if (bed.Owners.Count > 0)
                        {
                            row.Children.Add(new UiNode(keys.Node($"res-bed-clear-{i}"), UiNodeKind.Button)
                            {
                                Placement = P(62f, 22f, Right: rightX, Top: 3f),
                                Style = keys.Small,
                                Text = "Clear",
                                Action = keys.Do,
                                Argument = $"bed-clear:{i}",
                            });
                        }
                    }

                    scroll.Children.Add(row);

                    if (picking && !bed.IsRepairBed)
                    {
                        scroll.Children.Add(new UiNode(keys.Node($"res-bed-pick-note-{i}"), UiNodeKind.Label)
                        {
                            Placement = P(UiLength.Fill, 22f), Style = keys.Note,
                            Text = "    Assign residents to this bed (robots and animals cannot use regular beds):",
                        });

                        if (town.BedEligibleResidents.Count == 0)
                        {
                            scroll.Children.Add(new UiNode(keys.Node($"res-bed-pick-none-{i}"), UiNodeKind.Label)
                            {
                                Placement = P(UiLength.Fill, 24f), Style = keys.Note,
                                Text = "    No eligible organic residents in this town.",
                            });
                        }
                        else
                        {
                            var assignedSet = new HashSet<ulong>(bed.Owners.Select(o => o.Id));
                            for (int rIdx = 0; rIdx < town.BedEligibleResidents.Count; rIdx++)
                            {
                                var (rid, rname) = town.BedEligibleResidents[rIdx];
                                bool isAssigned = assignedSet.Contains(rid);
                                var pickRow = new UiNode(keys.Node($"res-bed-pick-row-{i}-{rIdx}"))
                                {
                                    Placement = P(UiLength.Fill, 24f), Style = keys.RowOdd,
                                };
                                pickRow.Children.Add(new UiNode(keys.Node($"res-bed-pick-{i}-{rIdx}"), UiNodeKind.Button)
                                {
                                    Placement = P(240f, 20f, 20f, 2f),
                                    Style = isAssigned ? keys.SmallChosen : keys.Small,
                                    Text = $"{(isAssigned ? "[x]" : "[ ]")} {Esc(rname)}",
                                    Action = keys.Do,
                                    Argument = $"bed-toggle:{i},{rid}",
                                });
                                scroll.Children.Add(pickRow);
                            }
                        }
                    }
                }
            }
        }
        else if (s_resSubTab == 2)
        {
            if (town.Animals.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-noanimal"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No town animals yet. Right-click your animal in town and choose Settle in town.",
                });
            }
            else
            {
                for (int i = 0; i < town.Animals.Count; i++)
                {
                    var a = town.Animals[i];
                    string tags = a.Robot ? " [machine]" : a.HasBackpack ? " [backpack]" : "";
                    var row = new UiNode(keys.Node($"res-animal-row-{i}"))
                    {
                        Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    string animalFull = $"{a.Name} ({a.Race}{tags})";
                    string animalFit = FitText(animalFull, rowW * 0.44f - 14f, 0.90f);
                    int aParen = animalFit.IndexOf(" (", StringComparison.Ordinal);
                    string animalStyled = aParen >= 0
                        ? $"{HexBright}{Esc(animalFit[..aParen])} {HexDim}{Esc(animalFit[(aParen + 1)..])}"
                        : $"{HexBright}{Esc(animalFit)}";
                    row.Children.Add(new UiNode(keys.Node($"res-animal-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(0f, 0.44f), 24f, 8f, 1f), Style = keys.Text,
                        Text = animalStyled, Tooltip = animalFit != animalFull ? animalFull : "",
                    });
                    string roleFit = FitText(a.Role, rowW * 0.56f - (a.FromPlayer ? 102f : 16f), 0.90f);
                    row.Children.Add(new UiNode(keys.Node($"res-animal-role-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-104f, 0.56f), 24f, new UiLength(8f, 0.44f), 1f), Style = keys.Text,
                        Text = Esc(roleFit), Tooltip = roleFit != a.Role ? a.Role : "",
                    });
                    if (a.FromPlayer)
                    {
                        row.Children.Add(new UiNode(keys.Node($"res-reclaim-animal-{i}"), UiNodeKind.Button)
                        {
                            Placement = P(86f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Rejoin squad", Action = keys.Do, Argument = $"reclaim-animal:{i}",
                        });
                    }
                    scroll.Children.Add(row);
                }
            }
        }
        else if (s_resSubTab == 4)
        {
            for (int i = 0; i < town.Prisoners.Count; i++)
            {
                var pr = town.Prisoners[i];
                var row = new UiNode(keys.Node($"res-prisoner-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                string factionPlain = pr.Faction.Length == 0 ? "" : $" · {pr.Faction}{(pr.Enemy ? " (enemy)" : "")}";
                string prFull = $"{pr.Name}{factionPlain} · {SentenceText(pr, town)}";
                string prFit = FitText(prFull, rowW - 210f, 0.90f);
                int prDot = prFit.IndexOf(" · ", StringComparison.Ordinal);
                string prStyled = prDot >= 0
                    ? $"{HexBright}{Esc(prFit[..prDot])} {HexDim}{Esc(prFit[(prDot + 1)..])}"
                    : $"{HexBright}{Esc(prFit)}";
                row.Children.Add(new UiNode(keys.Node($"res-prisoner-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-206f, 1f), 24f, 8f, 1f), Style = keys.Text,
                    Text = prStyled, Tooltip = prFit != prFull ? prFull : "",
                });
                row.Children.Add(new UiNode(keys.Node($"res-sentence-{i}"), UiNodeKind.Button)
                {
                    Placement = P(126f, 20f, Right: 70f, Top: 3f), Style = pr.ByPlayer ? keys.SmallChosen : keys.Small,
                    Text = SentenceButton(pr),
                    Action = keys.Do, Argument = $"sentence:{IdText(pr.Id)}",
                });
                row.Children.Add(new UiNode(keys.Node($"res-let-go-{i}"), UiNodeKind.Button)
                {
                    Placement = P(62f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Let go", Action = keys.Do, Argument = $"let-go:{IdText(pr.Id)}",
                });
                scroll.Children.Add(row);
            }
        }
        else if (s_resSubTab == 5)
        {
            for (int i = 0; i < town.Crimes.Count; i++)
            {
                var cr = town.Crimes[i];
                var row = new UiNode(keys.Node($"res-crime-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                string crFull = FiefdomText.T($"{cr.CulpritName} · {cr.Offense} (by {cr.Witness}; {cr.SentenceStatus})");
                string crFit = FitText(crFull, rowW - 284f, 0.90f);
                int crDot = crFit.IndexOf(" · ", StringComparison.Ordinal);
                string crStyled = crDot >= 0
                    ? $"{HexBright}{Esc(crFit[..crDot])} {HexBad}{Esc(crFit[(crDot + 1)..])}"
                    : $"{HexBright}{Esc(crFit)}";
                row.Children.Add(new UiNode(keys.Node($"res-crime-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-286f, 1f), 24f, 8f, 1f), Style = keys.Text,
                    Text = crStyled, Tooltip = crFit != crFull ? crFull : "",
                });
                if (cr.Caged)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-crime-rel-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(60f, 20f, Right: 214f, Top: 3f), Style = keys.Small, Text = "Release",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Release}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-fine-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 158f, Top: 3f), Style = keys.Small, Text = "Fine",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Fine}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-keep-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 102f, Top: 3f), Style = cr.Indefinite ? keys.SmallChosen : keys.Small, Text = "Keep",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.KeepCaged}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-exile-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(46f, 20f, Right: 52f, Top: 3f), Style = keys.Small, Text = "Exile",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Exile}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-enslave-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(46f, 20f, Right: 4f, Top: 3f), Style = keys.Danger, Text = "Slave",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Enslave}",
                    });
                }
                else
                {
                    row.Children.Add(new UiNode(keys.Node($"res-crime-fine-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 214f, Top: 3f), Style = keys.Small, Text = "Fine",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Fine}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-strip-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 158f, Top: 3f), Style = keys.Small, Text = "Strip",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.StripPost}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-cage-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(50f, 20f, Right: 104f, Top: 3f), Style = keys.Small, Text = "Cage",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Arrest}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-exile-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(48f, 20f, Right: 52f, Top: 3f), Style = keys.Small, Text = "Exile",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Exile}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-drop-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(44f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Drop",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Dismiss}",
                    });
                }
                scroll.Children.Add(row);
            }
        }
        else
        {
            if (town.Slaves.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-noslaves"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No enslaved workers in town.",
                });
            }
            else
            {
                for (int i = 0; i < town.Slaves.Count; i++)
                {
                    var s = town.Slaves[i];
                    var row = new UiNode(keys.Node($"res-slave-row-{i}"))
                    {
                        Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    string slFull = $"{s.Name} · {s.Status}";
                    string slFit = FitText(slFull, rowW - 88f, 0.90f);
                    int slDot = slFit.IndexOf(" · ", StringComparison.Ordinal);
                    string slStyled = slDot >= 0
                        ? $"{HexBright}{Esc(slFit[..slDot])} {HexDim}{Esc(slFit[(slDot + 1)..])}"
                        : $"{HexBright}{Esc(slFit)}";
                    row.Children.Add(new UiNode(keys.Node($"res-slave-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-84f, 1f), 24f, 8f, 1f), Style = keys.Text,
                        Text = slStyled, Tooltip = slFit != slFull ? slFull : "",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-free-slave-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(68f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Free", Action = keys.Do, Argument = $"free-slave:{IdText(s.Id)}",
                    });
                    scroll.Children.Add(row);
                }
            }
        }

        card.Children.Add(scroll);
        parent.Children.Add(card);
    }

    #endregion

    #region Tab 3: Settlers (includes Allowed Races)

    static void BuildSettlersTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        const float gap = 10f;
        float leftW = MathF.Floor((w - gap) * 0.52f);
        float rightW = w - gap - leftW;
        float leftInnerW = Math.Max(160f, leftW - 32f);
        float rightInnerW = Math.Max(160f, rightW - 30f);

        // Left card: single-line settler rules and steward
        var left = MakeCard(keys, "set-left", "SETTLER RULES AND STEWARD", "", 0f, 0f, leftW, h);
        var lscroll = new UiNode(keys.Node("set-left-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW - 10f, h - 34f, 5f, 28f), Flow = UiFlow.Column, Gap = Px(4f), Padding = Px(3f), ScrollBar = true, ScrollStep = Px(26f),
        };

        // Settlers Open/Closed
        var rOpen = MakeSettingRow(keys, "set-r-open", 0, "Settlers", leftInnerW - 100f);
        rOpen.Children.Add(new UiNode(keys.Node("set-open"), UiNodeKind.Button)
        {
            Placement = P(78f, 22f, Right: 4f, Top: 3f), Style = town.Open ? keys.SmallChosen : keys.Small,
            Text = town.Open ? "Open" : "Closed", Action = keys.Do, Argument = "open",
        });
        lscroll.Children.Add(rOpen);

        AddWrappedLines(lscroll, keys, "set-next", town.NextGroup, leftInnerW - 8f, keys.Note, 0.85f, 17f, "  ");

        // Resident cap
        var rCap = MakeSettingRow(keys, "set-r-cap", 1, "Resident cap", leftInnerW - 144f);
        rCap.Children.Add(new UiNode(keys.Node("set-cap-down"), UiNodeKind.Button)
        {
            Placement = P(32f, 22f, Right: 96f, Top: 3f), Style = keys.Small, Text = "-5", Action = keys.Do, Argument = "cap:-5",
        });
        rCap.Children.Add(new UiNode(keys.Node("set-cap"), UiNodeKind.Label)
        {
            Placement = P(56f, 22f, Right: 38f, Top: 3f), Style = keys.CenterText, Text = $"{town.Residents} / {town.Cap}",
        });
        rCap.Children.Add(new UiNode(keys.Node("set-cap-up"), UiNodeKind.Button)
        {
            Placement = P(32f, 22f, Right: 4f, Top: 3f), Style = keys.Small, Text = "+5", Action = keys.Do, Argument = "cap:5",
        });
        lscroll.Children.Add(rCap);

        // Animal cap
        var rACap = MakeSettingRow(keys, "set-r-acap", 2, "Animal cap", leftInnerW - 144f);
        rACap.Children.Add(new UiNode(keys.Node("set-acap-down"), UiNodeKind.Button)
        {
            Placement = P(32f, 22f, Right: 96f, Top: 3f), Style = keys.Small, Text = "-2", Action = keys.Do, Argument = "animal-cap:-2",
        });
        rACap.Children.Add(new UiNode(keys.Node("set-acap"), UiNodeKind.Label)
        {
            Placement = P(56f, 22f, Right: 38f, Top: 3f), Style = keys.CenterText, Text = $"{town.Animals.Count} / {town.AnimalCap}",
        });
        rACap.Children.Add(new UiNode(keys.Node("set-acap-up"), UiNodeKind.Button)
        {
            Placement = P(32f, 22f, Right: 4f, Top: 3f), Style = keys.Small, Text = "+2", Action = keys.Do, Argument = "animal-cap:2",
        });
        lscroll.Children.Add(rACap);

        // Arrival pace
        var rPace = MakeSettingRow(keys, "set-r-pace", 3, "Arrival pace", leftInnerW - 112f);
        rPace.Children.Add(new UiNode(keys.Node("set-pace"), UiNodeKind.Button)
        {
            Placement = P(96f, 22f, Right: 4f, Top: 3f), Style = keys.Small, Text = town.Pace.ToString(), Action = keys.Do, Argument = "pace",
        });
        lscroll.Children.Add(rPace);

        // Weather & harmed settlers
        string weatherLabel = town.Harms.Length > 0 ? FiefdomText.T($"Weather ({town.Harms})") : FiefdomText.T($"Weather ({town.Region}: none)");
        var rWeather = MakeSettingRow(keys, "set-r-weather", 4, weatherLabel, leftInnerW - 148f);
        rWeather.Children.Add(new UiNode(keys.Node("set-harmed"), UiNodeKind.Button)
        {
            Placement = P(132f, 22f, Right: 4f, Top: 3f), Style = town.AllowHarmed ? keys.SmallChosen : keys.Small,
            Text = town.AllowHarmed ? "Allow harmed: Yes" : "Allow harmed: No", Action = keys.Do, Argument = "harmed",
        });
        lscroll.Children.Add(rWeather);

        // Town pull
        var rPull = MakeSettingRow(keys, "set-r-pull", 5, "Town pull", leftInnerW - 110f);
        rPull.Children.Add(new UiNode(keys.Node("set-pull"), UiNodeKind.Label)
        {
            Placement = P(90f, 22f, Right: 8f, Top: 3f), Style = keys.RightText, Text = $"{HexGold}{town.Pull} / 100",
        });
        lscroll.Children.Add(rPull);
        if (town.PullReasons.Count > 0)
            AddWrappedLines(lscroll, keys, "set-pull-why", string.Join(", ", town.PullReasons.Select(FiefdomText.T)), leftInnerW - 8f, keys.Note, 0.85f, 17f, "  ");

        // Steward
        var rStew = MakeSettingRow(keys, "set-r-steward", 6, FiefdomText.T($"Steward: {town.Steward}"), leftInnerW - (town.StewardId.IsNone ? 16f : 90f));
        if (!town.StewardId.IsNone)
        {
            rStew.Children.Add(new UiNode(keys.Node("set-steward-clear"), UiNodeKind.Button)
            {
                Placement = P(74f, 22f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Remove", Action = keys.Do, Argument = "steward-clear",
            });
        }
        lscroll.Children.Add(rStew);
        AddWrappedLines(lscroll, keys, "set-steward-note", town.StewardNote, leftInnerW - 8f, keys.Note, 0.85f, 17f, "  ");

        string stewardSample = town.Steward is "none" or "away" ? "Bob"
            : town.Steward.IndexOf(" (", StringComparison.Ordinal) is int paren and > 0 ? town.Steward[..paren] : town.Steward;
        AddCompactTitleEditor(lscroll, keys, "set-steward-title", FiefdomSystem.StewardTitleKey, stewardSample, "Steward title", leftInnerW);

        left.Children.Add(lscroll);
        parent.Children.Add(left);

        // Right card: Allowed Races (scrollable, grouped by race group)
        int keptCount = town.Races.Count(r => r.BlockedMask == SexMask.Both);
        int partialCount = town.Races.Count(r => r.BlockedMask is SexMask.Male or SexMask.Female);
        int fullWelcome = town.Races.Count - keptCount - partialCount;
        string raceSummary = town.Races.Count == 0 ? "None in region"
            : partialCount > 0 ? FiefdomText.T($"{fullWelcome} all, {partialCount} partial, {keptCount} out")
            : FiefdomText.T($"{fullWelcome} welcome, {keptCount} out");
        var right = MakeCard(keys, "set-right", "ALLOWED RACES (SETTLERS)", raceSummary, leftW + gap, 0f, rightW, h);
        var rscroll = new UiNode(keys.Node("race-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rightW - 10f, h - 34f, 5f, 28f), Flow = UiFlow.Column, Gap = Px(4f), Padding = Px(2f), ScrollBar = true, ScrollStep = Px(28f),
        };

        if (town.Races.Count == 0)
        {
            rscroll.Children.Add(new UiNode(keys.Node("race-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 24f), Style = keys.Note, Text = "  No settler groups come from this region.",
            });
        }
        else
        {
            int n = 0;
            foreach (var group in town.Races.GroupBy(r => r.Group))
            {
                var races = group.ToList();
                bool hasTwo = races.Any(r => r.TwoSexes);
                bool allNone = races.All(r => r.BlockedMask == SexMask.None);
                bool allOut = races.All(r => r.BlockedMask == SexMask.Both);
                bool menOnly = hasTwo && races.All(r => r.TwoSexes ? r.BlockedMask == SexMask.Female : r.BlockedMask == SexMask.Both);
                bool womenOnly = hasTwo && races.All(r => r.TwoSexes ? r.BlockedMask == SexMask.Male : r.BlockedMask == SexMask.Both);
                int kept = races.Count(r => r.BlockedMask == SexMask.Both);
                string state = allNone ? "All welcome"
                    : allOut ? "All kept out"
                    : menOnly ? "Men only"
                    : womenOnly ? "Women only"
                    : hasTwo ? "Mixed"
                    : FiefdomText.T($"{kept}/{races.Count} out");
                var gh = new UiNode(keys.Node($"race-gh-{n}")) { Placement = P(UiLength.Fill, 24f), Style = keys.GroupHead };
                gh.Children.Add(new UiNode(keys.Node($"race-gh-lbl-{n}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-112f, 1f), 22f, 6f, 1f), Style = keys.CardTitle, Text = FiefdomText.T(group.Key).ToUpperInvariant(),
                });
                gh.Children.Add(new UiNode(keys.Node($"race-group-{n++}"), UiNodeKind.Button)
                {
                    Placement = P(102f, 20f, Right: 4f, Top: 2f), Style = !allOut ? keys.SmallChosen : keys.Small,
                    Text = state, Action = keys.Do, Argument = $"group:{group.Key}",
                });
                rscroll.Children.Add(gh);

                for (int i = 0; i < races.Count; i += 2)
                {
                    var pair = races.Skip(i).Take(2)
                        .Select(r =>
                        {
                            string lbl = !r.TwoSexes
                                ? (r.BlockedMask == SexMask.None ? r.Name : FiefdomText.T($"{r.Name}: out"))
                                : r.BlockedMask switch
                                {
                                    SexMask.None => r.Name,
                                    SexMask.Female => FiefdomText.T($"{r.Name}: men"),
                                    SexMask.Male => FiefdomText.T($"{r.Name}: women"),
                                    _ => FiefdomText.T($"{r.Name}: out"),
                                };
                            return ($"race-{n++}", lbl, $"race:{r.Id}", r.BlockedMask != SexMask.Both);
                        })
                        .ToArray();
                    rscroll.Children.Add(MakeButtonRow(keys, $"race-row-{n}", 24f, rightInnerW, pair));
                }
            }
        }

        right.Children.Add(rscroll);
        parent.Children.Add(right);
    }

    #endregion

    #region Tab 4: Policies

    static void BuildPoliciesTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        bool lawShown = town.LawShown;
        bool mpShown = FiefdomSystem.LocalViewer.IsMultiplayer;
        bool sideBySide = w >= 760f;
        const float colGap = 10f;
        float leftW = sideBySide ? MathF.Floor((w - colGap) * 0.46f) : w;
        float rightW = sideBySide ? w - colGap - leftW : w;
        float leftH = sideBySide ? h : MathF.Floor(h * 0.44f);
        float rightX = sideBySide ? leftW + colGap : 0f;
        float rightY = sideBySide ? 0f : leftH + 8f;
        float rightH = sideBySide ? h : Math.Max(140f, h - rightY);

        // Left card: scrollable Town Policies (every policy gets a clean two-line row so descriptions never truncate into unreadable ellipses)
        var leftCard = MakeCard(keys, "pol-top", "TOWN POLICIES", "", 0f, 0f, leftW, leftH);
        var pscroll = new UiNode(keys.Node("pol-left-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW - 10f, leftH - 34f, 5f, 28f), Flow = UiFlow.Column, Gap = Px(4f), Padding = Px(2f), ScrollBar = true, ScrollStep = Px(28f),
        };
        float rowInnerW = Math.Max(200f, leftW - 30f);
        int rowIdx = 0;

        void AddTogglePolicyRow(string rowId, string lblId, string btnId, string title, string desc, string btnText, bool chosen,
            string arg, float btnW = 76f, bool enabled = true)
        {
            var descLines = WrapText(desc, CharsFor(rowInnerW - 16f, 0.85f)).ToList();
            float rh = 28f + Math.Max(1, descLines.Count) * 16f + 4f;
            var row = new UiNode(keys.Node(rowId))
            {
                Placement = P(UiLength.Fill, rh), Style = rowIdx++ % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            row.Children.Add(new UiNode(keys.Node(lblId), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-(btnW + 18f), 1f), 22f, 8f, 3f), Style = keys.Text,
                Text = $"{HexBright}{Esc(title)}", Tooltip = desc,
            });
            row.Children.Add(new UiNode(keys.Node(btnId), UiNodeKind.Button)
            {
                Placement = P(btnW, 22f, Right: 6f, Top: 3f), Style = chosen ? keys.SmallChosen : keys.Small,
                Text = btnText, Action = enabled ? keys.Do : "", Argument = enabled ? arg : "",
            });
            for (int di = 0; di < descLines.Count; di++)
            {
                row.Children.Add(new UiNode(keys.Node($"{lblId}-d{di}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-16f, 1f), 16f, 8f, 26f + di * 16f), Style = keys.Note,
                    Text = Esc(descLines[di]),
                });
            }
            pscroll.Children.Add(row);
        }

        AddTogglePolicyRow("pol-r0", "pol-cage-lbl", "policy-auto-cage",
            "Auto-cage hostiles",
            "Guards and jailors haul downed hostiles into free town cages (off leaves cages free for you or other mods).",
            town.AutoCageHostiles ? "On" : "Off", town.AutoCageHostiles, "auto-cage", 68f);

        AddTogglePolicyRow("pol-rciv", "pol-civ-lbl", "policy-civ-fights",
            "Civilians join fights",
            "When off, non-guard townspeople stay at work while guards and turret gunners handle fights.",
            town.CiviliansJoinFights ? "On" : "Off", town.CiviliansJoinFights, "civ-fights", 68f);

        bool hideOnMap = FiefdomSettings.Current.HideSettlersOnMap;
        AddTogglePolicyRow("pol-rmap", "pol-map-lbl", "policy-map-hide",
            "Hide residents on world map",
            "Hides unselected town residents, animals, and town slaves on your world map (your screen only; syncs with Mod Settings).",
            hideOnMap ? "Hidden" : "Shown", hideOnMap, "toggle-map-hide", 76f);

        bool hideNames = FiefdomSettings.Current.HideResidentNames;
        AddTogglePolicyRow("pol-rnam", "pol-nam-lbl", "policy-name-hide",
            "Hide residents' overhead names",
            "Hides floating overhead names above unselected town residents, animals, and town slaves (your screen only; syncs with Mod Settings).",
            hideNames ? "Hidden" : "Shown", hideNames, "toggle-name-hide", 76f);

        AddTogglePolicyRow("pol-r1", "pol-ens-lbl", "policy-enslave",
            "Allow slavery",
            "Jailors enslave prisoners sentenced to it (Residents -> Prisoners) and put slaves to work by day.",
            town.EnslavePrisoners ? "On" : "Off", town.EnslavePrisoners, "enslave", 68f);

        // Slave uniform row
        bool hasSlaveUni = town.SlaveUniform.Length > 0;
        string suDesc = hasSlaveUni ? town.SlaveUniform : "None (stripped to shackles)";
        var suLines = WrapText(suDesc, CharsFor(rowInnerW - 16f, 0.85f)).ToList();
        var r2 = new UiNode(keys.Node("pol-r2"))
        {
            Placement = P(UiLength.Fill, 28f + Math.Max(1, suLines.Count) * 16f + 4f),
            Style = rowIdx++ % 2 == 0 ? keys.RowEven : keys.RowOdd,
        };
        r2.Children.Add(new UiNode(keys.Node("policy-slave-uniform"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(hasSlaveUni ? -210f : -154f, 1f), 22f, 8f, 3f), Style = keys.Text,
            Text = FiefdomText.T($"{HexBright}Slave uniform"), Tooltip = suDesc,
        });
        r2.Children.Add(new UiNode(keys.Node("policy-slave-uniform-set"), UiNodeKind.Button)
        {
            Placement = P(142f, 22f, Right: hasSlaveUni ? 60f : 6f, Top: 3f), Style = keys.Small,
            Text = hasSlaveUni ? "Update from selected" : "Use selected outfit", Action = keys.Do, Argument = $"set-uniform:{FiefdomSystem.SlaveUniformKey}",
        });
        if (hasSlaveUni)
        {
            r2.Children.Add(new UiNode(keys.Node("policy-slave-uniform-clear"), UiNodeKind.Button)
            {
                Placement = P(50f, 22f, Right: 6f, Top: 3f), Style = keys.Small,
                Text = "Clear", Action = keys.Do, Argument = $"clear-uniform:{FiefdomSystem.SlaveUniformKey}",
            });
        }
        for (int si = 0; si < suLines.Count; si++)
        {
            r2.Children.Add(new UiNode(keys.Node($"policy-slave-uniform-d{si}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-16f, 1f), 16f, 8f, 26f + si * 16f), Style = keys.Note,
                Text = hasSlaveUni ? $"{HexInk}{Esc(suLines[si])}" : Esc(suLines[si]),
            });
        }
        pscroll.Children.Add(r2);

        AddTogglePolicyRow("pol-no-steward", "policy-no-steward-lbl", "policy-no-steward",
            "With no steward",
            "Default sentence for unsentenced prisoners when the town has no steward.",
            town.NoStewardSentence switch
            {
                Sentence.Free => "Let go",
                Sentence.Enslave => "Enslaved",
                Sentence.Execute => "Executed",
                _ => "Held",
            }, town.NoStewardSentence != Sentence.Keep, "no-steward", 96f);

        AddTogglePolicyRow("pol-runaways", "policy-runaways-lbl", "policy-runaways",
            "Runaway slaves",
            "What guards do once an escaping town slave is caught.",
            town.Runaways switch
            {
                RunawayRule.LetGo => "Let go",
                RunawayRule.Execute => "Executed",
                _ => "Brought back",
            }, town.Runaways != RunawayRule.BringBack, "runaways", 104f);

        AddTogglePolicyRow("pol-free-after", "policy-free-after-lbl", "policy-free-after",
            "Slaves go free",
            "Automatically release town slaves after serving this many days.",
            town.FreeAfterDays switch
            {
                15 => "15 days",
                30 => "30 days",
                _ => "Never",
            }, town.FreeAfterDays > 0, "free-after", 96f);

        AddTogglePolicyRow("pol-loot", "policy-loot-lbl", "policy-loot",
            "Loot the fallen",
            "Porters strip downed hostiles in town into town stock.",
            town.Loot switch
            {
                LootRule.Gear => "Weapons, armor",
                LootRule.Everything => "Everything",
                _ => "Off",
            }, town.Loot != LootRule.Off, "loot", 118f);

        if (lawShown)
        {
            const string lawTitle = "Town law";
            const string lawDesc = "When a resident is caught committing a crime:";
            var lawDescLines = WrapText(lawDesc, CharsFor(rowInnerW - 16f, 0.85f)).ToList();
            float lawBtnsY = 24f + Math.Max(1, lawDescLines.Count) * 16f + 4f;
            var r3 = new UiNode(keys.Node("pol-r3"))
            {
                Placement = P(UiLength.Fill, lawBtnsY + 28f), Style = rowIdx++ % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            r3.Children.Add(new UiNode(keys.Node("policy-law-lbl"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-16f, 1f), 20f, 8f, 3f), Style = keys.Text,
                Text = $"{HexBright}{lawTitle}", Tooltip = lawDesc,
            });
            for (int di = 0; di < lawDescLines.Count; di++)
            {
                r3.Children.Add(new UiNode(keys.Node($"policy-law-d{di}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-16f, 1f), 16f, 8f, 24f + di * 16f), Style = keys.Note,
                    Text = Esc(lawDescLines[di]),
                });
            }
            LawPolicy[] lawChoices = [LawPolicy.NotifyOnly, LawPolicy.FineAuto, LawPolicy.Exile, LawPolicy.ArrestAndCage, LawPolicy.StewardDecides];
            float lawBtnGap = 4f;
            float lawBtnW = MathF.Floor((rowInnerW - 16f - lawBtnGap * (lawChoices.Length - 1)) / lawChoices.Length);
            for (int li = 0; li < lawChoices.Length; li++)
            {
                var lp = lawChoices[li];
                r3.Children.Add(new UiNode(keys.Node($"policy-law-{(int)lp}"), UiNodeKind.Button)
                {
                    Placement = P(lawBtnW, 22f, 8f + li * (lawBtnW + lawBtnGap), lawBtnsY),
                    Style = town.Law == lp ? keys.SmallChosen : keys.Small,
                    Text = FitText(CrimeRecord.PolicyLabel(lp), lawBtnW - 6f, SmallButtonScale),
                    Action = keys.Do, Argument = $"law:{(int)lp}",
                });
            }
            pscroll.Children.Add(r3);
        }

        if (mpShown)
        {
            bool leads = FiefdomSystem.LocalViewer.LeadsFaction;
            AddTogglePolicyRow("pol-mp", "policy-mp-lbl", "policy-allow-members",
                "Member management",
                "Owner and Leaders always manage; switch on to let regular faction Members edit this town.",
                town.AllowMembersManage ? "Members: On" : (leads ? "Leaders only" : "Locked"),
                town.AllowMembersManage, "allow-members", 112f, enabled: leads);
        }

        leftCard.Children.Add(pscroll);
        parent.Children.Add(leftCard);

        // Right card: Guard Response by Race or Faction (full height!)
        var rightCard = MakeCard(keys, "pol-card", "GUARD RESPONSE (RACES & FACTIONS)", "", rightX, rightY, rightW, rightH);
        float rx = 6f;
        float rInnerW = Math.Max(200f, rightW - 12f);
        const float barY = 28f, barH = 26f;
        int raceCount = 0, factionCount = 0;
        foreach (var line in town.Policies)
        {
            if (line.Faction) factionCount++;
            else raceCount++;
        }
        (string Id, string Label, bool Factions)[] kinds =
        [
            ("policy-kind-0", FiefdomText.T($"Races ({raceCount})"), false),
            ("policy-kind-1", FiefdomText.T($"Factions ({factionCount})"), true),
        ];
        foreach (var k in kinds)
        {
            float kw = Math.Max(78f, k.Label.Length * 7.5f + 18f);
            rightCard.Children.Add(new UiNode(keys.Node(k.Id), UiNodeKind.Button)
            {
                Placement = P(kw, barH, rx, barY), Style = s_policyFactions == k.Factions ? keys.SmallChosen : keys.Small,
                Text = k.Label, Action = keys.Do, Argument = $"policy-kind:{(k.Factions ? 1 : 0)}",
            });
            rx += kw + 4f;
        }
        rx += 6f;
        rightCard.Children.Add(new UiNode(keys.Node("policy-search-lbl"), UiNodeKind.Label)
        {
            Placement = P(52f, barH, rx, barY), Style = keys.Note, Text = "Search:",
        });
        rx += 54f;
        float polSearchW = Math.Clamp(rightW - rx - 6f - (s_policySearch.Length > 0 ? 26f : 0f), 80f, 220f);
        rightCard.Children.Add(new UiNode(keys.Node("policy-search"), UiNodeKind.TextBox)
        {
            Placement = P(polSearchW, barH, rx, barY), Style = keys.Input, Text = s_policySearch,
            Action = keys.TextAction, Argument = "search:policy", MaxLength = 40,
        });
        rx += polSearchW + 4f;
        if (s_policySearch.Length > 0)
        {
            rightCard.Children.Add(new UiNode(keys.Node("policy-search-clr"), UiNodeKind.Button)
            {
                Placement = P(22f, barH, rx, barY), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "clear-search:policy",
            });
        }

        string polHowText = s_policyFactions
            ? "Guards attack marked factions on sight inside town (costs relations). Once down they are caged, enslaved, or executed; your own sentence always wins."
            : "Guards attack marked races or sexes on sight inside town (costs relations). Once down they are caged, enslaved, or executed; your own sentence always wins.";
        var polHowLines = WrapText(polHowText, CharsFor(rInnerW - 8f, 0.85f)).ToList();
        float howY = barY + barH + 5f;
        for (int hi = 0; hi < polHowLines.Count; hi++)
        {
            rightCard.Children.Add(new UiNode(keys.Node(hi == 0 ? "policy-how" : $"policy-how-{hi}"), UiNodeKind.Label)
            {
                Placement = P(rInnerW - 4f, 16f, 8f, howY + hi * 16f), Style = keys.Note, Text = polHowLines[hi],
            });
        }

        float headY = howY + polHowLines.Count * 16f + 6f;
        var phead = new UiNode(keys.Node("pol-col-head")) { Placement = P(rInnerW, 22f, 6f, headY), Style = keys.HeaderBar, Pickable = false };
        phead.Children.Add(new UiNode(keys.Node("pol-ch-1"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-246f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = s_policyFactions ? "FACTION & LAST SEEN" : "RACE & LAST SEEN",
        });
        phead.Children.Add(new UiNode(keys.Node("pol-ch-3"), UiNodeKind.Label)
        {
            Placement = P(100f, 20f, Right: 136f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}ONCE DOWN"),
        });
        phead.Children.Add(new UiNode(keys.Node("pol-ch-2"), UiNodeKind.Label)
        {
            Placement = P(126f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}GUARD RESPONSE"),
        });
        rightCard.Children.Add(phead);

        float scrollY = headY + 24f;
        float scrollH = Math.Max(20f, rightH - scrollY - 6f);
        float polRowW = Math.Max(200f, rInnerW - 18f);
        var scroll = new UiNode(keys.Node("policy-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rInnerW, scrollH, 6f, scrollY), Flow = UiFlow.Column, Gap = Px(2f), ScrollBar = true, ScrollStep = Px(28f),
        };

        string q = s_policySearch.Trim();
        int shown = 0;
        for (int i = 0; i < town.Policies.Count; i++)
        {
            var p = town.Policies[i];
            if (p.Faction != s_policyFactions) continue;
            if (q.Length > 0 && !p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            var row = new UiNode(keys.Node($"policy-row-{i}"))
            {
                Placement = P(UiLength.Fill, 28f), Style = shown % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            string polFull = $"{FiefdomText.T(p.Name)} · {FiefdomText.T(p.Seen)}";
            string polFit = FitText(polFull, polRowW - 254f, 0.90f);
            int polDot = polFit.IndexOf(" · ", StringComparison.Ordinal);
            string polStyled = polDot >= 0
                ? $"{HexBright}{Esc(polFit[..polDot])} {HexDim}{Esc(polFit[(polDot + 1)..])}"
                : $"{HexBright}{Esc(polFit)}";
            row.Children.Add(new UiNode(keys.Node($"policy-name-{i}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-246f, 1f), 24f, 8f, 2f), Style = keys.Text,
                Text = polStyled, Tooltip = polFit != polFull ? polFull : "",
            });
            if (p.Attack)
            {
                row.Children.Add(new UiNode(keys.Node($"policy-fate-{i}"), UiNodeKind.Button)
                {
                    Placement = P(104f, 22f, Right: 130f, Top: 3f), Style = p.Fate == DownedFate.Cage ? keys.Small : keys.SmallChosen,
                    Text = p.Fate switch { DownedFate.Enslave => "Enslave", DownedFate.Execute => "Execute", _ => "Cage" },
                    Tooltip = p.Fate == DownedFate.Enslave && !town.EnslavePrisoners ? "Slavery is off: they are only caged until you allow it" : "",
                    Action = keys.Do, Argument = p.Faction ? $"fate-faction:{p.Id}" : $"fate:{p.Id}",
                });
            }
            string attackText = p.Faction || !p.TwoSexes
                ? (p.Attack ? "Attack on sight" : "Leave be")
                : p.AttackMask switch
                {
                    SexMask.Male => "Attack men",
                    SexMask.Female => "Attack women",
                    SexMask.Both => "Attack all",
                    _ => "Leave be",
                };
            row.Children.Add(new UiNode(keys.Node($"policy-attack-{i}"), UiNodeKind.Button)
            {
                Placement = P(122f, 22f, Right: 4f, Top: 3f), Style = p.Attack ? keys.SmallChosen : keys.Small,
                Text = attackText, Action = keys.Do, Argument = p.Faction ? $"attack-faction:{p.Id}" : $"attack:{p.Id}",
            });
            scroll.Children.Add(row);
            shown++;
        }
        if (shown == 0)
        {
            scroll.Children.Add(new UiNode(keys.Node("policy-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 26f), Style = keys.Note,
                Text = (s_policyFactions ? factionCount : raceCount) == 0 ? "  Nobody outside your faction has come near the town lately."
                    : s_policyFactions ? "  No factions match your search." : "  No races match your search.",
            });
        }

        rightCard.Children.Add(scroll);
        parent.Children.Add(rightCard);
    }

    #endregion

    #region Shared UI helpers

    static UiNode MakeCard(Keys keys, string id, string title, string rightNote, float x, float y, float w, float h)
    {
        var card = new UiNode(keys.Node(id)) { Placement = P(w, h, x, y), Style = keys.Card };
        float rightW = rightNote.Length > 0 ? Math.Min(185f, MathF.Floor(w * 0.44f)) : 0f;
        float titleW = Math.Max(80f, w - rightW - 20f);
        string fitTitle = FitText(title, titleW, 0.85f);
        card.Children.Add(new UiNode(keys.Node(id + "-t"), UiNodeKind.Label)
        {
            Placement = P(titleW, 22f, 8f, 4f), Style = keys.CardTitle, Text = fitTitle,
            Tooltip = fitTitle != title ? title : "",
        });
        if (rightNote.Length > 0)
        {
            string shownRight = rightNote.IndexOf('#') >= 0 ? rightNote : FitText(rightNote, rightW, 0.90f);
            card.Children.Add(new UiNode(keys.Node(id + "-r"), UiNodeKind.Label)
            {
                Placement = P(rightW, 22f, Right: 8f, Top: 4f), Style = keys.RightText, Text = shownRight,
                Tooltip = shownRight != rightNote ? rightNote : "",
            });
        }
        return card;
    }

    static float AddKvRow(UiNode card, Keys keys, string id, float y, int rowIdx, string keyText, string valueText, float rowW = 420f)
    {
        var row = new UiNode(keys.Node(id))
        {
            Placement = P(new UiLength(-12f, 1f), 24f, 6f, y), Style = rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd,
        };
        float keyPx = Math.Max(80f, rowW * 0.50f - 8f);
        float valPx = Math.Max(80f, rowW * 0.50f - 10f);
        string shownKey = keyText.IndexOf('#') >= 0 ? keyText : FitText(keyText, keyPx, 0.90f);
        string shownVal = valueText.IndexOf('#') >= 0 ? valueText : FitText(valueText, valPx, 0.90f);
        row.Children.Add(new UiNode(keys.Node(id + "-k"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-6f, 0.50f), 22f, 6f, 1f), Style = keys.Text, Text = shownKey,
            Tooltip = shownKey != keyText ? keyText : "",
        });
        row.Children.Add(new UiNode(keys.Node(id + "-v"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-10f, 0.50f), 22f, Right: 6f, Top: 1f), Style = keys.RightText, Text = shownVal,
            Tooltip = shownVal != valueText ? valueText : "",
        });
        card.Children.Add(row);
        return y + 25f;
    }

    static UiNode MakeSettingRow(Keys keys, string id, int rowIdx, string label, float labelMaxPx = 280f)
    {
        var row = new UiNode(keys.Node(id))
        {
            Placement = P(UiLength.Fill, 28f), Style = rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd,
        };
        string fit = FitText(label, labelMaxPx, 0.90f);
        row.Children.Add(new UiNode(keys.Node(id + "-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-148f, 1f), 24f, 8f, 2f), Style = keys.Text, Text = Esc(fit),
            Tooltip = fit != label ? label : "",
        });
        return row;
    }

    static UiNode MakeButtonRow(Keys keys, string id, float height, float rowWidthPx, params (string Id, string Caption, string Arg, bool Lit)[] buttons)
    {
        var row = new UiNode(keys.Node(id)) { Placement = P(UiLength.Fill, height), Pickable = false };
        if (buttons.Length == 0) return row;
        float share = 1f / buttons.Length;
        float btnTextW = Math.Max(36f, rowWidthPx * share - 12f);
        for (int i = 0; i < buttons.Length; i++)
        {
            var (bid, cap, arg, lit) = buttons[i];
            string fit = FitText(cap, btnTextW, SmallButtonScale);
            row.Children.Add(new UiNode(keys.Node(bid), UiNodeKind.Button)
            {
                Placement = P(new UiLength(i == buttons.Length - 1 ? 0f : -4f, share), height, new UiLength(0f, i * share), 0f),
                Style = lit ? keys.SmallChosen : keys.Small,
                Text = fit,
                Tooltip = fit != cap ? cap : "",
                Action = keys.Do,
                Argument = arg,
            });
        }
        return row;
    }

    /// <summary>
    /// Compact shift label for single-line work rows.
    /// </summary>
    static string HoursShort(Hours hours) => hours switch
    {
        Hours.Day => "Day only",
        Hours.Night => "Night only",
        Hours.TwoShifts => "Two shifts",
        _ => "All day",
    };

    /// <summary>
    /// A goods kind's name.
    /// </summary>
    static string GoodsName(Goods kind) => kind switch
    {
        Goods.Medicine => "Medicine",
        Goods.Drugs => "Drugs",
        Goods.Weapons => "Weapons",
        Goods.Armour => "Armor",
        Goods.Bags => "Bags",
        Goods.Robotics => "Robotics",
        Goods.Other => "Other",
        _ => "Food",
    };

    #endregion

    #region The notice

    /// <summary>
    /// The notice at the top of the screen while a group waits for the player's answer and the window is closed: what the group is, Accept (when
    /// it can be taken in), Refuse and Town window.
    /// </summary>
    static UiNode BuildNotice(UiFrameContext frame, Keys keys)
    {
        var hidden = new UiNode(keys.Node("notice")) { Visible = false };
        if (s_window is not null) return hidden;

        foreach (var town in FiefdomSystem.View.Details.Values)
        {
            if (!FiefdomSystem.LocalViewer.OwnsFaction(town.OwnerFaction) || !FiefdomSystem.LocalViewer.CanManage(town)) continue;
            if (town.Groups.FirstOrDefault(g => g.Waiting) is not { } group) continue;

            var sheet = new Sheet(keys, 640);
            sheet.Title("notice-title", FiefdomText.T($"Settlers at {town.Name}"));
            sheet.Line("notice-text", group.Text);
            if (group.CannotAccept is { } why) sheet.Line("notice-why", FiefdomText.T($"Can't take them in: {why}."), note: true);
            var buttons = new List<(string, string, string, bool)>();
            if (group.CannotAccept is null) buttons.Add(("notice-accept", "Accept", $"accept:{group.Serial}", false));
            buttons.Add(("notice-refuse", "Refuse", $"refuse:{group.Serial}", false));
            buttons.Add(("notice-open", "Town window", $"show:{town.Number}", false));
            sheet.Buttons([.. buttons]);
            return sheet.At(new Vector2((LayoutView(frame).Width - sheet.Width) / 2, 70), "notice");
        }
        return hidden;
    }

    #endregion

    #region Popup layout (Confirm, HireTalk, Notice)

    /// <summary>
    /// A simple top-to-bottom popup sheet used for small modal dialogs (Evict confirmation, Hiring dialogue, Settler notice).
    /// </summary>
    sealed class Sheet(Keys keys, float width)
    {
        const float Pad = 12, LineH = 22, ButtonH = 28, TitleH = 30;
        readonly List<UiNode> _nodes = [];
        float _y = Pad / 2;

        public float Width => width;

        public void Title(string id, string text)
        {
            string fit = FitText(text, width - Pad * 2, 1.0f);
            _nodes.Add(new UiNode(keys.Node(id), UiNodeKind.Label)
            {
                Placement = P(width - Pad * 2, TitleH, Pad, _y), Style = keys.Title, Text = fit,
                Tooltip = fit != text ? text : "",
            });
            _y += TitleH;
        }

        public void Line(string id, string text, bool note = false)
        {
            int indent = 0;
            while (indent < text.Length && text[indent] == ' ') indent++;
            string prefix = indent > 0 ? text[..indent] : "";
            string body = indent > 0 ? text[indent..] : text;
            int maxChars = Math.Max(24, (int)((width - Pad * 2) / 7.8f) - indent);
            int part = 0;
            foreach (string chunk in WrapText(body, maxChars))
            {
                string nodeId = part == 0 ? id : $"{id}-w{part}";
                _nodes.Add(new UiNode(keys.Node(nodeId), UiNodeKind.Label)
                {
                    Placement = P(width - Pad * 2, LineH, Pad, _y), Style = note ? keys.Note : keys.Text, Text = prefix + chunk,
                });
                _y += LineH;
                part++;
            }
        }

        public void Buttons(params (string Id, string Caption, string Argument, bool Lit)[] buttons)
        {
            if (buttons.Length == 0) return;
            float bw = (width - Pad * (buttons.Length + 1)) / buttons.Length;
            for (int i = 0; i < buttons.Length; i++)
            {
                var (id, caption, argument, lit) = buttons[i];
                _nodes.Add(new UiNode(keys.Node(id), UiNodeKind.Button)
                {
                    Placement = P(bw, ButtonH, Pad + i * (bw + Pad), _y), Style = lit ? keys.Chosen : keys.Button, Text = caption,
                    Action = keys.Do, Argument = argument,
                });
            }
            _y += ButtonH + 4;
        }

        public UiNode At(Vector2 at, string id)
        {
            var panel = new UiNode(keys.Node(id)) { Placement = P(width, _y + Pad / 2, at.X, at.Y), Style = keys.Panel };
            panel.Children.AddRange(_nodes);
            return panel;
        }

        public UiNode Centred(UiRect view, string id, string action, string argument)
        {
            float h = _y + Pad / 2;
            var panel = At(new Vector2((view.Width - width) / 2, Math.Max(10, (view.Height - h) / 2)), id);
            var root = new UiNode(keys.Node(id + "-backdrop")) { Style = keys.Backdrop, Action = action, Argument = argument };
            root.Children.Add(panel);
            return root;
        }
    }

    /// <summary>
    /// Places a gold map marker on the world map for every Road patrol that has a destination town picked, so settlements with duplicate names
    /// (such as Waystations or Slave Farms) are unmistakable on the map.
    /// </summary>
    static IEnumerable<UiMapMarker> PatrolMapMarkers(UiMapContext _)
    {
        var view = FiefdomSystem.View;
        if (view.Details.Count == 0) yield break;
        var viewer = FiefdomSystem.LocalViewer;
        var colour = new Vector4(1f, 0.82f, 0.25f, 1f);
        foreach (var town in view.Details.Values)
        {
            if (!viewer.OwnsFaction(town.OwnerFaction)) continue;
            foreach (var line in town.Lines)
            {
                if (line.Kind != PostKind.PatrolLeader) continue;
                foreach (var pt in line.Patrols)
                {
                    if (pt.Road.Length == 0 || pt.RoadPos == Vector2.Zero) continue;
                    string region = pt.RoadRegion.Length > 0 ? $" ({pt.RoadRegion})" : "";
                    yield return new UiMapMarker(
                        pt.RoadPos,
                        "Movement",
                        colour,
                        Label: FiefdomText.T($"Patrol {pt.Number}: {pt.RoadName}"),
                        Tooltip: FiefdomText.T($"{town.Name} - Road patrol {pt.Number} ({pt.Stage})\nDestination: {pt.RoadName}{region}"),
                        FromLevel: 0,
                        Scale: 1.15f);
                }
            }
        }
    }

    #endregion
}
