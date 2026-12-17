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

    private static bool ShowHide(string label, ref bool value)
    {
        bool changed = false;
        ImGui.Text(label);
        ImGui.SameLine();
        if (ImGui.RadioButton($"表示##{label}", value))
        { value = true; changed = true; }
        ImGui.SameLine();
        if (ImGui.RadioButton($"非表示##{label}", !value))
        { value = false; changed = true; }
        return changed;
    }

    private static string JobName(uint jobId)
    {
        if (jobId == 0) return "不明";
        return Plugin.Data.GetExcelSheet<ClassJob>()
            .TryGetRow(jobId, out var row)
            ? row.Name.ToString()
            : jobId.ToString();
    }

    public override void Draw()
    {
        var cfg = _plugin.Config;
        bool changed = false;
        changed |= ShowHide("ジョブアイコン", ref cfg.ShowJobIcon);
        changed |= ShowHide("エリア名（クリックでマップ）", ref cfg.ShowArea);
        changed |= ShowHide("エリア名にワールド名を併記", ref cfg.ShowWorld);
        changed |= ShowHide("テレポボタン", ref cfg.ShowTelepo);
        changed |= ShowHide("別エリアのメンバーだけ", ref cfg.OnlyRemote);
        ImGui.TextWrapped(
            "注意: 名前省略表示で省略形が同じ場合や、同名の別エリアメンバーが複数いる場合、" +
            "オーバーレイが入れ替わることがあります。");
        ImGui.TextWrapped(
            "別エリアのメンバーのジョブアイコンは自動では更新されません。" +
            "自分の行の「更新」ボタンを押すと最新のジョブに更新されます。" +
            "オフラインのメンバーは表示されません（再接続直後は更新ボタンで戻ります）。" +
            "居住区へのテレポは常にFCハウス→シェアハウスの順で、下の優先順位設定の対象外です。" +
            "日本語クライアント前提の判定を含みます。");

        if (ImGui.CollapsingHeader("対応エーテライトがない場合のテレポ先"))
        {
            ImGui.Text("上から順に試します。チェックを外すと飛びません。");
            int swapWith = -1, swapFrom = -1;
            for (int i = 0; i < cfg.TelepoFallbacks!.Count; i++)
            {
                var rule = cfg.TelepoFallbacks![i];
                string label = rule.Id switch
                {
                    "fc" => "FCハウス（室内・FCメンバー時）",
                    "shared" => "シェアハウス（室内・フレンド時）",
                    "city" => "対応する都市（居住区・室内）",
                    "zone" => "ゾーン名が一致するエーテライト（宿屋など）",
                    _ => rule.Id,
                };
                ImGui.PushID(rule.Id);
                if (ImGui.Checkbox(label, ref rule.Enabled))
                    changed = true;
                ImGui.SameLine();
                if (ImGui.SmallButton("上へ") && i > 0)
                { swapFrom = i; swapWith = i - 1; }
                ImGui.SameLine();
                if (ImGui.SmallButton("下へ")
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

        if (ImGui.CollapsingHeader("位置調整"))
        {
            changed |= ImGui.SliderFloat("アイコン X", ref cfg.IconX, -20f, 80f);
            changed |= ImGui.SliderFloat("アイコン Y", ref cfg.IconY, -20f, 48f);
            changed |= ImGui.SliderFloat("アイコン サイズ", ref cfg.IconSize, 16f, 64f);
            changed |= ImGui.SliderFloat("テレポボタン右端（行幅比）",
                ref cfg.TelepoRightFrac, 0.3f, 1.1f);
            changed |= ImGui.SliderFloat("エリア名 Y", ref cfg.AreaY, -10f, 48f);
            if (ImGui.Button("レイアウトを初期化"))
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
        ImGui.Text("診断: 値が最後に変化してからの秒数");
        long now = Environment.TickCount64;
        if (ImGui.BeginTable("diag", 5,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg
                | ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn("名前");
            ImGui.TableSetupColumn("ジョブ");
            ImGui.TableSetupColumn("エリア");
            ImGui.TableSetupColumn("座標");
            ImGui.TableSetupColumn("座標変化");
            ImGui.TableHeadersRow();
            foreach (var ms in _plugin.Members)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.Text(ms.Name);
                ImGui.TableNextColumn();
                ImGui.Text(JobName(ms.JobId));
                ImGui.TableNextColumn();
                ImGui.Text($"{ms.AreaName}{(ms.IsRemote ? " (別)" : "")}");
                ImGui.TableNextColumn();
                ImGui.Text(ms.PosValid
                    ? $"({ms.Pos.X:F1}, {ms.Pos.Y:F1}, {ms.Pos.Z:F1})"
                    : "不明");
                ImGui.TableNextColumn();
                ImGui.Text(ms.PosValid
                    ? $"{(now - ms.Track.PosChangedAt) / 1000}s前"
                    : "不明");
            }
            ImGui.EndTable();
        }
        if (_plugin.Members.Count == 0)
            ImGui.Text("パーティメンバーなし");

        if (ImGui.CollapsingHeader("開発"))
        {
            if (ImGui.Button("診断テキストをコピー"))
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
                    : "pos=不明 ") +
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
