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
using System.Globalization;
using System.Linq;

namespace XenCenterLib
{
    /// <summary>
    /// Protects the main key, the random key that encrypts saved session credentials,
    /// with one or more key slots. Each slot holds the main key wrapped by a key derived
    /// from one unlock method, so methods can be added, removed or re-keyed without
    /// re-encrypting the session.
    /// </summary>
    /// <remarks>
    /// Each slot is one string of '$'-separated fields whose first field is the slot type.
    /// A password slot is:
    /// <c>password$pbkdf2-sha256$&lt;iterations&gt;$&lt;salt&gt;$&lt;wrapped main key&gt;</c>
    /// with Base64 salt and wrapped key. Slots of a type or KDF this build does not
    /// recognise are skipped when unlocking and kept unchanged when serializing, so a
    /// newer release's slots survive being opened by this one.
    /// This class has no UI or platform dependencies.
    /// </remarks>
    public sealed class MainKeyVault
    {
        public const int MAIN_KEY_LENGTH = EncryptionUtils.AUTHENTICATED_KEY_LENGTH;

        /// <summary>
        /// The OWASP-recommended minimum for PBKDF2-HMAC-SHA256. Stored per slot, so it can
        /// be raised later without breaking existing slots.
        /// </summary>
        public const int PASSWORD_ITERATIONS = 600000;

        /// <summary>
        /// Upper bound accepted when reading a slot, so a tampered settings file cannot
        /// make unlocking hang.
        /// </summary>
        private const int MAX_PASSWORD_ITERATIONS = 10000000;

        private const int PASSWORD_SALT_LENGTH = 16;
        private const string PASSWORD_SLOT_TYPE = "password";
        private const string PBKDF2_SHA256 = "pbkdf2-sha256";
        private const char FIELD_SEPARATOR = '$';

        private readonly List<string> _slots;

        private MainKeyVault(IEnumerable<string> slots)
        {
            _slots = new List<string>(slots);
        }

        /// <summary>
        /// Reads a vault from its serialized slots.
        /// </summary>
        /// <returns>The vault, or null if there are no slots</returns>
        public static MainKeyVault Deserialize(string[] serializedSlots)
        {
            var slots = (serializedSlots ?? new string[0]).Where(s => !string.IsNullOrEmpty(s)).ToList();
            return slots.Count == 0 ? null : new MainKeyVault(slots);
        }

        public string[] Serialize()
        {
            return _slots.ToArray();
        }

        /// <summary>
        /// Creates a vault with a new random main key protected by the given password.
        /// </summary>
        public static MainKeyVault CreateWithPassword(string password, out byte[] mainKey)
        {
            mainKey = EncryptionUtils.GetRandomBytes(MAIN_KEY_LENGTH);
            var vault = new MainKeyVault(Enumerable.Empty<string>());
            vault.SetPassword(password, mainKey);
            return vault;
        }

        public bool HasPasswordSlot => _slots.Any(IsPasswordSlot);

        /// <summary>
        /// Replaces any password slot with one for <paramref name="password"/> wrapping
        /// <paramref name="mainKey"/>. Other slots are left unchanged, so they keep working
        /// as long as they wrap the same main key.
        /// </summary>
        public void SetPassword(string password, byte[] mainKey)
        {
            if (string.IsNullOrEmpty(password))
                throw new ArgumentException("Password must not be empty.", nameof(password));
            if (mainKey == null || mainKey.Length != MAIN_KEY_LENGTH)
                throw new ArgumentException($"Main key must be {MAIN_KEY_LENGTH} bytes.", nameof(mainKey));

            byte[] salt = EncryptionUtils.GetRandomBytes(PASSWORD_SALT_LENGTH);
            byte[] wrappingKey = EncryptionUtils.DeriveKeyFromPassword(password, salt, PASSWORD_ITERATIONS, MAIN_KEY_LENGTH);
            try
            {
                byte[] wrapped = EncryptionUtils.EncryptAuthenticated(mainKey, wrappingKey);

                string slot = string.Join(FIELD_SEPARATOR.ToString(),
                    PASSWORD_SLOT_TYPE,
                    PBKDF2_SHA256,
                    PASSWORD_ITERATIONS.ToString(CultureInfo.InvariantCulture),
                    Convert.ToBase64String(salt),
                    Convert.ToBase64String(wrapped));

                _slots.RemoveAll(IsPasswordSlot);
                _slots.Insert(0, slot);
            }
            finally
            {
                Array.Clear(wrappingKey, 0, wrappingKey.Length);
            }
        }

        /// <summary>
        /// Tries to recover the main key with a password.
        /// </summary>
        /// <returns>False if the password is wrong or no usable password slot exists</returns>
        public bool TryUnlockWithPassword(string password, out byte[] mainKey)
        {
            mainKey = null;

            if (string.IsNullOrEmpty(password))
                return false;

            foreach (string slot in _slots.Where(IsPasswordSlot))
            {
                if (!TryParsePasswordSlot(slot, out int iterations, out byte[] salt, out byte[] wrapped))
                    continue;

                byte[] wrappingKey = EncryptionUtils.DeriveKeyFromPassword(password, salt, iterations, MAIN_KEY_LENGTH);
                try
                {
                    if (EncryptionUtils.TryDecryptAuthenticated(wrapped, wrappingKey, out byte[] key) &&
                        key.Length == MAIN_KEY_LENGTH)
                    {
                        mainKey = key;
                        return true;
                    }
                }
                finally
                {
                    Array.Clear(wrappingKey, 0, wrappingKey.Length);
                }
            }

            return false;
        }

        private static bool IsPasswordSlot(string slot)
        {
            return slot.StartsWith(PASSWORD_SLOT_TYPE + FIELD_SEPARATOR, StringComparison.Ordinal);
        }

        private static bool TryParsePasswordSlot(string slot, out int iterations, out byte[] salt, out byte[] wrapped)
        {
            iterations = 0;
            salt = null;
            wrapped = null;

            string[] fields = slot.Split(FIELD_SEPARATOR);
            if (fields.Length != 5 || fields[1] != PBKDF2_SHA256)
                return false;

            if (!int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out iterations) ||
                iterations < 1 || iterations > MAX_PASSWORD_ITERATIONS)
                return false;

            try
            {
                salt = Convert.FromBase64String(fields[3]);
                wrapped = Convert.FromBase64String(fields[4]);
            }
            catch (FormatException)
            {
                return false;
            }

            return salt.Length >= PASSWORD_SALT_LENGTH;
        }
    }
}
