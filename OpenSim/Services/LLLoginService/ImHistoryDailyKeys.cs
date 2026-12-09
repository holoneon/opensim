using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using MySql.Data.MySqlClient;

namespace OpenSim.Services.LLLoginService
{
    internal abstract class ImHistoryDailyKeys
    {
        private sealed record CachedKey(string Wrapped, byte[] Key, long Expires);
        private readonly long cacheMilliseconds;
        private readonly object cacheLock = new();
        private readonly Dictionary<DateTime, CachedKey> cache = new();

        protected ImHistoryDailyKeys(int cacheSeconds)
        {
            if (cacheSeconds < 1 || cacheSeconds > 3600)
                throw new InvalidOperationException("IM history key cache lifetime must be between 1 and 3600 seconds.");
            cacheMilliseconds = cacheSeconds * 1000L;
        }

        protected abstract string KeyTable { get; }
        protected abstract string ReferenceColumn { get; }
        protected abstract string KeyReference { get; }
        protected abstract (string Wrapped, byte[] Key) GenerateKey(DateTime day);
        protected abstract byte[] UnwrapKey(DateTime day, string wrapped);

        private AesGcm Remember(DateTime day, string wrapped, byte[] key)
        {
            if (key == null || key.Length != 32 || string.IsNullOrEmpty(wrapped))
            {
                if (key != null)
                    CryptographicOperations.ZeroMemory(key);
                throw new CryptographicException("IM history provider returned an invalid data key.");
            }

            if (cache.Remove(day, out CachedKey previous))
                CryptographicOperations.ZeroMemory(previous.Key);
            cache.Add(day, new CachedKey(wrapped, key, Environment.TickCount64 + cacheMilliseconds));
            return new AesGcm(key, 16);
        }

        private AesGcm Unwrap(DateTime day, string source, string wrapped)
        {
            if (source != KeyReference || string.IsNullOrEmpty(wrapped))
                throw new CryptographicException("IM history wrapping key reference is unavailable.");
            if (cache.TryGetValue(day, out CachedKey entry) && entry.Wrapped == wrapped)
                return new AesGcm(entry.Key, 16);

            return Remember(day, wrapped, UnwrapKey(day, wrapped));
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

                byte[] key;
                (wrapped, key) = GenerateKey(day);
                try
                {
                    if (key == null || key.Length != 32 || string.IsNullOrEmpty(wrapped))
                        throw new CryptographicException("IM history provider returned an invalid data key.");

                    using MySqlCommand insert = db.CreateCommand();
                    insert.CommandText = $"""
                        INSERT INTO {KeyTable} (key_day, {ReferenceColumn}, wrapped_key)
                        VALUES (@day, @source, @wrapped)
                        """;
                    insert.Parameters.AddWithValue("@day", DayString(day));
                    insert.Parameters.AddWithValue("@source", KeyReference);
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

        private (string, string) ReadRecord(MySqlConnection db, DateTime day)
        {
            using MySqlCommand query = db.CreateCommand();
            query.CommandText = $"SELECT {ReferenceColumn}, wrapped_key FROM {KeyTable} WHERE key_day = @day";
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
