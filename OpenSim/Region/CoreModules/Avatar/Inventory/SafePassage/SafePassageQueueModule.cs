// Holoneon Safe Passage - manual admission queue, independent of migration jobs.
// One dedicated region process; no inventory access or migration start from touches.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using log4net;
using Mono.Addins;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Services.Interfaces;

namespace OpenSim.Region.CoreModules.Avatar.Inventory.SafePassage
{
    [Extension(Path = "/OpenSim/RegionModules", NodeName = "RegionModule", Id = "SafePassageQueueModule")]
    public sealed class SafePassageQueueModule : INonSharedRegionModule
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(SafePassageQueueModule));
        private const string Prefix = "[SAFE PASSAGE QUEUE] ";
        private readonly object gate = new();
        private bool enabled;
        private Scene scene;
        private UUID kiosk;
        private string queueFile;
        private int maxWaiting, maxHistory, touchDistance;
        private FileStream processLock;
        private QueueState state;
        // Bounded cooldown for repeated touches, not an identity or permission check.
        private readonly Dictionary<string, DateTime> lastTouch = new();

        public string Name => "SafePassageQueueModule";
        public Type ReplaceableInterface => null;

        public sealed record Ticket(long Number, string Avatar, string Identity, string Name,
            DateTime CreatedUtc, DateTime UpdatedUtc, string State);
        public sealed record QueueState(int Version, long NextNumber, bool Accepting, List<Ticket> Tickets);

        public void Initialise(IConfigSource config)
        {
            IConfig c = config.Configs["SafePassageQueue"];
            if (c == null || !c.GetBoolean("Enabled", false)) return;
            if (!UUID.TryParse(c.GetString("KioskUUID", ""), out kiosk) || kiosk == UUID.Zero)
            {
                Log.Error(Prefix + "Configure the root kiosk prim UUID.");
                return;
            }
            queueFile = c.GetString("QueueFile", "").Trim();
            if (!Path.IsPathFullyQualified(queueFile))
            {
                Log.Error(Prefix + "QueueFile must be an absolute path in a private directory.");
                return;
            }
            maxWaiting = Math.Clamp(c.GetInt("MaxActiveTickets", 200), 1, 1000);
            maxHistory = Math.Clamp(c.GetInt("MaxTicketHistory", 10000), maxWaiting, 100000);
            touchDistance = Math.Clamp(c.GetInt("TouchDistance", 16), 2, 64);
            enabled = true;
        }

        public void AddRegion(Scene s)
        {
            if (!enabled || s.RegionInfo.RegionName != "Holoneon Safe Passage") return;
            lock (gate)
            {
                try
                {
                    if (!Directory.Exists(Path.GetDirectoryName(queueFile)))
                        throw new IOException("Private queue directory does not exist.");
                    processLock = new FileStream(queueFile + ".lock", new FileStreamOptions
                    {
                        Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None,
                        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                    });
                    if (File.Exists(queueFile))
                    {
                        state = JsonSerializer.Deserialize<QueueState>(File.ReadAllText(queueFile));
                        Validate(state);
                    }
                    else Save(new QueueState(1, 1, false, new List<Ticket>()));
                    scene = s;
                }
                catch (Exception ex)
                {
                    Log.Error(Prefix + "Queue disabled; cannot safely open ticket store.", ex);
                    processLock?.Dispose();
                    processLock = null;
                    state = null;
                    return;
                }
            }
            s.EventManager.OnObjectGrab += OnGrab;
            s.AddCommand("Safe Passage", this, "safe-passage queue list", "safe-passage queue list",
                "List active tickets in number order.", ListCommand);
            s.AddCommand("Safe Passage", this, "safe-passage queue open", "safe-passage queue open",
                "Accept new tickets.", OpenCommand);
            s.AddCommand("Safe Passage", this, "safe-passage queue close", "safe-passage queue close",
                "Stop issuing new tickets; existing tickets remain.", CloseCommand);
            s.AddCommand("Safe Passage", this, "safe-passage queue next", "safe-passage queue next",
                "Call the lowest waiting ticket; does not start a migration.", NextCommand);
            s.AddCommand("Safe Passage", this, "safe-passage queue call", "safe-passage queue call <number>",
                "Call a particular waiting or held ticket.", CallCommand);
            s.AddCommand("Safe Passage", this, "safe-passage queue hold", "safe-passage queue hold <number>",
                "Hold a called ticket without losing its number.", HoldCommand);
            s.AddCommand("Safe Passage", this, "safe-passage queue done", "safe-passage queue done <number>",
                "Mark a called ticket completed.", DoneCommand);
            s.AddCommand("Safe Passage", this, "safe-passage queue cancel", "safe-passage queue cancel <number>",
                "Cancel an active ticket.", CancelCommand);
            Log.Info(Prefix + $"Loaded {state.Tickets.Count} tickets. Accepting: {state.Accepting}. Next number: {state.NextNumber}.");
        }

        public void RegionLoaded(Scene s) { }
        public void RemoveRegion(Scene s) { if (scene == s) Close(); }
        public void Close()
        {
            lock (gate)
            {
                if (scene != null)
                    scene.EventManager.OnObjectGrab -= OnGrab;
                scene = null;
                processLock?.Dispose();
                processLock = null;
                state = null;
            }
        }

        private bool Selected() => scene != null && scene.ConsoleScene() == scene;
        private static bool Active(Ticket t) => t.State == "waiting" || t.State == "called" || t.State == "held";
        private static string SafeText(string text, int limit)
        {
            return new string((text ?? "").Where(c => !char.IsControl(c)).Take(limit).ToArray());
        }

        private void Validate(QueueState q)
        {
            if (q == null || q.Version != 1 || q.NextNumber < 1 || q.Tickets == null ||
                q.Tickets.Count > maxHistory || q.Tickets.Any(t => t == null))
                throw new IOException("Invalid queue file.");
            if (q.Tickets.Any(t => t.Number < 1 || t.Number >= q.NextNumber ||
                    !UUID.TryParse(t.Avatar, out UUID id) || id == UUID.Zero ||
                    string.IsNullOrWhiteSpace(t.Identity) ||
                    !new[] { "waiting", "called", "held", "completed", "cancelled" }.Contains(t.State)) ||
                q.Tickets.Select(t => t.Number).Distinct().Count() != q.Tickets.Count ||
                q.Tickets.Count(t => t.State == "called") > 1 ||
                q.Tickets.Where(Active).GroupBy(t => (t.Avatar, t.Identity)).Any(g => g.Count() > 1))
                throw new IOException("Invalid ticket state; administrator review required.");
        }

        private void Save(QueueState value)
        {
            Validate(value);
            string tmp = queueFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tmp, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                }))
                {
                    JsonSerializer.Serialize(stream, value, new JsonSerializerOptions { WriteIndented = true });
                    stream.Flush(true);
                }
                File.Move(tmp, queueFile, true);
                state = value;
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }

        // Same authenticated HG identity convention as Safe Passage migration module.
        private string Identity(Scene s, IClientAPI client)
        {
            if (client == null || !client.IsActive ||
                !s.TryGetScenePresence(client.AgentId, out ScenePresence sp) ||
                sp.IsChildAgent || sp.ControllingClient != client)
                return null;
            var users = s.RequestModuleInterface<IUserManagement>();
            if (users == null || users.IsLocalGridUser(client.AgentId)) return null;
            var circuit = s.AuthenticateHandler.GetAgentCircuitData(client.CircuitCode);
            if (circuit?.ServiceURLs == null ||
                !circuit.ServiceURLs.TryGetValue("InventoryServerURI", out object endpoint) ||
                !Uri.TryCreate(endpoint?.ToString(), UriKind.Absolute, out Uri invUri) ||
                (invUri.Scheme != "http" && invUri.Scheme != "https"))
                return null;
            circuit.ServiceURLs.TryGetValue("HomeURI", out object home);
            string value = (home?.ToString() ?? "").TrimEnd('/') + "|" + invUri.AbsoluteUri.TrimEnd('/');
            return value.Length <= 2048 && !value.Any(char.IsControl) ? value : null;
        }

        private void OnGrab(uint localID, uint originalID, Vector3 offset, IClientAPI client,
            SurfaceTouchEventArgs surface)
        {
            string reply = null;
            try
            {
                lock (gate)
                {
                    var s = scene;
                    if (s == null || state == null || client == null || !client.IsActive) return;
                    var part = s.GetSceneObjectPart(localID);
                    // Only the configured root kiosk prim is allowed to issue tickets.
                    if (part == null || part.UUID != kiosk || part.ParentGroup?.RootPart != part) return;
                    if (!s.TryGetScenePresence(client.AgentId, out ScenePresence sp) ||
                        sp.IsChildAgent || sp.ControllingClient != client ||
                        Vector3.Distance(sp.AbsolutePosition, part.AbsolutePosition) > touchDistance)
                        return;
                    string identity = Identity(s, client);
                    if (identity == null)
                    {
                        reply = "Safe Passage tickets are for authenticated visitors from another grid.";
                    }
                    else
                    {
                        string avatar = client.AgentId.ToString();
                        string key = avatar + "|" + identity;
                        DateTime now = DateTime.UtcNow;
                        if (lastTouch.TryGetValue(key, out DateTime last) && (now - last).TotalSeconds < 3) return;
                        if (lastTouch.Count >= 2048)
                        {
                            foreach (string expired in lastTouch.Where(x => (now - x.Value).TotalSeconds >= 3)
                                .Select(x => x.Key).ToList()) lastTouch.Remove(expired);
                            if (lastTouch.Count >= 2048) return;
                        }
                        lastTouch[key] = now;
                        var existing = state.Tickets.FirstOrDefault(t => Active(t) && t.Avatar == avatar && t.Identity == identity);
                        if (existing != null)
                            reply = Describe(existing);
                        else if (!state.Accepting)
                            reply = "Safe Passage is not accepting new tickets right now. Please try again later.";
                        else if (state.Tickets.Count(Active) >= maxWaiting || state.Tickets.Count >= maxHistory ||
                            state.NextNumber == long.MaxValue)
                            reply = "The Safe Passage queue is full. Please contact an administrator.";
                        else
                        {
                            var t = new Ticket(state.NextNumber, avatar, identity, SafeText(client.Name, 128),
                                now, now, "waiting");
                            var rows = new List<Ticket>(state.Tickets) { t };
                            Save(state with { NextNumber = state.NextNumber + 1, Tickets = rows });
                            reply = Describe(t);
                            Log.Info(Prefix + $"Issued ticket #{t.Number} to {t.Name} ({t.Avatar}).");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(Prefix + "Ticket request failed.", ex);
                reply = "Unable to confirm your ticket. Please try again later or contact an administrator.";
            }
            if (reply != null && client?.IsActive == true)
                client.SendAgentAlertMessage(reply, false);
        }

        private string Describe(Ticket t)
        {
            string lead = $"Holoneon Safe Passage — ticket #{t.Number}. ";
            if (t.State == "called")
                return lead + "Your ticket has been called. Please contact the administrator. No migration has started automatically.";
            if (t.State == "held")
                return lead + "Your ticket is on hold. Contact the administrator; you have not lost your ticket.";
            int ahead = state.Tickets.Count(x => x.State == "called" ||
                (x.State == "waiting" && x.Number < t.Number));
            return lead + $"{ahead} ticket(s) ahead of you. You can leave and return; touch this kiosk to check your ticket again. " +
                "An administrator will arrange your migration. This is a waiting-list ticket only.";
        }

        private void ListCommand(string module, string[] args)
        {
            if (!Selected()) return;
            lock (gate)
            {
                if (state == null) return;
                Log.Info(Prefix + $"Accepting: {state.Accepting}; waiting: {state.Tickets.Count(t => t.State == "waiting")}; " +
                    $"called: {state.Tickets.Count(t => t.State == "called")}; held: {state.Tickets.Count(t => t.State == "held")}; next number: {state.NextNumber}");
                foreach (var t in state.Tickets.Where(Active).OrderBy(t => t.Number))
                {
                    bool present = GetMatchingClient(t) != null;
                    Log.Info(Prefix + $"#{t.Number} {t.State} | {SafeText(t.Name, 128)} | {t.Avatar} | " +
                        $"{SafeText(t.Identity, 2048)} | {(present ? "here" : "not here")}");
                }
            }
        }

        private void OpenCommand(string module, string[] args) => Accepting(true);
        private void CloseCommand(string module, string[] args) => Accepting(false);
        private void Accepting(bool open)
        {
            if (!Selected()) return;
            lock (gate)
            {
                if (state == null) return;
                try
                {
                    Save(state with { Accepting = open });
                    Log.Info(Prefix + (open ? "New ticket requests open." : "New ticket requests closed; existing tickets preserved."));
                }
                catch (Exception ex) { Log.Error(Prefix + "Unable to update queue.", ex); }
            }
        }

        private void NextCommand(string module, string[] args)
        {
            if (!Selected() || args.Length != 3) return;
            lock (gate)
            {
                if (state == null) return;
                var next = state.Tickets.Where(t => t.State == "waiting").OrderBy(t => t.Number).FirstOrDefault();
                if (next == null) { Log.Info(Prefix + "No waiting tickets."); return; }
                ChangeLocked(next.Number, "called");
            }
        }

        private void CallCommand(string module, string[] args) => Change(args, "called");
        private void HoldCommand(string module, string[] args) => Change(args, "held");
        private void DoneCommand(string module, string[] args) => Change(args, "completed");
        private void CancelCommand(string module, string[] args) => Change(args, "cancelled");
        private void Change(string[] args, string target)
        {
            if (!Selected() || args.Length != 4 || !long.TryParse(args[3], out long number) || number < 1)
            {
                Log.Warn(Prefix + "A valid ticket number is required.");
                return;
            }
            lock (gate) if (state != null) ChangeLocked(number, target);
        }

        private void ChangeLocked(long number, string target)
        {
            try
            {
                var old = state.Tickets.FirstOrDefault(t => t.Number == number);
                if (old == null || !Active(old)) throw new InvalidOperationException("No active ticket with that number.");
                bool allowed = target switch
                {
                    "called" => (old.State == "waiting" || old.State == "held") &&
                        !state.Tickets.Any(t => t.State == "called"),
                    "held" => old.State == "called",
                    "completed" => old.State == "called",
                    "cancelled" => true,
                    _ => false
                };
                if (!allowed) throw new InvalidOperationException("Invalid transition or another ticket is already called.");
                var t = old with { State = target, UpdatedUtc = DateTime.UtcNow };
                Save(state with { Tickets = state.Tickets.Select(x => x.Number == number ? t : x).ToList() });
                Log.Info(Prefix + $"#{number} {target} | {SafeText(t.Name, 128)} | source UUID {t.Avatar}");
                if (target == "called")
                {
                    var client = GetMatchingClient(t);
                    if (client != null) client.SendAgentAlertMessage(Describe(t), false);
                    else Log.Info(Prefix + "Visitor not present. Contact them manually; their ticket remains called.");
                }
            }
            catch (Exception ex) { Log.Warn(Prefix + "Ticket operation failed or notification unavailable: " + ex.Message); }
        }

        private IClientAPI GetMatchingClient(Ticket t)
        {
            var s = scene;
            if (s == null || !UUID.TryParse(t.Avatar, out UUID id) ||
                !s.TryGetScenePresence(id, out ScenePresence sp) || sp.IsChildAgent) return null;
            var client = sp.ControllingClient;
            return Identity(s, client) == t.Identity ? client : null;
        }
    }
}

