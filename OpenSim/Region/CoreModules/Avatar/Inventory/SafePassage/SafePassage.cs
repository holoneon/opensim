// Holoneon Safe Passage v0.2.6 - private pilot for OpenSim 0.9.3.1 / .NET 8.
// No public endpoints, permission bypass, source deletion or automatic retries.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using log4net;
using Mono.Addins;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Services.Interfaces;
using PermissionMask = OpenSim.Framework.PermissionMask;

namespace OpenSim.Region.CoreModules.Avatar.Inventory.SafePassage
{
    [Extension(Path = "/OpenSim/RegionModules", NodeName = "RegionModule", Id = "SafePassageModule")]
    public sealed class SafePassageModule : INonSharedRegionModule
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(SafePassageModule));
        private const string Prefix = "[SAFE PASSAGE] ";
        private const uint Required = (uint)(PermissionMask.Copy | PermissionMask.Transfer);
        private readonly object gate = new();
        private Scene scene;
        private bool enabled;
        private UUID source, destination;
        private string reportDir, statusDir, statusBaseUrl;
        private int delayMs, maxItems, transferDelayMs;
        private List<FolderRow> lastFolders;
        private string lastIdentity;
        private int lastItemIssueCount;
        private string selectedIdentity;
        private CancellationTokenSource running;
        private volatile string status = "Idle";
        private Dictionary<UUID, ItemRow> lastScan;
        private readonly HashSet<(UUID Source, UUID Destination, UUID Item)> attempted = new();

        public string Name => "SafePassageModule";
        public Type ReplaceableInterface => null;

        public void Initialise(IConfigSource config)
        {
            IConfig c = config.Configs["SafePassage"];
            if (c == null || !c.GetBoolean("Enabled", false))
                return;
            // Both blank (or both zero) means no pair is selected at startup.
            // The administrator can select a visiting/local pair from the console.
            string sourceText = c.GetString("SourceAvatar", "").Trim();
            string destText = c.GetString("DestinationAvatar", "").Trim();
            if (sourceText.Length == 0) sourceText = UUID.Zero.ToString();
            if (destText.Length == 0) destText = UUID.Zero.ToString();
            if (!UUID.TryParse(sourceText, out source) || !UUID.TryParse(destText, out destination) ||
                ((source == UUID.Zero) != (destination == UUID.Zero)) ||
                (source != UUID.Zero && source == destination))
            {
                Log.Error(Prefix + "Invalid default avatar pair; either set both UUIDs or leave both blank.");
                return;
            }

            reportDir = c.GetString("ReportDirectory", "");
            if (string.IsNullOrWhiteSpace(reportDir) || !Path.IsPathFullyQualified(reportDir))
            {
                Log.Error(Prefix + "ReportDirectory must be an absolute private directory; disabled.");
                return;
            }
            statusDir = c.GetString("StatusDirectory", "").Trim();
            statusBaseUrl = c.GetString("StatusBaseURL", "").Trim();
            if (!string.IsNullOrEmpty(statusDir) &&
                (!Path.IsPathFullyQualified(statusDir) ||
                !Uri.TryCreate(statusBaseUrl, UriKind.Absolute, out Uri webUrl) ||
                webUrl.Scheme != "https" || !string.IsNullOrEmpty(webUrl.Fragment) ||
                !string.IsNullOrEmpty(webUrl.Query)))
            {
                Log.Error(Prefix + "Invalid StatusDirectory or HTTPS StatusBaseURL; disabled.");
                return;
            }
            delayMs = Math.Clamp(c.GetInt("FolderDelayMs", 200), 100, 10000);
            transferDelayMs = Math.Clamp(c.GetInt("TransferDelayMs", 500), 100, 60000);
            maxItems = Math.Clamp(c.GetInt("MaxItems", 200000), 1, 200000);
            enabled = true;
            Log.Info(Prefix + (WebEnabled ? "Web status enabled: " + statusBaseUrl +
                "; directory: " + statusDir : "Web status disabled."));
        }

        public void AddRegion(Scene s)
        {
            if (!enabled || (s.RegionInfo.RegionName != "Holoneon Safe Passage" &&
                s.RegionInfo.RegionName != "Holoneon Safe Passage Two"))
                return;
            scene = s;
            s.AddCommand("Safe Passage", this, "safe-passage scan", "safe-passage scan",
                "Scan the configured visiting avatar's suitcase (read only).", ScanCommand);
            s.AddCommand("Safe Passage", this, "safe-passage status", "safe-passage status",
                "Report pilot job status.", StatusCommand);
            s.AddCommand("Safe Passage", this, "safe-passage cancel", "safe-passage cancel",
                "Cancel scan or a pending test before its transfer starts.", CancelCommand);
            s.AddCommand("Safe Passage", this, "safe-passage test",
                "safe-passage test <source-item-uuid> <destination-folder-uuid>",
                "Explicitly copy one scanned copy/transfer item via OpenSim.", TestCommand);
            s.AddCommand("Safe Passage", this, "safe-passage prepare", "safe-passage prepare [allow-exclusions]",
                "Persist scan as a migration plan; explicitly accept quarantined entries if needed.", PrepareCommand);
            s.AddCommand("Safe Passage", this, "safe-passage resume", "safe-passage resume [max-items]",
                "Run or resume the persistent migration queue.", ResumeCommand);
            s.AddCommand("Safe Passage", this, "safe-passage pause", "safe-passage pause",
                "Pause after the current transfer completes.", CancelCommand);
            s.AddCommand("Safe Passage", this, "safe-passage reconcile", "safe-passage reconcile <source-item> <destination-item>",
                "Confirm a previously uncertain delivery; never retries automatically.", ReconcileCommand);
            s.AddCommand("Safe Passage", this, "safe-passage skip", "safe-passage skip <source-item>",
                "Explicitly skip a pending or unresolved item.", SkipCommand);
            s.AddCommand("Safe Passage", this, "safe-passage repair", "safe-passage repair",
                "Move verified migration items from Lost And Found back to their planned folders.", RepairCommand);
            s.AddCommand("Safe Passage", this, "safe-passage url", "safe-passage url",
                "Issue or retrieve the private read-only status link.", UrlCommand);
            s.AddCommand("Safe Passage", this, "safe-passage select",
                "safe-passage select <source-uuid> <destination-uuid>",
                "Select an authorized foreign/local avatar pair; never starts a transfer.", SelectCommand);
            s.AddCommand("Safe Passage", this, "safe-passage clear", "safe-passage clear",
                "Deselect the pair without deleting its saved job or status URL.", ClearCommand);
            Log.Info(Prefix + $"Private pilot v0.2.6 enabled in {s.RegionInfo.RegionName}. " +
                $"Maximum inventory response rows: {maxItems}. " +
                (source == UUID.Zero ? "Use safe-passage select to choose a pair." : "Default pair configured."));
        }

        public void RegionLoaded(Scene s) { }
        public void RemoveRegion(Scene s) { if (scene == s) Close(); }
        public void Close()
        {
            lock (gate)
            {
                running?.Cancel();
                scene = null;
                lastScan = null;
            }
        }

        private bool Selected() => scene != null && scene.ConsoleScene() == scene;
        private void StatusCommand(string module, string[] args)
        {
            if (!Selected()) return;
            lock (gate)
            {
                if (source == UUID.Zero || destination == UUID.Zero)
                {
                    Log.Info(Prefix + "No avatar pair selected. Use safe-passage select.");
                    return;
                }
                Log.Info(Prefix + "Selected source: " + source + "; destination: " + destination);
                Log.Info(Prefix + (running == null ? "Idle. " : "Worker active. ") + status);
                Log.Info(Prefix + (File.Exists(PlanPath) ? "Saved migration plan exists." : "No saved plan."));
            }
        }

        private void ResetSelectionScan()
        {
            lastScan = null;
            lastFolders = null;
            lastIdentity = null;
            lastItemIssueCount = 0;
        }

        private void SelectCommand(string module, string[] args)
        {
            if (!Selected()) return;
            if (args.Length != 4 || !UUID.TryParse(args[2], out UUID srcId) ||
                !UUID.TryParse(args[3], out UUID dstId) ||
                srcId == UUID.Zero || dstId == UUID.Zero || srcId == dstId)
            {
                Log.Warn(Prefix + "Usage: safe-passage select <source-uuid> <destination-uuid>");
                return;
            }

            lock (gate)
            {
                if (scene == null || running != null)
                {
                    Log.Warn(Prefix + "Cannot change pair while a worker is active. Pause and wait for it to stop.");
                    return;
                }
                try
                {
                    var s = scene;
                    var users = s.RequestModuleInterface<IUserManagement>();
                    if (users == null || users.IsLocalGridUser(srcId) || !users.IsLocalGridUser(dstId))
                        throw new InvalidOperationException("Expected a foreign source and a local destination.");
                    // An actual connected HG visitor supplies the service identity.
                    // Do not accept a grid URI or arbitrary remote endpoint from console input.
                    string identity = SessionIdentity(s, srcId);
                    var root = s.InventoryService.GetRootFolder(dstId);
                    if (root == null || root.Owner != dstId || root.ID == UUID.Zero)
                        throw new InvalidOperationException("Destination local inventory root could not be verified.");

                    string jobDir = Path.Combine(reportDir, $"job-{srcId}-{dstId}");
                    string planPath = Path.Combine(jobDir, "plan.json");
                    bool exists = File.Exists(planPath);
                    if (exists)
                    {
                        var p = JsonSerializer.Deserialize<MigrationPlan>(File.ReadAllText(planPath));
                        if (p == null || p.Version != 2 || p.Source != srcId.ToString() ||
                            p.Destination != dstId.ToString() || p.Identity != identity ||
                            p.DestinationRoot != root.ID.ToString())
                            throw new InvalidOperationException(
                                "Existing job identity or destination root differs; administrator review required.");
                    }
                    else if (File.Exists(Path.Combine(jobDir, "journal.jsonl")))
                        throw new InvalidOperationException("Journal exists without a plan; administrator review required.");

                    // Commit the new selection only after all validation succeeds.
                    source = srcId;
                    destination = dstId;
                    selectedIdentity = identity;
                    ResetSelectionScan();
                    status = exists ? "Existing job selected. Use resume or url." :
                        "New pair selected. Use scan and prepare.";
                    Log.Info(Prefix + "Selected source: " + source + "; destination: " + destination);
                    Log.Info(Prefix + status);
                }
                catch (Exception ex)
                {
                    Log.Warn(Prefix + "Selection refused; previous selection unchanged: " + ex.Message);
                }
            }
        }

        private void ClearCommand(string module, string[] args)
        {
            if (!Selected() || args.Length != 2) return;
            lock (gate)
            {
                if (running != null)
                {
                    Log.Warn(Prefix + "Cannot clear an active pair. Pause and wait for the worker to stop.");
                    return;
                }
                source = UUID.Zero;
                destination = UUID.Zero;
                selectedIdentity = null;
                ResetSelectionScan();
                status = "No pair selected. Saved jobs and URLs unchanged.";
                Log.Info(Prefix + status);
            }
        }
        private void CancelCommand(string module, string[] args)
        {
            if (!Selected()) return;
            lock (gate) running?.Cancel();
            Log.Info(Prefix + "Cancel requested (an in-flight transfer cannot be undone).");
        }

        private void Start(Func<Scene, CancellationToken, Task> action)
        {
            lock (gate)
            {
                if (scene == null || running != null)
                {
                    Log.Warn(Prefix + "Unavailable or already running.");
                    return;
                }
                if (source == UUID.Zero || destination == UUID.Zero)
                {
                    Log.Warn(Prefix + "No pair selected; use safe-passage select.");
                    return;
                }
                Scene s = scene;
                CancellationTokenSource job = new();
                running = job;
                status = "Starting";
                _ = Task.Run(async () =>
                {
                    try { await action(s, job.Token); }
                    catch (OperationCanceledException)
                    {
                        status = "Cancelled; previous completed operations are not undone.";
                        Log.Info(Prefix + status);
                    }
                    catch (Exception ex)
                    {
                        status = "Failed: " + ex.Message;
                        Log.Error(Prefix + status, ex);
                    }
                    finally
                    {
                        lock (gate)
                        {
                            running = null;
                            job.Dispose();
                        }
                    }
                });
            }
        }

        private void CheckPresence(Scene s, bool both)
        {
            var users = s.RequestModuleInterface<IUserManagement>();
            if (users == null || users.IsLocalGridUser(source) || !users.IsLocalGridUser(destination))
                throw new InvalidOperationException("Expected a foreign source and local destination.");
            if (!s.TryGetScenePresence(source, out ScenePresence src) || src.IsChildAgent ||
                src.ControllingClient == null || !src.ControllingClient.IsActive)
                throw new InvalidOperationException("Source must be logged in here as a root agent.");
            if (selectedIdentity != null && SessionIdentity(s) != selectedIdentity)
                throw new InvalidOperationException("The visitor's home/inventory service identity changed; reselect.");
            if (both && (!s.TryGetScenePresence(destination, out ScenePresence dst) ||
                dst.IsChildAgent || dst.ControllingClient == null || !dst.ControllingClient.IsActive))
                throw new InvalidOperationException("Destination must also be logged in here.");
        }

        public sealed record FolderRow(string Id, string Parent, string Name, short Type);
        public sealed record ItemRow(string Id, string Folder, string Name, string AssetId,
            int AssetType, int InventoryType, string Creator, string CreatorData,
            uint Current, uint Base, uint Next, uint Everyone, uint Group,
            bool SourceCreatorUuidMatches, string Category);

        public sealed record ScanItemIssue(string Reason, string ItemId, string RequestedFolder,
            string ReportedOwner, string ReportedParent, string FirstSeenFolder);

        private string Categorize(InventoryItemBase item)
        {
            if (item.AssetType == (int)AssetType.Link || item.AssetType == (int)AssetType.LinkFolder)
                return "link";
            if ((item.CurrentPermissions & (uint)PermissionMask.Transfer) == 0)
                return "no-transfer";
            if ((item.CurrentPermissions & (uint)PermissionMask.Copy) == 0)
                return "no-copy";
            if ((item.BasePermissions & Required) != Required)
                return "inconsistent-base-permissions";
            return "copy-transfer";
        }

        private void ScanCommand(string module, string[] args)
        {
            if (!Selected() || args.Length != 2) return;
            Start(Scan);
        }

        private async Task Scan(Scene s, CancellationToken ct)
        {
            lock (gate) { ResetSelectionScan(); }
            CheckPresence(s, false);
            string identity = SessionIdentity(s);
            var inv = s.InventoryService;
            // Skeleton does not create a missing suitcase. Do not request a generic inventory root.
            var skeleton = inv.GetInventorySkeleton(source);
            if (skeleton == null) throw new InvalidOperationException("No foreign inventory skeleton.");
            var candidates = skeleton.Where(f => f != null && f.Owner == source &&
                f.Name == InventoryFolderBase.SUITCASE_FOLDER_NAME).ToList();
            if (candidates.Count != 1)
                throw new InvalidOperationException("Cannot uniquely identify My Suitcase; refusing to scan.");
            var root = candidates[0];
            var known = skeleton.Where(f => f != null && f.Owner == source)
                .GroupBy(f => f.ParentID).ToDictionary(g => g.Key, g => g.Select(f => f.ID).ToHashSet());
            var pending = new Queue<InventoryFolderBase>();
            pending.Enqueue(root);
            var seen = new HashSet<UUID>();
            var folders = new List<FolderRow>();
            var items = new Dictionary<UUID, ItemRow>();
            var warnings = new List<string>(); // structural discrepancies remain blocking
            var itemIssues = new List<ScanItemIssue>();
            int receivedItemRows = 0;
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                CheckPresence(s, false);
                if (SessionIdentity(s) != identity) throw new InvalidOperationException("Source session identity changed.");
                var f = pending.Dequeue();
                if (f.Owner != source || !seen.Add(f.ID) || seen.Count > 20000)
                    throw new InvalidOperationException("Unexpected folder owner, cycle or folder limit.");
                folders.Add(new FolderRow(f.ID.ToString(), f.ParentID.ToString(), f.Name, f.Type));
                var content = inv.GetFolderContent(source, f.ID);
                if (content == null || content.Items == null || content.Folders == null)
                    throw new IOException("Incomplete folder response: " + f.ID);
                var children = content.Folders.Select(x => x.ID).ToHashSet();
                if (known.TryGetValue(f.ID, out var expected) && !expected.SetEquals(children))
                    warnings.Add("Folder list changed or incomplete: " + f.ID);
                foreach (var child in content.Folders)
                {
                    if (child.Owner != source || child.ParentID != f.ID)
                        throw new InvalidOperationException("Unexpected child folder owner/parent.");
                    pending.Enqueue(child);
                }
                foreach (var item in content.Items)
                {
                    // Count all response rows, including malformed or duplicate ones,
                    // so this does not weaken the scan resource limit.
                    if (++receivedItemRows > maxItems)
                        throw new InvalidOperationException($"Item response row limit exceeded ({maxItems}).");
                    ct.ThrowIfCancellationRequested();
                    if (item == null || item.ID == UUID.Zero)
                    {
                        itemIssues.Add(new ScanItemIssue("missing-item-id", item?.ID.ToString(),
                            f.ID.ToString(), item?.Owner.ToString(), item?.Folder.ToString(), null));
                        continue;
                    }

                    bool duplicate = items.TryGetValue(item.ID, out ItemRow prior);
                    bool wrongOwner = item.Owner != source;
                    bool wrongParent = item.Folder != f.ID;
                    if (duplicate)
                        itemIssues.Add(new ScanItemIssue("duplicate-item-id", item.ID.ToString(),
                            f.ID.ToString(), item.Owner.ToString(), item.Folder.ToString(), prior.Folder));
                    if (wrongOwner)
                        itemIssues.Add(new ScanItemIssue("unexpected-item-owner", item.ID.ToString(),
                            f.ID.ToString(), item.Owner.ToString(), item.Folder.ToString(), null));
                    if (wrongParent)
                        itemIssues.Add(new ScanItemIssue("unexpected-item-parent", item.ID.ToString(),
                            f.ID.ToString(), item.Owner.ToString(), item.Folder.ToString(), null));
                    if (duplicate || wrongOwner || wrongParent)
                    {
                        // Quarantine the entire UUID, including an earlier apparently
                        // valid occurrence. Store no asset/creator/name from invalid rows.
                        string reason = duplicate ? "excluded-duplicate-item-id" :
                            wrongOwner ? "excluded-invalid-owner" : "excluded-invalid-parent";
                        items[item.ID] = new ItemRow(item.ID.ToString(),
                            prior?.Folder ?? f.ID.ToString(), "[excluded inventory entry]",
                            UUID.Zero.ToString(), -1, -1, "", "", 0, 0, 0, 0, 0, false, reason);
                        continue;
                    }
                    items.Add(item.ID, new ItemRow(item.ID.ToString(), f.ID.ToString(), item.Name,
                        item.AssetID.ToString(), item.AssetType, item.InvType, item.CreatorId,
                        item.CreatorData, item.CurrentPermissions, item.BasePermissions,
                        item.NextPermissions, item.EveryOnePermissions, item.GroupPermissions,
                        item.CreatorIdAsUuid == source, Categorize(item)));
                }
                status = $"Scanning: {folders.Count} folders, {items.Count} items";
                await Task.Delay(delayMs, ct);
            }
            ct.ThrowIfCancellationRequested();
            var categories = items.Values.GroupBy(x => x.Category)
                .ToDictionary(g => g.Key, g => g.Count());
            string path = WriteReport("scan", new
            {
                utc = DateTime.UtcNow, source = source.ToString(), destination = destination.ToString(),
                sourceSessionIdentity = identity, folderCount = folders.Count, itemCount = items.Count,
                sourceCreatorUuidMatches = items.Values.Count(x => x.SourceCreatorUuidMatches),
                textures = items.Values.Count(x => x.AssetType == (int)AssetType.Texture),
                categories, warnings, receivedItemRows, itemIssueCount = itemIssues.Count,
                quarantinedIds = items.Values.Count(x => x.Category.StartsWith("excluded-", StringComparison.Ordinal)),
                itemIssueCategories = itemIssues.GroupBy(x => x.Reason).ToDictionary(g => g.Key, g => g.Count()),
                itemIssues, folders, items = items.Values.ToList(),
                limitations = "Metadata only. No asset existence or dependency verification. " +
                    "Remote connectors can return partial data or empty responses on some failures."
            });
            // Structural discrepancies block preparation; item-level issues are quarantined.
            lock (gate)
            {
                if (warnings.Count == 0)
                {
                    lastScan = items;
                    lastFolders = folders;
                    lastIdentity = identity;
                    lastItemIssueCount = itemIssues.Count;
                }
            }
            status = $"Scan finished: {folders.Count} folders, {items.Count} distinct item UUIDs, " +
                $"{receivedItemRows} response rows, {warnings.Count} structural warnings, " +
                $"{itemIssues.Count} item issues. Report: {path}";
            Log.Info(Prefix + status);
            foreach (var pair in categories) Log.Info(Prefix + pair.Key + ": " + pair.Value);
            foreach (var group in itemIssues.GroupBy(x => x.Reason))
                Log.Warn(Prefix + group.Key + ": " + group.Count());
            if (warnings.Count > 0)
                Log.Warn(Prefix + "Structural warnings prevent preparing this scan.");
            else if (itemIssues.Count > 0)
                Log.Warn(Prefix + "Review itemIssues in the report. To explicitly accept quarantined exclusions, use safe-passage prepare allow-exclusions.");
        }

        private void TestCommand(string module, string[] args)
        {
            if (!Selected()) return;
            if (args.Length != 4 || !UUID.TryParse(args[2], out UUID id) ||
                !UUID.TryParse(args[3], out UUID folder) || folder == UUID.Zero)
            {
                Log.Warn(Prefix + "Usage: safe-passage test <item-uuid> <destination-folder-uuid>");
                return;
            }
            Start((s, ct) => Test(s, id, folder, ct));
        }

        private Task Test(Scene s, UUID id, UUID folder, CancellationToken ct)
        {
            CheckPresence(s, true);
            if (s.Permissions.BypassPermissions() || !s.Permissions.PropagatePermissions())
                throw new InvalidOperationException("Normal permission enforcement and propagation required.");
            ItemRow row;
            lock (gate)
            {
                if (lastScan == null || lastIdentity != SessionIdentity(s) ||
                    !lastScan.TryGetValue(id, out row) || row.Category != "copy-transfer")
                    throw new InvalidOperationException("Item must be eligible in the last clean scan.");
                if (attempted.Contains((source, destination, id)))
                    throw new InvalidOperationException("Item already attempted during this process; reconcile manually.");
            }
            var inv = s.InventoryService;
            var target = inv.GetFolder(destination, folder);
            var item = inv.GetItem(source, id);
            if (target == null || target.Owner != destination || target.ID != folder ||
                target.Type != -1)
                throw new InvalidOperationException("Destination must be an ordinary user-created folder.");
            if (item == null || item.Owner != source || item.Folder.ToString() != row.Folder ||
                item.AssetID.ToString() != row.AssetId || Categorize(item) != "copy-transfer")
                throw new InvalidOperationException("Item changed or is no longer eligible.");
            ct.ThrowIfCancellationRequested();
            CheckPresence(s, true);
            // Journal the attempt before any write; do not automatically reissue an unknown outcome.
            string attempt = WriteReport("attempt", new
            {
                utc = DateTime.UtcNow, sourceItem = id.ToString(), source = source.ToString(),
                destination = destination.ToString(), destinationFolder = folder.ToString(),
                state = "starting; reconcile before retry"
            });
            lock (gate) attempted.Add((source, destination, id));
            var result = s.GiveInventoryItem(destination, source, id, folder, out string message);
            var persisted = result == null ? null : inv.GetItem(destination, result.ID);
            bool verified = persisted != null && persisted.Owner == destination &&
                persisted.Folder == folder && persisted.AssetID == item.AssetID;
            string receipt = WriteReport("result", new
            {
                utc = DateTime.UtcNow, attempt, sourceItem = id.ToString(),
                destinationItem = result?.ID.ToString(), inventoryEntryVerified = verified, message,
                assetDependenciesVerified = false
            });
            if (verified && s.TryGetScenePresence(destination, out ScenePresence dst) &&
                !dst.IsChildAgent && dst.ControllingClient?.IsActive == true)
                dst.ControllingClient.SendBulkUpdateInventory(persisted);
            status = (verified ? "Destination inventory entry verified; inspect asset manually."
                : "Unconfirmed or rejected; reconcile manually before retry.") + " " + receipt;
            Log.Info(Prefix + status);
            return Task.CompletedTask;
        }

        // One job per configured avatar pair. All source IDs are scoped to the
        // authenticated HG inventory service; no network addresses supplied by console users.
        private string SessionIdentity(Scene s) => SessionIdentity(s, source);

        private string SessionIdentity(Scene s, UUID srcId)
        {
            if (!s.TryGetScenePresence(srcId, out ScenePresence src) || src.IsChildAgent ||
                src.ControllingClient == null || !src.ControllingClient.IsActive)
                throw new InvalidOperationException("Source is not connected.");
            var circuit = s.AuthenticateHandler.GetAgentCircuitData(src.ControllingClient.CircuitCode);
            if (circuit?.ServiceURLs == null ||
                !circuit.ServiceURLs.TryGetValue("InventoryServerURI", out object endpoint) ||
                !Uri.TryCreate(endpoint?.ToString(), UriKind.Absolute, out Uri invUri) ||
                (invUri.Scheme != "http" && invUri.Scheme != "https"))
                throw new InvalidOperationException("Source has no authenticated HG inventory service URL.");
            circuit.ServiceURLs.TryGetValue("HomeURI", out object home);
            return (home?.ToString() ?? "").TrimEnd('/') + "|" + invUri.AbsoluteUri.TrimEnd('/');
        }

        public sealed record FolderPlan(string SourceId, string TargetId, string TargetParent, string Name);
        public sealed record MigrationPlan(int Version, string Source, string Destination, string Identity,
            string DestinationRoot, string MigrationRoot, List<FolderPlan> Folders, List<ItemRow> Items);
        public sealed record JournalRow(string SourceId, string State, string DestinationId, string Detail, DateTime Utc);

        private string JobDir => Path.Combine(reportDir, $"job-{source}-{destination}");
        private string PlanPath => Path.Combine(JobDir, "plan.json");
        private string JournalPath => Path.Combine(JobDir, "journal.jsonl");

        private FileStream LockJob()
        {
            if (!Directory.Exists(reportDir))
                throw new IOException("Private report directory does not exist.");
            Directory.CreateDirectory(JobDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return new FileStream(Path.Combine(JobDir, "job.lock"), new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
        }

        private void PrepareCommand(string module, string[] args)
        {
            if (!Selected()) return;
            bool allowExclusions = args.Length == 3 && args[2] == "allow-exclusions";
            if (args.Length != 2 && !allowExclusions)
            {
                Log.Warn(Prefix + "Usage: safe-passage prepare [allow-exclusions]");
                return;
            }
            Start((s, ct) =>
            {
                Prepare(s, ct, allowExclusions);
                return Task.CompletedTask;
            });
        }

        private void Prepare(Scene s, CancellationToken ct, bool allowExclusions)
        {
            CheckPresence(s, true);
            using var jobLock = LockJob();
            if (File.Exists(PlanPath) || File.Exists(JournalPath))
                throw new InvalidOperationException("A job already exists. Use resume, not prepare.");
            if (lastScan == null || lastFolders == null || lastFolders.Count == 0 ||
                lastIdentity != SessionIdentity(s))
                throw new InvalidOperationException("Run a new scan without structural warnings with the source logged in.");
            if (lastItemIssueCount > 0 && !allowExclusions)
                throw new InvalidOperationException("Review the scan's itemIssues; use prepare allow-exclusions to accept quarantine.");
            var root = s.InventoryService.GetRootFolder(destination);
            if (root == null || root.Owner != destination || root.ID == UUID.Zero)
                throw new InvalidOperationException("Cannot identify local destination inventory root.");
            var map = new Dictionary<string, string>();
            var folders = new List<FolderPlan>();
            string migrationRoot = UUID.Random().ToString();
            foreach (var f in lastFolders)
            {
                ct.ThrowIfCancellationRequested();
                bool first = folders.Count == 0;
                string target = first ? migrationRoot : UUID.Random().ToString();
                string parent = first ? root.ID.ToString() : map[f.Parent];
                folders.Add(new FolderPlan(f.Id, target, parent,
                    first ? "Safe Passage " + DateTime.UtcNow.ToString("yyyy-MM-dd HHmmss") : f.Name));
                map.Add(f.Id, target);
            }
            var ordered = lastScan.Values.OrderBy(x => x.AssetType == (int)AssetType.Texture ? 0 :
                x.SourceCreatorUuidMatches ? 1 : x.AssetType == (int)AssetType.Notecard ? 2 : 3)
                .ThenBy(x => x.Folder).ThenBy(x => x.Id).ToList();
            var plan = new MigrationPlan(2, source.ToString(), destination.ToString(), lastIdentity,
                root.ID.ToString(), migrationRoot, folders, ordered);
            string tmp = PlanPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(tmp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                JsonSerializer.Serialize(stream, plan, new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(true);
            }
            File.Move(tmp, PlanPath);
            if (WebEnabled)
                PublishSnapshot(plan, new Dictionary<string, JournalRow>(), "prepared");
            status = $"Prepared {ordered.Count(x => x.Category == "copy-transfer")} eligible / " +
                $"{ordered.Count} total, {folders.Count} folders. No inventory writes. " + PlanPath;
            Log.Info(Prefix + status);
        }

        private MigrationPlan ReadPlan(Scene s)
        {
            if (!File.Exists(PlanPath)) throw new InvalidOperationException("No job; scan and prepare first.");
            var p = JsonSerializer.Deserialize<MigrationPlan>(File.ReadAllText(PlanPath));
            if (p == null || p.Version != 2 || p.Source != source.ToString() ||
                p.Destination != destination.ToString() || p.Identity != SessionIdentity(s))
                throw new InvalidOperationException("Plan does not match the authenticated source and configured destination.");
            if (p.Items == null || p.Folders == null || p.Items.Count > maxItems ||
                p.Folders.Count == 0 || p.Folders.Count > 20000)
                throw new InvalidOperationException("Invalid plan limits.");
            var root = s.InventoryService.GetRootFolder(destination);
            if (root == null || root.Owner != destination || root.ID.ToString() != p.DestinationRoot)
                throw new InvalidOperationException("Destination inventory root changed.");
            return p;
        }

        private Dictionary<string, JournalRow> ReadJournal(MigrationPlan plan)
        {
            var states = new Dictionary<string, JournalRow>();
            if (!File.Exists(JournalPath)) return states;
            using (var stream = File.OpenRead(JournalPath))
            {
                if (stream.Length > 0)
                {
                    stream.Seek(-1, SeekOrigin.End);
                    if (stream.ReadByte() != 10)
                        throw new IOException("Journal has an incomplete last line; preserve it and reconcile manually.");
                }
            }
            var eligible = plan.Items.Where(x => x.Category == "copy-transfer").Select(x => x.Id).ToHashSet();
            var used = new HashSet<string>();
            foreach (string line in File.ReadLines(JournalPath))
            {
                var entry = JsonSerializer.Deserialize<JournalRow>(line);
                if (entry == null || !eligible.Contains(entry.SourceId))
                    throw new IOException("Journal contains an unknown item.");
                states.TryGetValue(entry.SourceId, out var old);
                bool valid = entry.State switch
                {
                    "intent" => old == null,
                    "verified" => old?.State == "intent",
                    "skipped" => old == null || old.State == "intent",
                    _ => false
                };
                if (!valid || (entry.State == "verified" &&
                    (!UUID.TryParse(entry.DestinationId, out UUID destItem) || destItem == UUID.Zero ||
                    !used.Add(entry.DestinationId))))
                    throw new IOException("Journal state transition invalid; reconcile manually.");
                states[entry.SourceId] = entry;
            }
            return states;
        }

        private void Append(string id, string state, string target, string detail)
        {
            var row = new JournalRow(id, state, target, detail, DateTime.UtcNow);
            byte[] data = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(row) + "\n");
            using var stream = new FileStream(JournalPath, new FileStreamOptions
            {
                Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            stream.Write(data, 0, data.Length);
            stream.Flush(true);
        }

        private void CheckDestinationOffline(Scene s)
        {
            if (s.TryGetScenePresence(destination, out ScenePresence dst) &&
                !dst.IsChildAgent && dst.ControllingClient?.IsActive == true)
                throw new InvalidOperationException("Log the destination avatar out before bulk transfer or repair.");
            var info = s.GridUserService?.GetGridUserInfo(destination.ToString());
            if (info == null || info.Online)
                throw new InvalidOperationException("Destination must be offline grid-wide (GridUserService).");
        }

        private void VerifyTransferMode(Scene s, MigrationPlan p)
        {
            CheckPresence(s, false);
            CheckDestinationOffline(s);
            if (SessionIdentity(s) != p.Identity || s.Permissions.BypassPermissions() ||
                !s.Permissions.PropagatePermissions())
                throw new InvalidOperationException("Session changed or permission enforcement disabled.");
        }

        private async Task EnsureFolders(Scene s, MigrationPlan p, CancellationToken ct,
            int eligible, int completed, int skipped)
        {
            var inv = s.InventoryService;
            var ready = new HashSet<string> { p.DestinationRoot };
            int verifiedFolders = 0;
            var progressTimer = System.Diagnostics.Stopwatch.StartNew();
            void ReportFolders()
            {
                status = $"Preparing folders: {verifiedFolders}/{p.Folders.Count} verified.";
                Log.Info(Prefix + status);
                if (WebEnabled)
                    PublishProgress(p.Items.Count, eligible, completed, skipped, 0,
                        "running", verifiedFolders, p.Folders.Count);
                progressTimer.Restart();
            }
            ReportFolders();
            foreach (var row in p.Folders)
            {
                ct.ThrowIfCancellationRequested();
                VerifyTransferMode(s, p);
                if (!ready.Contains(row.TargetParent))
                    throw new InvalidOperationException("Invalid folder parent in plan.");
                var id = new UUID(row.TargetId);
                var parent = new UUID(row.TargetParent);
                var f = inv.GetFolder(destination, id);
                if (f == null)
                {
                    inv.AddFolder(new InventoryFolderBase(id, row.Name, destination, (short)-1, parent, 1));
                    f = inv.GetFolder(destination, id);
                }
                if (f == null || f.Owner != destination || f.ID != id || f.ParentID != parent ||
                    f.Name != row.Name || f.Type != -1)
                    throw new InvalidOperationException("Destination folder could not be verified: " + id);
                if (!ready.Add(row.TargetId)) throw new InvalidOperationException("Duplicate target folder.");
                verifiedFolders++;
                if (verifiedFolders == p.Folders.Count || progressTimer.ElapsedMilliseconds >= 5000)
                    ReportFolders();
                await Task.Delay(delayMs, ct);
            }
        }

        private void ResumeCommand(string module, string[] args)
        {
            if (!Selected()) return;
            int limit = int.MaxValue;
            if (args.Length > 3 || (args.Length == 3 && (!int.TryParse(args[2], out limit) || limit < 1)))
            {
                Log.Warn(Prefix + "Usage: safe-passage resume [max-items]");
                return;
            }
            Start((s, ct) => Monitored(s, ct, () => RunMigration(s, ct, limit)));
        }

        private async Task RunMigration(Scene s, CancellationToken ct, int limit)
        {
            CheckPresence(s, false);
            CheckDestinationOffline(s);
            using var jobLock = LockJob();
            var p = ReadPlan(s);
            VerifyTransferMode(s, p);
            var states = ReadJournal(p);
            var uncertain = states.Values.FirstOrDefault(x => x.State == "intent");
            if (uncertain != null)
                throw new InvalidOperationException("Uncertain prior transfer: " + uncertain.SourceId +
                    ". Reconcile or explicitly skip it before resuming.");
            var map = p.Folders.ToDictionary(x => x.SourceId);
            var eligible = p.Items.Where(x => x.Category == "copy-transfer").ToList();
            int completed = states.Values.Count(x => x.State == "verified");
            int skipped = states.Values.Count(x => x.State == "skipped");
            int processed = 0;
            await EnsureFolders(s, p, ct, eligible.Count, completed, skipped);
            status = "Destination folders verified; starting item transfers.";
            Log.Info(Prefix + status);
            if (WebEnabled)
                PublishProgress(p.Items.Count, eligible.Count, completed, skipped, 0, "running");
            var inv = s.InventoryService;
            foreach (var row in eligible)
            {
                if (states.ContainsKey(row.Id)) continue;
                if (processed >= limit) break;
                ct.ThrowIfCancellationRequested();
                VerifyTransferMode(s, p);
                var folder = map[row.Folder];
                UUID id = new UUID(row.Id), targetId = new UUID(folder.TargetId);
                var target = inv.GetFolder(destination, targetId);
                var item = inv.GetItem(source, id);
                if (target == null || target.Owner != destination || target.Type != -1 ||
                    target.ParentID.ToString() != folder.TargetParent)
                    throw new InvalidOperationException("Destination folder changed: " + targetId);
                if (item == null || item.Owner != source || item.Folder.ToString() != row.Folder ||
                    item.AssetID.ToString() != row.AssetId || item.Name != row.Name ||
                    item.AssetType != row.AssetType || item.InvType != row.InventoryType ||
                    item.CurrentPermissions != row.Current || item.BasePermissions != row.Base ||
                    item.NextPermissions != row.Next || Categorize(item) != "copy-transfer")
                    throw new InvalidOperationException("Source item changed or inaccessible: " + id +
                        ". No transfer attempted; restore the scanned item or seek administrator review.");
                ct.ThrowIfCancellationRequested();
                VerifyTransferMode(s, p);
                status = $"Transferring {completed + skipped + 1}/{eligible.Count}: {row.Name}";
                Log.Info(Prefix + status);
                // Durable intent precedes the normal HG transfer. A crash leaves an uncertain
                // state, not a retry. Do not alter source inventory from this module.
                Append(row.Id, "intent", null, "Transfer beginning");
                if (WebEnabled) PublishProgress(p.Items.Count, eligible.Count, completed, skipped, 1, "running");
                var result = s.GiveInventoryItem(destination, source, id, targetId, out string message);
                var persisted = result == null ? null : inv.GetItem(destination, result.ID);
                if (!Matches(persisted, row, targetId))
                    throw new InvalidOperationException("Transfer not confirmed: " + row.Id +
                        " returned " + (result?.ID.ToString() ?? "(no ID)") + " " + message +
                        ". Reconcile or skip; not automatically retried.");
                Append(row.Id, "verified", persisted.ID.ToString(), "Inventory entry verified; assets not independently audited");
                completed++;
                processed++;
                if (WebEnabled) PublishProgress(p.Items.Count, eligible.Count, completed, skipped, 0, "running");
                // Deliberately no unsolicited bulk item update: a viewer that has not
                // learned the new parent folder can move an item into Lost And Found.
                status = $"Verified {completed}/{eligible.Count}, explicitly skipped {skipped}, " +
                    $"excluded by scan {p.Items.Count - eligible.Count}.";
                Log.Info(Prefix + status);
                await Task.Delay(transferDelayMs, ct);
            }
            status = $"Verified {completed}/{eligible.Count}, explicitly skipped {skipped}, " +
                $"excluded {p.Items.Count - eligible.Count}, pending {eligible.Count - completed - skipped}. " +
                $"Destination folder UUID: {p.MigrationRoot}.";
            Log.Info(Prefix + status);
            WriteReport("bulk-summary", new { utc = DateTime.UtcNow, plan = PlanPath,
                p.MigrationRoot, eligible = eligible.Count, verified = completed, skipped,
                excluded = p.Items.Count - eligible.Count, pending = eligible.Count - completed - skipped,
                assetDependenciesVerified = false });
        }

        private bool Matches(InventoryItemBase item, ItemRow row, UUID folder) =>
            item != null && item.Owner == destination && item.Folder == folder &&
            item.AssetID.ToString() == row.AssetId && item.Name == row.Name &&
            item.AssetType == row.AssetType && item.InvType == row.InventoryType;

        private void ReconcileCommand(string module, string[] args)
        {
            if (!Selected() || args.Length != 4 || !UUID.TryParse(args[2], out UUID id) ||
                !UUID.TryParse(args[3], out UUID dest)) return;
            Start((s, ct) => Monitored(s, ct, () => Resolve(s, ct, id, dest, false)));
        }

        private void SkipCommand(string module, string[] args)
        {
            if (!Selected() || args.Length != 3 || !UUID.TryParse(args[2], out UUID id)) return;
            Start((s, ct) => Monitored(s, ct, () => Resolve(s, ct, id, UUID.Zero, true)));
        }

        private Task Resolve(Scene s, CancellationToken ct, UUID id, UUID dest, bool skip)
        {
            CheckPresence(s, false);
            CheckDestinationOffline(s);
            using var jobLock = LockJob();
            var p = ReadPlan(s);
            var states = ReadJournal(p);
            var row = p.Items.SingleOrDefault(x => x.Id == id.ToString() && x.Category == "copy-transfer");
            if (row == null) throw new InvalidOperationException("Not an eligible planned item.");
            states.TryGetValue(id.ToString(), out var state);
            if ((!skip && state?.State != "intent") ||
                (skip && state != null && state.State != "intent"))
                throw new InvalidOperationException("Item is not in a resolvable state.");
            ct.ThrowIfCancellationRequested();
            if (skip)
                Append(id.ToString(), "skipped", null, "Administrator explicitly skipped pending or uncertain transfer");
            else
            {
                var folder = new UUID(p.Folders.Single(x => x.SourceId == row.Folder).TargetId);
                if (dest == UUID.Zero || states.Values.Any(x => x.DestinationId == dest.ToString()) ||
                    !Matches(s.InventoryService.GetItem(destination, dest), row, folder))
                    throw new InvalidOperationException("Destination item does not match or was already claimed.");
                Append(id.ToString(), "verified", dest.ToString(), "Administrator reconciled matching inventory entry");
            }
            status = "Uncertain item resolved. Use resume to continue.";
            Log.Info(Prefix + status);
            return Task.CompletedTask;
        }

        private void RepairCommand(string module, string[] args)
        {
            if (!Selected() || args.Length != 2) return;
            Start((s, ct) => Monitored(s, ct, () => Repair(s, ct)));
        }

        private async Task Repair(Scene s, CancellationToken ct)
        {
            CheckPresence(s, false);
            CheckDestinationOffline(s);
            using var jobLock = LockJob();
            var p = ReadPlan(s);
            VerifyTransferMode(s, p);
            var states = ReadJournal(p);
            var inv = s.InventoryService;
            var map = p.Folders.ToDictionary(x => x.SourceId);
            var lost = inv.GetFolderForType(destination, FolderType.LostAndFound);
            if (lost == null || lost.Owner != destination || lost.Type != (short)FolderType.LostAndFound)
                throw new InvalidOperationException("Cannot verify destination Lost And Found folder.");
            int moved = 0, alreadyCorrect = 0, notMoved = 0;
            foreach (var row in p.Items)
            {
                if (!states.TryGetValue(row.Id, out var entry) || entry.State != "verified")
                    continue;
                ct.ThrowIfCancellationRequested();
                VerifyTransferMode(s, p);
                var f = map[row.Folder];
                UUID targetId = new UUID(f.TargetId);
                var item = inv.GetItem(destination, new UUID(entry.DestinationId));
                if (Matches(item, row, targetId))
                {
                    alreadyCorrect++;
                    continue;
                }
                // Only relocate the exact verified destination UUID, only when it
                // still contains the same asset/name/type and is in Lost And Found.
                // Never move an unrelated item or an item the user filed elsewhere.
                if (!Matches(item, row, lost.ID) || item.ID.ToString() != entry.DestinationId)
                {
                    notMoved++;
                    Log.Warn(Prefix + "Repair skipped missing or changed item " + entry.DestinationId);
                    continue;
                }
                var target = inv.GetFolder(destination, targetId);
                if (target == null || target.ID != targetId || target.Owner != destination ||
                    target.Type != -1 || target.ParentID.ToString() != f.TargetParent ||
                    target.Name != f.Name)
                {
                    notMoved++;
                    Log.Warn(Prefix + "Repair skipped missing or changed target " + targetId);
                    continue;
                }
                VerifyTransferMode(s, p);
                item.Folder = targetId;
                bool ok = inv.MoveItems(destination, new List<InventoryItemBase> { item });
                var after = inv.GetItem(destination, item.ID);
                if (!ok || !Matches(after, row, targetId) || after.ID != item.ID)
                    throw new InvalidOperationException("Repair move not verified: " + item.ID);
                moved++;
                await Task.Delay(delayMs, ct);
            }
            status = $"Repair: {moved} moved, {alreadyCorrect} already correct, {notMoved} unchanged.";
            Log.Info(Prefix + status);
            WriteReport("repair-summary", new { utc = DateTime.UtcNow, plan = PlanPath,
                moved, alreadyCorrect, notMoved });
        }

        // Only sanitized counts are readable by the web server. The bearer token
        // itself is stored in the private job directory, not in the public snapshot.
        private bool WebEnabled => !string.IsNullOrEmpty(statusDir);
        private string TokenPath => Path.Combine(JobDir, "status-token");
        private string GetStatusToken()
        {
            if (!WebEnabled) throw new InvalidOperationException("Web status is disabled.");
            if (!Directory.Exists(statusDir)) throw new IOException("StatusDirectory does not exist.");
            if (!File.Exists(TokenPath))
            {
                string generated = Convert.ToHexString(
                    System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                using var stream = new FileStream(TokenPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
                byte[] data = System.Text.Encoding.ASCII.GetBytes(generated);
                stream.Write(data, 0, data.Length);
                stream.Flush(true);
            }
            string token = File.ReadAllText(TokenPath).Trim();
            if (token.Length != 64 || token.Any(c => !"0123456789abcdef".Contains(c)))
                throw new IOException("Invalid private web status token.");
            return token;
        }

        private void PublishProgress(int total, int eligible, int verified, int skipped,
            int uncertain, string phase, int? foldersVerified = null, int? folderTotal = null)
        {
            string token = GetStatusToken();
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.ASCII.GetBytes(token))).ToLowerInvariant();
            string target = Path.Combine(statusDir, hash + ".json");
            string temp = Path.Combine(statusDir, "." + Guid.NewGuid().ToString("N") + ".tmp");
            var payload = new
            {
                phase, total, eligible, verified, skipped, excluded = total - eligible,
                uncertain, pending = eligible - verified - skipped - uncertain,
                foldersVerified, folderTotal,
                updatedUtc = DateTime.UtcNow, assetDependenciesVerified = false
            };
            try
            {
                using (var stream = new FileStream(temp, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead
                }))
                {
                    JsonSerializer.Serialize(stream, payload);
                    stream.Flush(true);
                }
                // Guarantee the PHP group can read, even with a restrictive service umask.
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
                File.Move(temp, target, true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        private void PublishSnapshot(MigrationPlan p, Dictionary<string, JournalRow> states, string phase)
        {
            int eligible = p.Items.Count(x => x.Category == "copy-transfer");
            int verified = states.Values.Count(x => x.State == "verified");
            int skipped = states.Values.Count(x => x.State == "skipped");
            int uncertain = states.Values.Count(x => x.State == "intent");
            if (phase == "settled")
                phase = uncertain > 0 ? "needs-attention" :
                    verified + skipped == eligible ? "complete" : "paused";
            if (uncertain > 0 && phase != "running") phase = "needs-attention";
            PublishProgress(p.Items.Count, eligible, verified, skipped, uncertain, phase);
        }

        // The monitor may read the private plan without a live source connection
        // solely to publish counters, never to authorize inventory writes.
        private MigrationPlan ReadStatusPlan()
        {
            var p = JsonSerializer.Deserialize<MigrationPlan>(File.ReadAllText(PlanPath));
            if (p == null || p.Version != 2 || p.Source != source.ToString() ||
                p.Destination != destination.ToString() ||
                (selectedIdentity != null && p.Identity != selectedIdentity) ||
                p.Items == null || p.Items.Count > maxItems)
                throw new IOException("Status plan is invalid.");
            return p;
        }

        private void PublishCurrent(string phase)
        {
            using var jobLock = LockJob();
            var p = ReadStatusPlan();
            PublishSnapshot(p, ReadJournal(p), phase);
        }

        private async Task Monitored(Scene s, CancellationToken ct, Func<Task> operation)
        {
            if (!WebEnabled) { await operation(); return; }
            // Do not start a new migration if its status cannot first be published.
            PublishCurrent("running");
            string phase = "settled";
            try { await operation(); }
            catch (OperationCanceledException) { throw; }
            catch
            {
                bool connected = s.TryGetScenePresence(source, out ScenePresence sp) &&
                    !sp.IsChildAgent && sp.ControllingClient?.IsActive == true;
                phase = connected ? "needs-attention" : "waiting-for-source";
                throw;
            }
            finally
            {
                try { PublishCurrent(phase); }
                catch (Exception ex)
                {
                    Log.Error(Prefix + "Unable to publish final web status; dashboard may be stale.", ex);
                }
            }
        }

        private void UrlCommand(string module, string[] args)
        {
            if (!Selected() || args.Length != 2) return;
            Start((s, ct) =>
            {
                CheckPresence(s, false);
                using var jobLock = LockJob();
                var p = ReadPlan(s);
                PublishSnapshot(p, ReadJournal(p), "settled");
                string url = statusBaseUrl + "#" + GetStatusToken();
                // Console operator must treat this URL as private; no public chat.
                Log.Info(Prefix + "PRIVATE read-only status URL: " + url);
                if (s.TryGetScenePresence(source, out ScenePresence src) &&
                    !src.IsChildAgent && src.ControllingClient?.IsActive == true)
                    src.ControllingClient.SendAgentAlertMessage("Your private Safe Passage status URL: " + url, false);
                status = "Private status link issued.";
                return Task.CompletedTask;
            });
        }

        private string WriteReport(string kind, object report)
        {
            // Pilot directory must be created in advance, private to the service account.
            if (!Directory.Exists(reportDir))
                throw new IOException("Private report directory does not exist: " + reportDir);
            string path = Path.Combine(reportDir,
                $"{kind}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            };
            using var stream = new FileStream(path, options);
            JsonSerializer.Serialize(stream, report, new JsonSerializerOptions { WriteIndented = true });
            stream.Flush(true);
            return path;
        }
    }
}

