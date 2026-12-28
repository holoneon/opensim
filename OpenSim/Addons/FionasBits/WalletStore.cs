#nullable enable

using System;
using System.Data;
using MySql.Data.MySqlClient;
using OpenMetaverse;

namespace OpenSim.Addons.FionasBits;

internal sealed class WalletStore(string connectionString)
{
    internal MySqlConnection Connect()
    {
        var connection = new MySqlConnection(connectionString);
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

    private static MySqlCommand Command(MySqlConnection connection, MySqlTransaction? transaction,
        string sql, params (string Name, object? Value)[] parameters)
    {
        var command = new MySqlCommand(sql, connection, transaction);
        command.CommandTimeout = 5;
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        return command;
    }

    internal static long DatabaseTime(MySqlConnection connection)
    {
        using var command = Command(connection, null, "SELECT UNIX_TIMESTAMP()");
        return Convert.ToInt64(command.ExecuteScalar());
    }

    internal static int Balance(MySqlConnection connection, UUID avatar,
        MySqlTransaction? transaction = null)
    {
        using var command = Command(connection, transaction,
            "SELECT balance FROM fionas_bits_wallet WHERE avatar_id = @id", ("@id", avatar.ToString()));
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static void LockWallet(MySqlConnection connection, MySqlTransaction transaction, UUID avatar)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO fionas_bits_wallet (avatar_id) VALUES (@id)
            ON DUPLICATE KEY UPDATE avatar_id = avatar_id
            """, ("@id", avatar.ToString()));
        command.ExecuteNonQuery();
    }

    private static void Adjust(MySqlConnection connection, MySqlTransaction transaction, UUID avatar, int delta)
    {
        using var command = Command(connection, transaction,
            "UPDATE fionas_bits_wallet SET balance = balance + @delta WHERE avatar_id = @id",
            ("@id", avatar.ToString()), ("@delta", delta));
        command.ExecuteNonQuery();
    }

    private static void Record(MySqlConnection connection, MySqlTransaction transaction, UUID entry,
        string kind, UUID sender, UUID recipient, UUID objectId, int amount, long? interval)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO fionas_bits_ledger
              (entry_id, kind, sender_id, recipient_id, object_id, amount, award_interval)
            VALUES (@entry, @kind, @sender, @recipient, @object, @amount, @interval)
            """, ("@entry", entry.ToString()), ("@kind", kind),
            ("@sender", sender == UUID.Zero ? null : sender.ToString()),
            ("@recipient", recipient.ToString()),
            ("@object", objectId == UUID.Zero ? null : objectId.ToString()),
            ("@amount", amount), ("@interval", interval));
        command.ExecuteNonQuery();
    }

    internal static int Award(MySqlConnection connection, UUID avatar, long interval)
    {
        using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        LockWallet(connection, transaction, avatar);
        int balance = Balance(connection, avatar, transaction);
        if (balance == int.MaxValue)
            return balance;

        using var existing = Command(connection, transaction, """
            SELECT 1 FROM fionas_bits_ledger WHERE recipient_id = @id AND award_interval = @interval
            """, ("@id", avatar.ToString()), ("@interval", interval));
        if (existing.ExecuteScalar() != null)
            return balance;

        Record(connection, transaction, UUID.Random(), "award", UUID.Zero, avatar, UUID.Zero, 1, interval);
        Adjust(connection, transaction, avatar, 1);
        transaction.Commit();
        return balance + 1;
    }

    internal bool Transfer(UUID entry, UUID sender, UUID recipient, UUID objectId,
        int amount, string kind, out string message)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        bool senderFirst = string.CompareOrdinal(sender.ToString(), recipient.ToString()) < 0;
        LockWallet(connection, transaction, senderFirst ? sender : recipient);
        LockWallet(connection, transaction, senderFirst ? recipient : sender);

        using var existing = Command(connection, transaction, """
            SELECT kind, sender_id, recipient_id, object_id, amount FROM fionas_bits_ledger WHERE entry_id = @entry
            """, ("@entry", entry.ToString()));
        using (var row = existing.ExecuteReader())
        {
            if (row.Read())
            {
                bool matches = row.GetString(0) == kind && !row.IsDBNull(1) &&
                    row.GetValue(1).ToString() == sender.ToString() && row.GetValue(2).ToString() == recipient.ToString() &&
                    (row.IsDBNull(3) ? objectId == UUID.Zero : row.GetValue(3).ToString() == objectId.ToString()) &&
                    row.GetInt32(4) == amount;
                message = matches ? string.Empty : "Payment ID was already used.";
                return matches;
            }
        }

        if (Balance(connection, sender, transaction) < amount)
        {
            message = "You don't have enough Bits.";
            return false;
        }
        if (Balance(connection, recipient, transaction) > int.MaxValue - amount)
        {
            message = "The recipient's wallet is full.";
            return false;
        }

        Record(connection, transaction, entry, kind, sender, recipient, objectId, amount, null);
        Adjust(connection, transaction, sender, -amount);
        Adjust(connection, transaction, recipient, amount);
        transaction.Commit();
        message = string.Empty;
        return true;
    }
}

