using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using log4net;
using Nini.Config;
using OpenMetaverse;
using OpenMetaverse.StructuredData;
using OpenSim.Framework;
using Caps = OpenSim.Framework.Capabilities.Caps;

namespace OpenSim.Region.CoreModules.Avatar.InstantMessage
{
    internal sealed class ImHistoryClient
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(ImHistoryClient));
        private static readonly HttpClient Http = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        })
        {
            Timeout = TimeSpan.FromSeconds(3),
            MaxResponseContentBufferSize = 16384
        };
        private static readonly SemaphoreSlim ArchiveSlots = new(64);
        private readonly Uri internalBase;
        private readonly string publicBase;
        private readonly string secret;

        private ImHistoryClient(Uri internalBase, Uri publicBase, string secret)
        {
            this.internalBase = internalBase;
            this.publicBase = publicBase.AbsoluteUri.TrimEnd('/');
            this.secret = secret;
        }

        public static ImHistoryClient Load(IConfigSource source)
        {
            IConfig config = source.Configs["IMHistory"];
            if (config?.GetBoolean("Enabled", false) != true)
                return null;

            string secret = Environment.GetEnvironmentVariable(
                config.GetString("RegionSecretEnvironment", "OPENSIM_IM_HISTORY_REGION_SECRET"));
            if (!TryBase(config.GetString("InternalBaseUrl", ""), out Uri internalBase)
                || (internalBase.Scheme != "https" && internalBase.Scheme != "http")
                || !TryBase(config.GetString("PublicBaseUrl", ""), out Uri publicBase)
                || publicBase.Scheme != "https" || string.IsNullOrEmpty(secret))
            {
                Log.Error("[IM HISTORY]: Configure the internal URL, public HTTPS URL and region secret.");
                return null;
            }

            try
            {
                byte[] bytes = Convert.FromBase64String(secret);
                if (bytes.Length == 32)
                    return new ImHistoryClient(internalBase, publicBase, Convert.ToBase64String(bytes));
            }
            catch (FormatException) { }
            Log.Error("[IM HISTORY]: The region secret must be a base64-encoded 32-byte value.");
            return null;
        }

        private static bool TryBase(string text, out Uri uri)
            => Uri.TryCreate(text.TrimEnd('/') + "/", UriKind.Absolute, out uri)
                && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

        private static OSDMap Credentials(UUID avatar, UUID session, UUID secureSession)
            => new()
            {
                ["avatar"] = OSD.FromString(avatar.ToString()),
                ["session"] = OSD.FromString(session.ToString()),
                ["secure_session"] = OSD.FromString(secureSession.ToString())
            };

        private async Task<HttpResponseMessage> Post(string operation, OSDMap data)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, new Uri(internalBase, operation));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            request.Content = new ByteArrayContent(OSDParser.SerializeLLSDXmlBytes(data));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/llsd+xml");
            return await Http.SendAsync(request).ConfigureAwait(false);
        }

        public void RegisterCaps(AgentCircuitData circuit, Caps caps)
        {
            if (circuit == null)
                return;
            try
            {
                using HttpResponseMessage response = Post("caps",
                    Credentials(circuit.AgentID, circuit.SessionID, circuit.SecureSessionID)).GetAwaiter().GetResult();
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    return;
                response.EnsureSuccessStatusCode();
                byte[] bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                if (OSDParser.DeserializeLLSDXml(bytes) is not OSDMap map)
                    return;
                string token = map["token"].AsString();
                if (token.Length != 64 || !Array.TrueForAll(token.ToCharArray(), Uri.IsHexDigit))
                    return;

                caps.RegisterHandler("PersistentChatConversationsRequest", publicBase + "/list/" + token);
                caps.RegisterHandler("PersistentChatHistoryRequest", publicBase + "/page/" + token);
            }
            catch (Exception ex)
            {
                Log.Warn($"[IM HISTORY]: Capability lookup failed ({ex.GetType().Name}).");
            }
        }

        public async Task Archive(UUID sender, UUID session, UUID secureSession, UUID recipient, string message)
        {
            if (!ArchiveSlots.Wait(0))
            {
                Log.Warn("[IM HISTORY]: Archive queue is full.");
                return;
            }

            try
            {
                OSDMap data = Credentials(sender, session, secureSession);
                data["recipient"] = OSD.FromString(recipient.ToString());
                data["message"] = OSD.FromString(message);
                using HttpResponseMessage response = await Post("archive", data).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.Forbidden
                    && response.StatusCode != HttpStatusCode.NotFound)
                    response.EnsureSuccessStatusCode();
            }
            catch (Exception ex)
            {
                Log.Warn($"[IM HISTORY]: Archival failed ({ex.GetType().Name}).");
            }
            finally
            {
                ArchiveSlots.Release();
            }
        }
    }
}
