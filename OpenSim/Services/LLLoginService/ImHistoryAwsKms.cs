using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using Amazon;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime.CredentialManagement;
using Nini.Config;

namespace OpenSim.Services.LLLoginService
{
    internal sealed class ImHistoryAwsKms : ImHistoryDailyKeys
    {
        private readonly string keyArn;
        private readonly IAmazonKeyManagementService client;

        public ImHistoryAwsKms(IConfig settings) : base(settings.GetInt("AwsKmsCacheSeconds", 300))
        {
            keyArn = settings.GetString("AwsKmsKeyArn", "").Trim();
            string[] parts = keyArn.Split(':');
            if (keyArn.Length > 255 || parts.Length != 6 || parts[0] != "arn" || parts[2] != "kms"
                || parts[3].Length == 0 || !parts[5].StartsWith("key/", StringComparison.Ordinal)
                || parts[5].Length <= 4)
                throw new InvalidOperationException("IM history requires a full AWS KMS key ARN.");

            string profile = settings.GetString("AwsKmsProfile", "holoneon-im-history").Trim();
            string profilesFile = settings.GetString("AwsKmsProfilesFile", "").Trim();
            // CredentialProfileStoreChain also handles credential_process, including
            // refreshing temporary IAM Roles Anywhere credentials as they expire.
            var profiles = new CredentialProfileStoreChain(profilesFile.Length == 0 ? null : profilesFile);
            if (profile.Length == 0 || !profiles.TryGetAWSCredentials(profile, out var credentials))
                throw new InvalidOperationException("IM history AWS KMS credentials profile was not found.");

            client = new AmazonKeyManagementServiceClient(credentials, new AmazonKeyManagementServiceConfig
            {
                RegionEndpoint = RegionEndpoint.GetBySystemName(parts[3]),
                Timeout = TimeSpan.FromSeconds(3),
                MaxErrorRetry = 0
            });
        }

        protected override string KeyTable => "im_history_aws_keys";
        protected override string ReferenceColumn => "kms_key_arn";
        protected override string KeyReference => keyArn;

        private static Dictionary<string, string> Context(DateTime day) => new()
        {
            ["purpose"] = "opensim-im-history",
            ["utc-day"] = DayString(day)
        };

        private static byte[] CopyPlaintext(MemoryStream secret)
        {
            using (secret)
            {
                if (secret == null)
                    throw new CryptographicException("AWS KMS returned no data key.");
                try
                {
                    if (secret.Length != 32)
                        throw new CryptographicException("AWS KMS returned an invalid data key length.");
                    return secret.ToArray();
                }
                finally
                {
                    if (secret.TryGetBuffer(out ArraySegment<byte> buffer))
                        CryptographicOperations.ZeroMemory(buffer.AsSpan());
                }
            }
        }

        protected override (string Wrapped, byte[] Key) GenerateKey(DateTime day)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            GenerateDataKeyResponse response = client.GenerateDataKeyAsync(new GenerateDataKeyRequest
            {
                KeyId = keyArn,
                KeySpec = DataKeySpec.AES_256,
                EncryptionContext = Context(day)
            }, timeout.Token).GetAwaiter().GetResult();

            byte[] plaintext = CopyPlaintext(response.Plaintext);
            using MemoryStream wrapped = response.CiphertextBlob;
            if (wrapped != null && wrapped.Length > 0)
                return (Convert.ToBase64String(wrapped.ToArray()), plaintext);

            CryptographicOperations.ZeroMemory(plaintext);
            throw new CryptographicException("AWS KMS returned no wrapped archive key.");
        }

        protected override byte[] UnwrapKey(DateTime day, string wrapped)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using MemoryStream ciphertext = new(Convert.FromBase64String(wrapped), writable: false);
            DecryptResponse response = client.DecryptAsync(new DecryptRequest
            {
                KeyId = keyArn,
                CiphertextBlob = ciphertext,
                EncryptionContext = Context(day)
            }, timeout.Token).GetAwaiter().GetResult();

            return CopyPlaintext(response.Plaintext);
        }
    }
}
