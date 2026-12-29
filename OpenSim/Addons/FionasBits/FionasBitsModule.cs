#nullable enable

using System;
using System.Linq;
using System.Threading;
using System.Collections.Concurrent;
using log4net;
using Mono.Addins;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;

[assembly: Addin("OpenSim.Addons.FionasBits", OpenSim.VersionInfo.VersionNumber)]
[assembly: AddinDependency("OpenSim.Region.Framework", OpenSim.VersionInfo.VersionNumber)]

namespace OpenSim.Addons.FionasBits;

[Extension(Path = "/OpenSim/RegionModules", NodeName = "RegionModule", Id = "FionasBitsModule")]
public sealed class FionasBitsModule : ISharedRegionModule, IMoneyModule
{
    private const int Gift = 5001;
    private const int PayObject = 5008;
    private const int AwardSeconds = 300;
    private const int AwardWindowSeconds = 25;
    private static readonly ILog Log = LogManager.GetLogger(typeof(FionasBitsModule));

    private readonly ConcurrentDictionary<UUID, Scene> _scenes = new();
    private readonly ConcurrentDictionary<IClientAPI, ClientState> _clients = new();
    private WalletStore? _store;
    private Timer? _timer;
    private int _polling;
    private UUID _scope;
    private bool _enableLandSales;

    // Serializes balance reads and sends on an individual viewer circuit.
    private sealed class ClientState(MoneyTransferRequest transfer)
    {
        internal readonly MoneyTransferRequest Transfer = transfer;
        internal int? LastBalance;
        internal long LastAwardInterval = -1;
    }

    public string Name => "FionasBitsModule";
    public Type ReplaceableInterface => null!;
    public int UploadCharge => 0;
    public int GroupCreationCharge => 0;
    public event ObjectPaid? OnObjectPaid;

    public void Initialise(IConfigSource source)
    {
        var config = source.Configs["FionasBits"];
        if (config?.GetBoolean("Enabled", false) != true)
            return;

        string connectionString = config.GetString("ConnectionString", "");
        if (string.IsNullOrWhiteSpace(connectionString) ||
            !UUID.TryParse(config.GetString("ScopeID", UUID.Zero.ToString()), out _scope))
        {
            Log.Error("[FIONA'S BITS] Check ConnectionString and ScopeID. Module disabled.");
            return;
        }

        _store = new WalletStore(connectionString);
        _enableLandSales = config.GetBoolean("EnableLandSales", false);
        Log.Info($"[FIONA'S BITS] Enabled. Land sales: {_enableLandSales}.");
    }

    public void PostInitialise()
    {
        if (_store != null)
            _timer = new Timer(Poll, null, TimeSpan.FromSeconds(Random.Shared.Next(1, 6)),
                TimeSpan.FromSeconds(10));
    }

    public void AddRegion(Scene scene)
    {
        if (_store == null || !_scenes.TryAdd(scene.RegionInfo.RegionID, scene))
            return;

        scene.RegisterModuleInterface<IMoneyModule>(this);
        scene.EventManager.OnNewClient += NewClient;
        scene.EventManager.OnClientClosed += ClientClosed;
        scene.EventManager.OnValidateLandBuy += ValidateLandBuy;
    }

    public void RegionLoaded(Scene scene)
    {
        if (_scenes.ContainsKey(scene.RegionInfo.RegionID) &&
            !ReferenceEquals(scene.RequestModuleInterface<IMoneyModule>(), this))
        {
            Log.Error("[FIONA'S BITS] Another money module is active. Disable it for this instance.");
            RemoveRegion(scene);
        }
    }

    public void RemoveRegion(Scene scene)
    {
        if (!_scenes.TryRemove(scene.RegionInfo.RegionID, out _))
            return;

        scene.EventManager.OnNewClient -= NewClient;
        scene.EventManager.OnClientClosed -= ClientClosed;
        scene.EventManager.OnValidateLandBuy -= ValidateLandBuy;
        scene.UnregisterModuleInterface<IMoneyModule>(this);
        foreach (var client in _clients.Keys)
        {
            if (ReferenceEquals(client.Scene, scene))
                Detach(client);
        }
    }

    public void Close()
    {
        _timer?.Dispose();
        foreach (var scene in _scenes.Values)
            RemoveRegion(scene);
    }

    private void NewClient(IClientAPI client)
    {
        MoneyTransferRequest transfer = (source, destination, amount, type, _) =>
            ViewerPayment(client, source, destination, amount, type);
        if (!_clients.TryAdd(client, new ClientState(transfer)))
            return;

        client.OnMoneyTransferRequest += transfer;
        client.OnMoneyBalanceRequest += BalanceRequest;
        client.OnEconomyDataRequest += EconomyRequest;
        client.OnRequestPayPrice += PayPriceRequest;
        client.OnObjectBuy += BuyFreeObject;
    }

    private void ClientClosed(UUID avatar, Scene scene)
    {
        foreach (var client in _clients.Keys)
        {
            if (client.AgentId == avatar && ReferenceEquals(client.Scene, scene))
                Detach(client);
        }
    }

    private void Detach(IClientAPI client)
    {
        if (!_clients.TryRemove(client, out var state))
            return;

        client.OnMoneyTransferRequest -= state.Transfer;
        client.OnMoneyBalanceRequest -= BalanceRequest;
        client.OnEconomyDataRequest -= EconomyRequest;
        client.OnRequestPayPrice -= PayPriceRequest;
        client.OnObjectBuy -= BuyFreeObject;
    }

    private static bool IsRootClient(IClientAPI client, Scene scene) =>
        client.IsActive && scene.TryGetSceneRootPresence(client.AgentId, out var presence) &&
        !presence.IsNPC && !presence.IsDeleted && ReferenceEquals(presence.ControllingClient, client);

    private bool IsLocal(Scene scene, UUID avatar) =>
        avatar != UUID.Zero && scene.UserManagementModule?.IsLocalGridUser(avatar) == true &&
        scene.UserAccountService.GetUserAccount(_scope, avatar) != null;

    private void BalanceRequest(IClientAPI client, UUID avatar, UUID session, UUID transaction)
    {
        if (avatar != client.AgentId || session != client.SessionId || client.Scene is not Scene scene ||
            !IsRootClient(client, scene) || !_clients.TryGetValue(client, out var state))
            return;

        try
        {
            lock (state)
            {
                int balance = IsLocal(scene, avatar) ? GetBalance(avatar) : 0;
                SendBalance(client, transaction, balance);
                state.LastBalance = balance;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("[FIONA'S BITS] Viewer balance request failed.", ex);
            client.SendAlertMessage("Fiona’s Bits is temporarily unavailable.");
        }
    }

    private static void SendBalance(IClientAPI client, UUID transaction, int balance) =>
        client.SendMoneyBalance(transaction, true, Array.Empty<byte>(), balance,
            0, UUID.Zero, false, UUID.Zero, false, 0, string.Empty);

    private static void EconomyRequest(IClientAPI client)
    {
        if (client.Scene is Scene scene)
            client.SendEconomyData(0, scene.RegionInfo.ObjectCapacity, 0, 0, 0, 0, 0, 0,
                0, 0, 0, 0, 0, 0, 0, 0, 0);
    }

    private static void PayPriceRequest(IClientAPI client, UUID objectId)
    {
        if (client.Scene is Scene scene && scene.GetSceneObjectPart(objectId)?.ParentGroup?.RootPart is { } root)
            client.SendPayPrice(objectId, root.PayPrice);
    }

    private static void BuyFreeObject(IClientAPI client, UUID avatar, UUID session, UUID groupId,
        UUID folder, uint objectLocalId, byte saleType, int salePrice)
    {
        if (avatar != client.AgentId || session != client.SessionId ||
            client.Scene is not Scene scene || !IsRootClient(client, scene))
            return;

        try
        {
            var part = scene.GetSceneObjectPart(objectLocalId);
            if (part == null || !part.IsRoot ||
                part.ParentGroup is not { IsDeleted: false, IsAttachment: false } ||
                (SaleType)saleType is not (SaleType.Original or SaleType.Copy or SaleType.Contents) ||
                part.ObjectSaleType != saleType || part.SalePrice != salePrice)
            {
                client.SendAlertMessage("This object's sale is no longer available at that price.");
                return;
            }

            if (salePrice != 0)
            {
                client.SendAlertMessage("Fiona’s Bits currently supports only free object purchases.");
                return;
            }

            var sales = scene.RequestModuleInterface<IBuySellModule>();
            if (sales == null)
            {
                client.SendAlertMessage("Object purchases are unavailable in this region.");
                return;
            }

            sales.BuyObject(client, folder, objectLocalId, saleType, salePrice);
        }
        catch (Exception ex)
        {
            Log.Warn("[FIONA'S BITS] Free object purchase could not be confirmed.", ex);
            client.SendAlertMessage("The purchase could not be confirmed. Check your inventory or the object before trying again.");
        }
    }

    // The core land module validates the parcel first and invokes our
    // deferred settlement callback immediately before changing ownership.
    // Never debit in the ordinary validation event: validator order varies.
    private void ValidateLandBuy(object sender, EventManager.LandBuyArgs e)
    {
        Log.Info(
            $"[FIONA'S BITS] Land buy request: " +
            $"buyer={e.agentId}, parcel={e.parcelLocalID}, " +
            $"price={e.parcelPrice}, area={e.parcelArea}, " +
            $"final={e.final}, groupOwned={e.groupOwned}, " +
            $"removeContribution={e.removeContribution}");
        if (sender is not Scene scene ||
            !ReferenceEquals(scene.RequestModuleInterface<IMoneyModule>(), this) ||
            !_scenes.ContainsKey(scene.RegionInfo.RegionID) ||
            !scene.TryGetSceneRootPresence(e.agentId, out var presence) ||
            !IsRootClient(presence.ControllingClient, scene))
            return;

        var client = presence.ControllingClient;
        e.economyValidated = false;
        try
        {
            if (!_enableLandSales || !scene.RegionInfo.RegionSettings.AllowLandResell)
            {
                client.SendAlertMessage("Land sales are disabled in this region.");
                return;
            }

            if (!e.final || e.groupOwned)
            {
                client.SendAlertMessage("Fiona’s Bits supports finalized individual parcel purchases only.");
                return;
            }

            var land = scene.LandChannel?.GetLandObject(e.parcelLocalID);
            if (land == null)
            {
                client.SendAlertMessage("This parcel is no longer available.");
                return;
            }

            var data = land.LandData;
            UUID seller = data.OwnerID;
            UUID parcel = data.GlobalID;
            int amount = data.SalePrice;

            if (!MatchesLandSale(data, e, seller, parcel, amount))
            {
                client.SendAlertMessage("This parcel is not available to you at the quoted price.");
                return;
            }

            if (!IsLocal(scene, e.agentId) || !IsLocal(scene, seller))
            {
                client.SendAlertMessage("Parcel purchases require two Holoneon accounts.");
                return;
            }

            // The core invokes this only after its own land validation has
            // succeeded, while holding its land-list lock.
            e.TrySettleEconomy = () =>
                SettleLandBuy(scene, client, e, seller, parcel, amount);
        }
        catch (Exception ex)
        {
            Log.Warn("[FIONA'S BITS] Land purchase validation failed.", ex);
            client.SendAlertMessage("Land purchase validation failed. Please try again later.");
        }
    }

    private static bool MatchesLandSale(LandData data, EventManager.LandBuyArgs e,
        UUID seller, UUID parcel, int amount) =>
        !data.IsGroupOwned && !e.groupOwned && e.final &&
        seller != UUID.Zero && seller != e.agentId && parcel != UUID.Zero &&
        data.OwnerID == seller && data.GlobalID == parcel &&
        data.SalePrice == amount && amount >= 0 && e.parcelPrice == amount &&
        data.Area == e.parcelArea && (data.Flags & (uint)ParcelFlags.ForSale) != 0 &&
        (data.AuthBuyerID == UUID.Zero || data.AuthBuyerID == e.agentId) &&
        (amount > 0 || data.AuthBuyerID == e.agentId);

    private bool SettleLandBuy(Scene scene, IClientAPI client, EventManager.LandBuyArgs e,
        UUID seller, UUID parcel, int amount)
    {
        UUID entry = UUID.Random();
        try
        {
            var land = scene.LandChannel?.GetLandObject(e.parcelLocalID);
            if (!_enableLandSales || !scene.RegionInfo.RegionSettings.AllowLandResell ||
                !IsRootClient(client, scene) || !e.landValidated ||
                e.parcelOwnerID != seller || land == null ||
                !MatchesLandSale(land.LandData, e, seller, parcel, amount) ||
                !IsLocal(scene, e.agentId) || !IsLocal(scene, seller))
            {
                client.SendAlertMessage("The parcel sale changed or is no longer authorized.");
                return false;
            }

            // Free transfers have no wallet movement. Paid transactions use
            // the existing atomic debit/credit and ledger transaction.
            if (amount > 0 &&
                !TryTransfer(scene, entry, e.agentId, seller, parcel,
                    amount, "land_purchase", out var message))
            {
                client.SendAlertMessage(message);
                return false;
            }

            e.amountDebited = amount;
            Log.Info($"[FIONA'S BITS] Parcel settlement authorized: entry={entry}, " +
                $"parcel={parcel}, buyer={e.agentId}, seller={seller}, amount={amount}.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[FIONA'S BITS] Parcel settlement could not be confirmed: " +
                $"entry={entry}, parcel={parcel}, buyer={e.agentId}, seller={seller}, amount={amount}.", ex);
            client.SendAlertMessage("The purchase could not be confirmed. Check your balance and parcel ownership before retrying.");
            return false;
        }
    }

    private static bool AllowsPayment(SceneObjectPart root, int amount)
    {
        // LSL PAY_HIDE is -1. A fixed price accepts only the configured amount.
        int[] prices = root.PayPrice;
        return prices.Length > 0 && (prices[0] == -2 || prices.Contains(amount));
    }

    private void ViewerPayment(IClientAPI client, UUID source, UUID destination, int amount, int type)
    {
        if (source != client.AgentId || client.Scene is not Scene scene ||
            !IsRootClient(client, scene) || !_clients.TryGetValue(client, out var state) ||
            (type != Gift && type != PayObject))
            return;

        try
        {
            UUID recipient = destination;
            UUID paidPart = UUID.Zero;
            if (type == PayObject)
            {
                var part = scene.GetSceneObjectPart(destination);
                var group = part?.ParentGroup;
                if (group == null || group.IsDeleted || group.IsAttachment ||
                    !AllowsPayment(group.RootPart, amount))
                {
                    client.SendAlertMessage("This object is unavailable or does not accept that amount.");
                    return;
                }
                recipient = group.OwnerID;
                paidPart = part!.UUID;
            }

            UUID entry = UUID.Random();
            if (!TryTransfer(scene, entry, source, recipient, paidPart, amount,
                type == Gift ? "tip" : "object_payment", out var message))
            {
                client.SendAlertMessage(message);
                return;
            }

            if (paidPart != UUID.Zero)
                NotifyObjectPaid(paidPart, source, amount);

            client.SendAlertMessage($"You paid {amount} {(amount == 1 ? "Bit" : "Bits")}.");
            lock (state)
            {
                int balance = GetBalance(source);
                SendBalance(client, entry, balance);
                state.LastBalance = balance;
            }
        }
        catch (Exception ex)
        {
            Log.Error("[FIONA'S BITS] Viewer payment or balance update failed.", ex);
            client.SendAlertMessage("Fiona’s Bits could not confirm the balance update. Check your balance before trying again.");
        }
    }

    private void NotifyObjectPaid(UUID objectId, UUID payer, int amount)
    {
        if (OnObjectPaid is not { } subscribers)
            return;

        foreach (ObjectPaid handler in subscribers.GetInvocationList())
        {
            try
            {
                handler(objectId, payer, amount);
            }
            catch (Exception ex)
            {
                Log.Warn("[FIONA'S BITS] A committed object payment could not be delivered to a script.", ex);
            }
        }
    }

    private bool TryTransfer(Scene scene, UUID entry, UUID sender, UUID recipient, UUID objectId,
        int amount, string kind, out string message)
    {
        if (amount <= 0 || sender == recipient)
        {
            message = "Enter a positive amount and choose a different recipient.";
            return false;
        }
        if (!IsLocal(scene, sender) || !IsLocal(scene, recipient))
        {
            message = "Fiona’s Bits payments require two Holoneon accounts.";
            return false;
        }
        return _store!.Transfer(entry, sender, recipient, objectId, amount, kind, out message);
    }

    private void Poll(object? _)
    {
        if (Interlocked.Exchange(ref _polling, 1) != 0)
            return;

        try
        {
            var active = _clients.Where(pair => pair.Key.Scene is Scene scene &&
                _scenes.ContainsKey(scene.RegionInfo.RegionID) && IsRootClient(pair.Key, scene)).ToArray();
            if (active.Length == 0)
                return;

            using var connection = _store!.Connect();
            long now = WalletStore.DatabaseTime(connection);
            long interval = now / AwardSeconds;
            bool awardWindow = now % AwardSeconds < AwardWindowSeconds;
            foreach (var (client, state) in active)
            {
                var scene = (Scene)client.Scene;
                lock (state)
                {
                    if (!IsRootClient(client, scene) || !IsLocal(scene, client.AgentId))
                        continue;

                    int balance;
                    if (awardWindow && state.LastAwardInterval != interval)
                    {
                        balance = WalletStore.Award(connection, client.AgentId, interval);
                        state.LastAwardInterval = interval;
                    }
                    else
                    {
                        balance = WalletStore.Balance(connection, client.AgentId);
                    }

                    if (state.LastBalance != balance)
                    {
                        SendBalance(client, UUID.Random(), balance);
                        state.LastBalance = balance;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("[FIONA'S BITS] Award and balance refresh pass failed.", ex);
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }

    public int GetBalance(UUID avatar)
    {
        using var connection = _store!.Connect();
        return WalletStore.Balance(connection, avatar);
    }

    // The only nonzero costs this module handles are explicit transfers.
    public bool AmountCovered(UUID avatar, int amount) => amount == 0;

    public bool UploadCovered(UUID avatar, int amount) => AmountCovered(avatar, amount);
    public void ApplyCharge(UUID avatar, int amount, MoneyTransactionType type, string extraData = "") { }
    public void ApplyUploadCharge(UUID avatar, int amount, string text) { }

    public bool ObjectGiveMoney(UUID objectID, UUID fromID, UUID toID, int amount, UUID txn, out string reason)
    {
        try
        {
            foreach (var scene in _scenes.Values)
            {
                if (scene.GetSceneObjectPart(objectID)?.ParentGroup is { IsDeleted: false } group &&
                    group.OwnerID == fromID)
                {
                    return TryTransfer(scene, txn == UUID.Zero ? UUID.Random() : txn, fromID, toID,
                        objectID, amount, "script_payment", out reason);
                }
            }
            reason = "The paying object is unavailable or has changed owners.";
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("[FIONA'S BITS] Script payment could not be confirmed.", ex);
            reason = "The payment could not be confirmed.";
            return false;
        }
    }

    public bool MoveMoney(UUID fromUser, UUID toUser, int amount, MoneyTransactionType type, string text)
    {
        // Restrict internal requests to gifts. Other simulator features have no configured charges.
        if ((int)type != Gift || _scenes.Values.FirstOrDefault() is not { } scene)
            return false;
        try
        {
            return TryTransfer(scene, UUID.Random(), fromUser, toUser, UUID.Zero,
                amount, "transfer", out _);
        }
        catch (Exception ex)
        {
            Log.Error("[FIONA'S BITS] Internal transfer could not be confirmed.", ex);
            return false;
        }
    }

    public void MoveMoney(UUID fromUser, UUID toUser, int amount, string text) =>
        MoveMoney(fromUser, toUser, amount, (MoneyTransactionType)Gift, text);
}

