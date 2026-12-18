using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySql.Data.MySqlClient;
using OpenMetaverse.StructuredData;

namespace OpenSim.Services.LLLoginService
{
    internal sealed class ImHistoryStore
    {
        private const long UuidEpochTicks = 499163040000000000L; // 1582-10-15 UTC
        private readonly string connectionString;
        private readonly int retentionDays;
        private readonly byte[] key;

        private readonly ImHistoryDailyKeys openBao;
        private readonly ImHistoryDailyKeys awsKms;
        private readonly ImHistoryDailyKeys writeProvider;

        public ImHistoryStore(string connectionString, int retentionDays, byte[] key,
            ImHistoryDailyKeys openBao = null, ImHistoryDailyKeys awsKms = null,
            ImHistoryDailyKeys writeProvider = null)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new InvalidOperationException("IM history requires a MariaDB connection string.");
            this.connectionString = new MySqlConnectionStringBuilder(connectionString) { OldGuids = false }.ConnectionString;
            this.retentionDays = retentionDays;
            this.key = key;
            this.openBao = openBao;
            this.awsKms = awsKms;
            this.writeProvider = writeProvider;
        }

        private MySqlConnection Connect()
        {
            MySqlConnection connection = new(connectionString);
            try
            {
                connection.Open();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private static string NewMessageId(DateTime created)
        {
            ulong ticks = (ulong)(created.Ticks - UuidEpochTicks);
            Span<byte> bytes = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)ticks);
            BinaryPrimitives.WriteUInt16BigEndian(bytes[4..], (ushort)(ticks >> 32));
            BinaryPrimitives.WriteUInt16BigEndian(bytes[6..], (ushort)((ticks >> 48) | 0x1000));
            RandomNumberGenerator.Fill(bytes[8..]);
            bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
            bytes[10] |= 1; // Locally generated node field.
            return new Guid(bytes, bigEndian: true).ToString("D");
        }

        internal static bool TryOrderKey(string id, out byte[] key)
        {
            key = null;
            if (!Guid.TryParseExact(id, "D", out Guid guid) || guid.ToString("D") != id)
                return false;
            Span<byte> bytes = stackalloc byte[16];
            guid.TryWriteBytes(bytes, bigEndian: true, out _);
            if ((bytes[6] & 0xf0) != 0x10 || (bytes[8] & 0xc0) != 0x80)
                return false;
            ulong ticks = ((ulong)(BinaryPrimitives.ReadUInt16BigEndian(bytes[6..]) & 0xfff) << 48)
                | ((ulong)BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]) << 32)
                | BinaryPrimitives.ReadUInt32BigEndian(bytes);
            key = new byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(key, ticks);
            // Convert the signed UUID tail order used by the viewer to binary SQL order.
            for (int i = 8; i < 16; ++i)
                key[i] = (byte)(bytes[i] ^ 0x80);
            return true;
        }

        private static byte[] AssociatedData(string first, string second, string id, string sender,
            DateTime? day, bool isAws)
        {
            string identity = first + "_" + second + "/" + id + "/" + sender;
            return Encoding.ASCII.GetBytes(day.HasValue
                ? identity + (isAws ? "/aws-kms/" : "/") + ImHistoryDailyKeys.DayString(day.Value) : identity);
        }

        private AesGcm LocalCipher() => new(key ?? throw new CryptographicException(
            "The original IM history AES key is required for this row."), 16);

        public void Archive(string sender, string recipient, string name, string message)
        {
            (string first, string second) = string.CompareOrdinal(sender, recipient) < 0
                ? (sender, recipient) : (recipient, sender);
            DateTime created = DateTime.UtcNow;
            string id = NewMessageId(created);
            _ = TryOrderKey(id, out byte[] order);
            byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(new[] { name, message });
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] tag = new byte[16];
            byte[] ciphertext = new byte[plaintext.Length];
            using MySqlConnection db = Connect();
            DateTime? day = writeProvider != null ? created.Date : null;
            bool isAws = day.HasValue && ReferenceEquals(writeProvider, awsKms);
            try
            {
                using AesGcm aes = day.HasValue ? writeProvider.ForWrite(db, day.Value) : LocalCipher();
                aes.Encrypt(nonce, plaintext, ciphertext, tag, AssociatedData(first, second, id, sender, day, isAws));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }

            using MySqlCommand insert = db.CreateCommand();
            string dayColumn = isAws ? "aws_key_day" : "key_day";
            insert.CommandText = day.HasValue ? $"""
                INSERT INTO im_history
                  (first_avatar, second_avatar, order_key, msg_id, sender, created_at, nonce, tag, ciphertext, {dayColumn})
                VALUES (@first, @second, @order, @id, @sender, @created, @nonce, @tag, @ciphertext, @day)
                """ : """
                INSERT INTO im_history
                  (first_avatar, second_avatar, order_key, msg_id, sender, created_at, nonce, tag, ciphertext)
                VALUES (@first, @second, @order, @id, @sender, @created, @nonce, @tag, @ciphertext)
                """;
            insert.Parameters.AddWithValue("@first", first);
            insert.Parameters.AddWithValue("@second", second);
            insert.Parameters.AddWithValue("@order", order);
            insert.Parameters.AddWithValue("@id", id);
            insert.Parameters.AddWithValue("@sender", sender);
            insert.Parameters.AddWithValue("@created", created);
            insert.Parameters.AddWithValue("@nonce", nonce);
            insert.Parameters.AddWithValue("@tag", tag);
            insert.Parameters.AddWithValue("@ciphertext", ciphertext);
            if (day.HasValue)
                insert.Parameters.AddWithValue("@day", ImHistoryDailyKeys.DayString(day.Value));
            insert.ExecuteNonQuery();
        }

        // MySql.Data materializes CHAR(36) identifiers as Guid values.
        private static string ReadId(MySqlDataReader rows, int column) => rows.GetValue(column).ToString();

        public OSDArray List(string avatar)
        {
            using MySqlConnection db = Connect();
            using MySqlCommand query = db.CreateCommand();
            query.CommandText = """
                SELECT recent.first_avatar, recent.second_avatar, msg.msg_id
                FROM (
                    SELECT first_avatar, second_avatar, MAX(order_key) AS newest
                    FROM im_history
                    WHERE first_avatar = @avatar AND created_at >= @cutoff
                    GROUP BY first_avatar, second_avatar
                    UNION ALL
                    SELECT first_avatar, second_avatar, MAX(order_key) AS newest
                    FROM im_history
                    WHERE second_avatar = @avatar AND created_at >= @cutoff
                    GROUP BY first_avatar, second_avatar
                ) recent
                JOIN im_history msg ON msg.first_avatar = recent.first_avatar
                    AND msg.second_avatar = recent.second_avatar AND msg.order_key = recent.newest
                ORDER BY recent.newest DESC LIMIT 10000
                """;
            query.Parameters.AddWithValue("@avatar", avatar);
            query.Parameters.AddWithValue("@cutoff", DateTime.UtcNow.AddDays(-retentionDays));
            using MySqlDataReader rows = query.ExecuteReader();
            OSDArray result = new();
            while (rows.Read())
            {
                string first = ReadId(rows, 0);
                string second = ReadId(rows, 1);
                result.Add(new OSDMap
                {
                    ["conversation_type"] = OSD.FromString("direct"),
                    ["conversation_id"] = OSD.FromString(first + "_" + second),
                    ["other_participant_id"] = OSD.FromString(first == avatar ? second : first),
                    ["last_msg_id"] = OSD.FromString(ReadId(rows, 2))
                });
            }
            return result;
        }

        public OSDArray Page(string first, string second, byte[] cursor)
        {
            using MySqlConnection db = Connect();
            using MySqlCommand query = db.CreateCommand();
            string openBaoFields = openBao != null
                ? "im.key_day, bao_keys.transit_key, bao_keys.wrapped_key" : "NULL, NULL, NULL";
            string awsFields = awsKms != null
                ? "im.aws_key_day, aws_keys.kms_key_arn, aws_keys.wrapped_key" : "NULL, NULL, NULL";
            string openBaoJoin = openBao != null
                ? "LEFT JOIN im_history_keys bao_keys ON bao_keys.key_day = im.key_day" : "";
            string awsJoin = awsKms != null
                ? "LEFT JOIN im_history_aws_keys aws_keys ON aws_keys.key_day = im.aws_key_day" : "";
            query.CommandText = $"""
                SELECT im.msg_id, im.sender, im.created_at, im.nonce, im.tag, im.ciphertext,
                    {openBaoFields}, {awsFields}
                FROM im_history im
                {openBaoJoin}
                {awsJoin}
                WHERE im.first_avatar = @first AND im.second_avatar = @second AND im.created_at >= @cutoff
                """;
            if (cursor != null)
            {
                query.CommandText += " AND order_key < @cursor";
                query.Parameters.AddWithValue("@cursor", cursor);
            }
            query.CommandText += " ORDER BY order_key DESC LIMIT 100";
            query.Parameters.AddWithValue("@first", first);
            query.Parameters.AddWithValue("@second", second);
            query.Parameters.AddWithValue("@cutoff", DateTime.UtcNow.AddDays(-retentionDays));

            using MySqlDataReader rows = query.ExecuteReader();
            OSDArray result = new();
            while (rows.Read())
            {
                string id = ReadId(rows, 0);
                string sender = ReadId(rows, 1);
                byte[] ciphertext = (byte[])rows.GetValue(5);
                byte[] plaintext = new byte[ciphertext.Length];
                bool isAws = !rows.IsDBNull(9);
                int offset = isAws ? 9 : 6;
                DateTime? day = !rows.IsDBNull(offset) ? rows.GetDateTime(offset) : null;
                string[] content;
                try
                {
                    using AesGcm aes = day.HasValue
                        ? (isAws ? awsKms : openBao).ForRead(day.Value, rows.GetString(offset + 1),
                            rows.GetString(offset + 2))
                        : LocalCipher();
                    aes.Decrypt((byte[])rows.GetValue(3), ciphertext, (byte[])rows.GetValue(4),
                        plaintext, AssociatedData(first, second, id, sender, day, isAws));
                    content = JsonSerializer.Deserialize<string[]>(plaintext);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plaintext);
                }
                result.Add(new OSDMap
                {
                    ["conversation_id"] = OSD.FromString(first + "_" + second),
                    ["msg_id"] = OSD.FromString(id),
                    ["from_id"] = OSD.FromString(sender),
                    ["from_name"] = OSD.FromString(content[0]),
                    ["message"] = OSD.FromString(content[1]),
                    ["dialog"] = OSD.FromInteger(0),
                    ["created_at"] = OSD.FromString(rows.GetDateTime(2)
                        .ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture))
                });
            }
            return result;
        }

        public void Purge()
        {
            openBao?.Maintain();
            awsKms?.Maintain();
            using MySqlConnection db = Connect();
            using MySqlCommand command = db.CreateCommand();
            command.CommandText = "DELETE FROM im_history WHERE created_at < @cutoff ORDER BY created_at LIMIT 1000";
            command.Parameters.AddWithValue("@cutoff", DateTime.UtcNow.AddDays(-retentionDays));
            for (int batch = 0; batch < 10 && command.ExecuteNonQuery() == 1000; ++batch) { }
        }
    }
}
