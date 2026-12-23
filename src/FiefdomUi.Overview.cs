using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Simulation;

namespace Fiefdom;

sealed partial class FiefdomUi
{
    #region Tab 0: Overview

    static void BuildOverviewTab(UiNode parent, float w, float h, Keys keys, TownCounts? counts, TownView town)
    {
        counts ??= new TownCounts(0, 0, 0, 0, 0);
        float y = 0f;

        // Town Health panel at the top of Overview: shows real setup blockers/warnings or a calm all-clear strip
        if (town.HealthAlerts.Count == 0)
        {
            var okBar = new UiNode(keys.Node("ov-health-ok")) { Placement = P(w, 26f, 0f, y), Style = keys.RowEven, Pickable = false };
            okBar.Children.Add(new UiNode(keys.Node("ov-health-ok-txt"), UiNodeKind.Label)
            {
                Placement = P(w - 16f, 18f, 8f, 4f), Style = keys.Text,
                Text = $"{HexGood}Town health: {HexInk}{Esc(FiefdomText.T("All clear (no blockers or missing supplies detected)."))}",
            });
            parent.Children.Add(okBar);
            y += 30f;
        }
        else
        {
            int blockers = 0, warnings = 0;
            foreach (var a in town.HealthAlerts)
            {
                if (a.Severity == HealthSeverity.Blocker) blockers++;
                else if (a.Severity == HealthSeverity.Warning) warnings++;
            }
            int visibleRows = Math.Min(town.HealthAlerts.Count, 3);
            float healthH = 28f + visibleRows * 24f + 6f;
            string blockerPart = FiefdomText.Plural("{1} blocker", "{1} blockers", blockers, blockers);
            string warnPart = FiefdomText.Plural("{1} warning", "{1} warnings", warnings, warnings);
            string notePart = FiefdomText.Plural("{1} note", "{1} notes", town.HealthAlerts.Count, town.HealthAlerts.Count);
            string countBadge = blockers > 0
                ? (warnings > 0 ? $"{HexBad}{Esc(blockerPart)}, {Esc(warnPart)}" : $"{HexBad}{Esc(blockerPart)}")
                : warnings > 0
                    ? $"{HexGold}{Esc(warnPart)}"
                    : $"{HexDim}{Esc(notePart)}";
            var healthCard = MakeCard(keys, "ov-health", "TOWN HEALTH", countBadge, 0f, y, w, healthH);
            var healthScroll = new UiNode(keys.Node("ov-health-scroll"), UiNodeKind.ScrollView)
            {
                Placement = P(w - 12f, healthH - 32f, 6f, 26f), Flow = UiFlow.Column, Gap = Px(2f), ScrollBar = town.HealthAlerts.Count > 3, ScrollStep = Px(24f),
            };
            float rowInnerW = w - (town.HealthAlerts.Count > 3 ? 28f : 14f);
            for (int ai = 0; ai < town.HealthAlerts.Count; ai++)
            {
                var alert = town.HealthAlerts[ai];
                string sevHex = alert.Severity == HealthSeverity.Blocker ? HexBad : alert.Severity == HealthSeverity.Warning ? HexGold : HexDim;
                string sevTag = alert.Severity == HealthSeverity.Blocker ? "BLOCKER" : alert.Severity == HealthSeverity.Warning ? "WARN" : "NOTE";
                bool hasJump = alert.ActionArg.Length > 0 || (alert.ActionTab.Length > 0 && alert.ActionTab != FiefdomWindow.OverviewTab);
                float btnW = hasJump ? 78f : 0f;
                float textW = Math.Max(140f, rowInnerW - btnW - 16f);
                float prefixW = (sevTag.Length + 3) * 7.2f;
                string fitSummary = FitText(alert.Summary, Math.Max(48f, textW - prefixW), 0.88f);
                string escTip = Esc($"{alert.Summary}\n{alert.Detail}");

                var arow = new UiNode(keys.Node($"ov-health-row-{ai}"))
                {
                    Placement = P(UiLength.Fill, 22f),
                    Style = alert.Severity == HealthSeverity.Blocker ? keys.NoticeBar : (ai % 2 == 0 ? keys.RowEven : keys.RowOdd),
                    Tooltip = Esc(alert.Detail),
                };
                arow.Children.Add(new UiNode(keys.Node($"ov-health-txt-{ai}"), UiNodeKind.Label)
                {
                    Placement = P(textW, 18f, 6f, 2f), Style = keys.Text,
                    Text = $"{sevHex}[{sevTag}] {HexInk}{Esc(fitSummary)}",
                    Tooltip = escTip,
                });
                if (hasJump)
                {
                    string jumpArg = alert.ActionArg.Length > 0 ? alert.ActionArg : $"jump-tab:{alert.ActionTab}";
                    string jumpLbl = alert.ActionArg switch
                    {
                        "jump-missing" => "View",
                        "jump-stalled" => "Inspect",
                        "jump-prisoners" => "Cages",
                        _ => "Open",
                    };
                    arow.Children.Add(new UiNode(keys.Node($"ov-health-btn-{ai}"), UiNodeKind.Button)
                    {
                        Placement = P(70f, 18f, Right: 4f, Top: 2f), Style = alert.Severity == HealthSeverity.Blocker ? keys.SmallChosen : keys.Small,
                        Text = jumpLbl, Tooltip = Esc(alert.Detail), Action = keys.Do, Argument = jumpArg,
                    });
                }
                healthScroll.Children.Add(arow);
            }
            healthCard.Children.Add(healthScroll);
            parent.Children.Add(healthCard);
            y += healthH + 6f;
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
        bool roofsClosed = FiefdomSettings.Current.HideResidentInteriors;
        float stopBtnW = Math.Min(136f, MathF.Floor(Math.Max(92f, (colW - 12f) * 0.34f)));
        float mapBtnW = Math.Min(132f, MathF.Floor(Math.Max(88f, (colW - stopBtnW - 12f) * 0.50f)));
        float roofBtnW = Math.Min(132f, MathF.Floor(Math.Max(88f, colW - stopBtnW - mapBtnW - 12f)));
        string mapBtnText = mapHidden ? "Map pins: Hidden" : "Map pins: Shown";
        string roofBtnText = roofsClosed ? "Roofs: Closed" : "Roofs: Open";
        parent.Children.Add(new UiNode(keys.Node("ov-map-hide"), UiNodeKind.Button)
        {
            Placement = P(mapBtnW, 26f, rightX, footY),
            Style = mapHidden ? keys.SmallChosen : keys.Small,
            Text = FitText(mapBtnText, mapBtnW - 10f, SmallButtonScale),
            Tooltip = "Hide or show unselected Fiefdom town residents, animals, and town slaves on your world map (syncs with Settings -> Mods -> Fiefdom).",
            Action = keys.Do,
            Argument = "toggle-map-hide",
        });
        parent.Children.Add(new UiNode(keys.Node("ov-roof-hide"), UiNodeKind.Button)
        {
            Placement = P(roofBtnW, 26f, rightX + mapBtnW + 6f, footY),
            Style = roofsClosed ? keys.SmallChosen : keys.Small,
            Text = FitText(roofBtnText, roofBtnW - 10f, SmallButtonScale),
            Tooltip = EngineHooks.SupportsInteriorOpenerFilter
                ? "Keep building roofs closed when unselected Fiefdom townspeople walk indoors (your own squad still opens interiors)."
                : "Keep building roofs closed when unselected Fiefdom townspeople walk indoors (waiting for a MeitouClient build with AddInteriorOpenerFilter).",
            Action = keys.Do,
            Argument = "toggle-interior-hide",
        });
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
}
