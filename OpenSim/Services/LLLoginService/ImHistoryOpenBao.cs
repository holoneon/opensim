using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nini.Config;

namespace OpenSim.Services.LLLoginService
{
    internal sealed class ImHistoryOpenBao : ImHistoryDailyKeys
    {
        private static readonly HttpClient Http = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        })
        {
            Timeout = TimeSpan.FromSeconds(2),
            MaxResponseContentBufferSize = 16384
        };

        private readonly Uri address;
        private readonly string keyPath;
        private readonly string tokenPath;
        public ImHistoryOpenBao(IConfig settings) : base(settings.GetInt("OpenBaoCacheSeconds", 300))
        {
            string endpoint = settings.GetString("OpenBaoAddress", "").Trim();
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri server) || server.Host.Length == 0
                || server.UserInfo.Length != 0 || server.Query.Length != 0 || server.Fragment.Length != 0
                || server.AbsolutePath != "/"
                || (server.Scheme != "https" && (server.Scheme != "http"
                    || !settings.GetBoolean("OpenBaoAllowHttp", false))))
                throw new InvalidOperationException("IM history requires a valid OpenBao HTTPS address. HTTP requires OpenBaoAllowHttp.");
            address = server;

            string mount = settings.GetString("OpenBaoTransitMount", "transit");
            string key = settings.GetString("OpenBaoTransitKey", "holoneon-im-history");
            if (!ValidSegment(mount) || !ValidSegment(key))
                throw new InvalidOperationException("Invalid IM history OpenBao mount or key name.");
            keyPath = mount + "/" + key;

            tokenPath = settings.GetString("OpenBaoTokenFile", "").Trim();
            if (tokenPath.Length == 0)
            {
                string directory = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
                if (string.IsNullOrEmpty(directory))
                    throw new InvalidOperationException("IM history OpenBao needs a systemd credential or OpenBaoTokenFile.");
                tokenPath = Path.Combine(directory, "opensim-im-history-openbao-token");
            }
            if (!Path.IsPathFullyQualified(tokenPath))
                throw new InvalidOperationException("IM history OpenBao token file must have an absolute path.");

        }

        private static bool ValidSegment(string name) => name.Length is > 0 and <= 100
            && Array.TrueForAll(name.ToCharArray(), c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

        private JsonDocument Request(string operation, string body)
        {
            string token = File.ReadAllText(tokenPath).Trim();
            if (token.Length == 0)
                throw new InvalidOperationException("IM history OpenBao token file is empty.");

            string[] parts = keyPath.Split('/');
            using HttpRequestMessage request = new(HttpMethod.Post,
                new Uri(address, "v1/" + parts[0] + "/" + operation + "/" + parts[1]));
            request.Headers.Add("X-Vault-Token", token);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = Http.Send(request);
            response.EnsureSuccessStatusCode();
            byte[] json = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            try
            {
                using MemoryStream stream = new(json, writable: false);
                return JsonDocument.Parse(stream);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(json);
            }
        }

        private static byte[] DecodeKey(JsonElement data)
        {
            byte[] key = data.GetProperty("plaintext").GetBytesFromBase64();
            if (key.Length == 32)
                return key;
            CryptographicOperations.ZeroMemory(key);
            throw new CryptographicException("OpenBao returned an invalid archive key length.");
        }

        protected override string KeyTable => "im_history_keys";
        protected override string ReferenceColumn => "transit_key";
        protected override string KeyReference => keyPath;

        protected override (string Wrapped, byte[] Key) GenerateKey(DateTime day)
        {
            using JsonDocument response = Request("datakey/plaintext", """{"bits":256}""");
            JsonElement data = response.RootElement.GetProperty("data");
            return (data.GetProperty("ciphertext").GetString(), DecodeKey(data));
        }

        protected override byte[] UnwrapKey(DateTime day, string wrapped)
        {
            using JsonDocument response = Request("decrypt", JsonSerializer.Serialize(new { ciphertext = wrapped }));
            return DecodeKey(response.RootElement.GetProperty("data"));
        }
    }
}
