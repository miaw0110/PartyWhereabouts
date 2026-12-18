using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace PartyWhereabouts;

// Overlay for party members in another area: the game party list
// hides their job icon and HP bar, so draw the job icon, current
// area name and a teleport button over the row instead. The
// diagnostic window records when each value last changed, which
// settles whether position/HP keep updating across areas.
public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/pwa";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPartyList PartyList { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static ITextureProvider Textures { get; private set; } = null!;
    [PluginService] internal static IDataManager Data { get; private set; } = null!;
    [PluginService] internal static IAetheryteList Aetherytes { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;

    internal Configuration Config { get; }
    internal List<MemberSnap> Members { get; private set; } = new();
    internal bool PartyAddonVisible { get; private set; }
    internal uint PartyDepthLayer { get; private set; }
    internal bool PreviewMode { get; set; }
    internal string RowsDiag { get; private set; } = "";

    private readonly WindowSystem _windows = new("PartyWhereabouts");
    private readonly MainWindow _window;
    // Last-change tracking for the diagnostic view, keyed by entity.
    private readonly Dictionary<ulong, Tracked> _tracked = new();
    private readonly Dictionary<ulong, long> _absentSince = new();

    internal sealed class Tracked
    {
        public Vector3 Pos; public long PosChangedAt;
        public uint Hp; public long HpChangedAt;
        public uint Territory; public long TerritoryChangedAt;
        public uint Job; public long JobChangedAt;
    }

    internal sealed class MemberSnap
    {
        public string Name = "";
        public uint EntityId;
        public ulong ContentId;
        public uint InfoJob;        // from InfoProxyPartyMember
        public uint InfoLocation;
        public ulong InfoState;
        public bool PosValid;
        public uint IntendedUse;
        public string ZoneName = "";
        public string RegionName = "";
        public uint JobId;
        public byte Level;
        public uint TerritoryId;
        public string AreaName = "";
        public string WorldName = "";
        public uint Hp, MaxHp;
        public ushort Mp, MaxMp;
        public Vector3 Pos;
        public bool IsSelf;
        public bool IsRemote;
        public bool SameTerritoryRemote;
        public int RowIndex = -1;
        public Vector2 RowPos, RowSize;
        public bool HasRow;
        public Tracked Track = new();
    }

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        int fallbackCount = Config.TelepoFallbacks?.Count ?? -1;
        Config.EnsureTelepoFallbacks();
        bool configChanged = Config.TelepoFallbacks!.Count != fallbackCount;
        Config.Language ??= ClientState.ClientLanguage
            == Dalamud.Game.ClientLanguage.Japanese ? "ja" : "en";
        L.En = Config.Language == "en";
        Config.JobCache ??= new();
        float iconX = Clamp(Config.IconX, -20f, 80f, 2f);
        float iconY = Clamp(Config.IconY, -20f, 48f, 6f);
        float iconSize = Clamp(Config.IconSize, 16f, 64f, 36f);
        float areaY = Clamp(Config.AreaY, -10f, 48f, 26f);
        float telepoFrac = Clamp(Config.TelepoRightFrac, 0.3f, 1.1f, 0.80f);
        configChanged |= iconX != Config.IconX || iconY != Config.IconY
            || iconSize != Config.IconSize || areaY != Config.AreaY
            || telepoFrac != Config.TelepoRightFrac;
        Config.IconX = iconX; Config.IconY = iconY;
        Config.IconSize = iconSize; Config.AreaY = areaY;
        Config.TelepoRightFrac = telepoFrac;
        var badJobs = new List<string>();
        foreach (var kv in Config.JobCache)
            if (kv.Value > 100) badJobs.Add(kv.Key);
        foreach (var k in badJobs) Config.JobCache.Remove(k);
        configChanged |= badJobs.Count > 0;
        while (Config.JobCache.Count > 200)
            foreach (var k in Config.JobCache.Keys)
            { Config.JobCache.Remove(k); configChanged = true; break; }
        if (configChanged) Config.Save();
        if (Config.Version < 2)
        {
            Config.TelepoRightFrac = 0.80f;
            Config.Version = 2;
            Config.Save();
        }
        _window = new MainWindow(this);
        _windows.AddWindow(_window);
        CommandManager.AddHandler(CommandName, new CommandInfo((_, _) => _window.Toggle())
        {
            HelpMessage = "Open Party Whereabouts settings / diagnostics.",
        });
        PluginInterface.UiBuilder.Draw += OnDraw;
        PluginInterface.UiBuilder.OpenMainUi += _window.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += _window.Toggle;
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= OnDraw;
        PluginInterface.UiBuilder.OpenMainUi -= _window.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= _window.Toggle;
        _windows.RemoveAllWindows();
        CommandManager.RemoveHandler(CommandName);
    }

    private static float Clamp(float v, float lo, float hi, float fallback)
        => float.IsFinite(v) ? Math.Clamp(v, lo, hi) : fallback;

    private bool _partyInfoRequested;
    private bool _listsRequested;
    private long _lastPartyInfoRequestAt;
    private long _lastListsRequestAt;
    private string _partyKey = "";

    // Ask the game for party/FC/friend list data so job fallback
    // and FC/friend checks work without opening those windows.
    // Requested once after login and once per party
    // composition change; never periodically and never on area
    // change. Job refresh between those is manual (update
    // button). Each request is a server round trip, so keep
    // them split and throttled.
    private unsafe void RequestInfoData()
    {
        if (!_partyInfoRequested)
        {
            long now = Environment.TickCount64;
            if (now - _lastPartyInfoRequestAt >= 5000)
            {
                _lastPartyInfoRequestAt = now;
                var info = FFXIVClientStructs.FFXIV.Client.UI.Info
                    .InfoProxyPartyMember.Instance();
                if (info != null)
                { info->RequestData(); _partyInfoRequested = true; }
            }
        }
        if (!_listsRequested
            && Environment.TickCount64 - _lastListsRequestAt >= 5000)
        {
            _lastListsRequestAt = Environment.TickCount64;
            var fc = FFXIVClientStructs.FFXIV.Client.UI.Info
                .InfoProxyFreeCompanyMember.Instance();
            var friend = FFXIVClientStructs.FFXIV.Client.UI.Info
                .InfoProxyFriendList.Instance();
            if (fc != null && friend != null)
            {
                fc->RequestData();
                friend->RequestData();
                _listsRequested = true;
            }
        }
    }

    // Manual refresh from the update button on the player's
    // own party-list row: party-member info (jobs) only.
    internal void RequestInfoManual()
    {
        if (Environment.TickCount64 - _lastPartyInfoRequestAt < 1000)
        {
            Chat.Print(L.T("[PartyWhereabouts] 少し待ってから押してください",
                "[PartyWhereabouts] Please wait a moment"));
            return;
        }
        _lastPartyInfoRequestAt = 0;
        _partyInfoRequested = false;
        RequestInfoData();
    }

    private readonly HashSet<string> _loggedErrors = new();
    private void LogOnce(string where, Exception ex)
    {
        if (_loggedErrors.Add(where))
            Log.Error(ex, "PartyWhereabouts {Where} failed", where);
    }

    private void OnDraw()
    {
        if (!ClientState.IsLoggedIn)
        {
            _partyInfoRequested = false;
            _listsRequested = false;
            _partyKey = "";
            PreviewMode = false;
        }
        if (!ClientState.IsLoggedIn
            || Condition[ConditionFlag.BetweenAreas])
        {
            // Clear stale rows, but do not reset the request
            // flags: area changes must not trigger auto requests.
            Members = new List<MemberSnap>();
            PartyAddonVisible = false;
        }
        // Same guard as PartyBuffDisplay: never touch addon nodes
        // during login / area transitions (stale node pointers).
        try
        {
            Members = ClientState.IsLoggedIn
                && !Condition[ConditionFlag.BetweenAreas]
                ? BuildMembers()
                : new List<MemberSnap>();
        }
        catch (Exception ex)
        {
            // Never keep stale rows clickable after a failure.
            Members = new List<MemberSnap>();
            PartyAddonVisible = false;
            LogOnce("BuildMembers", ex);
        }
        try { Overlay.Draw(this); }
        catch (Exception ex) { LogOnce("Overlay", ex); }
        try { _windows.Draw(); }
        catch (Exception ex) { LogOnce("Windows", ex); }
    }

    private static string AreaNameOf(Lumina.Excel.Sheets.TerritoryType? t)
    {
        if (t == null) return "";
        string name = t.Value.PlaceName.ValueNullable?.Name.ToString() ?? "";
        if (name.Length == 0)
            name = t.Value.PlaceNameZone.ValueNullable?.Name.ToString() ?? "";
        if (name.Length == 0)
            name = t.Value.PlaceNameRegion.ValueNullable?.Name.ToString() ?? "";
        return name;
    }

    private List<MemberSnap> BuildMembers()
    {
        var list = new List<MemberSnap>();
        uint selfId = ObjectTable.LocalPlayer?.EntityId ?? 0;
        uint ownTerritory = ClientState.TerritoryType;
        long now = Environment.TickCount64;

        foreach (var m in PartyList)
        {
            if (m == null) continue;
            var ms = new MemberSnap
            {
                Name = m.Name.ToString(),
                EntityId = m.EntityId,
                ContentId = m.ContentId,
                JobId = m.ClassJob.RowId,
                Level = m.Level,
                TerritoryId = m.Territory.RowId,
                AreaName = AreaNameOf(m.Territory.ValueNullable),
                IntendedUse = m.Territory.ValueNullable?.TerritoryIntendedUse.RowId ?? 0,
                ZoneName = m.Territory.ValueNullable?.PlaceNameZone.ValueNullable?.Name.ToString() ?? "",
                RegionName = m.Territory.ValueNullable?.PlaceNameRegion.ValueNullable?.Name.ToString() ?? "",
                WorldName = m.World.ValueNullable?.Name.ToString() ?? "",
                Hp = m.CurrentHP, MaxHp = m.MaxHP,
                Mp = m.CurrentMP, MaxMp = m.MaxMP,
                Pos = m.Position,
                IsSelf = selfId != 0 && m.EntityId == selfId,
            };
            // Remote members report position (-1000,-1000,-1000),
            // job 0, HP 0 in PartyList.
            ms.PosValid = ms.Pos.X > -999f && ms.Pos.Z > -999f;
            // Same territory but no live data (job/HP/position all
            // absent) means a different ward/instance/world: no
            // field carries ward or instance per member, so this
            // absence is the only signal. Needs field verification.
            bool absent = !ms.IsSelf && ms.TerritoryId != 0
                && ms.TerritoryId == ownTerritory
                && ms.JobId == 0 && ms.Hp == 0 && !ms.PosValid;
            if (absent)
            {
                if (!_absentSince.TryGetValue(ms.ContentId, out var since))
                { since = now; _absentSince[ms.ContentId] = now; }
                absent = now - since >= 2000;
            }
            else _absentSince.Remove(ms.ContentId);
            ms.SameTerritoryRemote = absent;
            ms.IsRemote = !ms.IsSelf && ms.TerritoryId != 0
                && (ms.TerritoryId != ownTerritory || absent);

            ulong trackKey = ms.ContentId != 0 ? ms.ContentId : ms.EntityId;
            if (!_tracked.TryGetValue(trackKey, out var tr))
            {
                tr = new Tracked
                {
                    Pos = ms.Pos, PosChangedAt = now,
                    Hp = ms.Hp, HpChangedAt = now,
                    Territory = ms.TerritoryId, TerritoryChangedAt = now,
                    Job = ms.JobId, JobChangedAt = now,
                };
                _tracked[trackKey] = tr;
            }
            else
            {
                if (Vector3.DistanceSquared(tr.Pos, ms.Pos) > 0.01f)
                { tr.Pos = ms.Pos; tr.PosChangedAt = now; }
                if (tr.Hp != ms.Hp) { tr.Hp = ms.Hp; tr.HpChangedAt = now; }
                if (tr.Territory != ms.TerritoryId)
                { tr.Territory = ms.TerritoryId; tr.TerritoryChangedAt = now; }
                if (tr.Job != ms.JobId) { tr.Job = ms.JobId; tr.JobChangedAt = now; }
            }
            ms.Track = tr;
            list.Add(ms);
        }

        if (list.Count > 8)
        {
            var capped = new List<MemberSnap>();
            foreach (var m in list) if (m.IsSelf) capped.Add(m);
            foreach (var m in list)
            {
                if (capped.Count >= 8) break;
                if (!m.IsSelf) capped.Add(m);
            }
            list = capped;
        }
        if (list.Count == 0 && ObjectTable.LocalPlayer is { } self)
        {
            var territory = Data.GetExcelSheet<
                Lumina.Excel.Sheets.TerritoryType>()
                .TryGetRow(ownTerritory, out var tRow) ? tRow : default;
            list.Add(new MemberSnap
            {
                Name = self.Name.ToString(),
                EntityId = self.EntityId,
                JobId = self.ClassJob.RowId,
                TerritoryId = ownTerritory,
                AreaName = AreaNameOf(territory),
                WorldName = self.CurrentWorld.ValueNullable?
                    .Name.ToString() ?? "",
                Pos = self.Position,
                PosValid = true,
                IsSelf = true,
                Track = new Tracked { Pos = self.Position, PosChangedAt = now },
            });
        }
        // Re-request party/FC/friend data when the party changes,
        // so job and FC/friend checks do not go stale (still not
        // periodic: once per composition change).
        var ids = list.ConvertAll(m => m.ContentId);
        ids.Sort();
        string partyKey = string.Join(",", ids);
        if (partyKey != _partyKey)
        {
            _partyKey = partyKey;
            _partyInfoRequested = false;
            _listsRequested = false;
        }
        // No periodic or area-change requests: job refresh is
        // manual via the update button on the player's own row.
        if (_tracked.Count > 64)
        {
            var keep = new HashSet<ulong>();
            foreach (var m in list)
                keep.Add(m.ContentId != 0 ? m.ContentId : m.EntityId);
            var stale = new List<ulong>();
            foreach (var k in _tracked.Keys)
                if (!keep.Contains(k)) stale.Add(k);
            foreach (var k in stale) _tracked.Remove(k);
        }
        if (_absentSince.Count > 64)
        {
            var keep = new HashSet<ulong>();
            foreach (var m in list) keep.Add(m.ContentId);
            var stale = new List<ulong>();
            foreach (var k in _absentSince.Keys)
                if (!keep.Contains(k)) stale.Add(k);
            foreach (var k in stale) _absentSince.Remove(k);
        }
        RequestInfoData();
        FillJobFallbacks(list);
        AttachRows(list, _window.IsOpen);
        return list;
    }

    // Job fallback chain for remote members (PartyList job is 0):
    // InfoProxyPartyMember entry (party-member window data), then
    // the last job seen while in the same area, cached by
    // name@world. Covers battle, gatherer and crafter jobs alike;
    // icon id is 62100 + job id for all of them.
    private unsafe void FillJobFallbacks(List<MemberSnap> members)
    {
        var proxy = FFXIVClientStructs.FFXIV.Client.UI.Info
            .InfoProxyPartyMember.Instance();
        if (proxy != null)
        {
            var span = proxy->CharDataSpan;
            if (span.Length > 64) span = span[..64];
            foreach (var entry in span)
            {
                foreach (var ms in members)
                {
                    bool byContent = ms.ContentId != 0
                        && entry.ContentId == ms.ContentId;
                    bool byName = entry.NameString == ms.Name
                        && (entry.ContentId == 0 || ms.ContentId == 0)
                        && members.FindAll(m => m.Name == ms.Name).Count == 1;
                    if (byContent || byName)
                    {
                        ms.InfoJob = entry.Job;
                        ms.InfoLocation = entry.Location;
                        ms.InfoState = (ulong)entry.State;
                    }
                }
            }
        }
        bool cacheChanged = false;
        foreach (var ms in members)
        {
            string key = $"{ms.Name}@{ms.WorldName}";
            if (ms.JobId != 0)
            {
                if (!Config.JobCache.TryGetValue(key, out var cached)
                    || cached != ms.JobId)
                { Config.JobCache[key] = ms.JobId; cacheChanged = true; }
            }
            // Job fallback must not be chained behind the level
            // cache: a remote member with a cached level used to
            // skip this entirely and keep JobId 0, so no icon drew
            //. Level is not displayed anymore.
            if (ms.JobId == 0)
            {
                if (ms.InfoJob != 0 && ms.InfoJob <= 100)
                {
                    ms.JobId = ms.InfoJob;
                    if (!Config.JobCache.TryGetValue(key, out var old)
                        || old != ms.JobId)
                    { Config.JobCache[key] = ms.JobId; cacheChanged = true; }
                }
                else if (Config.JobCache.TryGetValue(key, out var cached))
                    ms.JobId = cached;
            }
        }
        while (Config.JobCache.Count > 200)
            foreach (var k in Config.JobCache.Keys)
            { Config.JobCache.Remove(k); cacheChanged = true; break; }
        if (cacheChanged) Config.Save();
    }

    // Displayed row name vs member name, tolerating abbreviated
    // name display ("Nicol A.", "N. Aristea", "N. A.") and a
    // "@World" suffix. Ambiguity is handled by the caller, which
    // only accepts a unique hit.
    private static bool RowNameMatches(MemberSnap ms, string rowName)
    {
        if (rowName.Length == 0) return false;
        // Row names carry leading icon glyphs (private-use chars,
        // "??" for remote members); start at the first letter.
        int first = 0;
        while (first < rowName.Length
            && !char.IsLetter(rowName[first])) first++;
        if (first >= rowName.Length) return false;
        rowName = rowName.Substring(first).TrimEnd();
        int at = rowName.IndexOf('@');
        if (at >= 0)
        {
            if (ms.WorldName.Length > 0
                && rowName.Substring(at + 1) != ms.WorldName)
                return false;
            rowName = rowName.Substring(0, at);
        }
        if (rowName == ms.Name) return true;
        var rowParts = rowName.Split(' ');
        var nameParts = ms.Name.Split(' ');
        if (rowParts.Length != nameParts.Length) return false;
        for (int i = 0; i < rowParts.Length; i++)
        {
            string r = rowParts[i], n = nameParts[i];
            if (r == n) continue;
            // Abbreviated part: single initial, optional dot.
            string initial = r.TrimEnd('.');
            if (initial.Length == 1 && n.Length > 0
                && char.ToUpperInvariant(initial[0])
                    == char.ToUpperInvariant(n[0]))
                continue;
            return false;
        }
        return true;
    }

    private static bool Sane(float v) => float.IsFinite(v) && v > -10000f && v < 20000f;

    internal static unsafe bool SanePtr(void* p)
    {
        nint v = (nint)p;
        return v > 0x10000 && (v & 7) == 0;
    }

    // Party-row geometry, same defensive approach as
    // PartyBuffDisplay: the row node must belong to the addon's own
    // node list (pointer comparison only) before dereferencing.
    private unsafe void AttachRows(List<MemberSnap> members, bool buildDiag)
    {
        PartyAddonVisible = false;
        if (buildDiag) RowsDiag = "(party list not available)";
        var addon = GameGui.GetAddonByName<AddonPartyList>("_PartyList");
        if (addon == null) return;
        PartyAddonVisible = addon->IsVisible;
        PartyDepthLayer = addon->DepthLayer;
        if (!PartyAddonVisible) return;
        float scale = addon->Scale;
        if (!Sane(scale) || scale <= 0f || scale > 10f) scale = 1f;
        int count = addon->MemberCount;
        if (count < 0 || count > 8) return;
        var array = PartyListNumberArray.Instance();

        // Collect row geometry first, assign afterwards. The UI
        // puts self first while PartyList is leader-first, and a
        // remote member's entity id in the number array may not
        // match PartyList, so index-based fallback assigned the
        // remote row to self (already having a row) and dropped
        // it: row=False, nothing drew.
        var strings = PartyListStringArray.Instance();
        var rows = new List<(uint EntityId, string Name, Vector2 Pos, Vector2 Size, int Index)>();
        var diag = new System.Text.StringBuilder();
        for (int i = 0; i < count; i++)
        {
            uint entityId = 0;
            if (array != null && i < array->PartyMembers.Length)
            {
                var nm = array->PartyMembers[i];
                entityId = nm.EntityId;
                if (buildDiag)
                    diag.AppendLine(
                        $"row[{i}] entity={nm.EntityId:X8} " +
                        $"classIcon={nm.ClassIconId} " +
                        $"displayRow={nm.DisplayRow} targetable={nm.Targetable}");
            }
            // Displayed name for this row, same index as the
            // number array and the addon component. This is the
            // only per-row key that also works for remote members
            // (their entity id does not match PartyList).
            string rowName = "";
            if (strings != null && i < strings->Members.Length)
                rowName = strings->Members[i].Name.ToString();
            if (buildDiag) diag.AppendLine($"row[{i}] name={rowName}");

            var comp = addon->PartyMembers[i].PartyMemberComponent;
            if (!SanePtr(comp) || !SanePtr(comp->OwnerNode)) continue;
            var node = (AtkResNode*)comp->OwnerNode;
            var uld = &addon->UldManager;
            if (!SanePtr(uld->NodeList)) continue;
            int nodeCount = uld->NodeListCount;
            if (nodeCount <= 0 || nodeCount > 1024) continue;
            bool member = false;
            for (int n = 0; n < nodeCount; n++)
                if (uld->NodeList[n] == node) { member = true; break; }
            if (!member) continue;

            Vector2 pos;
            if (Sane(node->ScreenX) && Sane(node->ScreenY) &&
                (node->ScreenX != 0f || node->ScreenY != 0f))
                pos = new Vector2(node->ScreenX, node->ScreenY);
            else if (Sane(node->X) && Sane(node->Y))
                pos = new Vector2(addon->X + node->X * scale, addon->Y + node->Y * scale);
            else continue;
            float w = node->Width * Math.Max(node->ScaleX, 0.01f) * scale;
            float h = node->Height * Math.Max(node->ScaleY, 0.01f) * scale;
            var size = new Vector2(Sane(w) ? w : 0f, Sane(h) ? h : 0f);
            if (size.X > 0 && size.Y > 0)
                rows.Add((entityId, rowName, pos, size, i));
        }

        // Assign by displayed name first (unique within the party
        // in the normal case), then entity id, then leftover order.
        // Leftover order alone can swap two remote members when the
        // UI sort order differs from PartyList order, so it is only
        // a last resort (e.g. abbreviated name display settings).
        void Assign(MemberSnap ms, (uint, string, Vector2, Vector2, int) row)
        {
            ms.RowPos = row.Item3;
            ms.RowSize = row.Item4;
            ms.RowIndex = row.Item5;
            ms.HasRow = true;
        }
        var unassigned = new List<(uint, string, Vector2, Vector2, int)>();
        foreach (var row in rows)
        {
            MemberSnap? match = null;
            int nameHits = 0;
            foreach (var ms in members)
                if (!ms.HasRow && RowNameMatches(ms, row.Name))
                { match = ms; nameHits++; }
            if (nameHits != 1) match = null;
            if (match == null && row.EntityId != 0)
                foreach (var ms in members)
                    if (!ms.HasRow && ms.EntityId == row.EntityId
                        && (row.Name.Length == 0
                            || RowNameMatches(ms, row.Name)))
                    { match = ms; break; }
            if (match != null) Assign(match, row);
            else unassigned.Add(row);
        }
        if (rows.Count == members.Count)
            foreach (var row in unassigned)
                foreach (var ms in members)
                    if (!ms.HasRow) { Assign(ms, row); break; }
        if (buildDiag) RowsDiag = diag.ToString();
    }
}

// UI strings, Japanese / English.
public static class L
{
    public static bool En;
    public static string T(string ja, string en) => En ? en : ja;
}

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool ShowJobIcon = true;
    public bool ShowArea = true;
    public bool ShowWorld = false;
    public bool ShowTelepo = true;
    public bool OnlyRemote = true;   // off = preview on every row
    // UI language: "ja" or "en". Null = follow the client
    // language on first load.
    public string? Language;
    // Layout offsets relative to the row's top-left, in pixels at
    // row height 48; scaled by actual row height / 48.
    public float IconX = 2f, IconY = 6f, IconSize = 36f;
    public float AreaX = 42f, AreaY = 26f;
    public float TelepoX = -64f;     // legacy, unused
    // Teleport button right edge as a fraction of row width
    // (MP gauge right end is about 0.77).
    public float TelepoRightFrac = 0.80f;
    // Last job seen per "name@world", for remote members whose
    // PartyList job reads 0.
    public Dictionary<string, uint> JobCache = new();
    // Teleport fallbacks when the member's area has no unlocked
    // aetheryte, in priority order; each can be turned off.
    // No initializer: the config deserializer appends to an
    // existing list instead of replacing it, which duplicated
    // the rules on every reload.
    public List<TelepoFallback>? TelepoFallbacks;
    public void Save()
    {
        try { Plugin.PluginInterface.SavePluginConfig(this); }
        catch { /* retry on next change */ }
    }

    // Fill in any missing/unknown fallback rules, keeping the
    // user's order and on/off choices.
    public void EnsureTelepoFallbacks()
    {
        TelepoFallbacks ??= new();
        var known = new HashSet<string>();
        foreach (var d in TelepoFallback.Defaults()) known.Add(d.Id);
        var seen = new HashSet<string>();
        TelepoFallbacks.RemoveAll(r => r == null || !known.Contains(r.Id)
            || !seen.Add(r.Id));
        foreach (var d in TelepoFallback.Defaults())
            if (!TelepoFallbacks.Exists(r => r.Id == d.Id))
                TelepoFallbacks.Add(d);
    }
}

public sealed class TelepoFallback
{
    public string Id = "";
    public bool Enabled = true;
    public static List<TelepoFallback> Defaults() => new()
    {
        new() { Id = "fc" },      // FC estate (housing indoor, FC mate)
        new() { Id = "shared" },  // shared estate (housing indoor, friend)
        new() { Id = "city" },    // parent city of a housing district
        new() { Id = "zone" },    // aetheryte matching the zone name (inn)
    };
}
