using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using log4net;
using Nini.Config;
using OpenMetaverse;
using OpenMetaverse.StructuredData;
using OpenSim.Framework.Servers.HttpServer;
using OpenSim.Server.Handlers.Base;
using OpenSim.Services.Interfaces;

namespace OpenSim.Services.LLLoginService
{
    // Keep login grants in the process that authenticates local logins. A region can
    // retrieve an existing grant with circuit credentials, but cannot create one.
    public sealed class ImHistoryConnector : ServiceConnector
    {
        private sealed record Grant(UUID Avatar, UUID Session, UUID SecureSession,
            DateTime Deadline, string Token, IPresenceService Presence,
            IUserAccountService Accounts, UUID Scope)
        {
            public bool Active
            {
                get
                {
                    if (Presence.GetAgent(Session)?.UserID != Avatar.ToString())
                        return false;
                    lock (GrantLock)
                        return ByAvatar.TryGetValue(Avatar, out Grant current) && ReferenceEquals(current, this);
                }
            }
            public bool CanRead => DateTime.UtcNow < Deadline && Active;
        }

        private static readonly ILog Log = LogManager.GetLogger(typeof(ImHistoryConnector));
        private static readonly object GrantLock = new();
        private static readonly Dictionary<UUID, Grant> ByAvatar = new();
        private static readonly Dictionary<string, Grant> ByToken = new(StringComparer.Ordinal);
        private static int? TokenHours;
        private readonly byte[] regionSecret;
        private readonly ImHistoryStore store;
        private readonly Timer maintenance;

        public ImHistoryConnector(IConfigSource config, IHttpServer server, string configName)
            : base(config, server, configName)
        {
            IConfig settings = config.Configs["IMHistory"];
            if (settings?.GetBoolean("Enabled", false) != true)
            {
                Log.Info("[IM HISTORY]: Disabled. Set [IMHistory] Enabled = true to enable.");
                return;
            }

            int days = settings.GetInt("RetentionDays", 30);
            int hours = settings.GetInt("TokenHours", 8);
            if (days < 1 || days > 3650 || hours < 0 || hours > 8760)
                throw new InvalidOperationException("Invalid IM history retention or token lifetime.");

            regionSecret = LoadSecret(settings.GetString("RegionSecretEnvironment", "OPENSIM_IM_HISTORY_REGION_SECRET"));
            string provider = settings.GetString("KeyProvider", "Local").Trim();
            bool useOpenBao = provider.Equals("OpenBao", StringComparison.OrdinalIgnoreCase);
            bool useAwsKms = provider.Equals("AwsKms", StringComparison.OrdinalIgnoreCase);
            if (!useOpenBao && !useAwsKms && !provider.Equals("Local", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("IM history KeyProvider must be Local, OpenBao or AwsKms.");

            ImHistoryOpenBao openBao = useOpenBao || !string.IsNullOrWhiteSpace(settings.GetString("OpenBaoAddress", ""))
                ? new ImHistoryOpenBao(settings) : null;
            ImHistoryAwsKms awsKms = useAwsKms || !string.IsNullOrWhiteSpace(settings.GetString("AwsKmsKeyArn", ""))
                ? new ImHistoryAwsKms(settings) : null;
            ImHistoryDailyKeys writeProvider = useAwsKms ? (ImHistoryDailyKeys)awsKms : useOpenBao ? openBao : null;
            store = new ImHistoryStore(settings.GetString("ConnectionString", ""), days,
                LoadArchiveKey(settings, required: writeProvider == null), openBao, awsKms, writeProvider);
            server.AddStreamHandler(new Handler(this, "POST", "/im-history/internal/caps", IssueCaps));
            server.AddStreamHandler(new Handler(this, "POST", "/im-history/internal/archive", Archive));
            server.AddStreamHandler(new Handler(this, "GET", "/im-history/list/", List));
            server.AddStreamHandler(new Handler(this, "POST", "/im-history/page/", Page));
            TokenHours = hours;
            maintenance = new Timer(Maintain);
            maintenance.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            Log.Info($"[IM HISTORY]: Enabled. Archive and history handlers registered on port {server.Port}.");
        }

        private static byte[] LoadSecret(string variable)
        {
            return DecodeSecret(Environment.GetEnvironmentVariable(variable), $"environment variable {variable}");
        }

        private static byte[] LoadArchiveKey(IConfig settings, bool required)
        {
            string credential = settings.GetString("KeyCredential", "").Trim();
            if (credential.Length == 0)
            {
                string variable = settings.GetString("KeyEnvironment", "OPENSIM_IM_HISTORY_AES_KEY");
                string valueFromEnvironment = Environment.GetEnvironmentVariable(variable);
                return required || !string.IsNullOrEmpty(valueFromEnvironment)
                    ? DecodeSecret(valueFromEnvironment, $"environment variable {variable}") : null;
            }

            if (credential is "." or ".." || !Array.TrueForAll(credential.ToCharArray(),
                c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                throw new InvalidOperationException("IM history KeyCredential must be a systemd credential name.");

            string directory = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
            if (string.IsNullOrEmpty(directory) || !Path.IsPathFullyQualified(directory))
                throw new InvalidOperationException("IM history KeyCredential is set, but CREDENTIALS_DIRECTORY is unavailable.");

            string value;
            try
            {
                value = File.ReadAllText(Path.Combine(directory, credential));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"IM history cannot read systemd credential {credential}.");
            }

            return DecodeSecret(value, $"systemd credential {credential}");
        }

        private static byte[] DecodeSecret(string value, string source)
        {
            if (!string.IsNullOrEmpty(value))
            {
                try
                {
                    byte[] bytes = Convert.FromBase64String(value);
                    if (bytes.Length == 32)
                        return bytes;
                }
                catch (FormatException) { }
            }
            throw new InvalidOperationException($"IM history requires a base64-encoded 32-byte secret in {source}.");
        }

        internal static void Login(UUID avatar, UUID session, UUID secureSession,
            IPresenceService presence, IUserAccountService accounts, UUID scope)
        {
            if (TokenHours is not int hours || presence == null)
                return;

            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            Grant grant = new(avatar, session, secureSession,
                hours == 0 ? DateTime.MaxValue : DateTime.UtcNow.AddHours(hours),
                token, presence, accounts, scope);
            lock (GrantLock)
            {
                if (ByAvatar.TryGetValue(avatar, out Grant old))
                    ByToken.Remove(old.Token);
                ByAvatar[avatar] = grant;
                ByToken.Add(token, grant);
            }
        }

        internal static void Cancel(UUID avatar, UUID session)
        {
            lock (GrantLock)
            {
                if (ByAvatar.TryGetValue(avatar, out Grant grant) && grant.Session == session)
                {
                    ByAvatar.Remove(avatar);
                    ByToken.Remove(grant.Token);
                }
            }
        }

        private void Maintain(object state)
        {
            try
            {
                Grant[] grants;
                lock (GrantLock)
                    grants = new List<Grant>(ByAvatar.Values).ToArray();
                foreach (Grant grant in grants)
                {
                    if (!grant.Active)
                        Cancel(grant.Avatar, grant.Session);
                    else if (DateTime.UtcNow >= grant.Deadline)
                    {
                        lock (GrantLock)
                            ByToken.Remove(grant.Token);
                    }
                }
                store.Purge();
            }
            catch (Exception ex)
            {
                Log.Warn($"[IM HISTORY]: Maintenance failed ({ex.GetType().Name}).");
            }
            finally
            {
                maintenance?.Change(TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
            }
        }

        private static bool TryUuid(string text, out UUID id)
            => UUID.TryParse(text, out id) && !id.IsZero() && id.ToString() == text;

        private static OSDMap ReadMap(Stream request)
        {
            using MemoryStream data = new();
            byte[] buffer = new byte[4096];
            int count;
            while ((count = request.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (data.Length + count > 16384)
                    return null;
                data.Write(buffer, 0, count);
            }
            try
            {
                return OSDParser.DeserializeLLSDXml(data.ToArray()) as OSDMap;
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or FormatException or ArgumentException)
            {
                return null;
            }
        }

        private Grant RegionGrant(OSDMap input)
        {
            if (!TryUuid(input["avatar"].AsString(), out UUID avatar))
                return null;
            Grant grant;
            lock (GrantLock)
                ByAvatar.TryGetValue(avatar, out grant);
            if (grant == null || input["session"].AsString() != grant.Session.ToString()
                || input["secure_session"].AsString() != grant.SecureSession.ToString() || !grant.Active)
                return null;
            return grant;
        }

        private static Grant ViewerGrant(string path, string prefix)
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal) || path.Length != prefix.Length + 64)
                return null;
            Grant grant;
            lock (GrantLock)
                ByToken.TryGetValue(path[prefix.Length..], out grant);
            return grant?.CanRead == true ? grant : null;
        }

        private OSD IssueCaps(string path, Stream body, IOSHttpRequest request, IOSHttpResponse response)
        {
            OSDMap input = ReadMap(body);
            Grant grant = input == null ? null : RegionGrant(input);
            if (grant == null || DateTime.UtcNow >= grant.Deadline)
                return Error(response, 403);
            return new OSDMap { ["token"] = OSD.FromString(grant.Token) };
        }

        private OSD Archive(string path, Stream body, IOSHttpRequest request, IOSHttpResponse response)
        {
            OSDMap input = ReadMap(body);
            Grant grant = input == null ? null : RegionGrant(input);
            if (grant == null)
                return Error(response, 403);

            if (!TryUuid(input["recipient"].AsString(), out UUID recipient) || recipient == grant.Avatar
                || input["message"].Type != OSDType.String)
                return Error(response, 400);

            UserAccount to = grant.Accounts.GetUserAccount(grant.Scope, recipient);
            UserAccount from = grant.Accounts.GetUserAccount(grant.Scope, grant.Avatar);
            if (to?.LocalToGrid != true || from?.LocalToGrid != true)
                return Error(response, 404);

            string message = input["message"].AsString();
            if (Encoding.UTF8.GetByteCount(message) > 1024 || message.Contains('\0')
                || Encoding.UTF8.GetByteCount(from.Name) > 256 || from.Name.Contains('\0'))
                return Error(response, 400);
            store.Archive(grant.Avatar.ToString(), recipient.ToString(), from.Name, message);
            response.StatusCode = 204;
            return null;
        }

        private OSD List(string path, Stream body, IOSHttpRequest request, IOSHttpResponse response)
        {
            Grant grant = ViewerGrant(path, "/im-history/list/");
            if (grant == null)
                return Error(response, 403);
            OSD list = store.List(grant.Avatar.ToString());
            return grant.CanRead ? list : Error(response, 403);
        }

        private OSD Page(string path, Stream body, IOSHttpRequest request, IOSHttpResponse response)
        {
            Grant grant = ViewerGrant(path, "/im-history/page/");
            if (grant == null)
                return Error(response, 403);

            OSDMap input = ReadMap(body);
            if (input == null || input["conversation_id"].Type != OSDType.String
                || input["limit"].Type != OSDType.Integer || input["limit"].AsInteger() != 100)
                return Error(response, 400);

            string conversation = input["conversation_id"].AsString();
            string[] pair = conversation.Split('_');
            if (pair.Length != 2 || !TryUuid(pair[0], out _) || !TryUuid(pair[1], out _)
                || string.CompareOrdinal(pair[0], pair[1]) >= 0)
                return Error(response, 400);
            string avatar = grant.Avatar.ToString();
            if (pair[0] != avatar && pair[1] != avatar)
                return Error(response, 404);

            string cursor = null;
            byte[] key = null;
            if (input.TryGetValue("before_msg_id", out OSD before))
            {
                cursor = before.AsString();
                if (before.Type != OSDType.String || !ImHistoryStore.TryOrderKey(cursor, out key))
                    return Error(response, 400);
            }

            OSDMap page = new()
            {
                ["conversation_id"] = OSD.FromString(conversation),
                ["limit"] = OSD.FromInteger(100),
                ["messages"] = store.Page(pair[0], pair[1], key)
            };
            if (cursor != null)
                page["before_msg_id"] = OSD.FromString(cursor);
            return grant.CanRead ? page : Error(response, 403);
        }

        private static OSD Error(IOSHttpResponse response, int status)
        {
            response.StatusCode = status;
            return null;
        }

        private sealed class Handler : BaseStreamHandler
        {
            private readonly ImHistoryConnector owner;
            private readonly Func<string, Stream, IOSHttpRequest, IOSHttpResponse, OSD> dispatch;
            private readonly bool internalRoute;

            public Handler(ImHistoryConnector owner, string method, string path,
                Func<string, Stream, IOSHttpRequest, IOSHttpResponse, OSD> dispatch)
                : base(method, path)
            {
                this.owner = owner;
                this.dispatch = dispatch;
                internalRoute = path.StartsWith("/im-history/internal/", StringComparison.Ordinal);
            }

            protected override byte[] ProcessRequest(string path, Stream body,
                IOSHttpRequest request, IOSHttpResponse response)
            {
                response.ContentType = "application/llsd+xml";
                response.AddHeader("Cache-Control", "no-store");
                if (internalRoute)
                {
                    string authorization = request.Headers["Authorization"];
                    string expected = "Bearer " + Convert.ToBase64String(owner.regionSecret);
                    if (path != Path || authorization == null || !CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(authorization), Encoding.UTF8.GetBytes(expected)))
                    {
                        response.StatusCode = 403;
                        return Array.Empty<byte>();
                    }
                }

                try
                {
                    OSD result = dispatch(path, body, request, response);
                    return result == null ? Array.Empty<byte>() : OSDParser.SerializeLLSDXmlBytes(result);
                }
                catch (Exception ex)
                {
                    Log.Warn($"[IM HISTORY]: Request failed ({ex.GetType().Name}).");
                    response.StatusCode = 503;
                    return Array.Empty<byte>();
                }
            }
        }
    }
}
