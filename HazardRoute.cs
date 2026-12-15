namespace SekhemaHelper
{
    using GameHelper;
    using GameHelper.Navigation;
    using System.Runtime.InteropServices;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameHelper.Utils;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Numerics;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    // Draws a "Death crystal" (HourglassLethal) collection route on the LARGE-map overlay. The drawing
    // path is copied 1:1 from RunecraftHelper.DrawMonolithMapLabels (the proven way to paint over the
    // in-game map): foreground draw list, large-map-only, Radar projection (DeltaInWorldToMapDelta +
    // UpdateLargeMapDetails) inlined with Radar's calibration baselines. A plain background draw list is
    // hidden under the game's map texture, so it must be the foreground list.
    //
    // Active vs collected: StateMachine state "deactivated" (0 => active). The awake-entity list keeps
    // collected crystals, and a Sekhema floor loads EVERY room's crystals at once, so the route is
    // restricted to active crystals in the player's room (single-linkage cluster).
    internal static class HazardRoute
    {
        private const string HazardPathSuffix = "Hazards/HourglassLethal";

        // Calibration constants copied from Radar (Radar.cs) so placement matches it.
        private const float LargeMapXBias = 0.6f;
        private const float LargeMapYBias = 0.3f;
        private const float LargeMapScaleBaseline = 0.187812f;
        private static readonly double CameraAngle = 38.7 * Math.PI / 180;

        private struct Crystal
        {
            public uint Id;
            public Vector2 Grid;     // grid position (routing + room clustering)
            public float Height;
            public bool Active;      // StateMachine "deactivated" == 0
        }

        private static readonly List<Crystal> all = new(), activeRoom = new();
        private static long nextScan;
        private static string status = "idle";
        private static int terrainRevision, cacheHits, generations;
        public static object GetDiagnostics()
        {
            var current = routeResult;
            return new
            {
                status, terrainRevision, cacheHits, generations, busy = routeTask != null,
                order = current.Order, count = current.Wp.Count,
                computed = current.Router?.Computed ?? 0, reused = current.Router?.Reused ?? 0,
                straight = current.Straight, fallback = current.Fallback,
            };
        }

        public static void Draw(SekhemaHelperSettings settings)
        {
            var areaIdentity = Core.States.InGameStateObject.CurrentAreaInstance;
            if (observedArea != areaIdentity.AreaHash || observedAddress != areaIdentity.Address)
            {
                Reset();
                observedArea = areaIdentity.AreaHash;
                observedAddress = areaIdentity.Address;
            }
            if (!settings.DrawHazardRoute)
            {
                if (terrain != null || routeTask != null) Reset();
                status = "disabled";
                return;
            }
            if (routeTask?.IsCompleted == true)
            {
                if (routeTask.IsCompletedSuccessfully) routeResult = routeTask.Result;
                else { _ = routeTask.Exception; routeInputs = null; status = "worker-failed"; }
                routeTask = null;
            }

            try
            {
                DrawInner(settings);
            }
            catch
            {
                status = "draw-failed";
            }
        }

        private static void DrawInner(SekhemaHelperSettings settings)
        {
            status = "hidden";
            var gameUi = Core.States.InGameStateObject.GameUi;
            var largeMap = gameUi.LargeMap;
            if (largeMap == null || !largeMap.IsVisible || gameUi.WorldMapPanel.IsVisible)
                return;

            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            if (area?.Player == null || !area.Player.TryGetComponent<Render>(out var playerRender))
                return;
            var trackingPos = new Vector2(playerRender.GridPosition.X, playerRender.GridPosition.Y);
            float trackingHeight = playerRender.TerrainHeight;

            // ---- Radar large-map projection (UpdateLargeMapDetails), 1:1 from Runecraft ----
            var baseRes = GameOffsets.Objects.UiElement.UiElementBaseFuncs.BaseResolution;
            double baseDiag = Math.Sqrt(((double)baseRes.X * baseRes.X) + ((double)baseRes.Y * baseRes.Y));
            double diag = baseDiag * largeMap.Size.Y / baseRes.Y;
            if (diag <= 0)
                return;
            float scale = largeMap.Zoom * LargeMapScaleBaseline;
            if (scale <= 0)
                return;
            float mapScale = 240f / scale;
            float cos = (float)(diag * Math.Cos(CameraAngle) / mapScale);
            float sin = (float)(diag * Math.Sin(CameraAngle) / mapScale);
            var center = largeMap.Center + largeMap.Shift + largeMap.DefaultShift;
            center.X += LargeMapXBias;
            center.Y += LargeMapYBias;

            // Entity discovery is independent of the projection. Refresh active states
            // faster than the route throttle; map pan/zoom remains frame-accurate.
            long now = Environment.TickCount64;
            if (now >= nextScan)
            {
                nextScan = now + 100;
                all.Clear();
                foreach (var kv in area.AwakeEntities)
                {
                    var e = kv.Value;
                    if (e == null || string.IsNullOrEmpty(e.Path) ||
                        !e.Path.EndsWith(HazardPathSuffix, StringComparison.Ordinal) ||
                        !e.TryGetComponent<Render>(out var r)) continue;
                    all.Add(new Crystal { Id = e.Id, Grid = new(r.GridPosition.X, r.GridPosition.Y),
                        Height = r.TerrainHeight, Active = IsActive(e) });
                }
                if (settings.HazardIdGroupGap > 0) all.Sort(static (a, b) => a.Id.CompareTo(b.Id));
            }
            status = "no-active-room";
            if (all.Count == 0) return;

            var dl = ImGui.GetForegroundDrawList();
            var font = ImGui.GetFont();
            float fontPx = ImGui.GetFontSize();

            // Debug: label every crystal with its id (active = yellow, collected = grey).
            if (settings.DebugEnable)
            {
                var plate = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
                plate.W = 0.55f;
                uint plateCol = ImGui.GetColorU32(plate);
                uint shadow = ImGuiHelper.Color(new Vector4(0f, 0f, 0f, 1f));
                uint act = ImGuiHelper.Color(new Vector4(1f, 0.9f, 0.2f, 1f));
                uint col = ImGuiHelper.Color(new Vector4(0.55f, 0.55f, 0.55f, 1f));
                foreach (var c in all)
                {
                    var text = c.Id.ToString();
                    var ts = ImGui.CalcTextSize(text);
                    var delta = c.Grid - trackingPos;
                    float deltaZ = (c.Height - trackingHeight) / 10.86957f;
                    var screen = center + new Vector2((delta.X - delta.Y) * cos, (deltaZ - (delta.X + delta.Y)) * sin);
                    var at = screen - ts * 0.5f - new Vector2(0, 14f);
                    var pad = new Vector2(3f, 1f);
                    dl.AddRectFilled(at - pad, at + ts + pad, plateCol, 2f);
                    dl.AddText(font, fontPx, at + new Vector2(1f, 1f), shadow, text);
                    dl.AddText(font, fontPx, at, c.Active ? act : col, text);
                }
            }

            // ---- Route: only the player's CURRENT room, active crystals only ----
            var route = activeRoom;
            route.Clear();

            // DEBUG override: force the route through an EXPLICIT crystal-id set (ignoring active/collected
            // state, the id-group room split AND the inside-room gate). Lets a known scenario be reproduced
            // by typing its crystal ids, to investigate a routing bug. Empty / non-debug = normal path.
            if (settings.DebugEnable && TryParseIds(settings.HazardDebugCrystalIds, out var wantIds))
            {
                foreach (var c in all)
                    if (wantIds.Contains(c.Id))
                        route.Add(c);
                if (route.Count == 0)
                    return;
            }
            else
            {
                // Determine the player's room from ALL crystals (including already-collected ones) by their
                // contiguous entity-id block (dumps: 199-205, 495-501, 665-671; live: 1432-1438 vs 932-938 —
                // rooms differ by ~500). Picking the room from ALL crystals (not just active) means that once
                // the player clears their room the route simply disappears instead of jumping to the next
                // room — it only re-appears when the player physically walks into that next id-block.
                var room = PlayerRoomByIdGroup(all, trackingPos, settings.HazardIdGroupGap);

                // Only draw while the player is actually INSIDE the crystal room, not merely near it. The
                // crystals span their room, so the room's crystal bounding box (+ margin) approximates the
                // room; when the player is in a different encounter (e.g. a Ritual room next door) the
                // crystal group is across a wall and the player falls outside that box, so the route hides.
                if (!PlayerInsideRoom(room, trackingPos, settings.HazardRoomMargin))
                    return;

                foreach (var c in room)
                    if (c.Active)
                        route.Add(c);
                if (route.Count == 0)
                    return;
            }

            uint lineColor = ImGuiHelper.Color(settings.HazardRouteColor);
            uint markerColor = ImGuiHelper.Color(settings.HazardMarkerColor);
            uint labelColor = ImGuiHelper.Color(new Vector4(0f, 0f, 0f, 1f));

            // Order the crystals AND build their leg paths together. Both use the SAME walkable A*
            // distances (computed once, memoized) so the visit order reflects real walking distance over
            // the terrain — not straight-line distance through walls. Cached/throttled (grid-space),
            // then re-projected every frame so it tracks map pan/zoom.
            MaybeRecomputeRoute(area, settings, trackingPos, route);
            status = routeTask != null ? "computing" : routeInputs == null ? "worker-failed" : "ready";
            var result = routeResult;
            var wpGrid = result.Wp;
            var legs = result.Legs;
            var legInfo = result.Info;

            // Project a grid position onto the large map, sampling terrain height per cell (like Radar's
            // path drawing) so the line hugs the floor.
            var gridHeightData = area.GridHeightData;
            Vector2 ProjGrid(Vector2 g)
            {
                float h = HeightAt(gridHeightData, (int)g.X, (int)g.Y, trackingHeight);
                var d = g - trackingPos;
                float dz = (h - trackingHeight) / 10.86957f;
                return center + new Vector2((d.X - d.Y) * cos, (dz - (d.X + d.Y)) * sin);
            }

            // DEBUG: paint the walkability grid around the player ("where can I walk"). Green = walkable.
            // Reveals why an A* leg degrades to a straight line: the player typically stands on a cell the
            // grid marks non-walkable, with the connected floor a gap away. Bounded box + step keeps it cheap.
            if (settings.DebugEnable && settings.HazardDebugDrawWalkable)
            {
                var wd = area.GridWalkableData;
                int bpr = area.TerrainMetadata.BytesPerRow;
                if (wd != null && wd.Length > 0 && bpr > 0)
                {
                    var doors = terrain?.Doors;
                    int radius = (int)settings.HazardDebugWalkableRadius;
                    // Adaptive step: the painted cell count stays ~constant as the radius grows (a bigger
                    // radius just paints coarser cells), so a huge area can't tank the frame rate.
                    int step = Math.Max(2, radius / 120);
                    uint cellCol = ImGuiHelper.Color(new Vector4(0.2f, 1f, 0.3f, 0.28f));
                    int px = (int)trackingPos.X, py = (int)trackingPos.Y;
                    // Cell half-size in screen px: project a step-sized delta so cells tile without gaps.
                    var o0 = ProjGrid(new Vector2(px, py));
                    var o1 = ProjGrid(new Vector2(px + step, py));
                    float half = Math.Max(1f, Vector2.Distance(o0, o1) * 0.6f);
                    var hs = new Vector2(half, half);
                    for (int gy = py - radius; gy <= py + radius; gy += step)
                        for (int gx = px - radius; gx <= px + radius; gx += step)
                        {
                            if (!LineWalker.IsWalkable(wd, bpr, gx, gy, doors))
                                continue;
                            var s = ProjGrid(new Vector2(gx, gy));
                            dl.AddRectFilled(s - hs, s + hs, cellCol);
                        }
                }
            }

            for (int k = 0; k < legs.Count; k++)
            {
                var leg = legs[k];
                if (leg.Count >= 2)
                {
                    var p0 = ProjGrid(leg[0]);
                    for (int j = 1; j < leg.Count; j++)
                    {
                        var p1 = ProjGrid(leg[j]);
                        dl.AddLine(p0, p1, lineColor, settings.HazardRouteThickness);
                        p0 = p1;
                    }
                }

                // Marker + visit number at the leg's destination crystal (projected from the same
                // waypoint so the line meets the marker exactly).
                var screen = ProjGrid(wpGrid[k]);
                dl.AddCircleFilled(screen, settings.HazardMarkerRadius, markerColor, 16);
                dl.AddCircle(screen, settings.HazardMarkerRadius, lineColor, 16, 1.5f);

                var txt = (k + 1).ToString();
                var ts = ImGui.CalcTextSize(txt);
                dl.AddText(screen - (ts * 0.5f), labelColor, txt);

                // Debug: label each leg with its straight-line span + A*/straight at the leg midpoint.
                if (settings.DebugEnable && leg.Count >= 2 && k < legInfo.Count)
                {
                    var mid = ProjGrid((leg[0] + leg[leg.Count - 1]) * 0.5f);
                    var info = legInfo[k];
                    var its = ImGui.CalcTextSize(info);
                    dl.AddText(font, fontPx, mid - (its * 0.5f) + new Vector2(1f, 1f), labelColor, info);
                    dl.AddText(font, fontPx, mid - (its * 0.5f), lineColor, info);
                }
            }
        }

        // Route building runs on a BACKGROUND thread (like Radar's pathfinding), so the render thread
        // never blocks on A*. The draw call snapshots the inputs, kicks off a Task when they change (but
        // no more than ~4x/sec), and every frame just re-projects the last completed result. Because A*
        // is off the render thread, it uses the FULL iteration budget — no per-leg cap to tune, no
        // straight-line fallback from running out of budget mid-room.
        private const long RouteRecomputeIntervalMs = 250; // throttle: launch a rebuild at most ~4x/sec
        private const int RouteMaxWalkableOrderCount = 24;  // above this, order by straight line (matrix is O(n^2))

        // The completed route (grid space), swapped in atomically by the background task and read by the
        // render thread. Projected to screen every frame so it tracks map pan/zoom.
        private sealed class RouteResult
        {
            public List<Vector2> Wp = new();              // ordered crystal grid positions (visit order)
            public List<List<Vector2>> Legs = new();      // per-leg walkable path (player->1, 1->2, ...)
            public List<string> Info = new();             // per-leg debug label (span + A*/straight)
            public CrystalLegs Router;
            public string Order = "none", Fallback;
            public int Straight;
        }

        private static volatile RouteResult routeResult = new();
        private static Task<RouteResult> routeTask;
        private static CancellationTokenSource routeCancellation = new();
        private static string observedArea = string.Empty;
        private static IntPtr observedAddress;

        public static void Reset()
        {
            var previous = routeCancellation;
            previous.Cancel();
            if (routeTask is { } task)
                _ = task.ContinueWith(t => { _ = t.Exception; previous.Dispose(); }, TaskScheduler.Default);
            else previous.Dispose();
            routeCancellation = new();
            routeTask = null;
            routeResult = new();
            routeInputs = null;
            terrain = null;
            routeTick = nextScan = 0;
            all.Clear();
            activeRoom.Clear();
            status = "idle";
        }
        private static long routeTick;
        private static CrystalTerrain terrain;
        private static List<Vector2> routeInputs;
        private static (int X, int Y) playerBucket;

        // Render thread: check terrain AND door cells before accepting an unchanged
        // player/room. A missing grid may arrive after a straight fallback was drawn.
        private static void MaybeRecomputeRoute(
            AreaInstance area, SekhemaHelperSettings settings, Vector2 player, List<Crystal> active)
        {
            long now = Environment.TickCount64;
            if (now - routeTick < RouteRecomputeIntervalMs) return;
            routeTick = now;
            bool walk = settings.HazardWalkableRoute;
            bool needDoors = walk || (settings.DebugEnable && settings.HazardDebugDrawWalkable);
            var data = needDoors ? area.GridWalkableData : null;
            int stride = needDoors ? area.TerrainMetadata.BytesPerRow : 0;
            var doors = data != null && stride > 0 && data.Length >= stride ? LineWalker.BuildDoorOverrideMap(area) : null;
            if (terrain == null || !terrain.Matches(data, stride, doors, walk))
            {
                if (routeTask is { } stale)
                {
                    var previous = routeCancellation;
                    previous.Cancel();
                    _ = stale.ContinueWith(t => { _ = t.Exception; previous.Dispose(); }, TaskScheduler.Default);
                    routeCancellation = new();
                    routeTask = null;
                }
                terrain = new CrystalTerrain(data, stride, doors, walk);
                terrainRevision++;
                routeInputs = null;
                routeResult = new();
            }

            if (routeTask != null) return;
            var bucket = ((int)(player.X / 20f), (int)(player.Y / 20f));
            if (routeInputs != null && playerBucket == bucket && routeInputs.Count == active.Count)
            {
                int i = 0;
                while (i < active.Count && routeInputs[i] == active[i].Grid) i++;
                if (i == active.Count) { cacheHits++; return; }
            }
            var crystals = new List<Vector2>(active.Count);
            foreach (var c in active) crystals.Add(c.Grid);
            routeInputs = crystals;
            playerBucket = bucket;
            var snapshot = terrain;
            var last = routeResult.Router;
            var token = routeCancellation.Token;
            generations++;
            routeTask = Task.Run(() => ComputeRoute(snapshot, last, player, crystals, token), token);
        }

        private static RouteResult ComputeRoute(CrystalTerrain snapshot, CrystalLegs previous,
            Vector2 player, List<Vector2> crystals, CancellationToken token)
        {
            var router = new CrystalLegs(snapshot, previous, token);
            bool walkOrder = snapshot.CanWalk && crystals.Count <= RouteMaxWalkableOrderCount;
            var order = RouteOrder(crystals, player, walkOrder ? router.Dist : Vector2.Distance);
            var result = new RouteResult { Router = router, Order = walkOrder ? "walkable" : "straight" };
            var from = player;
            foreach (int i in order)
            {
                token.ThrowIfCancellationRequested();
                var to = crystals[i];
                var leg = router.Oriented(from, to);
                result.Wp.Add(to);
                result.Legs.Add(leg.Path);
                result.Info.Add($"{Vector2.Distance(from, to):0} {leg.Reason}");
                if (leg.Reason != "A*")
                {
                    result.Straight++;
                    result.Fallback ??= leg.Reason;
                }
                from = to;
            }
            router.Complete();
            return result;
        }

        // Parse a comma/space separated list of crystal entity ids (Debug override). Returns false when
        // the string holds no parseable id, so callers fall through to the normal room route.
        private static bool TryParseIds(string raw, out HashSet<uint> ids)
        {
            ids = new HashSet<uint>();
            if (string.IsNullOrWhiteSpace(raw))
                return false;
            foreach (var tok in raw.Split(new[] { ',', ' ', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                if (uint.TryParse(tok, out var id))
                    ids.Add(id);
            return ids.Count > 0;
        }

        private static float HeightAt(float[][] h, int x, int y, float fallback)
        {
            if (h != null && y >= 0 && y < h.Length && h[y] != null && x >= 0 && x < h[y].Length)
                return h[y][x];
            return fallback;
        }

        // Debug recon: dump every Hourglass/Crystal entity with the fields that could distinguish
        // active from disabled/collected. Triggered by the "Dump Crystals" settings button.
        public static void Dump(string filePath)
        {
            var inGame = Core.States.InGameStateObject;
            var area = inGame.CurrentAreaInstance;
            if (area == null)
                return;

            Vector2 pPos = default;
            if (area.Player != null && area.Player.TryGetComponent<Render>(out var pr))
                pPos = new Vector2(pr.GridPosition.X, pr.GridPosition.Y);

            int total = 0;
            var list = new List<Entity>();
            foreach (var kv in area.AwakeEntities)
            {
                total++;
                var e = kv.Value;
                if (e == null || string.IsNullOrEmpty(e.Path))
                    continue;
                if (e.Path.IndexOf("Hourglass", StringComparison.OrdinalIgnoreCase) < 0 &&
                    e.Path.IndexOf("Crystal", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                list.Add(e);
            }

            var addrToId = new Dictionary<long, uint>();
            foreach (var e in list)
            {
                long a = e.Address.ToInt64();
                if (a != 0)
                    addrToId[a] = e.Id;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"awake total={total}, hourglass/crystal matched={list.Count}");
            sb.AppendLine($"player grid=({pPos.X:F0},{pPos.Y:F0})");

            foreach (var e in list)
            {
                string grid = "(no-render)";
                float dist = -1f;
                if (e.TryGetComponent<Render>(out var r))
                {
                    var g = new Vector2(r.GridPosition.X, r.GridPosition.Y);
                    grid = $"({g.X:F0},{g.Y:F0})";
                    dist = Vector2.Distance(pPos, g);
                }

                bool targetable = e.TryGetComponent<Targetable>(out var t) && t.IsTargetable;
                string states = "(none)";
                IntPtr smAddr = IntPtr.Zero;
                if (e.TryGetComponent<StateMachine>(out var sm) && sm.States != null)
                {
                    smAddr = sm.Address;
                    var parts = new List<string>();
                    foreach (var s in sm.States)
                        parts.Add($"{s.Name}={s.Value}");
                    states = string.Join(", ", parts);
                }

                sb.AppendLine($"id={e.Id} addr=0x{e.Address.ToInt64():X} valid={e.IsValid} " +
                              $"state={e.EntityState} targetable={targetable} dist={dist:F0} grid={grid}");
                sb.AppendLine($"    SM=0x{smAddr.ToInt64():X} [{states}]");

                if (smAddr != IntPtr.Zero)
                {
                    var hits = new List<string>();
                    ScanForCrystalRefs(smAddr, 0x300, addrToId, e.Id, "SM", hits);

                    var first = Mem.Read<IntPtr>(smAddr + 0x20);
                    var last = Mem.Read<IntPtr>(smAddr + 0x28);
                    long lc = (first != IntPtr.Zero && last.ToInt64() > first.ToInt64())
                        ? (last.ToInt64() - first.ToInt64()) / 8 : 0;
                    sb.AppendLine($"    listeners={lc}");
                    for (long i = 0; i < lc && i < 32; i++)
                    {
                        var node = Mem.Read<IntPtr>(first + (int)(i * 8));
                        if (node == IntPtr.Zero)
                            continue;
                        ScanForCrystalRefs(node, 0x200, addrToId, e.Id, $"node[{i}]", hits);
                        var sub = Mem.Read<IntPtr>(node);
                        if (sub != IntPtr.Zero)
                            ScanForCrystalRefs(sub - 0x100, 0x200, addrToId, e.Id, $"*node[{i}]", hits);
                    }

                    sb.AppendLine(hits.Count > 0
                        ? $"    REFS-> {string.Join("; ", hits)}"
                        : "    REFS-> (none found in SM/listeners)");
                }
            }

            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(filePath, sb.ToString());
        }

        private static void ScanForCrystalRefs(
            IntPtr baseAddr, int len, Dictionary<long, uint> addrToId, uint selfId, string tag, List<string> hits)
        {
            if (baseAddr == IntPtr.Zero)
                return;
            var bytes = Mem.ReadBytes(baseAddr, len);
            for (int off = 0; off + 8 <= bytes.Length; off += 8)
            {
                long val = BitConverter.ToInt64(bytes, off);
                if (val == 0)
                    continue;
                if (addrToId.TryGetValue(val, out var id) && id != selfId)
                    hits.Add($"{tag}+0x{off:X}->id{id}");
            }
        }

        // Active vs collected from the StateMachine. Confirmed across 21 live crystals + Ghidra
        // (2026-06-22): active reads deactivated=0 / targetable=1; collected reads deactivated=1 /
        // targetable=0. The named "deactivated" state is the game's authoritative, patch-resistant
        // signal. As a belt-and-suspenders cross-check we also read the StateMachine's terminal-state
        // byte at +0x10 (ctor FUN_1420a7aa0, init 0 -> 1 when the crystal is collected): if EITHER the
        // named state OR that byte says collected, the crystal is collected (handles a rare frame where
        // the states vector reads incompletely). See docs/re-findings-sekhema.md §4.5.
        private static bool IsActive(Entity e)
        {
            if (!e.TryGetComponent<StateMachine>(out var sm) || sm.States == null)
                return false;

            // Direct terminal-state byte (Ghidra-confirmed). Non-zero => machine finished => collected.
            if (sm.Address != IntPtr.Zero && Mem.Read<byte>(sm.Address + 0x10) != 0)
                return false;

            bool sawDeactivated = false, deactivated = false;
            bool sawTargetable = false, targetable = false;
            foreach (var s in sm.States)
            {
                if (s.Name == "deactivated")
                {
                    sawDeactivated = true;
                    deactivated = s.Value != 0;
                }
                else if (s.Name == "targetable")
                {
                    sawTargetable = true;
                    targetable = s.Value != 0;
                }
            }

            if (sawDeactivated)
                return !deactivated;
            if (sawTargetable)
                return targetable;
            return false;
        }

        // Keep only the crystals in the player's room, grouped by entity-id contiguity. A Sekhema floor
        // loads every room's crystals into one area instance, but each room's crystals are spawned as a
        // contiguous id block (dumps: 199-205 / 495-501 / 665-671; live: 1432-1438 vs 932-938), so a gap
        // larger than maxIdGap marks a room boundary. Returns the id-group containing the crystal nearest
        // the player. This is cheaper and more robust than spatial clustering (no chaining across
        // corridors, no distance tuning).
        // True if the player is within the room's crystal bounding box, expanded by margin. Defines
        // "the player is in this crystal room" geometrically — keeps the route hidden when the player
        // is in an adjacent, non-crystal room whose nearest crystal group is just across a wall.
        private static bool PlayerInsideRoom(ReadOnlySpan<Crystal> room, Vector2 player, float margin)
        {
            if (room.IsEmpty)
                return false;

            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            foreach (var c in room)
            {
                if (c.Grid.X < minX) minX = c.Grid.X;
                if (c.Grid.Y < minY) minY = c.Grid.Y;
                if (c.Grid.X > maxX) maxX = c.Grid.X;
                if (c.Grid.Y > maxY) maxY = c.Grid.Y;
            }

            return player.X >= minX - margin && player.X <= maxX + margin &&
                   player.Y >= minY - margin && player.Y <= maxY + margin;
        }

        private static ReadOnlySpan<Crystal> PlayerRoomByIdGroup(List<Crystal> all, Vector2 player, int maxIdGap)
        {
            var sorted = CollectionsMarshal.AsSpan(all);
            if (sorted.Length <= 1 || maxIdGap <= 0) return sorted;
            int nearest = 0;
            float best = float.MaxValue;
            for (int i = 0; i < sorted.Length; i++)
            {
                float distance = Vector2.DistanceSquared(player, sorted[i].Grid);
                if (distance < best) { best = distance; nearest = i; }
            }
            int first = nearest, last = nearest;
            while (first > 0 && sorted[first].Id - sorted[first - 1].Id <= (uint)maxIdGap) first--;
            while (last + 1 < sorted.Length && sorted[last + 1].Id - sorted[last].Id <= (uint)maxIdGap) last++;
            return sorted[first..(last + 1)];
        }

        // Greedy nearest-neighbour tour from the player, then a 2-opt pass to untangle crossings. The
        // distance metric is injected (walkable A* length, or straight line as a fallback).
        private static List<int> RouteOrder(List<Vector2> crystals, Vector2 start, Func<Vector2, Vector2, float> dist)
        {
            int n = crystals.Count;
            var order = new List<int>(n);
            var used = new bool[n];

            Vector2 cur = start;
            for (int step = 0; step < n; step++)
            {
                int best = -1;
                float bestD = float.MaxValue;
                for (int j = 0; j < n; j++)
                {
                    if (used[j])
                        continue;
                    float d = dist(cur, crystals[j]);
                    if (d < bestD)
                    {
                        bestD = d;
                        best = j;
                    }
                }

                used[best] = true;
                order.Add(best);
                cur = crystals[best];
            }

            TwoOpt(crystals, order, start, dist);
            return order;
        }

        // Standard 2-opt over the open path, anchored at the (fixed) player start.
        private static void TwoOpt(List<Vector2> crystals, List<int> order, Vector2 start, Func<Vector2, Vector2, float> dist)
        {
            int n = order.Count;
            if (n < 3)
                return;

            Vector2 P(int idx) => crystals[order[idx]];

            bool improved = true;
            int guard = 0;
            while (improved && guard++ < 64)
            {
                improved = false;
                for (int i = 0; i < n - 1; i++)
                {
                    Vector2 a = i == 0 ? start : P(i - 1);
                    for (int k = i + 1; k < n; k++)
                    {
                        Vector2 b = P(i);
                        Vector2 c = P(k);
                        Vector2 d = k + 1 < n ? P(k + 1) : c;
                        float before = dist(a, b) + (k + 1 < n ? dist(c, d) : 0f);
                        float after = dist(a, c) + (k + 1 < n ? dist(b, d) : 0f);
                        if (after + 0.01f < before)
                        {
                            order.Reverse(i, k - i + 1);
                            improved = true;
                        }
                    }
                }
            }
        }
    }
}
