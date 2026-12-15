/* Copyright (c) XCP-ng
 *
 * Redistribution and use in source and binary forms,
 * with or without modification, are permitted provided
 * that the following conditions are met:
 *
 * *   Redistributions of source code must retain the above
 *     copyright notice, this list of conditions and the
 *     following disclaimer.
 * *   Redistributions in binary form must reproduce the above
 *     copyright notice, this list of conditions and the
 *     following disclaimer in the documentation and/or other
 *     materials provided with the distribution.
 *
 * THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND
 * CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES,
 * INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF
 * MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
 * DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR
 * CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
 * SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING,
 * BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
 * SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS
 * INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY,
 * WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING
 * NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
 * OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF
 * SUCH DAMAGE.
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using XenCenterLib;
using XenCenterLib.Fido2;

namespace MainKeyVaultTests
{
    /// <summary>
    /// Self-checking tests for <see cref="MainKeyVault"/> and the authenticated and legacy
    /// encryption in <see cref="EncryptionUtils"/>. Runs entirely in memory: no files,
    /// settings or network are touched. Exits with 0 if every test passes, 1 otherwise.
    /// </summary>
    internal static class Program
    {
        private static int _passed;
        private static readonly List<string> Failures = new List<string>();

        private static int Main()
        {
            Run("Authenticated string round-trips, including non-ASCII text", AuthenticatedRoundTrip);
            Run("Encrypting the same text twice gives different output", RandomIv);
            Run("Authenticated decryption rejects a wrong key", AuthenticatedWrongKey);
            Run("Authenticated decryption rejects tampered or truncated data", AuthenticatedTamper);
            Run("Authenticated format is told apart from legacy and DPAPI formats", FormatDetection);
            Run("PBKDF2-SHA256 matches a published test vector", Pbkdf2KnownAnswer);
            Run("PBKDF2 treats composed and decomposed Unicode passwords alike", Pbkdf2Normalization);
            Run("Legacy SHA256 password format still decrypts", LegacyDecrypt);
            Run("Vault: new vault unlocks with its password only", VaultCreateAndUnlock);
            Run("Vault: survives serialize/deserialize; slot format as documented", VaultSerialization);
            Run("Vault: changing the password keeps the main key", VaultChangePassword);
            Run("Vault: unknown slot types are preserved", VaultPreservesUnknownSlots);
            Run("Vault: tampered or malformed slots are rejected", VaultRejectsBadSlots);
            Run("Vault: empty input deserializes to null", VaultEmpty);
            Run("Migration: legacy entries re-encrypt under a vault key", MigrationSimulation);
            Run("HKDF-SHA256 matches RFC 5869 test cases 1 and 3", HkdfKnownAnswers);
            Run("Secret slot: unlocks with the same secret only", SecretSlotUnlock);
            Run("Secret slot: RSA PKCS#1 v1.5 signature works as the secret", SecretSlotRsaSignature);
            Run("Secret slot: survives password change and serialization", SecretSlotWithPasswordChange);
            Run("Secret slot: remove, multiple slots, malformed slots", SecretSlotManagement);
            Run("Secret slot: invalid arguments are rejected", SecretSlotValidation);
            Run("FIDO2: PRF input maps to the WebAuthn hmac-secret salt", Fido2PrfSalt);
            Run("FIDO2: enrol and unlock with a (simulated) key", Fido2EnrollAndUnlock);
            Run("FIDO2: backup key shares the salt; unknown key does not match", Fido2MultipleKeys);
            Run("FIDO2: cancelling enrolment or unlock changes nothing", Fido2Cancel);
            Run("FIDO2: unavailable authenticator and Linux stub", Fido2Unavailable);
            Run("FIDO2: slots coexist with Hello and password changes", Fido2WithOtherSlots);
            Run("FIDO2: enrolment refuses a re-enrolled key, a mismatched answer and a cancelled token", Fido2EnrolmentChecks);
            Run("Vault: one password slot tried, iteration cap, credential ID bounds, single-slot removal", VaultHardening);
            Run("FIDO2: platform authenticator for this OS", Fido2PlatformAuthenticator);
            Run("Timing: one PBKDF2 derivation at 600,000 iterations", Timing);

            Console.WriteLine();
            Console.WriteLine($"{_passed} passed, {Failures.Count} failed");
            foreach (var failure in Failures)
                Console.WriteLine("  FAILED: " + failure);

            return Failures.Count == 0 ? 0 : 1;
        }

        #region Tests

        private static void AuthenticatedRoundTrip()
        {
            byte[] key = EncryptionUtils.GetRandomBytes(32);
            foreach (string text in new[] { "", "root host.example 443 p@ss", "pässwörd ✓ 密码 \U0001F512" })
            {
                string enc = EncryptionUtils.EncryptStringAuthenticated(text, key);
                AssertEqual(text, EncryptionUtils.DecryptStringAuthenticated(enc, key), "round-trip");
            }
        }

        private static void RandomIv()
        {
            byte[] key = EncryptionUtils.GetRandomBytes(32);
            string a = EncryptionUtils.EncryptStringAuthenticated("same text", key);
            string b = EncryptionUtils.EncryptStringAuthenticated("same text", key);
            Assert(a != b, "ciphertexts should differ");
        }

        private static void AuthenticatedWrongKey()
        {
            string enc = EncryptionUtils.EncryptStringAuthenticated("secret", EncryptionUtils.GetRandomBytes(32));
            AssertThrows<CryptographicException>(
                () => EncryptionUtils.DecryptStringAuthenticated(enc, EncryptionUtils.GetRandomBytes(32)), "wrong key");
        }

        private static void AuthenticatedTamper()
        {
            byte[] key = EncryptionUtils.GetRandomBytes(32);
            byte[] data = EncryptionUtils.EncryptAuthenticated(Encoding.UTF8.GetBytes("secret data here"), key);

            // Flip one bit in each region: IV, ciphertext, tag
            foreach (int index in new[] { 0, 20, data.Length - 1 })
            {
                var copy = (byte[])data.Clone();
                copy[index] ^= 0x01;
                Assert(!EncryptionUtils.TryDecryptAuthenticated(copy, key, out _), $"bit flip at byte {index} accepted");
            }

            Assert(!EncryptionUtils.TryDecryptAuthenticated(data.Take(data.Length - 1).ToArray(), key, out _), "truncated data accepted");
            Assert(!EncryptionUtils.TryDecryptAuthenticated(new byte[0], key, out _), "empty data accepted");
            Assert(!EncryptionUtils.TryDecryptAuthenticated(data, new byte[16], out _), "16-byte key accepted");
            Assert(EncryptionUtils.TryDecryptAuthenticated(data, key, out _), "untampered data rejected");
        }

        private static void FormatDetection()
        {
            byte[] key = EncryptionUtils.GetRandomBytes(32);
            Assert(EncryptionUtils.IsAuthenticatedString(EncryptionUtils.EncryptStringAuthenticated("x", key)), "authenticated not detected");
            Assert(!EncryptionUtils.IsAuthenticatedString(MakeLegacyCipherText("x", "pw")), "legacy detected as authenticated");
            Assert(!EncryptionUtils.IsAuthenticatedString(EncryptionUtils.Protect("x")), "DPAPI detected as authenticated");
            Assert(!EncryptionUtils.IsAuthenticatedString(null), "null detected as authenticated");
        }

        private static void Pbkdf2KnownAnswer()
        {
            // Widely published PBKDF2-HMAC-SHA256 vector (RFC 6070 inputs, SHA256 output)
            byte[] dk = EncryptionUtils.DeriveKeyFromPassword(
                "passwordPASSWORDpassword",
                Encoding.ASCII.GetBytes("saltSALTsaltSALTsaltSALTsaltSALTsalt"),
                4096, 40);
            AssertEqual("348c89dbcbd32b2f32d814b8116e84cf2b17347ebc1800181c4e2a1fb8dd53e1c635518c7dac47e9", ToHex(dk), "derived key");
        }

        private static void Pbkdf2Normalization()
        {
            byte[] salt = EncryptionUtils.GetRandomBytes(16);
            byte[] composed = EncryptionUtils.DeriveKeyFromPassword("café", salt, 1000, 32);
            byte[] decomposed = EncryptionUtils.DeriveKeyFromPassword("café", salt, 1000, 32);
            AssertEqual(ToHex(composed), ToHex(decomposed), "NFC normalization");
        }

        private static void LegacyDecrypt()
        {
            string entry = "root host.example 443 p@ss connected My Pool";
            string legacy = MakeLegacyCipherText(entry, "old password");
            AssertEqual(entry, EncryptionUtils.DecryptString(legacy, "old password"), "legacy decrypt");

            // A wrong password must not give back the original text (it usually throws on padding)
            string wrong = null;
            try { wrong = EncryptionUtils.DecryptString(legacy, "not the password"); }
            catch (CryptographicException) { }
            Assert(wrong != entry, "wrong password decrypted legacy data");
        }

        private static void VaultCreateAndUnlock()
        {
            var vault = MainKeyVault.CreateWithPassword("correct horse", out byte[] mainKey);
            AssertEqual(32, mainKey.Length, "main key length");
            Assert(vault.HasPasswordSlot, "no password slot");

            Assert(vault.TryUnlockWithPassword("correct horse", out byte[] unlocked), "correct password rejected");
            AssertEqual(ToHex(mainKey), ToHex(unlocked), "unlocked key");

            Assert(!vault.TryUnlockWithPassword("wrong horse", out byte[] none), "wrong password accepted");
            Assert(none == null, "main key returned on failure");
            Assert(!vault.TryUnlockWithPassword("", out _), "empty password accepted");
            Assert(!vault.TryUnlockWithPassword(null, out _), "null password accepted");

            var other = MainKeyVault.CreateWithPassword("correct horse", out byte[] otherKey);
            Assert(ToHex(mainKey) != ToHex(otherKey), "two vaults share a main key");
            Assert(vault.Serialize()[0] != other.Serialize()[0], "two vaults share a salt");
        }

        private static void VaultSerialization()
        {
            var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);
            string[] slots = vault.Serialize();
            AssertEqual(1, slots.Length, "slot count");

            string[] fields = slots[0].Split('$');
            AssertEqual(5, fields.Length, "field count");
            AssertEqual("password", fields[0], "type");
            AssertEqual("pbkdf2-sha256", fields[1], "kdf");
            AssertEqual("600000", fields[2], "iterations");
            AssertEqual(16, Convert.FromBase64String(fields[3]).Length, "salt length");

            var reloaded = MainKeyVault.Deserialize(slots);
            Assert(reloaded.TryUnlockWithPassword("pw", out byte[] key), "reloaded vault rejected password");
            AssertEqual(ToHex(mainKey), ToHex(key), "reloaded key");
        }

        private static void VaultChangePassword()
        {
            var vault = MainKeyVault.CreateWithPassword("old", out byte[] mainKey);
            vault.SetPassword("new", mainKey);

            Assert(!vault.TryUnlockWithPassword("old", out _), "old password still works");
            Assert(vault.TryUnlockWithPassword("new", out byte[] key), "new password rejected");
            AssertEqual(ToHex(mainKey), ToHex(key), "main key changed");
            AssertEqual(1, vault.Serialize().Count(s => s.StartsWith("password$")), "password slot count");

            // Data encrypted before the change still decrypts after it
            string enc = EncryptionUtils.EncryptStringAuthenticated("entry", mainKey);
            AssertEqual("entry", EncryptionUtils.DecryptStringAuthenticated(enc, key), "data after change");
        }

        private static void VaultPreservesUnknownSlots()
        {
            var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);
            const string fido = "fido2$credid$salt$wrapped";
            const string hello = "hello$keyname$wrapped";

            var mixed = MainKeyVault.Deserialize(new[] { fido, vault.Serialize()[0], hello });
            Assert(mixed.TryUnlockWithPassword("pw", out _), "password slot not found among unknown slots");

            mixed.SetPassword("pw2", mainKey);
            string[] slots = mixed.Serialize();
            Assert(slots.Contains(fido), "fido2 slot lost");
            Assert(slots.Contains(hello), "hello slot lost");
            AssertEqual(3, slots.Length, "slot count");

            var onlyUnknown = MainKeyVault.Deserialize(new[] { fido });
            Assert(!onlyUnknown.HasPasswordSlot, "unknown slot reported as password slot");
            Assert(!onlyUnknown.TryUnlockWithPassword("pw", out _), "unknown slot unlocked with password");
        }

        private static void VaultRejectsBadSlots()
        {
            var vault = MainKeyVault.CreateWithPassword("pw", out _);
            string[] f = vault.Serialize()[0].Split('$');

            var cases = new Dictionary<string, string>
            {
                { "iterations changed", Join(f[0], f[1], "599999", f[3], f[4]) },
                { "iterations too large", Join(f[0], f[1], "99999999", f[3], f[4]) },
                { "iterations negative", Join(f[0], f[1], "-1", f[3], f[4]) },
                { "unknown kdf", Join(f[0], "argon2id", f[2], f[3], f[4]) },
                { "salt too short", Join(f[0], f[1], f[2], Convert.ToBase64String(new byte[8]), f[4]) },
                { "bad base64", Join(f[0], f[1], f[2], "!!!", f[4]) },
                { "wrapped key tampered", Join(f[0], f[1], f[2], f[3], FlipBase64(f[4])) },
                { "missing field", Join(f[0], f[1], f[2], f[3]) },
            };

            foreach (var c in cases)
            {
                var bad = MainKeyVault.Deserialize(new[] { c.Value });
                bool unlocked;
                try { unlocked = bad.TryUnlockWithPassword("pw", out _); }
                catch (Exception e) { Fail($"{c.Key}: threw {e.GetType().Name}"); continue; }
                Assert(!unlocked, c.Key + " was accepted");
            }
        }

        private static void VaultEmpty()
        {
            Assert(MainKeyVault.Deserialize(null) == null, "null");
            Assert(MainKeyVault.Deserialize(new string[0]) == null, "empty array");
            Assert(MainKeyVault.Deserialize(new[] { "", null }) == null, "only blank slots");
        }

        /// <summary>
        /// Mirrors the data flow of Settings.TryUnlockServerList in XenAdmin, which can't be
        /// called from here because it depends on the WinForms settings and dialogs.
        /// </summary>
        private static void MigrationSimulation()
        {
            const string password = "migrate me";
            string[] entries =
            {
                "root host1 443 pw1 connected Pool A",
                "$VNC$ vm-uuid -1 vncpw connected ",
            };
            string[] legacyList = entries.Select(e => MakeLegacyCipherText(e, password)).ToArray();

            // Unlock the legacy list, then re-encrypt under a new vault
            string[] decrypted = legacyList.Select(e => EncryptionUtils.DecryptString(e, password)).ToArray();
            var vault = MainKeyVault.CreateWithPassword(password, out byte[] mainKey);
            string[] migrated = decrypted.Select(e => EncryptionUtils.EncryptStringAuthenticated(e, mainKey)).ToArray();
            string[] slots = vault.Serialize();

            Assert(migrated.All(EncryptionUtils.IsAuthenticatedString), "migrated entries not in new format");

            // Next start: unlock through the vault only
            Assert(MainKeyVault.Deserialize(slots).TryUnlockWithPassword(password, out byte[] key), "vault rejected password");
            string[] restored = migrated.Select(e => EncryptionUtils.DecryptStringAuthenticated(e, key)).ToArray();
            Assert(entries.SequenceEqual(restored), "entries changed by migration");
        }

        private static void HkdfKnownAnswers()
        {
            byte[] ikm = Enumerable.Repeat((byte)0x0b, 22).ToArray();

            byte[] okm1 = EncryptionUtils.HkdfSha256(ikm, FromHex("000102030405060708090a0b0c"), FromHex("f0f1f2f3f4f5f6f7f8f9"), 42);
            AssertEqual("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865", ToHex(okm1), "test case 1");

            byte[] okm3 = EncryptionUtils.HkdfSha256(ikm, new byte[0], new byte[0], 42);
            AssertEqual("8da4e775a563c18f715f802a063c5a31b8a11f5c5ee1879ec3454e5f3c738d2d9d201395faa4b61a96c8", ToHex(okm3), "test case 3");
        }

        private static void SecretSlotUnlock()
        {
            var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);
            byte[] challenge = MainKeyVault.NewChallenge();
            byte[] secret = EncryptionUtils.GetRandomBytes(256);
            byte[] credentialId = Encoding.UTF8.GetBytes("XCP-ng Center main key 0123456789ABCDEF");

            vault.AddSecretSlot("hello", credentialId, challenge, secret, mainKey);

            var slots = vault.GetSecretSlots("hello");
            AssertEqual(1, slots.Count, "slot count");
            AssertEqual(ToHex(challenge), ToHex(slots[0].Challenge), "challenge");
            AssertEqual(ToHex(credentialId), ToHex(slots[0].CredentialId), "credential id");

            Assert(vault.TryUnlockWithSecret(slots[0], secret, out byte[] key), "correct secret rejected");
            AssertEqual(ToHex(mainKey), ToHex(key), "main key");

            byte[] wrong = (byte[])secret.Clone();
            wrong[0] ^= 0x01;
            Assert(!vault.TryUnlockWithSecret(slots[0], wrong, out byte[] none), "wrong secret accepted");
            Assert(none == null, "main key returned on failure");
            Assert(!vault.TryUnlockWithSecret(slots[0], null, out _), "null secret accepted");
            Assert(vault.TryUnlockWithPassword("pw", out _), "password stopped working");

            AssertEqual(0, vault.GetSecretSlots("fido2").Count, "hello slot listed as fido2");
        }

        /// <summary>
        /// Windows Hello signs the slot's challenge with an RSA key using PKCS#1 v1.5, and the
        /// signature is the secret. This checks that principle with a software RSA key.
        /// </summary>
        private static void SecretSlotRsaSignature()
        {
            using (var rsa = new RSACng(2048))
            {
                var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);
                byte[] challenge = MainKeyVault.NewChallenge();

                byte[] enrolSignature = rsa.SignData(challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                vault.AddSecretSlot("hello", Encoding.UTF8.GetBytes("test key"), challenge, enrolSignature, mainKey);

                var reloaded = MainKeyVault.Deserialize(vault.Serialize());
                var slot = reloaded.GetSecretSlots("hello").Single();

                byte[] unlockSignature = rsa.SignData(slot.Challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                AssertEqual(ToHex(enrolSignature), ToHex(unlockSignature), "signature is not deterministic");

                Assert(reloaded.TryUnlockWithSecret(slot, unlockSignature, out byte[] key), "signature did not unlock");
                AssertEqual(ToHex(mainKey), ToHex(key), "main key");

                using (var otherRsa = new RSACng(2048))
                {
                    byte[] otherSignature = otherRsa.SignData(slot.Challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    Assert(!reloaded.TryUnlockWithSecret(slot, otherSignature, out _), "another key's signature unlocked");
                }
            }
        }

        private static void SecretSlotWithPasswordChange()
        {
            var vault = MainKeyVault.CreateWithPassword("old", out byte[] mainKey);
            byte[] secret = EncryptionUtils.GetRandomBytes(64);
            vault.AddSecretSlot("hello", new byte[] { 1 }, MainKeyVault.NewChallenge(), secret, mainKey);

            vault.SetPassword("new", mainKey);
            var reloaded = MainKeyVault.Deserialize(vault.Serialize());

            Assert(reloaded.TryUnlockWithPassword("new", out _), "new password rejected");
            Assert(reloaded.TryUnlockWithSecret(reloaded.GetSecretSlots("hello").Single(), secret, out byte[] key), "hello slot lost by password change");
            AssertEqual(ToHex(mainKey), ToHex(key), "main key");
        }

        private static void SecretSlotManagement()
        {
            var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);
            byte[] secretA = EncryptionUtils.GetRandomBytes(64);
            byte[] secretB = EncryptionUtils.GetRandomBytes(64);
            vault.AddSecretSlot("hello", new byte[] { 1 }, MainKeyVault.NewChallenge(), secretA, mainKey);
            vault.AddSecretSlot("hello", new byte[] { 2 }, MainKeyVault.NewChallenge(), secretB, mainKey);
            vault.AddSecretSlot("fido2", new byte[] { 3 }, MainKeyVault.NewChallenge(), secretA, mainKey);

            var hello = vault.GetSecretSlots("hello");
            AssertEqual(2, hello.Count, "hello slot count");
            Assert(vault.TryUnlockWithSecret(hello[1], secretB, out _), "second slot rejected its secret");
            Assert(!vault.TryUnlockWithSecret(hello[1], secretA, out _), "second slot accepted the first slot's secret");

            // A hello slot this build cannot parse is still removed with the rest of its type
            var withMalformed = MainKeyVault.Deserialize(vault.Serialize().Concat(new[] { "hello$keyname$wrapped" }).ToArray());
            AssertEqual(2, withMalformed.GetSecretSlots("hello").Count, "malformed slot listed");

            withMalformed.RemoveSecretSlots("hello");
            string[] remaining = withMalformed.Serialize();
            Assert(!remaining.Any(s => s.StartsWith("hello$")), "hello slots remain");
            AssertEqual(1, remaining.Count(s => s.StartsWith("fido2$")), "fido2 slot removed");
            Assert(withMalformed.TryUnlockWithPassword("pw", out _), "password slot removed");
        }

        private static void SecretSlotValidation()
        {
            var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);
            byte[] challenge = MainKeyVault.NewChallenge();
            byte[] secret = EncryptionUtils.GetRandomBytes(64);
            byte[] id = { 1 };

            foreach (string badType in new[] { "password", "Hello", "a$b", "", null })
                AssertThrows<ArgumentException>(() => vault.AddSecretSlot(badType, id, challenge, secret, mainKey), $"type '{badType}'");

            AssertThrows<ArgumentException>(() => vault.RemoveSecretSlots("password"), "removing password via secret API");
            AssertThrows<ArgumentException>(() => vault.AddSecretSlot("hello", new byte[0], challenge, secret, mainKey), "empty credential id");
            AssertThrows<ArgumentException>(() => vault.AddSecretSlot("hello", id, new byte[16], secret, mainKey), "short challenge");
            AssertThrows<ArgumentException>(() => vault.AddSecretSlot("hello", id, challenge, new byte[16], mainKey), "short secret");
            AssertThrows<ArgumentException>(() => vault.AddSecretSlot("hello", id, challenge, secret, new byte[16]), "short main key");
            AssertEqual(0, vault.GetSecretSlots("hello").Count, "a rejected slot was added");
        }

        private static void Fido2PrfSalt()
        {
            byte[] input = EncryptionUtils.GetRandomBytes(32);
            byte[] expected;
            using (var sha = SHA256.Create())
                expected = sha.ComputeHash(Encoding.UTF8.GetBytes("WebAuthn PRF").Concat(new byte[] { 0 }).Concat(input).ToArray());

            AssertEqual(ToHex(expected), ToHex(Fido2Prf.ToHmacSecretSalt(input)), "salt");
            AssertEqual(32, Fido2Prf.ToHmacSecretSalt(new byte[0]).Length, "salt length for empty input");
        }

        private static void Fido2EnrollAndUnlock()
        {
            var key = new FakeSecurityKey();
            var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);

            Assert(Fido2Unlock.Enroll(key, vault, mainKey, IntPtr.Zero), "enrolment reported cancelled");
            Assert(Fido2Unlock.HasSlots(vault), "no fido2 slot");
            AssertEqual(1, key.MakeCredentialCalls, "make credential calls");
            AssertEqual(Fido2Unlock.RP_ID, key.LastRpId, "rp id");

            var reloaded = MainKeyVault.Deserialize(vault.Serialize());
            byte[] unlocked = Fido2Unlock.Unlock(key, reloaded, IntPtr.Zero);
            AssertEqual(ToHex(mainKey), ToHex(unlocked), "main key");
        }

        private static void Fido2MultipleKeys()
        {
            var keyA = new FakeSecurityKey();
            var keyB = new FakeSecurityKey();
            var keyC = new FakeSecurityKey();
            var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);

            Fido2Unlock.Enroll(keyA, vault, mainKey, IntPtr.Zero);
            Fido2Unlock.Enroll(keyB, vault, mainKey, IntPtr.Zero);

            var slots = vault.GetSecretSlots(Fido2Unlock.SLOT_TYPE);
            AssertEqual(2, slots.Count, "slot count");
            AssertEqual(ToHex(slots[0].Challenge), ToHex(slots[1].Challenge), "keys do not share the PRF input");

            int callsBeforeUnlock = keyB.GetPrfCalls;
            AssertEqual(ToHex(mainKey), ToHex(Fido2Unlock.Unlock(keyB, vault, IntPtr.Zero)), "backup key");
            AssertEqual(1, keyB.GetPrfCalls - callsBeforeUnlock, "one prompt for all keys");
            AssertEqual(2, keyB.LastAllowListCount, "allow list size");

            try
            {
                Fido2Unlock.Unlock(keyC, vault, IntPtr.Zero);
                Fail("unknown key unlocked or did not throw");
            }
            catch (Fido2Exception e)
            {
                AssertEqual(Fido2Error.NoMatchingSlot, e.Error, "error for unknown key");
            }
        }

        private static void Fido2Cancel()
        {
            var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);

            var cancelCreate = new FakeSecurityKey { CancelMakeCredential = true };
            Assert(!Fido2Unlock.Enroll(cancelCreate, vault, mainKey, IntPtr.Zero), "cancelled create reported success");

            var cancelPrf = new FakeSecurityKey { CancelGetPrf = true };
            Assert(!Fido2Unlock.Enroll(cancelPrf, vault, mainKey, IntPtr.Zero), "cancelled PRF reported success");
            AssertEqual(0, vault.GetSecretSlots(Fido2Unlock.SLOT_TYPE).Count, "slot added despite cancel");

            var key = new FakeSecurityKey();
            Fido2Unlock.Enroll(key, vault, mainKey, IntPtr.Zero);
            key.CancelGetPrf = true;
            Assert(Fido2Unlock.Unlock(key, vault, IntPtr.Zero) == null, "cancelled unlock returned a key");
        }

        private static void Fido2Unavailable()
        {
            var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);

            var unavailable = new FakeSecurityKey { Available = false };
            AssertFido2Error(Fido2Error.NotSupported, () => Fido2Unlock.Enroll(unavailable, vault, mainKey, IntPtr.Zero), "enrol");

            var linux = new LibFido2Authenticator();
            Assert(!linux.IsAvailable, "Linux stub reports available");
            AssertFido2Error(Fido2Error.NotSupported, () => linux.MakeCredential("rp", new byte[16], "u", new byte[0][], IntPtr.Zero, CancellationToken.None), "stub MakeCredential");
            AssertFido2Error(Fido2Error.NotSupported, () => linux.GetPrfOutput("rp", new[] { new byte[16] }, new byte[32], IntPtr.Zero, CancellationToken.None), "stub GetPrfOutput");
            AssertFido2Error(Fido2Error.NotSupported, () => Fido2Unlock.Unlock(linux, vault, IntPtr.Zero), "unlock via stub");
        }

        private static void Fido2WithOtherSlots()
        {
            var key = new FakeSecurityKey();
            var vault = MainKeyVault.CreateWithPassword("old", out byte[] mainKey);
            byte[] helloSecret = EncryptionUtils.GetRandomBytes(256);
            vault.AddSecretSlot("hello", new byte[] { 1 }, MainKeyVault.NewChallenge(), helloSecret, mainKey);
            Fido2Unlock.Enroll(key, vault, mainKey, IntPtr.Zero);

            vault.SetPassword("new", mainKey);
            var reloaded = MainKeyVault.Deserialize(vault.Serialize());
            AssertEqual(ToHex(mainKey), ToHex(Fido2Unlock.Unlock(key, reloaded, IntPtr.Zero)), "fido2 after password change");

            reloaded.RemoveSecretSlots(Fido2Unlock.SLOT_TYPE);
            Assert(!Fido2Unlock.HasSlots(reloaded), "fido2 slot not removed");
            Assert(reloaded.TryUnlockWithSecret(reloaded.GetSecretSlots("hello").Single(), helloSecret, out _), "hello slot lost");
            Assert(reloaded.TryUnlockWithPassword("new", out _), "password slot lost");
        }

        private static void Fido2EnrolmentChecks()
        {
            var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);

            var key = new FakeSecurityKey();
            Fido2Unlock.Enroll(key, vault, mainKey, IntPtr.Zero);
            AssertFido2Error(Fido2Error.AlreadyEnrolled, () => Fido2Unlock.Enroll(key, vault, mainKey, IntPtr.Zero), "second enrolment of one key");
            AssertEqual(1, vault.GetSecretSlots(Fido2Unlock.SLOT_TYPE).Count, "slots after refused enrolment");

            var mismatched = new FakeSecurityKey { AnswerWithUnknownCredential = true };
            AssertFido2Error(Fido2Error.Failed, () => Fido2Unlock.Enroll(mismatched, vault, mainKey, IntPtr.Zero), "assertion from another credential");
            AssertEqual(1, vault.GetSecretSlots(Fido2Unlock.SLOT_TYPE).Count, "slot added from another credential");

            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                Assert(!Fido2Unlock.Enroll(new FakeSecurityKey(), vault, mainKey, IntPtr.Zero, cancelled.Token), "cancelled token enrolled");
                Assert(Fido2Unlock.Unlock(key, vault, IntPtr.Zero, cancelled.Token) == null, "cancelled token unlocked");
            }
        }

        private static void VaultHardening()
        {
            // Only the first password slot is tried
            var first = MainKeyVault.CreateWithPassword("first", out _).Serialize();
            var second = MainKeyVault.CreateWithPassword("second", out _).Serialize();
            var twoPasswords = MainKeyVault.Deserialize(first.Concat(second).ToArray());
            Assert(twoPasswords.TryUnlockWithPassword("first", out _), "first password slot");
            Assert(!twoPasswords.TryUnlockWithPassword("second", out _), "second password slot was tried");

            // Iteration counts above the cap are refused without deriving
            var f = first[0].Split('$');
            var tooMany = MainKeyVault.Deserialize(new[] { Join(f[0], f[1], "2000001", f[3], f[4]) });
            var sw = Stopwatch.StartNew();
            Assert(!tooMany.TryUnlockWithPassword("first", out _), "slot above the iteration cap unlocked");
            Assert(sw.ElapsedMilliseconds < 500, "slot above the iteration cap was derived");

            // Credential ID bounds
            var vault = MainKeyVault.CreateWithPassword("pw", out byte[] mainKey);
            byte[] secret = EncryptionUtils.GetRandomBytes(32);
            AssertThrows<ArgumentException>(() => vault.AddSecretSlot("hello", new byte[1024], MainKeyVault.NewChallenge(), secret, mainKey), "1024-byte credential id");
            var oversized = MainKeyVault.Deserialize(vault.Serialize().Concat(new[]
            {
                Join("hello", "hkdf-sha256", Convert.ToBase64String(new byte[1024]), Convert.ToBase64String(new byte[32]), Convert.ToBase64String(new byte[64])),
                Join("hello", "hkdf-sha256", "", Convert.ToBase64String(new byte[32]), Convert.ToBase64String(new byte[64]))
            }).ToArray());
            AssertEqual(0, oversized.GetSecretSlots("hello").Count, "oversized or empty credential id listed");
            AssertEqual(2, oversized.SecretSlotCount, "secret slot count including unreadable slots");

            // Removing one credential's slot keeps the others
            vault.AddSecretSlot("hello", new byte[] { 1 }, MainKeyVault.NewChallenge(), secret, mainKey);
            vault.AddSecretSlot("hello", new byte[] { 2 }, MainKeyVault.NewChallenge(), secret, mainKey);
            vault.RemoveSecretSlot("hello", new byte[] { 1 });
            AssertEqual(1, vault.GetSecretSlots("hello").Count, "slots after removing one");
            AssertEqual(2, (int)vault.GetSecretSlots("hello").Single().CredentialId[0], "wrong slot removed");
            AssertEqual(1, vault.SecretSlotCount, "secret slot count");

            // A password that cannot be NFC-normalized still derives a stable key
            byte[] salt = EncryptionUtils.GetRandomBytes(16);
            string unpaired = "pass\uD800word";
            AssertEqual(ToHex(EncryptionUtils.DeriveKeyFromPassword(unpaired, salt, 10, 32)),
                ToHex(EncryptionUtils.DeriveKeyFromPassword(unpaired, salt, 10, 32)), "unnormalizable password key");
        }

        /// <summary>
        /// Calls WebAuthNGetApiVersionNumber only; no credential operation and no UI.
        /// </summary>
        private static void Fido2PlatformAuthenticator()
        {
            var authenticator = Fido2Authenticators.ForCurrentPlatform();
            AssertEqual("WebAuthnAuthenticator", authenticator.GetType().Name, "authenticator type on Windows");
            Console.WriteLine($"      webauthn.dll supports PRF unlock (API >= 4): {authenticator.IsAvailable}");
        }

        private static void AssertFido2Error(Fido2Error expected, Action action, string what)
        {
            try
            {
                action();
                Fail($"{what}: no Fido2Exception thrown");
            }
            catch (Fido2Exception e)
            {
                AssertEqual(expected, e.Error, what);
            }
        }

        /// <summary>
        /// Simulates a security key: each credential has a random secret, and the PRF output is
        /// HMAC-SHA256(secret, PRF salt), as the CTAP2 hmac-secret extension computes it.
        /// </summary>
        private sealed class FakeSecurityKey : IFido2Authenticator
        {
            private readonly Dictionary<string, byte[]> _credentials = new Dictionary<string, byte[]>();

            public bool Available { get; set; } = true;
            public bool CancelMakeCredential { get; set; }
            public bool CancelGetPrf { get; set; }
            public bool AnswerWithUnknownCredential { get; set; }
            public int MakeCredentialCalls { get; private set; }
            public int GetPrfCalls { get; private set; }
            public int LastAllowListCount { get; private set; }
            public string LastRpId { get; private set; }

            public bool IsAvailable => Available;

            public byte[] MakeCredential(string rpId, byte[] userId, string userName, IList<byte[]> excludeCredentialIds,
                IntPtr ownerWindow, CancellationToken cancellationToken)
            {
                MakeCredentialCalls++;
                LastRpId = rpId;
                if (CancelMakeCredential || cancellationToken.IsCancellationRequested)
                    return null;
                if (excludeCredentialIds.Any(c => _credentials.ContainsKey(ToHex(c))))
                    throw new Fido2Exception(Fido2Error.AlreadyEnrolled);

                byte[] id = EncryptionUtils.GetRandomBytes(64);
                _credentials[ToHex(id)] = EncryptionUtils.GetRandomBytes(32);
                return id;
            }

            public Fido2PrfResult GetPrfOutput(string rpId, IList<byte[]> credentialIds, byte[] prfInput,
                IntPtr ownerWindow, CancellationToken cancellationToken)
            {
                GetPrfCalls++;
                LastAllowListCount = credentialIds.Count;
                if (CancelGetPrf || cancellationToken.IsCancellationRequested)
                    return null;
                if (AnswerWithUnknownCredential)
                    return new Fido2PrfResult(EncryptionUtils.GetRandomBytes(64), EncryptionUtils.GetRandomBytes(32));

                byte[] id = credentialIds.FirstOrDefault(c => _credentials.ContainsKey(ToHex(c)));
                if (id == null)
                    return new Fido2PrfResult(EncryptionUtils.GetRandomBytes(64), EncryptionUtils.GetRandomBytes(32));

                using (var hmac = new HMACSHA256(_credentials[ToHex(id)]))
                    return new Fido2PrfResult(id, hmac.ComputeHash(Fido2Prf.ToHmacSecretSalt(prfInput)));
            }
        }

        private static void Timing()
        {
            byte[] salt = EncryptionUtils.GetRandomBytes(16);
            var sw = Stopwatch.StartNew();
            EncryptionUtils.DeriveKeyFromPassword("timing", salt, MainKeyVault.PASSWORD_ITERATIONS, 32);
            sw.Stop();
            Console.WriteLine($"      PBKDF2 x{MainKeyVault.PASSWORD_ITERATIONS:N0}: {sw.ElapsedMilliseconds} ms");
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Produces the "cipher,iv" format written by releases before the key-slot vault:
        /// AES-CBC keyed with the unsalted SHA256 of the UTF-16 password, UTF-16 plaintext.
        /// </summary>
        private static string MakeLegacyCipherText(string clearText, string password)
        {
            byte[] iv = EncryptionUtils.GetRandomBytes(16);
            using (var alg = new AesManaged { Key = EncryptionUtils.ComputeHash(password), IV = iv })
            using (var ms = new MemoryStream())
            {
                using (var cs = new CryptoStream(ms, alg.CreateEncryptor(), CryptoStreamMode.Write))
                {
                    byte[] clear = Encoding.Unicode.GetBytes(clearText);
                    cs.Write(clear, 0, clear.Length);
                    cs.FlushFinalBlock();
                }
                return $"{Convert.ToBase64String(ms.ToArray())},{Convert.ToBase64String(iv)}";
            }
        }

        private static string Join(params string[] fields) => string.Join("$", fields);

        private static string FlipBase64(string base64)
        {
            byte[] bytes = Convert.FromBase64String(base64);
            bytes[bytes.Length / 2] ^= 0x01;
            return Convert.ToBase64String(bytes);
        }

        private static byte[] FromHex(string hex) =>
            Enumerable.Range(0, hex.Length / 2).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();

        private static string ToHex(byte[] bytes) =>
            bytes == null ? "<null>" : BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

        private static void Run(string name, Action test)
        {
            int failuresBefore = Failures.Count;
            try
            {
                test();
            }
            catch (Exception e)
            {
                Fail($"unexpected {e.GetType().Name}: {e.Message}");
            }

            bool ok = Failures.Count == failuresBefore;
            if (ok)
                _passed++;
            else
                for (int i = failuresBefore; i < Failures.Count; i++)
                    Failures[i] = $"{name}: {Failures[i]}";

            Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}");
        }

        private static void Fail(string message) => Failures.Add(message);

        private static void Assert(bool condition, string message)
        {
            if (!condition)
                Fail(message);
        }

        private static void AssertEqual<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                Fail($"{what}: expected '{expected}', got '{actual}'");
        }

        private static void AssertThrows<TException>(Action action, string what) where TException : Exception
        {
            try
            {
                action();
                Fail($"{what}: no {typeof(TException).Name} thrown");
            }
            catch (TException)
            {
            }
        }

        #endregion
    }
}
