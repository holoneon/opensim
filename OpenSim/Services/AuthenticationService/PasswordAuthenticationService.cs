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
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using OpenMetaverse;
using OpenSim.Services.Interfaces;
using log4net;
using Nini.Config;
using System.Reflection;
using OpenSim.Data;
using OpenSim.Framework;
using OpenSim.Framework.Console;

namespace OpenSim.Services.AuthenticationService
{
    // Generic Authentication service used for identifying
    // and authenticating principals.
    // Principals may be clients acting on users' behalf,
    // or any other components that need
    // verifiable identification.
    //
    public class PasswordAuthenticationService :
            AuthenticationServiceBase, IAuthenticationService, IViewerMfaAuthenticationService
    {
        private static readonly ILog m_log =
                LogManager.GetLogger(
                MethodBase.GetCurrentMethod().DeclaringType);

        private readonly bool m_migrateLegacyPasswordsOnLogin;

        private static bool MigrationEnabled(IConfigSource config)
        {
            return config.Configs["AuthenticationService"]?.GetBoolean(
                "MigrateLegacyPasswordsOnLogin", false) ?? false;
        }

        private static string GetPasswordVerifier(AuthenticationData data)
        {
            if (data != null && data.Data != null &&
                data.Data.TryGetValue("passwordVerifier", out object value))
                return value?.ToString() ?? String.Empty;

            return String.Empty;
        }

        public PasswordAuthenticationService(IConfigSource config, IUserAccountService userService) :
                base(config, userService)
        {
            m_migrateLegacyPasswordsOnLogin = MigrationEnabled(config);
            m_log.Debug("[AUTH SERVICE]: Started with User Account access");
        }

        public PasswordAuthenticationService(IConfigSource config) :
                base(config)
        {
            m_migrateLegacyPasswordsOnLogin = MigrationEnabled(config);
        }

        private bool UpgradeVerifiedLegacyPassword(UUID principalID, string viewerHash,
            AuthenticationData original)
        {
            // Migration is optional; unsupported providers or missing schema
            // leave valid legacy accounts working, but are reported.
            if (m_Database is not ILegacyPasswordMigration migration ||
                !original.Data.ContainsKey("passwordVerifier"))
            {
                m_log.Warn("[AUTH SERVICE]: Argon2id migration unavailable for authentication datastore/schema");
                return true;
            }

            // Use the digest that was just verified; do not MD5 it again.
            // On resource exhaustion, defer migration, not authentication.
            if (!LegacyViewerPasswordVerifier.TryCreate(viewerHash, out string verifier))
            {
                m_log.Warn("[AUTH SERVICE]: Argon2id migration deferred");
                return true;
            }

            try
            {
                if (migration.TryUpgradeLegacyPassword(principalID,
                    original.Data["passwordHash"].ToString(),
                    original.Data["passwordSalt"].ToString(), verifier))
                {
                    m_log.InfoFormat("[AUTH SERVICE]: Migrated password to Argon2id for {0}", principalID);
                    return true;
                }

                // A concurrent reset or migration won the compare-and-swap.
                // Authenticate only against the freshly read credential, never
                // the old snapshot, and do not enter the impersonation path.
                AuthenticationData current = m_Database.Get(principalID);
                if (current == null || current.Data == null)
                    return false;

                string currentVerifier = GetPasswordVerifier(current);
                if (currentVerifier.Length != 0)
                    return LegacyViewerPasswordVerifier.Verify(currentVerifier, viewerHash);

                if (!current.Data.TryGetValue("passwordHash", out object hash) ||
                    !current.Data.TryGetValue("passwordSalt", out object salt) ||
                    String.IsNullOrEmpty(hash?.ToString()) || salt == null)
                    return false;

                return hash.ToString() == Util.Md5Hash(viewerHash + ":" + salt.ToString());
            }
            catch (Exception ex)
            {
                // Do not log query parameters, exception messages, verifiers
                // or password-equivalent values.
                m_log.WarnFormat("[AUTH SERVICE]: Argon2id migration database error ({0})",
                    ex.GetType().Name);
                return false;
            }
        }

        public bool ViewerMfaReady => m_Database is IViewerMfaData mfa && mfa.ViewerMfaReady;

        private static byte[] DecodeMfaValue(string value)
        {
            if (value == null || value.Length != 43 ||
                !Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{43}\z"))
                return null;
            byte[] bytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "=");
            string canonical = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return canonical == value ? bytes : null;
        }

        public string AuthenticateViewer(UUID principalID, string password, int lifetime,
            string challenge, string attempt, string secret, out UUID realID,
            out bool required, out string newAttempt)
        {
            realID = UUID.Zero;
            required = false;
            newAttempt = null;
            if (m_Database is not IViewerMfaData mfa || mfa.RequiredViewerMfaAccount(principalID) is not string account)
                return Authenticate(principalID, password, lifetime, out realID);

            AuthenticationData data = m_Database.Get(principalID);
            if (data?.Data == null || password == null || password.Length != 32 ||
                !Regex.IsMatch(password, @"\A[0-9a-f]{32}\z"))
                return String.Empty;

            // Check the password without issuing an authentication token.
            string verifier = GetPasswordVerifier(data);
            bool valid = verifier.Length != 0 ?
                LegacyViewerPasswordVerifier.Verify(verifier, password) :
                data.Data.TryGetValue("passwordHash", out object hash) &&
                data.Data.TryGetValue("passwordSalt", out object salt) &&
                !String.IsNullOrEmpty(hash?.ToString()) && salt != null &&
                hash.ToString() == Util.Md5Hash(password + ":" + salt.ToString());
            if (!valid)
                return String.Empty;

            if (String.IsNullOrEmpty(attempt) && String.IsNullOrEmpty(secret))
            {
                required = true;
                byte[] digest = DecodeMfaValue(challenge);
                if (digest == null)
                    return String.Empty;
                string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                if (mfa.CreateViewerMfaAttempt(principalID, account, id, digest))
                    newAttempt = id;
                return String.Empty;
            }

            if (!String.IsNullOrEmpty(challenge) || attempt == null || attempt.Length != 64 ||
                !Regex.IsMatch(attempt, @"\A[0-9a-f]{64}\z") || DecodeMfaValue(secret) == null)
                return String.Empty;

            byte[] proof = SHA256.HashData(Encoding.ASCII.GetBytes(secret));
            string token = UUID.Random().ToString();
            if (!mfa.ConsumeViewerMfaAndIssueToken(principalID, attempt, proof, data, token, lifetime))
                return String.Empty;

            // Only migrate after both factors have succeeded. Migration is
            // deferred for MFA accounts until an explicit password reset.
            return token;
        }

        public string Authenticate(UUID principalID, string password, int lifetime)
        {
            UUID realID;
            return Authenticate(principalID, password, lifetime, out realID);
        }

        public string Authenticate(UUID principalID, string password, int lifetime, out UUID realID)
        {
            realID = UUID.Zero;
            if (RequiresViewerMfa(principalID))
                return String.Empty;

            AuthenticationData data = m_Database.Get(principalID);
            UserAccount user = null;
            if (m_UserAccountService != null)
                user = m_UserAccountService.GetUserAccount(UUID.Zero, principalID);

            if (data == null || data.Data == null)
            {
                m_log.DebugFormat("[AUTH SERVICE]: PrincipalID {0} or its data not found", principalID);
                return String.Empty;
            }

            // A populated modern verifier is authoritative. Never retry the
            // old MD5 password or impersonation path after a failed check.
            string verifier = GetPasswordVerifier(data);
            if (verifier.Length != 0)
            {
                if (LegacyViewerPasswordVerifier.Verify(verifier, password))
                    return GetToken(principalID, lifetime);

                return String.Empty;
            }

            if (!data.Data.ContainsKey("passwordHash") ||
                !data.Data.ContainsKey("passwordSalt"))
            {
		m_log.Debug("[AUTH SERVICE]: No hash or salt found in data!");
                return String.Empty;
            }

            string hashed = Util.Md5Hash(password + ":" +
                    data.Data["passwordSalt"].ToString());

            if (data.Data["passwordHash"].ToString() == hashed)
            {
                if (m_migrateLegacyPasswordsOnLogin &&
                    !UpgradeVerifiedLegacyPassword(principalID, password, data))
                    return String.Empty;

                return GetToken(principalID, lifetime);
            }

            if (user == null)
            {
                m_log.DebugFormat("[PASS AUTH]: No user record for {0}", principalID);
                return String.Empty;
            }

            int impersonateFlag = 1 << 6;

            if ((user.UserFlags & impersonateFlag) == 0)
                return String.Empty;

            m_log.DebugFormat("[PASS AUTH]: Attempting impersonation");

            List<UserAccount> accounts = m_UserAccountService.GetUserAccountsWhere(UUID.Zero, "UserLevel >= 200");
            if (accounts == null || accounts.Count == 0)
            {
                m_log.DebugFormat("[PASS AUTH]: No suitable gods found");
                return String.Empty;
            }

            foreach (UserAccount a in accounts)
            {
                if (RequiresViewerMfa(a.PrincipalID))
                    continue;
                data = m_Database.Get(a.PrincipalID);
                // Migrated administrators cannot use the legacy
                // impersonation mechanism. Review it separately for MFA.
                if (data == null || data.Data == null ||
                    GetPasswordVerifier(data).Length != 0 ||
                    !data.Data.ContainsKey("passwordHash") ||
                    !data.Data.ContainsKey("passwordSalt"))
                {
                    m_log.DebugFormat("[PASS AUTH]: {0} {1} has no suitable password set", a.FirstName, a.LastName);
                    continue;
                }

                hashed = Util.Md5Hash(password + ":" +
                        data.Data["passwordSalt"].ToString());

                if (data.Data["passwordHash"].ToString() == hashed)
                {
                    realID = a.PrincipalID;
                    return GetToken(principalID, lifetime);
                }
                else
                {
                    m_log.DebugFormat(
                        "[AUTH SERVICE]: Salted hash of given password did not match for PrincipalID {0}.  Authentication failure.",
                        data.PrincipalID);
                }
            }

            m_log.DebugFormat("[PASS AUTH]: Impersonation of {0} failed", principalID);
            return String.Empty;
        }
    }
}
