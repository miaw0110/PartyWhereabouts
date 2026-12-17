using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Lumina.Excel.Sheets;

namespace PartyWhereabouts;

// One borderless ImGui window per remote member row, so the
// teleport button and area name are real ImGui buttons. The
// background-draw-list + manual mouse polling version never saw
// clicks over the party list.
public static class Overlay
{
    public static void Draw(Plugin plugin)
    {
        var cfg = plugin.Config;
        if (!plugin.PartyAddonVisible || Plugin.GameGui.GameUiHidden) return;
        if (Plugin.Condition[Dalamud.Game.ClientState.Conditions
                .ConditionFlag.WatchingCutscene]
            || Plugin.Condition[Dalamud.Game.ClientState.Conditions
                .ConditionFlag.WatchingCutscene78]
            || Plugin.Condition[Dalamud.Game.ClientState.Conditions
                .ConditionFlag.BoundByDuty]
            || Plugin.Condition[Dalamud.Game.ClientState.Conditions
                .ConditionFlag.BoundByDuty56]
            || Plugin.Condition[Dalamud.Game.ClientState.Conditions
                .ConditionFlag.BoundByDuty95]) return;

        foreach (var ms in plugin.Members)
        {
            if (!ms.HasRow) continue;
            const ulong offlineBits = 32UL | 1024UL;  // Disconnected|OfflineExd
            if (!ms.IsSelf && (ms.InfoState & offlineBits) != 0) continue;
            if (cfg.OnlyRemote && !ms.IsSelf && !ms.IsRemote) continue;
            float s = ms.RowSize.Y / 48f;
            if (s <= 0f) continue;

            // Job icon on the background draw list: no window, so
            // it never captures clicks meant for the party list.
            if (cfg.ShowJobIcon && ms.JobId != 0
                && (!ms.IsSelf || !cfg.OnlyRemote))
            {
                var tex = Plugin.Textures
                    .GetFromGameIcon(new GameIconLookup(62100 + ms.JobId))
                    .GetWrapOrEmpty();
                var p = ms.RowPos + new Vector2(cfg.IconX, cfg.IconY) * s;
                float size = cfg.IconSize * s;
                ImGui.GetBackgroundDrawList().AddImage(
                    tex.Handle, p, p + new Vector2(size, size));
            }

            // Teleport button with its right edge at the MP gauge
            // end, area name to its right. The clickable window
            // covers only the buttons, not the whole row, so
            // clicking the member row still targets them. Reserve
            // the button's space even when hidden, so the area
            // name does not move.
            var label = ms.IsSelf ? L.T("更新", "Refresh") : L.T("テレポ", "Teleport");
            float buttonW = (ImGui.CalcTextSize(label).X + 10f * s) / s;
            float telepoX = ms.RowSize.X / s * cfg.TelepoRightFrac - buttonW;
            float areaX = telepoX + buttonW + 6f;
            bool inDutyContent = ms.IntendedUse is not (0 or 1 or 2
                or 13 or 14 or 21 or 23 or 30 or 38 or 41 or 46
                or 47 or 48 or 54 or 56 or 60 or 61 or 63)
                || Plugin.Condition[Dalamud.Game.ClientState.Conditions
                    .ConditionFlag.BoundByDuty];
            bool showTelepo = (ms.IsSelf && cfg.ShowJobIcon
                    && (!cfg.OnlyRemote
                        || plugin.Members.Exists(m => m.IsRemote)))
                || (cfg.ShowTelepo && ms.IsRemote && !inDutyContent);
            bool showArea = !ms.IsSelf && cfg.ShowArea
                && ms.AreaName.Length > 0;
            if (!showTelepo && !showArea) continue;
            float winX = showTelepo ? telepoX : areaX;
            string areaLabel = cfg.ShowWorld && ms.WorldName.Length > 0
                ? $"{ms.AreaName} @ {ms.WorldName}" : ms.AreaName;
            if (ms.SameTerritoryRemote)
                areaLabel += L.T("（別ワード等）", " (other ward/instance)");
            float winW = (showTelepo ? buttonW * s + 10f * s : 0f)
                + (showArea
                    ? (showTelepo ? 6f * s : 0f)
                        + ImGui.CalcTextSize(areaLabel).X + 20f * s
                    : 0f);
            ImGui.SetNextWindowPos(ms.RowPos + new Vector2(winX * s, 0f));
            ImGui.SetNextWindowSize(new Vector2(winW, ms.RowSize.Y));
            const ImGuiWindowFlags flags =
                ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground
                | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings
                | ImGuiWindowFlags.NoFocusOnAppearing
                | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoScrollbar;
            // Remote members all have EntityId 0, so key the
            // window by content id / name instead.
            string winId = ms.ContentId != 0
                ? $"##pwa{ms.ContentId}" : $"##pwa{ms.Name}@{ms.WorldName}@{ms.RowIndex}";
            if (!ImGui.Begin(winId, flags))
            {
                ImGui.End();
                continue;
            }
            if (showTelepo)
            {
                ImGui.SetCursorPos(new Vector2(0f, cfg.AreaY * s));
                if (ImGui.Button(label))
                {
                    if (ms.IsSelf) plugin.RequestInfoManual();
                    else Actions.FlagAndTeleport(ms, cfg);
                }
            }
            if (showArea)
            {
                ImGui.SetCursorPos(
                    new Vector2((areaX - winX) * s, cfg.AreaY * s));
                ImGui.PushStyleColor(ImGuiCol.Button,
                    new Vector4(0f, 0f, 0f, 0.45f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered,
                    new Vector4(0f, 0f, 0f, 0.65f));
                ImGui.PushStyleColor(ImGuiCol.ButtonActive,
                    new Vector4(0f, 0f, 0f, 0.8f));
                if (ImGui.Button(areaLabel))
                    Actions.OpenMapFlag(ms);
                ImGui.PopStyleColor(3);
            }
            ImGui.End();
        }
    }
}

public static class Actions
{
    private static uint MapIdOf(uint territoryId) =>
        Plugin.Data.GetExcelSheet<TerritoryType>()
            .TryGetRow(territoryId, out var row) ? row.Map.RowId : 0;

    internal static unsafe void OpenMapFlag(Plugin.MemberSnap ms)
    {
        uint mapId = MapIdOf(ms.TerritoryId);
        Plugin.Log.Information("Area click: territory={Territory} map={Map}",
            ms.TerritoryId, mapId);
        if (mapId == 0)
        {
            Plugin.Chat.Print($"[PartyWhereabouts] マップが見つかりません: {ms.AreaName}");
            return;
        }
        // Open the area map without a flag (remote position is
        // unavailable, and the user does not want a flag).
        var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMap.Instance();
        if (agent != null)
            agent->OpenMapByMapId(mapId, ms.TerritoryId);
    }

    internal static unsafe void FlagAndTeleport(
        Plugin.MemberSnap ms, Configuration cfg)
    {
        // Direct entry in the member's territory, first unlocked
        // entry wins. Housing districts have no aetheryte of
        // their own (only estate teleport entries), so they go
        // through the fallback rules like housing interiors:
        // FC estate for an FC mate, shared estate for a friend,
        // otherwise the corresponding city. Personal estates
        // and apartments are never used.
        uint aetheryteId = 0;
        byte subIndex = 0;
        bool housing = ms.TerritoryId is 339 or 340 or 341 or 641 or 979;
        if (!housing)
            foreach (var a in Plugin.Aetherytes)
            {
                if (a.TerritoryId != ms.TerritoryId) continue;
                aetheryteId = a.AetheryteId;
                subIndex = a.SubIndex;
                break;
            }
        // No corresponding aetheryte: try the user's fallback
        // rules in their configured priority order, skipping
        // disabled ones. First hit wins.
        if (aetheryteId == 0)
            foreach (var rule in cfg.TelepoFallbacks!)
            {
                if (!rule.Enabled) continue;
                (aetheryteId, subIndex) = rule.Id switch
                {
                    "fc" => EstateFallback(ms, fc: true),
                    "shared" => EstateFallback(ms, fc: false),
                    "city" => CityFallback(ms),
                    "zone" => ZoneFallback(ms),
                    _ => (0u, (byte)0),
                };
                if (aetheryteId == 0) continue;
                break;
            }
        Plugin.Log.Information(
            "Telepo click: territory={Territory} aetheryte={Aetheryte} sub={Sub}",
            ms.TerritoryId, aetheryteId, subIndex);
        if (aetheryteId == 0)
        {
            Plugin.Chat.Print(
                L.T($"[PartyWhereabouts] {ms.AreaName} に解放済みエーテライトがありません",
                    $"[PartyWhereabouts] No unlocked aetheryte for {ms.AreaName}"));
            return;
        }
        var telepo = FFXIVClientStructs.FFXIV.Client.Game.UI.Telepo.Instance();
        bool ok = telepo != null && telepo->Teleport(aetheryteId, subIndex);
        Plugin.Log.Information("Teleport result: {Result}", ok);
        if (ok)
        {
            string dest = "";
            foreach (var a in Plugin.Aetherytes)
                if (a.AetheryteId == aetheryteId && a.SubIndex == subIndex)
                {
                    dest = a.AetheryteData.ValueNullable?
                        .PlaceName.ValueNullable?.Name.ToString() ?? "";
                    break;
                }
            if (dest.StartsWith("ハウス") || dest.StartsWith("アパルトメント")
                || dest.Contains("Estate") || dest.Contains("Apartment"))
            {
                string district = ms.AreaName.Split('：', ':')[0].Trim();
                if (district.Length > 0 && district != ms.AreaName)
                    dest = L.T($"{district}の{dest}", $"{dest} ({district})");
            }
            Plugin.Chat.Print(dest.Length > 0
                ? L.T($"[PartyWhereabouts] {dest} へテレポします",
                      $"[PartyWhereabouts] Teleporting to {dest}")
                : L.T("[PartyWhereabouts] テレポします",
                      "[PartyWhereabouts] Teleporting"));
        }
        if (!ok)
            Plugin.Chat.Print(L.T(
                "[PartyWhereabouts] テレポを開始できませんでした",
                "[PartyWhereabouts] Could not start teleport"));
    }

    // Housing district or interior: FC estate for an FC mate,
    // shared estate for a friend (whether the friend shares
    // that estate is not knowable; accepted approximation).
    private static unsafe (uint, byte) EstateFallback(
        Plugin.MemberSnap ms, bool fc)
    {
        bool inDistrict = ms.TerritoryId is 339 or 340 or 341 or 641 or 979;
        if (ms.IntendedUse != 14 && !inDistrict) return (0, 0);
        if (fc ? !IsFcMate(ms) : !IsFriend(ms)) return (0, 0);
        uint district = DistrictTerritoryOf(ms);
        if (district == 0) return (0, 0);
        foreach (var a in Plugin.Aetherytes)
        {
            if (a.TerritoryId is not (339 or 340 or 341 or 641 or 979))
                continue;
            if (a.TerritoryId != district) continue;
            if (EstateKind(a) == (fc ? "fc" : "shared"))
                return (a.AetheryteId, a.SubIndex);
        }
        return (0, 0);
    }

    // FC and personal estates share aetheryte ids, so tell them
    // apart by the place name (e.g. "ハウス（フリーカンパニー）").
    private static string EstateKind(
        Dalamud.Game.ClientState.Aetherytes.IAetheryteEntry a)
    {
        if (a.IsApartment) return "apartment";
        if (a.IsSharedHouse) return "shared";
        string place = a.AetheryteData.ValueNullable?
            .PlaceName.ValueNullable?.Name.ToString() ?? "";
        if (place.Contains("フリーカンパニー")
            || place.Contains("Free Company")) return "fc";
        if (place.Contains("個人")) return "personal";
        return "other";
    }

    private static uint DistrictTerritoryOf(Plugin.MemberSnap ms) =>
        ms.TerritoryId is 339 or 340 or 341 or 641 or 979
            ? ms.TerritoryId
            : ms.AreaName.StartsWith("ミスト・ヴィレッジ") ? 339u
            : ms.AreaName.StartsWith("ラベンダーベッド") ? 340u
            : ms.AreaName.StartsWith("ゴブレットビュート") ? 341u
            : ms.AreaName.StartsWith("シロガネ") ? 641u
            : ms.AreaName.StartsWith("エンピレアム") ? 979u
            : ms.AreaName.StartsWith("Mist") ? 339u
            : ms.AreaName.StartsWith("Lavender Beds") ? 340u
            : ms.AreaName.StartsWith("The Goblet") ? 341u
            : ms.AreaName.StartsWith("Shirogane") ? 641u
            : ms.AreaName.StartsWith("Empyreum") ? 979u
            : 0u;

    // Parent city of a housing district. Indoor territories
    // (e.g. 342 Lavender Beds cottage) are not the district id,
    // so match the district name prefix of the area name too.
    private static (uint, byte) CityFallback(Plugin.MemberSnap ms)
    {
        uint cityId = ms.TerritoryId switch
        {
            339 => 8,    // Mist -> Limsa Lominsa
            340 => 2,    // Lavender Beds -> Gridania
            341 => 9,    // Goblet -> Ul'dah
            641 => 111,  // Shirogane -> Kugane
            979 => 70,   // Empyreum -> Ishgard
            _ when ms.AreaName.StartsWith("ミスト・ヴィレッジ") => 8,
            _ when ms.AreaName.StartsWith("ラベンダーベッド") => 2,
            _ when ms.AreaName.StartsWith("ゴブレットビュート") => 9,
            _ when ms.AreaName.StartsWith("シロガネ") => 111,
            _ when ms.AreaName.StartsWith("エンピレアム") => 70,
            _ when ms.AreaName.StartsWith("Mist") => 8,
            _ when ms.AreaName.StartsWith("Lavender Beds") => 2,
            _ when ms.AreaName.StartsWith("The Goblet") => 9,
            _ when ms.AreaName.StartsWith("Shirogane") => 111,
            _ when ms.AreaName.StartsWith("Empyreum") => 70,
            _ => 0,
        };
        if (cityId != 0)
            foreach (var a in Plugin.Aetherytes)
                if (a.AetheryteId == cityId)
                    return (cityId, a.SubIndex);
        return (0, 0);
    }

    // Inn rooms and similar: an unlocked aetheryte whose place
    // name starts with the zone name (e.g. zone "リムサ・ロミンサ").
    private static (uint, byte) ZoneFallback(Plugin.MemberSnap ms)
    {
        if (ms.ZoneName.Length == 0) return (0, 0);
        // Inn zones read e.g. "グリダニア市街" while the aetheryte
        // place is "グリダニア：新市街": strip the city suffix.
        string zone = ms.ZoneName;
        if (zone.EndsWith("市街")) zone = zone.Substring(0, zone.Length - 2);
        if (zone.Length == 0) return (0, 0);
        foreach (var a in Plugin.Aetherytes)
        {
            string place = a.AetheryteData.ValueNullable?
                .PlaceName.ValueNullable?.Name.ToString() ?? "";
            if (place.StartsWith(zone)
                && EstateKind(a) is not ("personal" or "apartment"))
                return (a.AetheryteId, a.SubIndex);
        }
        return (0, 0);
    }

    private static unsafe bool IsFriend(Plugin.MemberSnap ms)
    {
        var proxy = FFXIVClientStructs.FFXIV.Client.UI.Info
            .InfoProxyFriendList.Instance();
        if (proxy == null) return false;
        var span = proxy->CharDataSpan;
        if (span.Length > 512) span = span[..512];
        foreach (var entry in span)
            if (ms.ContentId != 0
                    ? entry.ContentId == ms.ContentId
                    : entry.NameString == ms.Name)
                return true;
        return false;
    }

    private static unsafe bool IsFcMate(Plugin.MemberSnap ms)
    {
        var proxy = FFXIVClientStructs.FFXIV.Client.UI.Info
            .InfoProxyFreeCompanyMember.Instance();
        if (proxy == null) return false;
        var span = proxy->CharDataSpan;
        if (span.Length > 512) span = span[..512];
        foreach (var entry in span)
            if (ms.ContentId != 0
                    ? entry.ContentId == ms.ContentId
                    : entry.NameString == ms.Name)
                return true;
        return false;
    }

}
