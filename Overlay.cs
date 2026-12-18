using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.UI;
using Lumina.Excel.Sheets;

namespace PartyWhereabouts;

// One borderless ImGui window per remote member row, so the
// teleport button and area name are real ImGui buttons. The
// background-draw-list + manual mouse polling version never saw
// clicks over the party list.
public static class Overlay
{
    private static readonly List<(Vector2, Vector2)> EmptyRects = new();
    private static List<(Vector2, Vector2)> _occluderCache = new();
    private static long _occluderCacheAt;

    public static void Draw(Plugin plugin)
    {
        var cfg = plugin.Config;
        if (Plugin.GameGui.GameUiHidden) return;
        if (!Plugin.ClientState.IsLoggedIn
            || Plugin.Condition[Dalamud.Game.ClientState.Conditions
                .ConditionFlag.BetweenAreas]) return;
        if (!plugin.PreviewMode && !plugin.PartyAddonVisible) return;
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

        bool anyDrawable = plugin.Members.Exists(m => m.HasRow
            && (m.IsSelf || m.IsRemote));
        var occluders = plugin.PreviewMode || !anyDrawable
            ? EmptyRects : Occluders(plugin.PartyDepthLayer);
        var rows = plugin.Members;
        if (plugin.PreviewMode && !rows.Exists(m => m.HasRow))
        {
            // Solo: no party list rows, so preview on dummy rows.
            rows = new List<Plugin.MemberSnap>();
            uint[] jobs = { 19, 24, 20, 25 };
            for (int i = 0; i < jobs.Length; i++)
                rows.Add(new Plugin.MemberSnap
                {
                    Name = $"Preview {i + 1}",
                    JobId = jobs[i],
                    IsRemote = true,
                    HasRow = true,
                    RowIndex = i,
                    RowPos = new Vector2(80, 160 + i * 52),
                    RowSize = new Vector2(320, 48),
                });
        }
        foreach (var ms in rows)
        {
            if (!ms.HasRow) continue;
            const ulong offlineBits = 32UL | 1024UL;  // Disconnected|OfflineExd
            if (!plugin.PreviewMode && !ms.IsSelf && (ms.InfoState & offlineBits) != 0) continue;
            if (!plugin.PreviewMode && cfg.OnlyRemote && !ms.IsSelf && !ms.IsRemote) continue;
            float s = ms.RowSize.Y / 48f;
            if (s <= 0f) continue;
            // A game window above the party list (inventory etc.)
            // must cover the overlay: ImGui always draws on top
            // of the game UI, so hide rows it overlaps instead.
            // Test the whole overlay footprint (icon + buttons,
            // which can extend past the row), not just the row.
            if (!plugin.PreviewMode && occluders.Count > 0)
            {
                float left = ms.RowPos.X + Math.Min(0f, cfg.IconX * s);
                float right = ms.RowPos.X
                    + ms.RowSize.X * Math.Max(1f, cfg.TelepoRightFrac)
                    + ImGui.CalcTextSize(ms.AreaName).X + 40f * s;
                var pos = new Vector2(left, ms.RowPos.Y);
                var size = new Vector2(right - left, ms.RowSize.Y);
                if (occluders.Exists(r => Overlaps(r, pos, size)))
                    continue;
            }

            // Job icon on the background draw list: no window, so
            // it never captures clicks meant for the party list.
            if (cfg.ShowJobIcon && (ms.JobId != 0 || plugin.PreviewMode)
                && (plugin.PreviewMode || !ms.IsSelf || !cfg.OnlyRemote))
            {
                var tex = Plugin.Textures
                    .GetFromGameIcon(new GameIconLookup(62100 + (ms.JobId != 0 ? ms.JobId : 19)))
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
            var label = ms.IsSelf && !plugin.PreviewMode ? L.T("更新", "Refresh") : L.T("テレポ", "Teleport");
            float buttonW = (ImGui.CalcTextSize(label).X + 10f * s) / s;
            float telepoX = ms.RowSize.X / s * cfg.TelepoRightFrac - buttonW;
            float areaX = telepoX + buttonW + 6f;
            bool inDutyContent = ms.IntendedUse is not (0 or 1 or 2
                or 13 or 14 or 21 or 23 or 30 or 38 or 41 or 46
                or 47 or 48 or 54 or 56 or 60 or 61 or 63)
                || Plugin.Condition[Dalamud.Game.ClientState.Conditions
                    .ConditionFlag.BoundByDuty];
            bool showTelepo = plugin.PreviewMode && cfg.ShowTelepo
                || (!plugin.PreviewMode && ms.IsSelf
                    && (!cfg.OnlyRemote
                        || plugin.Members.Exists(m => m.IsRemote)))
                || (cfg.ShowTelepo && ms.IsRemote && !inDutyContent);
            bool showArea = cfg.ShowArea
                && (plugin.PreviewMode
                    || (!ms.IsSelf && ms.AreaName.Length > 0));
            if (!showTelepo && !showArea) continue;
            float winX = showTelepo ? telepoX : areaX;
            string areaName = ms.AreaName.Length > 0
                ? ms.AreaName : L.T("プレビューエリア", "Preview Area");
            string areaLabel = cfg.ShowWorld && ms.WorldName.Length > 0
                ? $"{areaName} @ {ms.WorldName}" : areaName;
            if (ms.SameTerritoryRemote)
                areaLabel += L.T("（別ワード等）", " (other ward/instance)");
            float winW = (showTelepo ? buttonW * s + 10f * s : 0f)
                + (showArea
                    ? (showTelepo ? 6f * s : 0f)
                        + ImGui.CalcTextSize(areaLabel).X + 20f * s
                    : 0f);
            float bandY = Math.Clamp(cfg.AreaY, 0f, 40f) * s;
            ImGui.SetNextWindowPos(ms.RowPos + new Vector2(winX * s, bandY));
            ImGui.SetNextWindowSize(new Vector2(winW,
                Math.Max(1f, ms.RowSize.Y - bandY)));
            var flags =
                ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground
                | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings
                | ImGuiWindowFlags.NoFocusOnAppearing
                | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoScrollbar;
            if (plugin.PreviewMode) flags |= ImGuiWindowFlags.NoInputs;
            // Remote members all have EntityId 0, so key the
            // window by content id / name instead.
            string winId = ms.ContentId != 0
                ? $"##pwa{ms.ContentId}" : $"##pwa{ms.Name}@{ms.WorldName}@{ms.RowIndex}";
            if (!ImGui.Begin(winId, flags))
            {
                ImGui.End();
                continue;
            }
            // Defer click actions until after End so an
            // exception in teleport/map handling cannot leave
            // the ImGui window/style stack unbalanced.
            int clicked = 0;
            try
            {
                if (showTelepo)
                {
                    ImGui.SetCursorPos(Vector2.Zero);
                    if (ImGui.Button(label) && !plugin.PreviewMode)
                        clicked = 1;
                }
                if (showArea)
                {
                    ImGui.SetCursorPos(
                        new Vector2((areaX - winX) * s, 0f));
                    ImGui.PushStyleColor(ImGuiCol.Button,
                        new Vector4(0f, 0f, 0f, 0.45f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered,
                        new Vector4(0f, 0f, 0f, 0.65f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonActive,
                        new Vector4(0f, 0f, 0f, 0.8f));
                    try
                    {
                        if (ImGui.Button(areaLabel) && !plugin.PreviewMode)
                            clicked = 2;
                    }
                    finally { ImGui.PopStyleColor(3); }
                }
            }
            finally { ImGui.End(); }
            if (clicked == 1)
            {
                if (ms.IsSelf) plugin.RequestInfoManual();
                else Actions.FlagAndTeleport(ms, cfg);
            }
            else if (clicked == 2)
                Actions.OpenMapFlag(ms);
        }
    }

    private static bool Overlaps(
        (Vector2 Pos, Vector2 Size) r, Vector2 pos, Vector2 size)
        => pos.X < r.Pos.X + r.Size.X && pos.X + size.X > r.Pos.X
        && pos.Y < r.Pos.Y + r.Size.Y && pos.Y + size.Y > r.Pos.Y;

    // Visible game windows in a deeper layer than the party
    // list, as screen rectangles.
    private static unsafe List<(Vector2, Vector2)> Occluders(uint partyDepth)
    {
        // Scanning every loaded addon each frame is wasteful;
        // 100ms is plenty for window open/close.
        long now = Environment.TickCount64;
        if (now - _occluderCacheAt < 100) return _occluderCache;
        _occluderCacheAt = now;
        var rects = new List<(Vector2, Vector2)>();
        try
        {
            var manager = RaptureAtkUnitManager.Instance();
            if (manager == null) return rects;
            var entries = manager->AllLoadedUnitsList.Entries;
            if (entries.Length > 1024) return _occluderCache;
            foreach (var entry in entries)
            {
                var unit = entry.Value;
                if (!Plugin.SanePtr(unit) || !unit->IsVisible) continue;
                var root = unit->RootNode;
                if (unit->DepthLayer < partyDepth) continue;
                // HUD elements (names starting with '_') sit in
                // deep layers too and would hide the overlay
                // permanently; only real windows occlude.
                string name = unit->NameString;
                if (name.StartsWith('_')) continue;
                // Always-present non-windows: the cursor addon
                // sits at (0,0) and would permanently hide a
                // party list placed in the top-left corner.
                // Full-screen transparent overlays from other
                // plugins cover everything on paper but draw
                // nothing there; exclude them by name so a real
                // full-screen window still occludes.
                if (name is "CursorAddon"
                    || name.StartsWith("KTK_Overlay")) continue;
                if (!Plugin.SanePtr(root)) continue;
                float scale = unit->Scale;
                if (!float.IsFinite(scale) || scale <= 0f || scale > 10f)
                    continue;
                float w = root->Width * scale;
                float h = root->Height * scale;
                if (w <= 0f || h <= 0f) continue;
                rects.Add((new Vector2(unit->X, unit->Y),
                    new Vector2(w, h)));
            }
        }
        catch
        {
            // Occlusion is cosmetic; never break the overlay.
            return _occluderCache;
        }
        _occluderCache = rects;
        return rects;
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
                && EstateKind(a) is not ("personal" or "apartment"
                    or "fc" or "shared"))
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
