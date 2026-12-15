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
    /// A secret slot, for an authenticator that returns the same secret for the same
    /// challenge (a Windows Hello signature, a FIDO2 hmac-secret output), is:
    /// <c>&lt;type&gt;$hkdf-sha256$&lt;credential id&gt;$&lt;challenge&gt;$&lt;wrapped main key&gt;</c>
    /// where the wrapping key is HKDF-SHA256 of the secret, salted with the challenge.
    /// Binary fields are Base64. Slots of a type or KDF this build does not recognise are
    /// skipped when unlocking and kept unchanged when serializing, so a newer release's
    /// slots survive being opened by this one.
    /// This class has no UI or platform dependencies; obtaining a secret from an
    /// authenticator is up to the caller.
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
        /// make unlocking hang. Leaves room to raise <see cref="PASSWORD_ITERATIONS"/>.
        /// </summary>
        private const int MAX_PASSWORD_ITERATIONS = 2000000;

        /// <summary>
        /// Credential IDs are at most 1023 bytes in WebAuthn; a longer or empty one can only
        /// come from a damaged or tampered settings file.
        /// </summary>
        private const int MAX_CREDENTIAL_ID_LENGTH = 1023;

        private const int PASSWORD_SALT_LENGTH = 16;
        private const string PASSWORD_SLOT_TYPE = "password";
        private const string PBKDF2_SHA256 = "pbkdf2-sha256";
        private const string HKDF_SHA256 = "hkdf-sha256";
        private const int CHALLENGE_LENGTH = 32;
        private const int MIN_SECRET_LENGTH = 32;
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
        /// The number of slots other than the password slot, including ones this build cannot read.
        /// </summary>
        public int SecretSlotCount => _slots.Count(s => !IsPasswordSlot(s));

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
        /// <remarks>
        /// <see cref="SetPassword"/> keeps a single password slot, so only the first readable
        /// one is tried: each attempt costs a full key derivation, and a tampered settings file
        /// with many password slots must not be able to stall unlocking.
        /// </remarks>
        /// <returns>False if the password is wrong or no usable password slot exists</returns>
        public bool TryUnlockWithPassword(string password, out byte[] mainKey)
        {
            mainKey = null;

            if (string.IsNullOrEmpty(password))
                return false;

            int iterations = 0;
            byte[] salt = null, wrapped = null;
            if (!_slots.Where(IsPasswordSlot).Any(s => TryParsePasswordSlot(s, out iterations, out salt, out wrapped)))
                return false;

            byte[] wrappingKey = EncryptionUtils.DeriveKeyFromPassword(password, salt, iterations, MAIN_KEY_LENGTH);
            try
            {
                if (EncryptionUtils.TryDecryptAuthenticated(wrapped, wrappingKey, out byte[] key))
                {
                    if (key.Length == MAIN_KEY_LENGTH)
                    {
                        mainKey = key;
                        return true;
                    }

                    Array.Clear(key, 0, key.Length);
                }

                return false;
            }
            finally
            {
                Array.Clear(wrappingKey, 0, wrappingKey.Length);
            }
        }

        /// <summary>
        /// A random challenge for a new secret slot, to pass to the authenticator.
        /// </summary>
        public static byte[] NewChallenge()
        {
            return EncryptionUtils.GetRandomBytes(CHALLENGE_LENGTH);
        }

        /// <summary>
        /// The secret slots of the given type that this build can read.
        /// </summary>
        public IList<SecretSlot> GetSecretSlots(string type)
        {
            CheckSecretSlotType(type);
            var result = new List<SecretSlot>();

            foreach (string slot in _slots.Where(s => s.StartsWith(type + FIELD_SEPARATOR, StringComparison.Ordinal)))
            {
                string[] fields = slot.Split(FIELD_SEPARATOR);
                if (fields.Length != 5 || fields[1] != HKDF_SHA256)
                    continue;

                try
                {
                    var parsed = new SecretSlot(type,
                        Convert.FromBase64String(fields[2]),
                        Convert.FromBase64String(fields[3]),
                        Convert.FromBase64String(fields[4]));

                    if (parsed.Challenge.Length >= CHALLENGE_LENGTH &&
                        parsed.CredentialId.Length > 0 && parsed.CredentialId.Length <= MAX_CREDENTIAL_ID_LENGTH)
                        result.Add(parsed);
                }
                catch (FormatException)
                {
                }
            }

            return result;
        }

        /// <summary>
        /// Adds a slot wrapping <paramref name="mainKey"/> with a key derived from
        /// <paramref name="secret"/>, the authenticator's response to <paramref name="challenge"/>.
        /// </summary>
        /// <param name="type">The slot type, e.g. "hello"; lowercase letters and digits</param>
        /// <param name="credentialId">Identifies the authenticator's credential, opaque to the vault</param>
        public void AddSecretSlot(string type, byte[] credentialId, byte[] challenge, byte[] secret, byte[] mainKey)
        {
            CheckSecretSlotType(type);
            if (credentialId == null || credentialId.Length == 0 || credentialId.Length > MAX_CREDENTIAL_ID_LENGTH)
                throw new ArgumentException($"Credential ID must be 1 to {MAX_CREDENTIAL_ID_LENGTH} bytes.", nameof(credentialId));
            if (challenge == null || challenge.Length < CHALLENGE_LENGTH)
                throw new ArgumentException($"Challenge must be at least {CHALLENGE_LENGTH} bytes.", nameof(challenge));
            if (secret == null || secret.Length < MIN_SECRET_LENGTH)
                throw new ArgumentException($"Secret must be at least {MIN_SECRET_LENGTH} bytes.", nameof(secret));
            if (mainKey == null || mainKey.Length != MAIN_KEY_LENGTH)
                throw new ArgumentException($"Main key must be {MAIN_KEY_LENGTH} bytes.", nameof(mainKey));

            byte[] wrappingKey = DeriveSecretWrappingKey(type, challenge, secret);
            try
            {
                byte[] wrapped = EncryptionUtils.EncryptAuthenticated(mainKey, wrappingKey);

                _slots.Add(string.Join(FIELD_SEPARATOR.ToString(),
                    type,
                    HKDF_SHA256,
                    Convert.ToBase64String(credentialId),
                    Convert.ToBase64String(challenge),
                    Convert.ToBase64String(wrapped)));
            }
            finally
            {
                Array.Clear(wrappingKey, 0, wrappingKey.Length);
            }
        }

        /// <summary>
        /// Tries to recover the main key from a secret slot with the authenticator's response
        /// to the slot's challenge.
        /// </summary>
        /// <returns>False if the secret does not unlock the slot</returns>
        public bool TryUnlockWithSecret(SecretSlot slot, byte[] secret, out byte[] mainKey)
        {
            mainKey = null;

            if (slot == null || secret == null || secret.Length < MIN_SECRET_LENGTH)
                return false;

            byte[] wrappingKey = DeriveSecretWrappingKey(slot.Type, slot.Challenge, secret);
            try
            {
                if (EncryptionUtils.TryDecryptAuthenticated(slot.WrappedKey, wrappingKey, out byte[] key) &&
                    key.Length == MAIN_KEY_LENGTH)
                {
                    mainKey = key;
                    return true;
                }

                return false;
            }
            finally
            {
                Array.Clear(wrappingKey, 0, wrappingKey.Length);
            }
        }

        /// <summary>
        /// Removes every slot of the given secret slot type, including ones this build cannot read.
        /// </summary>
        public void RemoveSecretSlots(string type)
        {
            CheckSecretSlotType(type);
            _slots.RemoveAll(s => s.StartsWith(type + FIELD_SEPARATOR, StringComparison.Ordinal));
        }

        /// <summary>
        /// Removes the readable secret slots of the given type for one credential.
        /// </summary>
        public void RemoveSecretSlot(string type, byte[] credentialId)
        {
            CheckSecretSlotType(type);
            if (credentialId == null)
                throw new ArgumentNullException(nameof(credentialId));

            string prefix = string.Join(FIELD_SEPARATOR.ToString(), type, HKDF_SHA256, Convert.ToBase64String(credentialId)) + FIELD_SEPARATOR;
            _slots.RemoveAll(s => s.StartsWith(prefix, StringComparison.Ordinal));
        }

        private static byte[] DeriveSecretWrappingKey(string type, byte[] challenge, byte[] secret)
        {
            byte[] info = System.Text.Encoding.ASCII.GetBytes("xcp-ng-center/main-key-slot/" + type);
            return EncryptionUtils.HkdfSha256(secret, challenge, info, MAIN_KEY_LENGTH);
        }

        private static void CheckSecretSlotType(string type)
        {
            if (string.IsNullOrEmpty(type) || type == PASSWORD_SLOT_TYPE ||
                !type.All(c => c >= 'a' && c <= 'z' || c >= '0' && c <= '9'))
                throw new ArgumentException("Secret slot type must be lowercase letters and digits, and not \"password\".", nameof(type));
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

    /// <summary>
    /// A readable secret slot: what the caller needs to ask its authenticator for the secret.
    /// </summary>
    public sealed class SecretSlot
    {
        internal SecretSlot(string type, byte[] credentialId, byte[] challenge, byte[] wrappedKey)
        {
            Type = type;
            CredentialId = credentialId;
            Challenge = challenge;
            WrappedKey = wrappedKey;
        }

        public string Type { get; }
        public byte[] CredentialId { get; }
        public byte[] Challenge { get; }
        internal byte[] WrappedKey { get; }
    }
}
