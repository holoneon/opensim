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
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using log4net;

namespace OpenSim.Framework
{
    // Argon2id over the lowercase ASCII MD5 credential from legacy viewers.
    // Linux/Holoneon uses the Debian libsodium runtime.
    public static class LegacyViewerPasswordVerifier
    {
        private static readonly ILog s_log = LogManager.GetLogger(typeof(LegacyViewerPasswordVerifier));
        private const string SodiumLibrary = "libsodium.so.23";
        private const int EncodedSize = 128;
        private static readonly System.Lazy<bool> s_sodiumReady =
            new System.Lazy<bool>(() => sodium_init() >= 0);

        // Shared by hash creation and verification in this process.
        private static readonly SemaphoreSlim s_argonSlots = new SemaphoreSlim(4, 4);
        private static int s_reportedNativeError;

        private static readonly Regex s_verifierFormat = new Regex(
            @"\A\$argon2id\$v=19\$m=65536,t=3,p=1\$[A-Za-z0-9+/]{22}\$[A-Za-z0-9+/]{43}\z",
            RegexOptions.CultureInvariant);
        private static readonly Regex s_viewerHashFormat = new Regex(
            @"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant);

        [DllImport(SodiumLibrary, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int sodium_init();

        [DllImport(SodiumLibrary, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int crypto_pwhash_alg_argon2id13();

        [DllImport(SodiumLibrary, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int crypto_pwhash_str_alg(
            [Out] byte[] str, [In] byte[] passwd, ulong passwdlen,
            ulong opslimit, UIntPtr memlimit, int alg);

        [DllImport(SodiumLibrary, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int crypto_pwhash_str_verify(
            [In] byte[] str, [In] byte[] passwd, ulong passwdlen);

        private static bool IsViewerHash(string value)
        {
            return value != null && value.Length == 32 && s_viewerHashFormat.IsMatch(value);
        }

        public static bool IsSupportedVerifier(string value)
        {
            return value != null && value.Length < EncodedSize && s_verifierFormat.IsMatch(value);
        }

        // Input is already a viewer digest; callers must not rehash it.
        public static bool TryCreate(string viewerHash, out string verifier)
        {
            verifier = null;
            if (!IsViewerHash(viewerHash) || !s_argonSlots.Wait(0))
                return false;

            byte[] passwordBytes = null;
            try
            {
                if (!s_sodiumReady.Value)
                {
                    ReportNativeError();
                    return false;
                }

                passwordBytes = Encoding.ASCII.GetBytes(viewerHash);
                byte[] encoded = new byte[EncodedSize];
                int result = crypto_pwhash_str_alg(encoded, passwordBytes,
                    (ulong)passwordBytes.Length, 3UL, new UIntPtr(65536u * 1024u),
                    crypto_pwhash_alg_argon2id13());
                if (result != 0)
                    return false;

                int length = Array.IndexOf(encoded, (byte)0);
                if (length <= 0)
                    return false;
                string candidate = Encoding.ASCII.GetString(encoded, 0, length);
                if (!IsSupportedVerifier(candidate))
                    return false;

                verifier = candidate;
                return true;
            }
            catch (Exception ex) when (IsNativeError(ex))
            {
                ReportNativeError();
                return false;
            }
            finally
            {
                if (passwordBytes != null)
                    CryptographicOperations.ZeroMemory(passwordBytes);
                s_argonSlots.Release();
            }
        }

        public static bool Verify(string verifier, string viewerHash)
        {
            if (!IsSupportedVerifier(verifier) || !IsViewerHash(viewerHash) ||
                !s_argonSlots.Wait(0))
                return false;

            byte[] passwordBytes = null;
            try
            {
                if (!s_sodiumReady.Value)
                {
                    ReportNativeError();
                    return false;
                }

                passwordBytes = Encoding.ASCII.GetBytes(viewerHash);
                byte[] verifierBytes = Encoding.ASCII.GetBytes(verifier + "\0");
                return crypto_pwhash_str_verify(
                    verifierBytes, passwordBytes, (ulong)passwordBytes.Length) == 0;
            }
            catch (Exception ex) when (IsNativeError(ex))
            {
                ReportNativeError();
                return false;
            }
            finally
            {
                if (passwordBytes != null)
                    CryptographicOperations.ZeroMemory(passwordBytes);
                s_argonSlots.Release();
            }
        }

        private static bool IsNativeError(Exception ex)
        {
            return ex is DllNotFoundException || ex is EntryPointNotFoundException ||
                ex is BadImageFormatException;
        }

        private static void ReportNativeError()
        {
            if (Interlocked.Exchange(ref s_reportedNativeError, 1) == 0)
                s_log.Error("[AUTH SERVICE]: Argon2id unavailable; check libsodium.so.23");
        }
    }
}
