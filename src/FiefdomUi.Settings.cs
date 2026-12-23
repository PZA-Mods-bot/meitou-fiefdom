using Meitou.Data.Ui;
using Meitou.Game.Ui;

namespace Fiefdom;

sealed partial class FiefdomUi
{
    #region Tab 6: Town Settings

    static void BuildSettingsTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        const float colGap = 10f;
        float leftW = MathF.Floor((w - colGap) * 0.54f);
        float rightW = w - colGap - leftW;
        float rightX = leftW + colGap;

        // Left card: Display & Visual Calm (local screen settings synced with Settings -> Mods -> Fiefdom)
        var visCard = MakeCard(keys, "setg-vis", "DISPLAY & VISUAL CALM (YOUR SCREEN)", "Syncs with Mod Settings", 0f, 0f, leftW, h);
        var vscroll = new UiNode(keys.Node("setg-vis-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW - 10f, h - 34f, 5f, 28f), Flow = UiFlow.Column, Gap = Px(6f), Padding = Px(2f), ScrollBar = true, ScrollStep = Px(28f),
        };
        float vInnerW = Math.Max(200f, leftW - 30f);
        int vIdx = 0;

        void AddSettingToggle(UiNode into, string rowId, string title, string desc, string btnText, bool chosen, string arg, float btnW = 86f, bool enabled = true)
        {
            var descLines = WrapText(desc, CharsFor(vInnerW - 16f, 0.85f)).ToList();
            float rh = 28f + Math.Max(1, descLines.Count) * 16f + 6f;
            var row = new UiNode(keys.Node(rowId))
            {
                Placement = P(UiLength.Fill, rh), Style = vIdx++ % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            row.Children.Add(new UiNode(keys.Node(rowId + "-lbl"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-(btnW + 18f), 1f), 22f, 8f, 3f), Style = keys.Text,
                Text = $"{HexBright}{Esc(title)}", Tooltip = Esc(desc),
            });
            row.Children.Add(new UiNode(keys.Node(rowId + "-btn"), UiNodeKind.Button)
            {
                Placement = P(btnW, 22f, Right: 6f, Top: 3f), Style = chosen ? keys.SmallChosen : keys.Small,
                Text = btnText, Enabled = enabled, Action = enabled ? keys.Do : "", Argument = enabled ? arg : "",
            });
            for (int di = 0; di < descLines.Count; di++)
            {
                row.Children.Add(new UiNode(keys.Node($"{rowId}-d{di}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-16f, 1f), 16f, 8f, 26f + di * 16f), Style = keys.Note,
                    Text = Esc(descLines[di]),
                });
            }
            into.Children.Add(row);
        }

        bool hideMap = FiefdomSettings.Current.HideSettlersOnMap;
        AddSettingToggle(vscroll, "setg-map-hide",
            "Hide town residents on the world map",
            "Hides unselected town residents, guards, merchants, town animals, and town slaves' blue dots on your world map (selected characters still show).",
            hideMap ? "Hidden" : "Shown", hideMap, "toggle-map-hide");

        bool hideNames = FiefdomSettings.Current.HideResidentNames;
        AddSettingToggle(vscroll, "setg-name-hide",
            "Hide town residents' overhead names",
            "Hides floating overhead names above unselected town residents, guards, merchants, town animals, and town slaves (your own squad members still show).",
            hideNames ? "Hidden" : "Shown", hideNames, "toggle-name-hide");

        bool hideRoofs = FiefdomSettings.Current.HideResidentInteriors;
        string roofDesc = EngineHooks.SupportsInteriorOpenerFilter
            ? "Stops unselected town residents, guards, merchants, town animals, and town slaves from popping building roofs open when they walk indoors (your own squad still opens interiors)."
            : "Stops unselected town residents from popping building roofs open when they walk indoors (waiting for a MeitouClient build with AddInteriorOpenerFilter).";
        AddSettingToggle(vscroll, "setg-roof-hide",
            "Keep roofs closed for town residents",
            roofDesc,
            hideRoofs ? "Closed" : "Open", hideRoofs, "toggle-interior-hide");

        visCard.Children.Add(vscroll);
        parent.Children.Add(visCard);

        // Right column: Multiplayer Permissions + Town Status / Danger Zone
        bool mpShown = FiefdomSystem.LocalViewer.IsMultiplayer;
        float mpInnerW = rightW - 16f;
        var mpDesc = mpShown
            ? WrapText("Owner and Leaders can always manage every town. Turn this on to let regular faction Members edit jobs, policies, and storage in this town.", CharsFor(mpInnerW, 0.85f)).ToList()
            : [];
        float mpH = mpShown ? Math.Max(140f, 30f + mpDesc.Count * 17f + 42f) : 0f;
        if (mpShown)
        {
            bool leads = FiefdomSystem.LocalViewer.LeadsFaction;
            var mpCard = MakeCard(keys, "setg-mp", "MULTIPLAYER PERMISSIONS", leads ? "Leader" : "Member", rightX, 0f, rightW, mpH);
            for (int i = 0; i < mpDesc.Count; i++)
            {
                mpCard.Children.Add(new UiNode(keys.Node($"setg-mp-d-{i}"), UiNodeKind.Label)
                {
                    Placement = P(mpInnerW, 17f, 8f, 30f + i * 17f), Style = keys.Note, Text = Esc(mpDesc[i]),
                });
            }
            mpCard.Children.Add(new UiNode(keys.Node("policy-allow-members"), UiNodeKind.Button)
            {
                Placement = P(160f, 24f, 8f, mpH - 34f), Style = town.AllowMembersManage ? keys.SmallChosen : keys.Small,
                Text = town.AllowMembersManage ? "Members: Allowed" : (leads ? "Leaders only" : "Locked"),
                Enabled = leads, Action = leads ? keys.Do : "", Argument = leads ? "allow-members" : "",
            });
            parent.Children.Add(mpCard);
        }

        float dzY = mpShown ? mpH + 8f : 0f;
        float dzH = Math.Max(140f, h - dzY);
        var dzCard = MakeCard(keys, "setg-danger", "TOWN STATUS", Esc(town.Name), rightX, dzY, rightW, dzH);
        float dzInnerW = rightW - 16f;
        var dzLines = WrapText("Turning off Fiefdom for this outpost stops settler arrivals, shifts, wages, and town management here. Your saved rules, storage marks, and settings are kept if you turn it back on later.", CharsFor(dzInnerW, 0.85f)).ToList();
        for (int i = 0; i < dzLines.Count; i++)
        {
            dzCard.Children.Add(new UiNode(keys.Node($"setg-dz-d-{i}"), UiNodeKind.Label)
            {
                Placement = P(dzInnerW, 17f, 8f, 30f + i * 17f), Style = keys.Note, Text = Esc(dzLines[i]),
            });
        }
        bool canStop = FiefdomSystem.LocalViewer.LeadsFaction;
        dzCard.Children.Add(new UiNode(keys.Node("window-stop"), UiNodeKind.Button)
        {
            Placement = P(176f, 26f, 8f, 36f + dzLines.Count * 17f + 10f), Style = keys.Danger,
            Text = "Stop being a town...",
            Tooltip = canStop ? "Turn off Fiefdom management for this outpost (asks confirmation first)." : "Only faction Owner or Leaders may stop a town.",
            Enabled = canStop,
            Action = canStop ? keys.Do : "",
            Argument = canStop ? "ask-stop-town" : "",
        });
        parent.Children.Add(dzCard);
    }

    #endregion
}
