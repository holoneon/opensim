/*
 * Copyright (c) Contributors, http://opensimulator.org/
 * See CONTRIBUTORS.TXT for a full list of copyright holders.
 *
 * Redistribution and use in source and binary forms, with or without
 * modification, are permitted provided that the following conditions are met:
 *     * Redistributions of source code must retain the above copyright
 *       notice, this list of conditions and the following disclaimer.
 *     * Redistributions in binary form must reproduce the above copyright
 *       notice, this list of conditions and the following disclaimer in the
 *       documentation and/or other materials provided with the distribution.
 *     * Neither the name of the OpenSimulator Project nor the
 *       names of its contributors may be used to endorse or promote products
 *       derived from this software without specific prior written permission.
 *
 * THIS SOFTWARE IS PROVIDED BY THE DEVELOPERS ``AS IS'' AND ANY
 * EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
 * WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
 * DISCLAIMED. IN NO EVENT SHALL THE CONTRIBUTORS BE LIABLE FOR ANY
 * DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
 * (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
 * LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND
 * ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
 * (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
 * SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Data;
using OpenMetaverse;
using OpenSim.Framework;
using MySql.Data.MySqlClient;

namespace OpenSim.Data.MySQL
{
    public class MySqlAuthenticationData : MySqlFramework, IAuthenticationData, ILegacyPasswordMigration, IViewerMfaData
    {
        private string m_Realm;
        private List<string> m_ColumnNames;
        private int m_LastExpire;
        private readonly bool m_mfaPolicyExists;
        public bool ViewerMfaReady { get; }

        // private string m_connectionString;

        protected virtual Assembly Assembly
        {
            get { return GetType().Assembly; }
        }

        public MySqlAuthenticationData(string connectionString, string realm)
                : base(connectionString)
        {
            m_Realm = realm;
            m_connectionString = connectionString;

            using (MySqlConnection dbcon = new MySqlConnection(m_connectionString))
            {
                dbcon.Open();
                Migration m = new Migration(dbcon, Assembly, "AuthStore");
                m.Update();
                using (MySqlCommand cmd = new MySqlCommand(
                    "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() " +
                    "AND table_name = 'viewer_mfa_policy'", dbcon))
                    m_mfaPolicyExists = Convert.ToInt32(cmd.ExecuteScalar()) == 1;
                using (MySqlCommand cmd = new MySqlCommand(
                    "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() " +
                    "AND table_name IN ('viewer_mfa_attempts','accounts')", dbcon))
                    ViewerMfaReady = m_mfaPolicyExists && Convert.ToInt32(cmd.ExecuteScalar()) == 2;
                dbcon.Close();
            }
        }

        public AuthenticationData Get(UUID principalID)
        {
            AuthenticationData ret = new AuthenticationData();
            ret.Data = new Dictionary<string, object>();

            using (MySqlConnection dbcon = new MySqlConnection(m_connectionString))
            {
                dbcon.Open();

                using (MySqlCommand cmd
                    = new MySqlCommand("select * from `" + m_Realm + "` where UUID = ?principalID", dbcon))
                {
                    cmd.Parameters.AddWithValue("?principalID", principalID.ToString());

                    using(IDataReader result = cmd.ExecuteReader())
                    {
                         if(result.Read())
                        {
                            ret.PrincipalID = principalID;

                            CheckColumnNames(result);

                            foreach(string s in m_ColumnNames)
                            {
                                if(s == "UUID")
                                    continue;

                                ret.Data[s] = result[s].ToString();
                            }

                            dbcon.Close();
                            return ret;
                        }
                        else
                        {
                            dbcon.Close();
                            return null;
                        }
                    }
                }
            }
        }

        private void CheckColumnNames(IDataReader result)
        {
            if (m_ColumnNames != null)
                return;

            List<string> columnNames = new List<string>();

            DataTable schemaTable = result.GetSchemaTable();
            foreach (DataRow row in schemaTable.Rows)
                columnNames.Add(row["ColumnName"].ToString());

            m_ColumnNames = columnNames;
        }

        public bool Store(AuthenticationData data)
        {
            data.Data.Remove("UUID");

            string[] fields = new List<string>(data.Data.Keys).ToArray();

            using (MySqlCommand cmd = new MySqlCommand())
            {
                string update = "update `"+m_Realm+"` set ";
                bool first = true;
                foreach (string field in fields)
                {
                    if (!first)
                        update += ", ";
                    update += "`" + field + "` = ?"+field;

                    first = false;

                    cmd.Parameters.AddWithValue("?"+field, data.Data[field]);
                }

                update += " where UUID = ?principalID";

                cmd.CommandText = update;
                cmd.Parameters.AddWithValue("?principalID", data.PrincipalID.ToString());

                if (ExecuteNonQuery(cmd) < 1)
                {
                    string insert = "insert into `" + m_Realm + "` (`UUID`, `" +
                            String.Join("`, `", fields) +
                            "`) values (?principalID, ?" + String.Join(", ?", fields) + ")";

                    cmd.CommandText = insert;

                    if (ExecuteNonQuery(cmd) < 1)
                        return false;
                }
            }

            return true;
        }

        // Replace only the exact legacy credential previously verified. Never
        // use Store() here: it can update unrelated fields or insert a row.
        public bool TryUpgradeLegacyPassword(UUID principalID, string expectedHash,
            string expectedSalt, string verifier)
        {
            if (!LegacyViewerPasswordVerifier.IsSupportedVerifier(verifier) ||
                String.IsNullOrEmpty(expectedHash) || expectedSalt == null)
                return false;

            using (MySqlConnection connection = new MySqlConnection(m_connectionString))
            {
                connection.Open();
                using (MySqlCommand cmd = new MySqlCommand(
                    "UPDATE `" + m_Realm + "` SET passwordVerifier = ?verifier, " +
                    "passwordHash = '', passwordSalt = '' " +
                    "WHERE UUID = ?principalID " +
                    "AND (passwordVerifier IS NULL OR OCTET_LENGTH(passwordVerifier) = 0) " +
                    "AND BINARY passwordHash = BINARY ?expectedHash " +
                    "AND BINARY passwordSalt = BINARY ?expectedSalt", connection))
                {
                    cmd.Parameters.AddWithValue("?principalID", principalID.ToString());
                    cmd.Parameters.AddWithValue("?expectedHash", expectedHash);
                    cmd.Parameters.AddWithValue("?expectedSalt", expectedSalt);
                    cmd.Parameters.AddWithValue("?verifier", verifier);
                    return cmd.ExecuteNonQuery() == 1;
                }
            }
        }

        public bool SetDataItem(UUID principalID, string item, string value)
        {
            using (MySqlCommand cmd
                = new MySqlCommand("update `" + m_Realm + "` set `" + item + "` = ?" + item + " where UUID = ?UUID"))
            {
                cmd.Parameters.AddWithValue("?"+item, value);
                cmd.Parameters.AddWithValue("?UUID", principalID.ToString());

                if (ExecuteNonQuery(cmd) > 0)
                    return true;
            }

            return false;
        }

        public string RequiredViewerMfaAccount(UUID principalID)
        {
            if (!m_mfaPolicyExists)
                return null;
            using (MySqlConnection connection = new MySqlConnection(m_connectionString))
            {
                connection.Open();
                using (MySqlCommand cmd = new MySqlCommand(
                    "SELECT account_id FROM viewer_mfa_policy WHERE principal_id=?principal AND mfa_required<>0", connection))
                {
                    cmd.Parameters.AddWithValue("?principal", principalID.ToString());
                    return cmd.ExecuteScalar()?.ToString();
                }
            }
        }

        public bool CreateViewerMfaAttempt(UUID principalID, string accountID, string attempt,
            byte[] challenge)
        {
            if (!ViewerMfaReady)
                return false;
            using (MySqlConnection conn = new MySqlConnection(m_connectionString))
            {
                conn.Open();
                using (MySqlTransaction tx = conn.BeginTransaction())
                {
                    // Serialize attempt creation for this principal. Do not create
                    // challenges for disabled/locked accounts or a changed mapping.
                    using (MySqlCommand cmd = new MySqlCommand(
                        "SELECT p.account_id FROM viewer_mfa_policy p JOIN accounts a ON a.account_id=p.account_id " +
                        "WHERE p.principal_id=?principal AND p.mfa_required=1 AND p.account_id=?account " +
                        "AND a.status='active' AND (a.auth_locked_until IS NULL OR a.auth_locked_until<=UTC_TIMESTAMP()) FOR UPDATE", conn, tx))
                    {
                        cmd.Parameters.AddWithValue("?principal", principalID.ToString());
                        cmd.Parameters.AddWithValue("?account", accountID);
                        if (cmd.ExecuteScalar() == null)
                            return false;
                    }
                    using (MySqlCommand cmd = new MySqlCommand(
                        "SELECT COUNT(*) FROM viewer_mfa_attempts WHERE principal_id=?principal " +
                        "AND created_at>UTC_TIMESTAMP(6)-INTERVAL 60 SECOND", conn, tx))
                    {
                        cmd.Parameters.AddWithValue("?principal", principalID.ToString());
                        if (Convert.ToInt32(cmd.ExecuteScalar()) >= 5)
                            return false;
                    }
                    using (MySqlCommand cmd = new MySqlCommand(
                        "INSERT INTO viewer_mfa_attempts (attempt_id,principal_id,account_id,client_challenge,created_at,expires_at) " +
                        "VALUES (?attempt,?principal,?account,?challenge,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)+INTERVAL 180 SECOND)", conn, tx))
                    {
                        cmd.Parameters.AddWithValue("?attempt", attempt);
                        cmd.Parameters.AddWithValue("?principal", principalID.ToString());
                        cmd.Parameters.AddWithValue("?account", accountID);
                        cmd.Parameters.AddWithValue("?challenge", challenge);
                        if (cmd.ExecuteNonQuery() != 1)
                            return false;
                    }
                    tx.Commit();
                    return true;
                }
            }
        }

        private static string CredentialField(AuthenticationData credential, string name)
        {
            return credential.Data.TryGetValue(name, out object value) ? value?.ToString() ?? "" : "";
        }

        public bool ConsumeViewerMfaAndIssueToken(UUID principalID, string attempt,
            byte[] challenge, AuthenticationData credential, string token, int lifetime)
        {
            if (!ViewerMfaReady)
                return false;
            using (MySqlConnection conn = new MySqlConnection(m_connectionString))
            {
                conn.Open();
                using (MySqlTransaction tx = conn.BeginTransaction())
                {
                    // Compare-and-swap approval and the exact credential verified
                    // by the caller. A reset, expiry, remapping, or replay fails.
                    using (MySqlCommand cmd = new MySqlCommand(
                        "UPDATE viewer_mfa_attempts t JOIN viewer_mfa_policy p ON p.principal_id=t.principal_id AND p.account_id=t.account_id " +
                        "JOIN accounts a ON a.account_id=t.account_id JOIN `" + m_Realm + "` au ON BINARY au.UUID=BINARY t.principal_id " +
                        "SET t.consumed_at=UTC_TIMESTAMP(6) WHERE t.attempt_id=?attempt AND t.principal_id=?principal " +
                        "AND t.client_challenge=?challenge AND t.expires_at>UTC_TIMESTAMP(6) AND t.approved_at IS NOT NULL " +
                        "AND t.consumed_at IS NULL AND p.mfa_required=1 AND a.status='active' " +
                        "AND (a.auth_locked_until IS NULL OR a.auth_locked_until<=UTC_TIMESTAMP()) " +
                        "AND BINARY COALESCE(au.passwordVerifier,'')=BINARY ?verifier " +
                        "AND BINARY au.passwordHash=BINARY ?hash AND BINARY au.passwordSalt=BINARY ?salt", conn, tx))
                    {
                        cmd.Parameters.AddWithValue("?attempt", attempt);
                        cmd.Parameters.AddWithValue("?principal", principalID.ToString());
                        cmd.Parameters.AddWithValue("?challenge", challenge);
                        cmd.Parameters.AddWithValue("?verifier", CredentialField(credential, "passwordVerifier"));
                        cmd.Parameters.AddWithValue("?hash", CredentialField(credential, "passwordHash"));
                        cmd.Parameters.AddWithValue("?salt", CredentialField(credential, "passwordSalt"));
                        if (cmd.ExecuteNonQuery() != 1)
                            return false;
                    }
                    using (MySqlCommand cmd = new MySqlCommand(
                        "INSERT INTO tokens (UUID,token,validity) VALUES (?principal,?token,DATE_ADD(NOW(),INTERVAL ?lifetime MINUTE))", conn, tx))
                    {
                        cmd.Parameters.AddWithValue("?principal", principalID.ToString());
                        cmd.Parameters.AddWithValue("?token", token);
                        cmd.Parameters.AddWithValue("?lifetime", lifetime);
                        if (cmd.ExecuteNonQuery() != 1)
                            return false;
                    }
                    tx.Commit();
                    return true;
                }
            }
        }

        public bool SetToken(UUID principalID, string token, int lifetime)
        {
            if (System.Environment.TickCount - m_LastExpire > 30000)
                DoExpire();

            using (MySqlCommand cmd
                = new MySqlCommand(
                    m_mfaPolicyExists ?
                    "INSERT INTO tokens (UUID,token,validity) SELECT ?principalID,?token,DATE_ADD(NOW(),INTERVAL ?lifetime MINUTE) " +
                    "WHERE NOT EXISTS (SELECT 1 FROM viewer_mfa_policy WHERE principal_id=?principalID AND mfa_required<>0)" :
                    "insert into tokens (UUID, token, validity) values (?principalID, ?token, date_add(now(), interval ?lifetime minute))"))
            {
                cmd.Parameters.AddWithValue("?principalID", principalID.ToString());
                cmd.Parameters.AddWithValue("?token", token);
                cmd.Parameters.AddWithValue("?lifetime", lifetime.ToString());

                if (ExecuteNonQuery(cmd) > 0)
                    return true;
            }

            return false;
        }

        public bool CheckToken(UUID principalID, string token, int lifetime)
        {
            if (System.Environment.TickCount - m_LastExpire > 30000)
                DoExpire();

            using (MySqlCommand cmd
                = new MySqlCommand(
                    "update tokens set validity = date_add(now(), interval ?lifetime minute) where UUID = ?principalID and token = ?token and validity > now()"))
            {
                cmd.Parameters.AddWithValue("?principalID", principalID.ToString());
                cmd.Parameters.AddWithValue("?token", token);
                cmd.Parameters.AddWithValue("?lifetime", lifetime.ToString());

                if (ExecuteNonQuery(cmd) > 0)
                    return true;
            }

            return false;
        }

        private void DoExpire()
        {
            using (MySqlCommand cmd = new MySqlCommand("delete from tokens where validity < now()"))
            {
                ExecuteNonQuery(cmd);
            }

            m_LastExpire = System.Environment.TickCount;
        }
    }
}