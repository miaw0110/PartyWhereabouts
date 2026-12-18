using System;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Lumina.Excel.Sheets;

namespace PartyWhereabouts;

// Settings + diagnostics. The diagnostic table shows whether
// position keeps updating while a member is in another area.
public sealed class MainWindow : Window
{
    private readonly Plugin _plugin;
    private bool _savePending;

    public MainWindow(Plugin plugin)
        : base("Party Whereabouts##pwa")
    {
        _plugin = plugin;
        Size = new Vector2(560, 420);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void OnClose() => _plugin.PreviewMode = false;

    private static bool ShowHide(string label, ref bool value)
    {
        bool changed = false;
        ImGui.Text(label);
        ImGui.SameLine();
        if (ImGui.RadioButton($"{L.T("表示", "Show")}##{label}", value))
        { value = true; changed = true; }
        ImGui.SameLine();
        if (ImGui.RadioButton($"{L.T("非表示", "Hide")}##{label}", !value))
        { value = false; changed = true; }
        return changed;
    }

    private static string JobName(uint jobId)
    {
        if (jobId == 0) return L.T("不明", "Unknown");
        return Plugin.Data.GetExcelSheet<ClassJob>()
            .TryGetRow(jobId, out var row)
            ? row.Name.ToString()
            : jobId.ToString();
    }

    public override void Draw()
    {
        var cfg = _plugin.Config;
        bool changed = false;
        ImGui.Text(L.T("言語", "Language"));
        ImGui.SameLine();
        if (ImGui.RadioButton("日本語##lang", cfg.Language != "en"))
        { cfg.Language = "ja"; L.En = false; changed = true; }
        ImGui.SameLine();
        if (ImGui.RadioButton("English##lang", cfg.Language == "en"))
        { cfg.Language = "en"; L.En = true; changed = true; }
        changed |= ShowHide(L.T("ジョブアイコン", "Job icon"), ref cfg.ShowJobIcon);
        changed |= ShowHide(L.T("エリア名（クリックでマップ）", "Area name (click to open map)"), ref cfg.ShowArea);
        changed |= ShowHide(L.T("エリア名にワールド名を併記", "Show world name with area"), ref cfg.ShowWorld);
        changed |= ShowHide(L.T("テレポボタン", "Teleport button"), ref cfg.ShowTelepo);
        changed |= ShowHide(L.T("別エリアのメンバーだけ", "Only members in another area"), ref cfg.OnlyRemote);
        bool preview = _plugin.PreviewMode;
        if (ImGui.Checkbox(L.T("プレビュー表示（全行にダミー表示）",
                "Preview (dummy display on every row)"), ref preview))
            _plugin.PreviewMode = preview;
        ImGui.TextWrapped(L.T(
            "注意: 名前省略表示で省略形が同じ場合や、同名の別エリアメンバーが複数いる場合、" +
            "オーバーレイが入れ替わることがあります。",
            "Note: if abbreviated names collide, or several members in " +
            "another area share a name, overlays may be swapped."));
        ImGui.TextWrapped(L.T(
            "別エリアのメンバーのジョブアイコンは自動では更新されません。" +
            "自分の行の「更新」ボタンを押すと最新のジョブに更新されます。" +
            "オフラインのメンバーは表示されません（再接続直後は更新ボタンで戻ります）。",
            "Job icons for members in another area do not update " +
            "automatically. Press the Refresh button on your own row " +
            "to update them. Offline members are not shown (after " +
            "they reconnect, press Refresh to bring them back)."));

        if (ImGui.CollapsingHeader(L.T("対応エーテライトがない場合のテレポ先", "Teleport destination when no aetheryte matches")))
        {
            ImGui.Text(L.T("上から順に試します。チェックを外すと飛びません。", "Tried top to bottom. Unchecked destinations are skipped."));
            int swapWith = -1, swapFrom = -1;
            for (int i = 0; i < cfg.TelepoFallbacks!.Count; i++)
            {
                var rule = cfg.TelepoFallbacks![i];
                string label = rule.Id switch
                {
                    "fc" => L.T("FCハウス（室内・FCメンバー時）", "FC estate (housing, FC member)"),
                    "shared" => L.T("シェアハウス（室内・フレンド時）", "Shared estate (housing, friend)"),
                    "city" => L.T("対応する都市（居住区・室内）", "Corresponding city (housing)"),
                    "zone" => L.T("ゾーン名が一致するエーテライト（宿屋など）", "Aetheryte matching the zone name (inn, etc.)"),
                    _ => rule.Id,
                };
                ImGui.PushID(rule.Id);
                if (ImGui.Checkbox(label, ref rule.Enabled))
                    changed = true;
                ImGui.SameLine();
                if (ImGui.SmallButton(L.T("上へ", "Up")) && i > 0)
                { swapFrom = i; swapWith = i - 1; }
                ImGui.SameLine();
                if (ImGui.SmallButton(L.T("下へ", "Down"))
                    && i < cfg.TelepoFallbacks!.Count - 1)
                { swapFrom = i; swapWith = i + 1; }
                ImGui.PopID();
            }
            if (swapFrom >= 0)
            {
                (cfg.TelepoFallbacks![swapFrom], cfg.TelepoFallbacks![swapWith])
                    = (cfg.TelepoFallbacks![swapWith], cfg.TelepoFallbacks![swapFrom]);
                changed = true;
            }
        }

        if (ImGui.CollapsingHeader(L.T("位置調整", "Layout")))
        {
            changed |= ImGui.SliderFloat(L.T("アイコン X", "Icon X"), ref cfg.IconX, -20f, 80f);
            changed |= ImGui.SliderFloat(L.T("アイコン Y", "Icon Y"), ref cfg.IconY, -20f, 48f);
            changed |= ImGui.SliderFloat(L.T("アイコン サイズ", "Icon size"), ref cfg.IconSize, 16f, 64f);
            changed |= ImGui.SliderFloat(L.T("テレポボタン右端（行幅比）", "Teleport button right edge (row width ratio)"),
                ref cfg.TelepoRightFrac, 0.3f, 1.1f);
            changed |= ImGui.SliderFloat(L.T("エリア名 Y", "Area name Y"), ref cfg.AreaY, -10f, 48f);
            if (ImGui.Button(L.T("レイアウトを初期化", "Reset layout")))
            {
                cfg.IconX = 2f; cfg.IconY = 6f; cfg.IconSize = 36f;
                cfg.TelepoRightFrac = 0.80f; cfg.AreaY = 26f;
                changed = true;
            }
        }
        if (changed) _savePending = true;
        if (_savePending && !ImGui.IsAnyItemActive())
        { cfg.Save(); _savePending = false; }

        ImGui.Separator();
        ImGui.Text(L.T("診断: 値が最後に変化してからの秒数", "Diagnostics: seconds since the value last changed"));
        long now = Environment.TickCount64;
        if (ImGui.BeginTable("diag", 5,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg
                | ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn(L.T("名前", "Name"));
            ImGui.TableSetupColumn(L.T("ジョブ", "Job"));
            ImGui.TableSetupColumn(L.T("エリア", "Area"));
            ImGui.TableSetupColumn(L.T("座標", "Position"));
            ImGui.TableSetupColumn(L.T("座標変化", "Pos. changed"));
            ImGui.TableHeadersRow();
            foreach (var ms in _plugin.Members)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.Text(ms.Name);
                ImGui.TableNextColumn();
                ImGui.Text(JobName(ms.JobId));
                ImGui.TableNextColumn();
                ImGui.Text($"{ms.AreaName}{(ms.IsRemote ? L.T(" (別)", " (remote)") : "")}");
                ImGui.TableNextColumn();
                ImGui.Text(ms.PosValid
                    ? $"({ms.Pos.X:F1}, {ms.Pos.Y:F1}, {ms.Pos.Z:F1})"
                    : L.T("不明", "Unknown"));
                ImGui.TableNextColumn();
                ImGui.Text(ms.PosValid
                    ? $"{(now - ms.Track.PosChangedAt) / 1000}s" + L.T("前", " ago")
                    : L.T("不明", "Unknown"));
            }
            ImGui.EndTable();
        }
        if (_plugin.Members.Count == 0)
            ImGui.Text(L.T("パーティメンバーなし", "No party members"));

        if (ImGui.CollapsingHeader(L.T("開発", "Development")))
        {
            ImGui.TextWrapped(L.T(
                "名前やワールド名などが含まれます。公開の場へ貼る場合はご注意ください。",
                "Includes names and world names. Take care when posting it publicly."));
            if (ImGui.Button(L.T("診断テキストをコピー", "Copy diagnostic text")))
                ImGui.SetClipboardText(DiagnosticText());
        }
    }

    private string DiagnosticText()
    {
        long now = Environment.TickCount64;
        var sb = new StringBuilder();
        var cfg = _plugin.Config;
        sb.AppendLine("PartyWhereabouts diagnostic");
        sb.AppendLine(
            $"version={typeof(Plugin).Assembly.GetName().Version} " +
            $"partyAddonVisible={_plugin.PartyAddonVisible} " +
            $"members={_plugin.Members.Count}");
        sb.AppendLine(
            $"config icon={cfg.ShowJobIcon} area={cfg.ShowArea} " +
            $"world={cfg.ShowWorld} telepo={cfg.ShowTelepo} " +
            $"onlyRemote={cfg.OnlyRemote} " +
            $"layout=({cfg.IconX},{cfg.IconY},{cfg.IconSize}," +
            $"{cfg.TelepoRightFrac},{cfg.AreaY})");
        sb.AppendLine("fallbacks=" + string.Join(",",
            cfg.TelepoFallbacks!.ConvertAll(
                r => $"{r.Id}:{(r.Enabled ? "on" : "off")}")));
        foreach (var ms in _plugin.Members)
            sb.AppendLine(
                $"{ms.Name} job={ms.JobId}({JobName(ms.JobId)}) infoJob={ms.InfoJob} " +
                $"infoLoc={ms.InfoLocation} state={ms.InfoState:X} use={ms.IntendedUse} " +
                $"zone={ms.ZoneName} region={ms.RegionName} area={ms.AreaName}" +
                $"({ms.TerritoryId}) remote={ms.IsRemote} world={ms.WorldName} " +
                (ms.PosValid
                    ? $"pos=({ms.Pos.X:F1},{ms.Pos.Y:F1},{ms.Pos.Z:F1}) " +
                      $"posChanged={(now - ms.Track.PosChangedAt) / 1000}s ago "
                    : "pos=unknown ") +
                $"row={ms.HasRow} " +
                $"rowPos=({ms.RowPos.X:F0},{ms.RowPos.Y:F0}) " +
                $"rowSize=({ms.RowSize.X:F0}x{ms.RowSize.Y:F0}) " +
                $"entity={ms.EntityId:X8}");
        sb.AppendLine("-- party list rows --");
        sb.Append(_plugin.RowsDiag);
        sb.AppendLine("-- unlocked aetherytes --");
        foreach (var a in Plugin.Aetherytes)
            sb.AppendLine(
                $"id={a.AetheryteId} sub={a.SubIndex} territory={a.TerritoryId} " +
                $"name={a.AetheryteData.ValueNullable?.PlaceName.ValueNullable?.Name} " +
                $"shared={a.IsSharedHouse} apartment={a.IsApartment}");
        sb.AppendLine("-- aetheryte sheet rows for member territories --");
        var territories = new System.Collections.Generic.HashSet<uint>();
        foreach (var ms in _plugin.Members) territories.Add(ms.TerritoryId);
        foreach (var row in Plugin.Data.GetExcelSheet<Aetheryte>())
            if (territories.Contains(row.Territory.RowId))
                sb.AppendLine(
                    $"sheet id={row.RowId} territory={row.Territory.RowId} " +
                    $"isAetheryte={row.IsAetheryte} " +
                    $"name={row.PlaceName.ValueNullable?.Name}");
        return sb.ToString();
    }
}
