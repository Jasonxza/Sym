using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Oxide.Core;
using Oxide.Game.Rust;
using Oxide.Game.Rust.Cui;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("SimpleSymmetryClone", "OpenAI", "1.9.2")]
    [Description("Admin-only rotational and mirrored building/deployable symmetry with a control panel, centre ESP and linked destruction.")]
    public class SimpleSymmetryClone : RustPlugin
    {
        private const string UiName = "SimpleSymmetryClone.UI";
        private const float DetectRadius = 50f;
        private const int DefaultMaxCopies = 5;

        private readonly Dictionary<ulong, PlayerState> states = new Dictionary<ulong, PlayerState>();

        // Per foundation prefab: offset (in the piece's own frame) from its anchor point to the true middle of the piece.
        // Triangle foundations are not anchored at their middle, so this is learned from the first complete symmetric shape.
        private readonly Dictionary<string, Vector3> centreOffsets = new Dictionary<string, Vector3>();

        // Every placed piece + its clones share one Group. Kill one -> kill them all.
        private class Group
        {
            public List<BaseEntity> Members = new List<BaseEntity>();
        }
        private readonly Dictionary<BaseEntity, Group> groups = new Dictionary<BaseEntity, Group>();

        private class PlayerState
        {
            public bool Enabled;
            public bool UiOpen;
            public float ShowUntil; // Time.realtimeSinceStartup until which the centre marker is drawn
            public Vector3 Center;
            public Quaternion CenterRotation = Quaternion.identity;
            public bool HasCenter;
            public string Mode = "n6s";
        }

        private class PluginConfig
        {
            public int MaximumCopiesPerPlacement = DefaultMaxCopies;
            public float CloneDelay = 0.15f;
            public bool CopyDeployableInventories = true;
            public bool CopyTurretAuthorization = true;
            public bool CopyHealth = true;
            public bool CopySkins = true;
            public bool RequireAuthLevel2 = true;
            public bool IncludeDeployables = true;
            public bool LinkedDestroy = true;
            public bool LinkedUpgrade = true;
        }

        private PluginConfig config;

        protected override void LoadDefaultConfig()
        {
            config = new PluginConfig();
            SaveConfig();
        }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                config = Config.ReadObject<PluginConfig>();
                if (config == null) throw new Exception();
            }
            catch
            {
                PrintWarning("Invalid config. Creating a fresh configuration.");
                LoadDefaultConfig();
            }
        }

        protected override void SaveConfig()
        {
            Config.WriteObject(config, true);
        }

        private void Init()
        {
            permission.RegisterPermission("simplesymmetryclone.use", this);
            cmd.AddChatCommand("sym", this, nameof(ChatSymmetry));
            cmd.AddConsoleCommand("symmetry.ui", this, nameof(ConsoleUI));
            cmd.AddConsoleCommand("symmetry.toggle", this, nameof(ConsoleToggle));
            cmd.AddConsoleCommand("symmetry.set", this, nameof(ConsoleSet));
            cmd.AddConsoleCommand("symmetry.delete", this, nameof(ConsoleDelete));
            cmd.AddConsoleCommand("symmetry.mode", this, nameof(ConsoleMode));
            cmd.AddConsoleCommand("symmetry.auto", this, nameof(ConsoleAuto));
        }

        private void OnServerInitialized()
        {
            // Redraw the centre marker once per second (ddraw lasts slightly longer than the tick)
            timer.Every(1f, DrawAllCenters);
        }

        private void Unload()
        {
            foreach (BasePlayer player in BasePlayer.activePlayerList)
                DestroyUI(player);
            states.Clear();
            groups.Clear();
            centreOffsets.Clear();
        }

        // ------------------------------------------------------------------
        // Permissions / state
        // ------------------------------------------------------------------

        private bool IsAllowed(BasePlayer player)
        {
            if (player == null) return false;
            bool admin = player.net != null && player.net.connection != null && player.net.connection.authLevel >= 2;
            if (config.RequireAuthLevel2) return admin;
            return admin || permission.UserHasPermission(player.UserIDString, "simplesymmetryclone.use");
        }

        private PlayerState GetState(BasePlayer player)
        {
            PlayerState state;
            if (!states.TryGetValue(player.userID, out state))
            {
                state = new PlayerState();
                states[player.userID] = state;
            }
            return state;
        }

        // ------------------------------------------------------------------
        // Commands
        // ------------------------------------------------------------------

        private void ChatSymmetry(BasePlayer player, string command, string[] args)
        {
            if (!IsAllowed(player))
            {
                SendReply(player, "You must be a server owner (auth level 2) to use this plugin.");
                return;
            }

            PlayerState state = GetState(player);
            if (args == null || args.Length == 0)
            {
                state.UiOpen = !state.UiOpen;
                if (state.UiOpen) CreateUI(player);
                else DestroyUI(player);
                return;
            }

            string sub = args[0].ToLowerInvariant();
            if (sub == "ui")
            {
                state.UiOpen = !state.UiOpen;
                if (state.UiOpen) CreateUI(player);
                else DestroyUI(player);
                return;
            }
            else if (sub == "on") state.Enabled = true;
            else if (sub == "off") state.Enabled = false;
            else if (sub == "toggle") state.Enabled = !state.Enabled;
            else if (sub == "set") SetCenter(player);
            else if (sub == "here") SetCenterHere(player);
            else if (sub == "show")
            {
                if (!state.HasCenter) { SendReply(player, "No symmetry centre set. Use /sym set first."); return; }
                ShowCenterFor(state, 20f);
                SendReply(player, "Showing symmetry centre for 20 seconds.");
                return;
            }
            else if (sub == "delete") state.HasCenter = false;
            else if (sub == "auto") AutoDetect(player);
            else if (sub == "debug")
            {
                DebugDump(player);
                return;
            }
            else if (IsValidMode(sub)) state.Mode = sub;
            else
            {
                SendReply(player, "Usage: /sym [ui|toggle|show|set|delete|here|auto|debug|n2s|n3s|n4s|n6s|m2s|m4s]");
                return;
            }

            // Auto mode: enabling symmetry with no centre yet finds the middle of your nearest foundation layout
            if (state.Enabled && !state.HasCenter) SetCenter(player);
            if (state.Enabled && state.HasCenter) ShowCenterFor(state, 5f);

            UpdateUI(player);
            SendReply(player, "Symmetry " + (state.Enabled ? "enabled" : "disabled") + " | Mode: " + state.Mode.ToUpperInvariant());
        }

        private void ConsoleUI(ConsoleSystem.Arg arg)
        {
            BasePlayer player = arg.Player();
            if (!IsAllowed(player)) return;
            PlayerState state = GetState(player);
            state.UiOpen = !state.UiOpen;
            if (state.UiOpen) CreateUI(player);
            else DestroyUI(player);
        }

        private void ConsoleToggle(ConsoleSystem.Arg arg)
        {
            BasePlayer player = arg.Player();
            if (!IsAllowed(player)) return;
            PlayerState state = GetState(player);
            state.Enabled = !state.Enabled;
            if (state.Enabled && !state.HasCenter) SetCenter(player);
            if (state.Enabled && state.HasCenter) ShowCenterFor(state, 5f);
            UpdateUI(player);
        }

        private void ConsoleSet(ConsoleSystem.Arg arg)
        {
            BasePlayer player = arg.Player();
            if (!IsAllowed(player)) return;
            SetCenter(player);
            UpdateUI(player);
        }

        private void ConsoleDelete(ConsoleSystem.Arg arg)
        {
            BasePlayer player = arg.Player();
            if (!IsAllowed(player)) return;
            GetState(player).HasCenter = false;
            UpdateUI(player);
        }

        private void ConsoleAuto(ConsoleSystem.Arg arg)
        {
            BasePlayer player = arg.Player();
            if (!IsAllowed(player)) return;
            AutoDetect(player);
            UpdateUI(player);
        }

        private void ConsoleMode(ConsoleSystem.Arg arg)
        {
            BasePlayer player = arg.Player();
            if (!IsAllowed(player) || arg.Args == null || arg.Args.Length == 0) return;
            string mode = (arg.GetString(0, string.Empty) ?? string.Empty).ToLowerInvariant();
            if (!IsValidMode(mode)) return;
            GetState(player).Mode = mode;
            UpdateUI(player);
        }

        private bool IsValidMode(string mode)
        {
            return mode == "n2s" || mode == "n3s" || mode == "n4s" || mode == "n6s" || mode == "m2s" || mode == "m4s";
        }

        // ------------------------------------------------------------------
        // Centre setting + ESP
        // ------------------------------------------------------------------

        // /sym here : use exactly where you are standing as the centre (stand on the middle vertex of a hexagram).
        private void SetCenterHere(BasePlayer player)
        {
            PlayerState state = GetState(player);
            state.Center = player.transform.position;
            state.CenterRotation = Quaternion.Euler(0f, SnapYaw(player.eyes.rotation.eulerAngles.y), 0f);
            state.HasCenter = true;
            ShowCenterFor(state, 20f);
            SendReply(player, "Centre set to your position.");
        }

        private void ShowCenterFor(PlayerState state, float seconds)
        {
            state.ShowUntil = Time.realtimeSinceStartup + seconds;
        }

        // ------------------------------------------------------------------
        // /sym debug : print real foundation geometry (anchors, yaw, sockets) to the server console
        // ------------------------------------------------------------------

        private void DebugDump(BasePlayer player)
        {
            PlayerState state = GetState(player);
            List<BuildingBlock> nearby = new List<BuildingBlock>();
            Vis.Entities(player.transform.position, 20f, nearby, LayerMask.GetMask("Construction"));
            List<BuildingBlock> foundations = nearby.Where(IsFoundation)
                .OrderBy(b => Vector3.Distance(b.transform.position, player.transform.position))
                .ToList();

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== SimpleSymmetryClone debug ===");
            sb.AppendLine("Mode: " + state.Mode + " | Enabled: " + state.Enabled + " | HasCenter: " + state.HasCenter);
            if (state.HasCenter) sb.AppendLine("Centre: " + state.Center.ToString("F4") + " | CentreYaw: " + state.CenterRotation.eulerAngles.y.ToString("F3"));
            sb.AppendLine("Foundations within 20m: " + foundations.Count);

            foreach (BuildingBlock b in foundations)
            {
                Vector3 mid = CentreOf(b.PrefabName, b.transform.position, b.transform.rotation);
                sb.AppendLine("- " + b.PrefabName + " id=" + b.net.ID);
                sb.AppendLine("    anchor=" + b.transform.position.ToString("F4") + " yaw=" + b.transform.eulerAngles.y.ToString("F3"));
                sb.AppendLine("    middle(used)=" + mid.ToString("F4") + (state.HasCenter ? " distToCentre=" + FlatDistance(mid, state.Center).ToString("F4") : ""));
                Vector3 learned;
                if (centreOffsets.TryGetValue(b.PrefabName, out learned))
                    sb.AppendLine("    learnedOffset=" + learned.ToString("F4"));
                sb.AppendLine("    sockets: " + DumpSockets(b));
            }

            Puts(sb.ToString());
            SendReply(player, "Debug dump for " + foundations.Count + " foundations printed to the server console (and logged). Copy it from there.");
            try { LogToFile("debug", sb.ToString(), this, false); } catch { }
        }

        private string DumpSockets(BuildingBlock block)
        {
            try
            {
                object definition = GetMemberValue(block, "blockDefinition");
                if (definition == null) return "no blockDefinition";
                IEnumerable sockets = GetMemberValue(definition, "allSockets") as IEnumerable;
                if (sockets == null) return "no allSockets";

                StringBuilder sb = new StringBuilder();
                foreach (object socket in sockets)
                {
                    if (socket == null) continue;
                    object name = GetMemberValue(socket, "socketName");
                    object local = GetMemberValue(socket, "position");
                    string world = local is Vector3 ? block.transform.TransformPoint((Vector3)local).ToString("F4") : "?";
                    sb.Append("[" + name + " local=" + (local is Vector3 ? ((Vector3)local).ToString("F4") : "?") + " world=" + world + "] ");
                }
                return sb.Length == 0 ? "none" : sb.ToString();
            }
            catch (Exception ex)
            {
                return "error: " + ex.Message;
            }
        }

        // Reads a public/non-public field or property by name, searching base types too
        private object GetMemberValue(object target, string name)
        {
            if (target == null) return null;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type type = target.GetType();
            while (type != null)
            {
                FieldInfo field = type.GetField(name, flags | BindingFlags.DeclaredOnly);
                if (field != null) return field.GetValue(target);
                PropertyInfo property = type.GetProperty(name, flags | BindingFlags.DeclaredOnly);
                if (property != null && property.CanRead && property.GetIndexParameters().Length == 0) return property.GetValue(target, null);
                type = type.BaseType;
            }
            return null;
        }

        // Snap to 30 degrees so axes line up with triangle/hex foundations
        private float SnapYaw(float yaw)
        {
            return Mathf.Round(yaw / 30f) * 30f;
        }

        // silent = automatic detection after placing a foundation (no chat spam, never changes the selected mode)
        private void SetCenter(BasePlayer player, bool silent = false, Vector3? aimAt = null)
        {
            if (player == null) return;

            RaycastHit hit;
            int mask = LayerMask.GetMask("Construction");
            // Aim point: given position, else what you're looking at, else your own position
            Vector3 aim = aimAt ?? (Physics.Raycast(player.eyes.HeadRay(), out hit, 200f, mask) ? hit.point : player.transform.position);

            List<BuildingBlock> nearby = new List<BuildingBlock>();
            Vis.Entities(aim, DetectRadius, nearby, mask);
            List<BuildingBlock> foundations = nearby.Where(IsFoundation)
                .Where(b => b.OwnerID == player.userID || b.OwnerID == 0UL)
                .ToList();

            if (foundations.Count < 2)
            {
                if (!silent) SendReply(player, "Need at least 2 of your foundations to detect the centre. For a single piece, stand on the exact centre and use /sym here.");
                return;
            }

            BuildingBlock seed = foundations.OrderBy(b => Vector3.Distance(b.transform.position, aim)).FirstOrDefault();
            if (seed == null)
            {
                if (!silent) SendReply(player, "Could not identify the foundation you are aiming at.");
                return;
            }

            List<BuildingBlock> cluster = GetConnectedFoundationCluster(seed, foundations);
            if (cluster.Count < 2)
            {
                if (!silent) SendReply(player, "Not enough connected foundations were found for automatic detection.");
                return;
            }

            PlayerState state = GetState(player);
            Quaternion yaw = Quaternion.Euler(0f, seed.transform.eulerAngles.y, 0f);

            // Selected mode first. A manual Set may also try the other modes so the layout decides the mode too;
            // automatic detection never switches mode (a half-built hexagon would otherwise look like a 3-sided shape).
            List<string> modes = new List<string> { state.Mode };
            if (!silent)
                foreach (string m in new[] { "n6s", "n4s", "n3s", "n2s" })
                    if (!modes.Contains(m)) modes.Add(m);

            // Learn where the true middle of each foundation type is (triangle anchors are off-centre)
            foreach (IGrouping<string, BuildingBlock> group in cluster.GroupBy(b => b.PrefabName))
            {
                if (centreOffsets.ContainsKey(group.Key)) continue;
                Vector3 learned;
                if (LearnCentreOffset(group.ToList(), modes, yaw, out learned))
                {
                    centreOffsets[group.Key] = learned;
                    Puts("Learned piece-centre offset for " + group.Key + ": " + learned);
                }
            }

            // Build candidate centres: piece middles, midpoints of neighbours, centroids around the aim point, whole-cluster centroid
            List<Vector3> pts = cluster.Select(b => CentreOf(b.PrefabName, b.transform.position, b.transform.rotation)).ToList();
            List<Vector3> candidates = new List<Vector3>();
            candidates.AddRange(pts);
            for (int i = 0; i < pts.Count; i++)
                for (int j = i + 1; j < pts.Count; j++)
                    if (FlatDistance(pts[i], pts[j]) <= 4.6f)
                        candidates.Add((pts[i] + pts[j]) * 0.5f);
            foreach (float r in new[] { 2.0f, 3.0f, 4.0f, 5.0f })
            {
                List<Vector3> around = pts.Where(p => FlatDistance(p, aim) <= r).ToList();
                if (around.Count > 0) candidates.Add(Average(around));
            }
            candidates.Add(Average(pts));

            const float MatchTolerance = 0.25f;
            Vector3? best = null;
            string bestMode = null;
            foreach (string mode in modes)
            {
                PlayerState probe = new PlayerState { Mode = mode, CenterRotation = yaw, HasCenter = true };
                bool found = false;
                Vector3 pick = Vector3.zero;

                // A rotationally symmetric set of pieces has its centroid exactly on the centre of rotation,
                // so for the normal modes use that instead of a nearby "close enough" candidate.
                if (mode.StartsWith("n"))
                {
                    probe.Center = Average(pts);
                    if (WorstMismatch(pts, probe) <= MatchTolerance) { pick = probe.Center; found = true; }
                }

                // Otherwise (mirror modes, or extra non-symmetric pieces) take the candidate that fits best,
                // using distance to the aim point only to break ties.
                if (!found)
                {
                    float bestScore = float.MaxValue;
                    float bestDist = float.MaxValue;
                    foreach (Vector3 candidate in candidates)
                    {
                        probe.Center = candidate;
                        float score = WorstMismatch(pts, probe);
                        if (score > MatchTolerance) continue;
                        float d = FlatDistance(candidate, aim);
                        if (score < bestScore - 0.02f || (Mathf.Abs(score - bestScore) <= 0.02f && d < bestDist))
                        {
                            bestScore = score;
                            bestDist = d;
                            pick = candidate;
                            found = true;
                        }
                    }
                }

                if (found) { best = pick; bestMode = mode; break; }
            }

            if (!best.HasValue)
            {
                // Report why, so a failed match is visible instead of silent
                PlayerState diag = new PlayerState { Mode = state.Mode, CenterRotation = yaw, Center = Average(pts), HasCenter = true };
                float off = WorstMismatch(pts, diag);
                string why = cluster.Count + " connected foundations found, closest fit to " + state.Mode.ToUpperInvariant() +
                             " is off by " + off.ToString("0.00") + "m";
                if (silent)
                    SendReply(player, "Symmetry waiting: " + why + ". Keep building the shape.");
                else
                    SendReply(player, "No centre fits: " + why + ". Finish the shape, or stand on the exact centre and use /sym here.");
                Puts("Detection failed for " + player.displayName + ": " + why);
                return;
            }

            state.Center = best.Value;
            state.CenterRotation = yaw;
            state.Mode = bestMode;
            state.HasCenter = true;
            ShowCenterFor(state, 20f);
            SendReply(player, "Symmetry centre found automatically (" + state.Mode.ToUpperInvariant() + ", " + cluster.Count + " foundations matched).");
            UpdateUI(player);
        }

        private float FlatDistance(Vector3 a, Vector3 b)
        {
            a.y = 0f;
            b.y = 0f;
            return Vector3.Distance(a, b);
        }

        private Vector3 Average(List<Vector3> points)
        {
            Vector3 sum = Vector3.zero;
            foreach (Vector3 p in points) sum += p;
            return sum / points.Count;
        }

        // True middle of a piece = anchor + offset rotated into the piece's own frame (offset is zero until learned)
        private Vector3 CentreOf(string prefab, Vector3 position, Quaternion rotation)
        {
            Vector3 offset;
            if (prefab == null || !centreOffsets.TryGetValue(prefab, out offset)) return position;
            return position + rotation * offset;
        }

        // Score a candidate offset: piece middles must form a symmetric shape for the mode (0 = perfect), and must not collapse onto each other
        private float OffsetScore(Vector3 offset, List<Vector3> anchors, List<Quaternion> rotations, PlayerState probe)
        {
            List<Vector3> middles = new List<Vector3>(anchors.Count);
            for (int i = 0; i < anchors.Count; i++)
                middles.Add(anchors[i] + rotations[i] * offset);

            for (int i = 0; i < middles.Count; i++)
                for (int j = i + 1; j < middles.Count; j++)
                    if (FlatDistance(middles[i], middles[j]) < 1.0f) return float.MaxValue;

            probe.Center = Average(middles);
            return WorstMismatch(middles, probe);
        }

        // Search for the anchor-to-middle offset that makes a complete shape symmetric. Only learns from a full ring (>= 3 sides).
        private bool LearnCentreOffset(List<BuildingBlock> blocks, List<string> modes, Quaternion yaw, out Vector3 offset)
        {
            offset = Vector3.zero;
            if (blocks.Count < 3 || blocks.Count > 40) return false;

            List<Vector3> anchors = blocks.Select(b => b.transform.position).ToList();
            List<Quaternion> rotations = blocks.Select(b => b.transform.rotation).ToList();

            foreach (string mode in modes)
            {
                if (!mode.StartsWith("n")) continue;
                int sides = int.Parse(mode.Substring(1, 1));
                if (sides < 3 || blocks.Count < sides) continue;

                PlayerState probe = new PlayerState { Mode = mode, CenterRotation = yaw, HasCenter = true };

                // Pieces anchored at their middle (e.g. squares) need no offset
                if (OffsetScore(Vector3.zero, anchors, rotations, probe) <= 0.15f)
                {
                    offset = Vector3.zero;
                    return true;
                }

                float bestScore = float.MaxValue;
                Vector3 best = Vector3.zero;
                for (float x = -2.5f; x <= 2.501f; x += 0.1f)
                {
                    for (float z = -2.5f; z <= 2.501f; z += 0.1f)
                    {
                        Vector3 o = new Vector3(x, 0f, z);
                        float score = OffsetScore(o, anchors, rotations, probe);
                        if (score < bestScore) { bestScore = score; best = o; }
                    }
                }

                // Refine: shrinking pattern search down to sub-millimetre steps, so the learned offset is accurate
                float stepSize = 0.1f;
                for (int guard = 0; guard < 600 && stepSize > 0.0005f; guard++)
                {
                    bool improved = false;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            if (dx == 0 && dz == 0) continue;
                            Vector3 o = new Vector3(best.x + dx * stepSize, 0f, best.z + dz * stepSize);
                            float score = OffsetScore(o, anchors, rotations, probe);
                            if (score < bestScore - 0.00001f) { bestScore = score; best = o; improved = true; }
                        }
                    }
                    if (!improved) stepSize *= 0.5f;
                }

                // Only trust a near-perfect fit (a loose fit is what put the centre off before)
                if (bestScore <= 0.08f)
                {
                    offset = best;
                    return true;
                }
            }
            return false;
        }

        // Largest distance from any transformed foundation to its nearest real foundation (0 = perfect symmetry)
        private float WorstMismatch(List<Vector3> pts, PlayerState probe)
        {
            float worst = 0f;
            foreach (Vector3 p in pts)
            {
                foreach (TransformResult t in GetTransforms(p, Quaternion.identity, probe))
                {
                    float nearest = float.MaxValue;
                    foreach (Vector3 other in pts)
                        nearest = Mathf.Min(nearest, FlatDistance(t.Position, other));
                    worst = Mathf.Max(worst, nearest);
                }
            }
            return worst;
        }

        // True when every foundation, transformed by the current mode about the probe centre, lands on another foundation
        private bool LayoutIsSymmetric(List<Vector3> pts, PlayerState probe)
        {
            const float tolerance = 0.5f;
            foreach (Vector3 p in pts)
            {
                foreach (TransformResult t in GetTransforms(p, Quaternion.identity, probe))
                {
                    bool found = false;
                    foreach (Vector3 other in pts)
                    {
                        if (FlatDistance(t.Position, other) <= tolerance) { found = true; break; }
                    }
                    if (!found) return false;
                }
            }
            return true;
        }

        private void DrawAllCenters()
        {
            foreach (KeyValuePair<ulong, PlayerState> kv in states)
            {
                PlayerState s = kv.Value;
                if (!s.HasCenter) continue; // marker stays on for as long as a centre exists
                BasePlayer p = BasePlayer.FindByID(kv.Key);
                if (p == null || !p.IsConnected || !IsAllowed(p)) continue;
                DrawCenter(p, s);
            }
        }

        private void DrawCenter(BasePlayer p, PlayerState s)
        {
            const float dur = 1.1f;
            const float len = 14f;
            Vector3 c = s.Center;
            Color active = s.Enabled ? Color.green : Color.red;

            p.SendConsoleCommand("ddraw.sphere", dur, active, c, 0.5f);
            p.SendConsoleCommand("ddraw.line", dur, active, c, c + Vector3.up * 8f);
            p.SendConsoleCommand("ddraw.text", dur, Color.white, c + Vector3.up * 8.5f,
                "<size=18>SYMMETRY " + s.Mode.ToUpperInvariant() + (s.Enabled ? " ON" : " OFF") + "</size>");

            bool mirror = s.Mode.StartsWith("m");
            int sides = int.Parse(s.Mode.Substring(1, 1));

            if (!mirror)
            {
                float step = 360f / sides;
                for (int i = 0; i < sides; i++)
                {
                    Vector3 dir = s.CenterRotation * Quaternion.Euler(0f, step * i, 0f) * Vector3.forward;
                    p.SendConsoleCommand("ddraw.line", dur, i == 0 ? Color.yellow : Color.cyan, c, c + dir * len);
                }
            }
            else
            {
                // Mirror planes: draw the axis lines lying in each plane
                Vector3 right = s.CenterRotation * Vector3.right;
                Vector3 fwd = s.CenterRotation * Vector3.forward;
                p.SendConsoleCommand("ddraw.line", dur, Color.magenta, c - right * len, c + right * len);
                if (sides == 4)
                    p.SendConsoleCommand("ddraw.line", dur, Color.magenta, c - fwd * len, c + fwd * len);
            }
        }

        // ------------------------------------------------------------------
        // Detection
        // ------------------------------------------------------------------

        private bool IsFoundation(BuildingBlock block)
        {
            if (block == null) return false;
            string prefab = (block.PrefabName ?? string.Empty).ToLowerInvariant();
            return prefab.Contains("foundation");
        }

        private List<BuildingBlock> GetConnectedFoundationCluster(BuildingBlock seed, List<BuildingBlock> candidates)
        {
            List<BuildingBlock> cluster = new List<BuildingBlock>();
            Queue<BuildingBlock> queue = new Queue<BuildingBlock>();
            HashSet<BuildingBlock> visited = new HashSet<BuildingBlock>();
            queue.Enqueue(seed);
            visited.Add(seed);

            const float linkDistance = 4.6f;
            while (queue.Count > 0)
            {
                BuildingBlock current = queue.Dequeue();
                cluster.Add(current);
                foreach (BuildingBlock candidate in candidates)
                {
                    if (candidate == null || visited.Contains(candidate)) continue;
                    Vector3 a = current.transform.position;
                    Vector3 b = candidate.transform.position;
                    a.y = 0f;
                    b.y = 0f;
                    if (Vector3.Distance(a, b) > linkDistance) continue;
                    visited.Add(candidate);
                    queue.Enqueue(candidate);
                }
            }
            return cluster;
        }

        private void AutoDetect(BasePlayer player)
        {
            PlayerState state = GetState(player);
            if (!state.HasCenter)
            {
                SendReply(player, "Press Set Symmetry while aiming at one of your foundations first.");
                return;
            }

            List<BuildingBlock> nearby = new List<BuildingBlock>();
            Vis.Entities(state.Center, DetectRadius, nearby, LayerMask.GetMask("Construction"));
            List<BuildingBlock> foundations = nearby.Where(IsFoundation)
                .Where(b => b.OwnerID == player.userID).ToList();
            if (foundations.Count < 2)
            {
                SendReply(player, "Not enough owned foundations found for automatic detection.");
                return;
            }
            BuildingBlock seed = foundations.OrderBy(b => Vector3.Distance(b.transform.position, state.Center)).FirstOrDefault();
            List<BuildingBlock> cluster = seed == null ? foundations : GetConnectedFoundationCluster(seed, foundations);
            AutoDetect(player, cluster);
        }

        private void AutoDetect(BasePlayer player, List<BuildingBlock> foundations)
        {
            if (foundations == null || foundations.Count < 2)
            {
                SendReply(player, "Not enough foundations to detect symmetry.");
                return;
            }

            PlayerState state = GetState(player);
            List<Vector3> localPositions = foundations
                .Where(b => b != null)
                .Select(b => Quaternion.Inverse(state.CenterRotation) * (CentreOf(b.PrefabName, b.transform.position, b.transform.rotation) - state.Center))
                .Select(v => new Vector3(v.x, 0f, v.z))
                .ToList();

            int[] candidates = { 6, 4, 3, 2 };
            int detected = 0;
            const float tolerance = 0.65f;

            foreach (int sides in candidates)
            {
                bool matches = true;
                float step = 360f / sides;
                for (int turn = 1; turn < sides && matches; turn++)
                {
                    Quaternion rotation = Quaternion.Euler(0f, step * turn, 0f);
                    foreach (Vector3 position in localPositions)
                    {
                        Vector3 rotated = rotation * position;
                        float nearest = float.MaxValue;
                        foreach (Vector3 other in localPositions)
                        {
                            float distance = Vector3.Distance(rotated, other);
                            if (distance < nearest) nearest = distance;
                        }
                        if (nearest > tolerance)
                        {
                            matches = false;
                            break;
                        }
                    }
                }

                if (matches)
                {
                    detected = sides;
                    break;
                }
            }

            if (detected == 0)
            {
                // Do NOT silently change the mode any more - that caused misaligned 4-way copies.
                SendReply(player, "Layout not symmetric enough to auto-detect. Mode left as " + state.Mode.ToUpperInvariant() + ". Check the centre marker and pick a mode with the arrows.");
                return;
            }

            state.Mode = "n" + detected + "s";
            SendReply(player, "Auto-detected: " + (detected == 2 ? "Normal 2-Sided" : detected == 3 ? "Normal 3-Sided" : detected == 4 ? "Normal 4-Sided" : "Normal 6-Sided") + ".");
        }

        // ------------------------------------------------------------------
        // UI
        // ------------------------------------------------------------------

        private void CreateUI(BasePlayer player)
        {
            if (player == null || !IsAllowed(player)) return;
            DestroyUI(player);
            PlayerState state = GetState(player);
            CuiElementContainer ui = new CuiElementContainer();

            ui.Add(new CuiPanel
            {
                Image = { Color = "0.055 0.065 0.075 0.96" },
                RectTransform = { AnchorMin = "0.5 0.5", AnchorMax = "0.5 0.5", OffsetMin = "-390 -205", OffsetMax = "390 205" },
                CursorEnabled = true
            }, "Overlay", UiName);

            AddLabel(ui, UiName, "SIMPLE SYMMETRY", 22, "0.03 0.87", "0.64 0.98", TextAnchor.MiddleLeft, "0.92 0.95 1 1");
            AddLabel(ui, UiName, "ADMIN BUILD CONTROL", 11, "0.03 0.81", "0.64 0.88", TextAnchor.MiddleLeft, "0.35 0.72 1 1");
            AddLabel(ui, UiName, state.Enabled ? "SYMMETRY ACTIVE" : "SYMMETRY DISABLED", 15, "0.66 0.88", "0.97 0.97", TextAnchor.MiddleRight, state.Enabled ? "0.2 1 0.55 1" : "1 0.35 0.3 1");

            AddHexDiagram(ui, state);
            AddButton(ui, UiName, "Set Symmetry", "symmetry.set", "0.70 0.66", "0.96 0.82", "0.12 0.15 0.19 1");
            AddButton(ui, UiName, state.Enabled ? "Disable Symmetry" : "Toggle Symmetry", "symmetry.toggle", "0.70 0.43", "0.96 0.61", state.Enabled ? "0.32 0.12 0.13 1" : "0.08 0.23 0.18 1");
            AddButton(ui, UiName, "Delete Symmetry", "symmetry.delete", "0.70 0.20", "0.96 0.38", "0.25 0.13 0.13 1");

            AddButton(ui, UiName, "RESCAN", "symmetry.auto", "0.04 0.08", "0.22 0.17", "0.08 0.22 0.34 1");
            AddButton(ui, UiName, "<", "symmetry.mode " + PreviousMode(state.Mode), "0.26 0.08", "0.34 0.17", "0.12 0.15 0.19 1");
            AddLabel(ui, UiName, "MODE  " + state.Mode.ToUpperInvariant(), 14, "0.35 0.08", "0.61 0.17", TextAnchor.MiddleCenter, "1 0.82 0.25 1");
            AddButton(ui, UiName, ">", "symmetry.mode " + NextMode(state.Mode), "0.62 0.08", "0.70 0.17", "0.12 0.15 0.19 1");
            AddButton(ui, UiName, "CLOSE", "symmetry.ui", "0.82 0.04", "0.96 0.13", "0.18 0.19 0.22 1");

            AddLabel(ui, UiName, state.HasCenter ? "CENTRE: SET" : "CENTRE: NOT SET", 11, "0.04 0.015", "0.45 0.065", TextAnchor.MiddleLeft, state.HasCenter ? "0.2 1 0.55 1" : "1 0.65 0.2 1");
            AddLabel(ui, UiName, "Copies per placement: " + Mathf.Clamp(config.MaximumCopiesPerPlacement, 1, 12), 10, "0.48 0.015", "0.96 0.065", TextAnchor.MiddleRight, "0.65 0.7 0.75 1");

            CuiHelper.AddUi(player, ui);
        }

        private void AddHexDiagram(CuiElementContainer ui, PlayerState state)
        {
            ui.Add(new CuiPanel
            {
                Image = { Color = "0.12 0.14 0.16 1" },
                RectTransform = { AnchorMin = "0.04 0.22", AnchorMax = "0.66 0.78" }
            }, UiName, UiName + ".Diagram");

            int sides = int.Parse(state.Mode.Substring(1, 1));
            bool mirror = state.Mode.StartsWith("m");
            string title = (mirror ? "MIRROR " : "NORMAL ") + sides + " SIDED";
            AddLabel(ui, UiName + ".Diagram", title, 20, "0.18 0.40", "0.82 0.60", TextAnchor.MiddleCenter, "1 1 1 1");

            float[,] positions;
            if (sides == 2)
                positions = new float[,] { { 0.50f, 0.88f }, { 0.50f, 0.12f } };
            else if (sides == 3)
                positions = new float[,] { { 0.50f, 0.88f }, { 0.86f, 0.24f }, { 0.14f, 0.24f } };
            else if (sides == 4)
                positions = new float[,] { { 0.50f, 0.88f }, { 0.88f, 0.50f }, { 0.50f, 0.12f }, { 0.12f, 0.50f } };
            else
                positions = new float[,] { { 0.50f, 0.92f }, { 0.85f, 0.70f }, { 0.85f, 0.30f }, { 0.50f, 0.08f }, { 0.15f, 0.30f }, { 0.15f, 0.70f } };

            for (int i = 0; i < sides; i++)
            {
                float x = positions[i, 0];
                float y = positions[i, 1];
                ui.Add(new CuiPanel
                {
                    Image = { Color = "0.03 0.39 0.98 1" },
                    RectTransform = { AnchorMin = (x - 0.075f) + " " + (y - 0.035f), AnchorMax = (x + 0.075f) + " " + (y + 0.035f) }
                }, UiName + ".Diagram");
            }

            AddLabel(ui, UiName + ".Diagram", mirror ? "REFLECTED BUILD PIECES" : "ROTATED BUILD PIECES", 11,
                "0.20 0.18", "0.80 0.30", TextAnchor.MiddleCenter, "0.65 0.72 0.80 1");
        }

        private void AddLabel(CuiElementContainer ui, string parent, string text, int size, string min, string max, TextAnchor align, string color)
        {
            ui.Add(new CuiLabel
            {
                Text = { Text = text, FontSize = size, Align = align, Color = color },
                RectTransform = { AnchorMin = min, AnchorMax = max }
            }, parent);
        }

        private void AddButton(CuiElementContainer ui, string parent, string label, string command, string min, string max, string color)
        {
            ui.Add(new CuiButton
            {
                Button = { Command = command, Color = color },
                Text = { Text = label, FontSize = 14, Align = TextAnchor.MiddleCenter, Color = "1 1 1 1" },
                RectTransform = { AnchorMin = min, AnchorMax = max }
            }, parent);
        }

        private string PreviousMode(string mode)
        {
            string[] modes = { "n2s", "n3s", "n4s", "n6s", "m2s", "m4s" };
            int index = Array.IndexOf(modes, mode);
            return modes[(index + modes.Length - 1) % modes.Length];
        }

        private string NextMode(string mode)
        {
            string[] modes = { "n2s", "n3s", "n4s", "n6s", "m2s", "m4s" };
            int index = Array.IndexOf(modes, mode);
            return modes[(index + 1) % modes.Length];
        }

        private void UpdateUI(BasePlayer player)
        {
            if (player == null) return;
            PlayerState state = GetState(player);
            if (state.UiOpen) CreateUI(player);
        }

        private void DestroyUI(BasePlayer player)
        {
            if (player != null) CuiHelper.DestroyUi(player, UiName);
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (player == null) return;
            DestroyUI(player);
            states.Remove(player.userID);
        }

        // ------------------------------------------------------------------
        // Placement cloning
        // ------------------------------------------------------------------

        private void OnEntityBuilt(Planner planner, GameObject gameObject)
        {
            if (planner == null || gameObject == null) return;
            BasePlayer player = planner.GetOwnerPlayer();
            BaseEntity entity = gameObject.ToBaseEntity();
            if (!IsAllowed(player) || entity == null) return;

            PlayerState state = GetState(player);

            // Foundations first: with symmetry on and no centre yet, work the centre out as soon as the shape fits the mode
            BuildingBlock placedBlock = entity as BuildingBlock;
            if (state.Enabled && !state.HasCenter && placedBlock != null && IsFoundation(placedBlock))
            {
                Vector3 placedAt = entity.transform.position;
                timer.Once(0.3f, () =>
                {
                    if (player != null && player.IsConnected && state.Enabled && !state.HasCenter)
                        SetCenter(player, true, placedAt);
                });
                return;
            }

            if (!state.Enabled || !state.HasCenter) return;
            if (entity.OwnerID != 0UL && entity.OwnerID != player.userID) return;
            if (!IsSupportedEntity(entity)) return;
            if (groups.ContainsKey(entity)) return; // already part of a group (is a clone)

            Vector3 sourcePosition = entity.transform.position;
            Quaternion sourceRotation = entity.transform.rotation;
            string prefab = entity.PrefabName;
            ulong skin = entity.skinID;
            float health = entity.Health();
            BuildingBlock sourceBlock = entity as BuildingBlock;
            BuildingGrade.Enum? grade = sourceBlock == null ? (BuildingGrade.Enum?)null : sourceBlock.grade;

            timer.Once(Mathf.Clamp(config.CloneDelay, 0.05f, 2f), () =>
            {
                if (entity == null || entity.IsDestroyed || player == null || !player.IsConnected) return;
                CreateSymmetryCopies(player, entity, prefab, sourcePosition, sourceRotation, skin, health, grade, state);
            });
        }

        private bool IsSupportedEntity(BaseEntity entity)
        {
            if (entity == null) return false;
            if (entity is BuildingBlock || entity is Door) return true;
            if (!config.IncludeDeployables) return false;
            string name = (entity.PrefabName ?? "").ToLowerInvariant();
            return name.Contains("autoturret") || name.Contains("flameturret") ||
                   name.Contains("guntrap") || name.Contains("shotguntrap") ||
                   name.Contains("landmine") || name.Contains("beartrap") ||
                   name.Contains("wall.external") || name.Contains("window.bars") ||
                   name.Contains("door.hinged") || name.Contains("door.double") ||
                   name.Contains("wall.frame.garagedoor") || name.Contains("storage") ||
                   name.Contains("box") || name.Contains("furnace") ||
                   name.Contains("researchtable") || name.Contains("workbench") ||
                   name.Contains("sleepingbag") || name.Contains("vendingmachine") ||
                   name.Contains("light") || name.Contains("switch") ||
                   name.Contains("generator") || name.Contains("sam_site") ||
                   name.Contains("turret");
        }

        // True if a piece with the same prefab already sits at this spot
        private bool AlreadyThere(Vector3 position, Quaternion rotation, string prefab)
        {
            Vector3 centre = CentreOf(prefab, position, rotation);
            List<BaseEntity> found = new List<BaseEntity>();
            Vis.Entities(centre, 1.0f, found);
            return found.Any(e => e != null && !e.IsDestroyed && e.PrefabName == prefab &&
                                  Vector3.Distance(CentreOf(prefab, e.transform.position, e.transform.rotation), centre) < 0.3f); // full 3D distance: a half wall stacked above another is NOT a duplicate
        }

        private void CreateSymmetryCopies(BasePlayer player, BaseEntity source, string prefab, Vector3 sourcePosition,
            Quaternion sourceRotation, ulong skin, float health, BuildingGrade.Enum? grade, PlayerState state)
        {
            if (source == null || source.IsDestroyed || string.IsNullOrEmpty(prefab)) return;

            // Read grade and skin from the source as it is NOW (a skin can be applied just after placement)
            skin = source.skinID;
            BuildingBlock liveSource = source as BuildingBlock;
            if (liveSource != null) grade = liveSource.grade;

            List<TransformResult> results = GetTransforms(sourcePosition, sourceRotation, state);
            int made = 0;
            int max = Mathf.Clamp(config.MaximumCopiesPerPlacement, 1, 12);

            Group group = new Group();
            group.Members.Add(source);

            foreach (TransformResult result in results)
            {
                if (made >= max) break;
                if (Vector3.Distance(CentreOf(prefab, result.Position, result.Rotation), CentreOf(prefab, sourcePosition, sourceRotation)) < 0.1f) continue; // lands on the source
                if (AlreadyThere(result.Position, result.Rotation, prefab)) continue;                                                                    // lands on an existing piece

                BaseEntity copy = GameManager.server.CreateEntity(prefab, result.Position, result.Rotation, true);
                if (copy == null) continue;

                copy.OwnerID = player.userID;
                if (config.CopySkins) copy.skinID = skin;
                copy.Spawn();

                if (config.CopyHealth && health > 0f)
                {
                    BaseCombatEntity combat = copy as BaseCombatEntity;
                    if (combat != null) combat.SetHealth(Mathf.Min(health, combat.MaxHealth()));
                }

                BuildingBlock newBlock = copy as BuildingBlock;
                if (newBlock != null && grade.HasValue)
                    ApplyGradeAndSkin(newBlock, grade.Value, config.CopySkins ? skin : 0UL);

                BaseEntity copyRef = copy;
                if (config.CopyDeployableInventories)
                    timer.Once(0.1f, () => CopyEntityInventory(source, copyRef));

                if (config.CopyTurretAuthorization)
                    timer.Once(0.1f, () => CopyAuthorization(source, copyRef));

                copy.SendNetworkUpdateImmediate();
                group.Members.Add(copy);
                made++;
            }

            if (group.Members.Count > 1)
            {
                foreach (BaseEntity member in group.Members)
                    groups[member] = group;
            }
        }

        private class TransformResult
        {
            public Vector3 Position;
            public Quaternion Rotation;
        }

        private List<TransformResult> GetTransforms(Vector3 sourcePosition, Quaternion sourceRotation, PlayerState state)
        {
            List<TransformResult> output = new List<TransformResult>();
            Quaternion inverse = Quaternion.Inverse(state.CenterRotation);
            Vector3 localPosition = inverse * (sourcePosition - state.Center);
            Quaternion localRotation = inverse * sourceRotation;
            bool mirror = state.Mode.StartsWith("m");
            int sides = int.Parse(state.Mode.Substring(1, 1));

            if (!mirror)
            {
                float step = 360f / sides;
                for (int i = 1; i < sides; i++)
                {
                    Quaternion turn = Quaternion.Euler(0f, step * i, 0f);
                    output.Add(new TransformResult
                    {
                        Position = state.Center + state.CenterRotation * (turn * localPosition),
                        Rotation = state.CenterRotation * turn * localRotation
                    });
                }
            }
            else
            {
                // m2s = one mirror plane. m4s = two planes + the 180 degree rotation (so 3 copies, 4 total).
                Vector3[] normals = sides == 2
                    ? new[] { Vector3.forward }
                    : new[] { Vector3.forward, Vector3.right };

                foreach (Vector3 normal in normals)
                {
                    Vector3 mirroredPosition = Vector3.Reflect(localPosition, normal);
                    Vector3 forward = Vector3.Reflect(localRotation * Vector3.forward, normal);
                    Vector3 up = Vector3.Reflect(localRotation * Vector3.up, normal);
                    if (forward.sqrMagnitude < 0.001f || up.sqrMagnitude < 0.001f) continue;
                    Quaternion mirroredRotation = Quaternion.LookRotation(forward, up);
                    output.Add(new TransformResult
                    {
                        Position = state.Center + state.CenterRotation * mirroredPosition,
                        Rotation = state.CenterRotation * mirroredRotation
                    });
                }

                if (sides == 4)
                {
                    Quaternion half = Quaternion.Euler(0f, 180f, 0f);
                    output.Add(new TransformResult
                    {
                        Position = state.Center + state.CenterRotation * (half * localPosition),
                        Rotation = state.CenterRotation * half * localRotation
                    });
                }
            }

            return output;
        }

        // ------------------------------------------------------------------
        // Linked destruction (entkill / damage / demolish) and linked upgrades
        // ------------------------------------------------------------------

        private void OnEntityKill(BaseNetworkable networkable)
        {
            if (!config.LinkedDestroy) return;
            BaseEntity entity = networkable as BaseEntity;
            if (entity == null) return;

            Group group;
            if (!groups.TryGetValue(entity, out group)) return;

            // Detach everyone first so the follow-up kills don't re-trigger this hook.
            groups.Remove(entity);
            group.Members.Remove(entity);

            List<BaseEntity> others = group.Members.Where(m => m != null && !m.IsDestroyed).ToList();
            foreach (BaseEntity other in others)
                groups.Remove(other);
            group.Members.Clear();

            if (others.Count == 0) return;

            NextTick(() =>
            {
                foreach (BaseEntity other in others)
                    if (other != null && !other.IsDestroyed) other.Kill();
            });
        }

        // Oxide calls one of these two depending on the Rust version (newer builds pass the building skin too)
        private object OnStructureUpgrade(BuildingBlock block, BasePlayer player, BuildingGrade.Enum grade)
        {
            LinkUpgrade(block, player);
            return null;
        }

        private object OnStructureUpgrade(BuildingBlock block, BasePlayer player, BuildingGrade.Enum grade, ulong skin)
        {
            LinkUpgrade(block, player);
            return null;
        }

        // Once the upgrade has finished, copy the source's real grade AND building skin onto every linked piece
        private void LinkUpgrade(BuildingBlock block, BasePlayer player)
        {
            if (!config.LinkedUpgrade || block == null || !IsAllowed(player)) return;

            Group group;
            if (!groups.TryGetValue(block, out group)) return;

            List<BuildingBlock> others = group.Members
                .Select(m => m as BuildingBlock)
                .Where(b => b != null && !b.IsDestroyed && b != block)
                .ToList();

            timer.Once(0.3f, () =>
            {
                if (block == null || block.IsDestroyed) return;
                BuildingGrade.Enum grade = block.grade;
                ulong skin = config.CopySkins ? block.skinID : 0UL;
                foreach (BuildingBlock other in others)
                {
                    if (other == null || other.IsDestroyed) continue;
                    if (other.grade == grade && other.skinID == skin) continue;
                    ApplyGradeAndSkin(other, grade, skin);
                }
            });
        }

        // Sets grade and building skin together. Setting the grade on its own resets the skin, which is why skins were lost.
        private void ApplyGradeAndSkin(BuildingBlock block, BuildingGrade.Enum grade, ulong skin)
        {
            if (block == null || block.IsDestroyed) return;

            bool applied = false;
            try
            {
                MethodInfo method = typeof(BuildingBlock).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .FirstOrDefault(m => m.Name == "ChangeGradeAndSkin");
                if (method != null)
                {
                    ParameterInfo[] parameters = method.GetParameters();
                    object[] args = new object[parameters.Length];
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        Type t = parameters[i].ParameterType;
                        if (t == typeof(BuildingGrade.Enum)) args[i] = grade;
                        else if (t == typeof(ulong)) args[i] = skin;
                        else if (t == typeof(bool)) args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : true;
                        else args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
                    }
                    method.Invoke(block, args);
                    applied = true;
                }
            }
            catch (Exception ex)
            {
                PrintWarning("ChangeGradeAndSkin failed, using fallback: " + ex.Message);
            }

            if (!applied)
            {
                // Fallback for builds without that method: set the grade first, then the skin, then refresh
                block.SetGrade(grade);
                block.skinID = skin;
                try
                {
                    MethodInfo refresh = typeof(BuildingBlock).GetMethod("UpdateSkin", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                    if (refresh != null) refresh.Invoke(block, null);
                }
                catch { }
            }

            block.health = block.MaxHealth();
            block.SendNetworkUpdateImmediate();
        }

        // ------------------------------------------------------------------
        // Inventory / authorization copying
        // ------------------------------------------------------------------

        private void CopyEntityInventory(BaseEntity source, BaseEntity target)
        {
            if (source == null || target == null || source.IsDestroyed || target.IsDestroyed) return;
            ItemContainer sourceContainer = FindItemContainer(source);
            ItemContainer targetContainer = FindItemContainer(target);
            if (sourceContainer == null || targetContainer == null) return;

            foreach (Item item in sourceContainer.itemList.ToArray())
            {
                if (item == null || item.info == null) continue;
                Item duplicate = ItemManager.Create(item.info, item.amount, item.skin);
                if (duplicate == null) continue;
                duplicate.condition = item.condition;
                if (!duplicate.MoveToContainer(targetContainer))
                    duplicate.Remove();
            }
            target.SendNetworkUpdateImmediate();
        }

        private ItemContainer FindItemContainer(BaseEntity entity)
        {
            Type type = entity.GetType();
            while (type != null)
            {
                FieldInfo[] fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                foreach (FieldInfo field in fields)
                {
                    if (!typeof(ItemContainer).IsAssignableFrom(field.FieldType)) continue;
                    try
                    {
                        ItemContainer container = field.GetValue(entity) as ItemContainer;
                        if (container != null) return container;
                    }
                    catch { }
                }

                PropertyInfo[] properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                foreach (PropertyInfo property in properties)
                {
                    if (!typeof(ItemContainer).IsAssignableFrom(property.PropertyType) || !property.CanRead) continue;
                    try
                    {
                        ItemContainer container = property.GetValue(entity, null) as ItemContainer;
                        if (container != null) return container;
                    }
                    catch { }
                }
                type = type.BaseType;
            }
            return null;
        }

        private void CopyAuthorization(BaseEntity source, BaseEntity target)
        {
            if (source == null || target == null || source.IsDestroyed || target.IsDestroyed) return;
            CopyCollectionMember(source, target, "authorizedPlayers");
            CopyCollectionMember(source, target, "authorizedPlayersList");
            target.SendNetworkUpdateImmediate();
        }

        private void CopyCollectionMember(object source, object target, string memberName)
        {
            Type type = source.GetType();
            while (type != null)
            {
                FieldInfo field = type.GetField(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null)
                {
                    try
                    {
                        object from = field.GetValue(source);
                        if (from is IList)
                        {
                            IList destination = field.GetValue(target) as IList;
                            if (destination != null)
                            {
                                destination.Clear();
                                foreach (object value in (IList)from) destination.Add(value);
                            }
                        }
                        else if (from is ICollection)
                        {
                            MethodInfo clear = from.GetType().GetMethod("Clear");
                            MethodInfo add = from.GetType().GetMethods().FirstOrDefault(m => m.Name == "Add" && m.GetParameters().Length == 1);
                            object destination = field.GetValue(target);
                            if (clear != null && add != null && destination != null)
                            {
                                clear.Invoke(destination, null);
                                foreach (object value in (ICollection)from) add.Invoke(destination, new[] { value });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        PrintWarning("Could not copy " + memberName + ": " + ex.Message);
                    }
                    return;
                }
                type = type.BaseType;
            }
        }
    }
}
