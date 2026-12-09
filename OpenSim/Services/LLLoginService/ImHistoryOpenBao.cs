using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySql.Data.MySqlClient;
using Nini.Config;

namespace OpenSim.Services.LLLoginService
{
    internal sealed class ImHistoryOpenBao
    {
        private sealed record CachedKey(string Wrapped, byte[] Key, long Expires);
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
        private readonly long cacheMilliseconds;
        private readonly object cacheLock = new();
        private readonly Dictionary<DateTime, CachedKey> cache = new();

        public ImHistoryOpenBao(IConfig settings)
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

            int seconds = settings.GetInt("OpenBaoCacheSeconds", 300);
            if (seconds < 1 || seconds > 3600)
                throw new InvalidOperationException("IM history OpenBaoCacheSeconds must be between 1 and 3600.");
            cacheMilliseconds = seconds * 1000L;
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

        private AesGcm Remember(DateTime day, string wrapped, byte[] key)
        {
            if (cache.Remove(day, out CachedKey previous))
                CryptographicOperations.ZeroMemory(previous.Key);
            cache.Add(day, new CachedKey(wrapped, key, Environment.TickCount64 + cacheMilliseconds));
            return new AesGcm(key, 16);
        }

        private AesGcm Unwrap(DateTime day, string source, string wrapped)
        {
            if (source != keyPath || string.IsNullOrEmpty(wrapped))
                throw new CryptographicException("IM history OpenBao key reference is unavailable.");
            if (cache.TryGetValue(day, out CachedKey entry) && entry.Wrapped == wrapped)
                return new AesGcm(entry.Key, 16);

            using JsonDocument response = Request("decrypt", JsonSerializer.Serialize(new { ciphertext = wrapped }));
            return Remember(day, wrapped, DecodeKey(response.RootElement.GetProperty("data")));
        }

        public AesGcm ForRead(DateTime day, string source, string wrapped)
        {
            lock (cacheLock)
            {
                ExpireKeys();
                return Unwrap(day, source, wrapped);
            }
        }

        public AesGcm ForWrite(MySqlConnection db, DateTime day)
        {
            lock (cacheLock)
            {
                ExpireKeys();
                if (cache.TryGetValue(day, out CachedKey entry))
                    return new AesGcm(entry.Key, 16);

                (string source, string wrapped) = ReadRecord(db, day);
                if (wrapped != null)
                    return Unwrap(day, source, wrapped);

                using JsonDocument response = Request("datakey/plaintext", """{"bits":256}""");
                JsonElement data = response.RootElement.GetProperty("data");
                wrapped = data.GetProperty("ciphertext").GetString();
                if (string.IsNullOrEmpty(wrapped))
                    throw new CryptographicException("OpenBao returned an empty wrapped archive key.");

                byte[] key = DecodeKey(data);
                try
                {
                    using MySqlCommand insert = db.CreateCommand();
                    insert.CommandText = """
                        INSERT INTO im_history_keys (key_day, transit_key, wrapped_key)
                        VALUES (@day, @source, @wrapped)
                        """;
                    insert.Parameters.AddWithValue("@day", DayString(day));
                    insert.Parameters.AddWithValue("@source", keyPath);
                    insert.Parameters.AddWithValue("@wrapped", wrapped);
                    insert.ExecuteNonQuery();
                    AesGcm aes = Remember(day, wrapped, key);
                    key = null;
                    return aes;
                }
                catch (MySqlException ex) when (ex.Number == 1062)
                {
                    // A concurrent writer committed the sole key for this UTC day.
                    (source, wrapped) = ReadRecord(db, day);
                    return Unwrap(day, source, wrapped);
                }
                finally
                {
                    if (key != null)
                        CryptographicOperations.ZeroMemory(key);
                }
            }
        }

        private static (string, string) ReadRecord(MySqlConnection db, DateTime day)
        {
            using MySqlCommand query = db.CreateCommand();
            query.CommandText = "SELECT transit_key, wrapped_key FROM im_history_keys WHERE key_day = @day";
            query.Parameters.AddWithValue("@day", DayString(day));
            using MySqlDataReader row = query.ExecuteReader();
            return row.Read() ? (row.GetString(0), row.GetString(1)) : (null, null);
        }

        internal static string DayString(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        private void ExpireKeys()
        {
            long now = Environment.TickCount64;
            foreach ((DateTime day, CachedKey entry) in cache)
            {
                if (entry.Expires <= now)
                {
                    CryptographicOperations.ZeroMemory(entry.Key);
                    cache.Remove(day);
                }
            }
        }

        public void Maintain()
        {
            lock (cacheLock)
                ExpireKeys();
        }
    }
}
