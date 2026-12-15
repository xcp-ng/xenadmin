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
using XenCenterLib;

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
