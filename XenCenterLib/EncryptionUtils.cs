/* Copyright (c) Cloud Software Group, Inc. 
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
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace XenCenterLib
{
    public static class EncryptionUtils
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        private const int SALT_LENGTH = 16;

        /// <summary>
        /// Marks strings produced by <see cref="EncryptStringAuthenticated"/>. Base64 never
        /// contains '$', so the prefix cannot collide with the "cipher,salt" strings written
        /// by <see cref="Protect"/> or by older releases.
        /// </summary>
        private const string AUTHENTICATED_PREFIX = "2$";
        private const int AES_BLOCK_LENGTH = 16;
        private const int HMAC_TAG_LENGTH = 32;
        public const int AUTHENTICATED_KEY_LENGTH = 32;
        private const int MIN_PBKDF2_SALT_LENGTH = 8;
        private static readonly byte[] EncryptionSubkeyLabel = Encoding.ASCII.GetBytes("xcp-ng-center/aes-256-cbc");
        private static readonly byte[] MacSubkeyLabel = Encoding.ASCII.GetBytes("xcp-ng-center/hmac-sha256");

        public enum HashMethod
        {
            Md5,
            Sha256
        }

        private static string StringOf(this HashMethod method)
        {
            switch (method)
            {
                case HashMethod.Md5:
                    return "MD5";
                case HashMethod.Sha256:
                    return "SHA256";
                default:
                    throw new ArgumentOutOfRangeException(nameof(method), method, null);
            }
        }

        /// <summary>
        /// Returns a secure hash of the given input string.
        /// </summary>
        /// <param name="input">The string to hash</param>
        /// <param name="method">The hash algorithm implementation to use.</param>
        /// <returns>The secure hash</returns>
        public static byte[] ComputeHash(string input, HashMethod method = HashMethod.Sha256)
        {
            if (input == null)
                return null;

            UnicodeEncoding ue = new UnicodeEncoding();
            byte[] bytes = ue.GetBytes(input);

            using (var hasher = HashAlgorithm.Create(method.StringOf()))
                return hasher?.ComputeHash(bytes);
        }

        public static string Protect(string data)
        {
            return ProtectForScope(data, DataProtectionScope.CurrentUser);
        }

        public static string Unprotect(string protectedString)
        {
            return UnprotectForScope(protectedString, DataProtectionScope.CurrentUser);
        }

        public static string ProtectForLocalMachine(string data)
        {
            return ProtectForScope(data, DataProtectionScope.LocalMachine);
        }

        public static string UnprotectForLocalMachine(string protectedString)
        {
            return UnprotectForScope(protectedString, DataProtectionScope.LocalMachine);
        }

        private static string ProtectForScope(string data, DataProtectionScope scope)
        {
            byte[] saltBytes = GetSalt();
            byte[] dataBytes = Encoding.Unicode.GetBytes(data);
            byte[] protectedBytes = ProtectedData.Protect(dataBytes, saltBytes, scope);
            return $"{Convert.ToBase64String(protectedBytes)},{Convert.ToBase64String(saltBytes)}";
        }

        private static string UnprotectForScope(string protectedString, DataProtectionScope scope)
        {
            var parts = protectedString.Split(new[] {','}, 2);
            byte[] saltBytes = parts.Length == 2
                ? Convert.FromBase64String(parts[1])
                : new UnicodeEncoding().GetBytes("XenRocks"); //backwards compatibility
            byte[] protectedBytes = Convert.FromBase64String(parts[0]);
            byte[] dataBytes = ProtectedData.Unprotect(protectedBytes, saltBytes, scope);
            return Encoding.Unicode.GetString(dataBytes);
        }

        /// <summary>
        /// Decrypts a string in the legacy password format: AES-CBC keyed with an unsalted
        /// SHA256 (or, for the oldest data, MD5) hash of the password, with no integrity check.
        /// Only used to read and migrate data written by older releases; new data is written
        /// with <see cref="EncryptStringAuthenticated"/>.
        /// </summary>
        /// <param name="cipherText64">The "cipher,iv" Base64 string to decrypt</param>
        /// <param name="key">The password the data was encrypted with</param>
        /// <returns>The decrypted text.</returns>
        public static string DecryptString(string cipherText64, string key)
        {
            var parts = cipherText64.Split(new[] {','}, 2);
            byte[] saltBytes = parts.Length == 2
                ? Convert.FromBase64String(parts[1])
                : new UnicodeEncoding().GetBytes("XenRocks"); //backwards compatibility
            byte[] cipherBytes = Convert.FromBase64String(parts[0]);

            try
            {
                using (var alg = new AesManaged
                       {
                           IV = saltBytes,
                           Key = ComputeHash(key),
                           Padding = PaddingMode.PKCS7,//default value
                           Mode = CipherMode.CBC//default value
                       })
                    return DecryptString(cipherBytes, alg);
            }
            catch (Exception e)
            {
                log.Warn("Failed to decrypt. Trying legacy mode.", e);

                using (var alg = Rijndael.Create())
                {
                    alg.IV = saltBytes;
                    alg.Key = ComputeHash(key, HashMethod.Md5);
                    return DecryptString(cipherBytes, alg); //backwards compatibility
                }
            }
        }

        private static string DecryptString(byte[] cipherBytes, SymmetricAlgorithm alg)
        {
            using (var ms = new MemoryStream())
            {
                using (var cs = new CryptoStream(ms, alg.CreateDecryptor(), CryptoStreamMode.Write))
                {
                    cs.Write(cipherBytes, 0, cipherBytes.Length);
                    cs.FlushFinalBlock(); //important for getting the padding right
                    return Encoding.Unicode.GetString(ms.ToArray());
                }
            }
        }

        private static byte[] GetSalt()
        {
            return GetRandomBytes(SALT_LENGTH);
        }

        public static byte[] GetRandomBytes(int length)
        {
            using (var rng = RandomNumberGenerator.Create())
            {
                var bytes = new byte[length];
                rng.GetBytes(bytes);
                return bytes;
            }
        }

        /// <summary>
        /// Derives a key from a password with PBKDF2-HMAC-SHA256. The password is
        /// NFC-normalized and UTF-8 encoded first, so the same password typed with
        /// different Unicode compositions derives the same key.
        /// </summary>
        public static byte[] DeriveKeyFromPassword(string password, byte[] salt, int iterations, int length)
        {
            if (password == null)
                throw new ArgumentNullException(nameof(password));
            if (salt == null || salt.Length < MIN_PBKDF2_SALT_LENGTH)
                throw new ArgumentException($"Salt must be at least {MIN_PBKDF2_SALT_LENGTH} bytes.", nameof(salt));
            if (iterations < 1)
                throw new ArgumentOutOfRangeException(nameof(iterations));

            byte[] passwordBytes = Encoding.UTF8.GetBytes(NormalizePassword(password));
            try
            {
                using (var kdf = new Rfc2898DeriveBytes(passwordBytes, salt, iterations, HashAlgorithmName.SHA256))
                    return kdf.GetBytes(length);
            }
            finally
            {
                Array.Clear(passwordBytes, 0, passwordBytes.Length);
            }
        }

        /// <summary>
        /// NFC form of the password. A string that cannot be normalized (e.g. one containing an
        /// unpaired surrogate) is used as it is: that outcome is the same every time for the same
        /// string, so the derived key is still stable.
        /// </summary>
        private static string NormalizePassword(string password)
        {
            try
            {
                return password.Normalize(NormalizationForm.FormC);
            }
            catch (ArgumentException)
            {
                return password;
            }
        }

        /// <summary>
        /// HKDF-SHA256 (RFC 5869): derives <paramref name="length"/> bytes of key material from
        /// a secret that is high-entropy but not necessarily uniform, such as a signature.
        /// </summary>
        public static byte[] HkdfSha256(byte[] inputKeyMaterial, byte[] salt, byte[] info, int length)
        {
            if (inputKeyMaterial == null)
                throw new ArgumentNullException(nameof(inputKeyMaterial));
            if (length < 1 || length > 255 * HMAC_TAG_LENGTH)
                throw new ArgumentOutOfRangeException(nameof(length));

            byte[] prk;
            using (var extract = new HMACSHA256(salt != null && salt.Length > 0 ? salt : new byte[HMAC_TAG_LENGTH]))
                prk = extract.ComputeHash(inputKeyMaterial);

            try
            {
                info = info ?? new byte[0];
                var okm = new byte[length];
                var previous = new byte[0];

                using (var expand = new HMACSHA256(prk))
                {
                    for (int offset = 0, counter = 1; offset < length; counter++)
                    {
                        var block = new byte[previous.Length + info.Length + 1];
                        Buffer.BlockCopy(previous, 0, block, 0, previous.Length);
                        Buffer.BlockCopy(info, 0, block, previous.Length, info.Length);
                        block[block.Length - 1] = (byte)counter;

                        previous = expand.ComputeHash(block);
                        int count = Math.Min(previous.Length, length - offset);
                        Buffer.BlockCopy(previous, 0, okm, offset, count);
                        offset += count;
                    }
                }

                return okm;
            }
            finally
            {
                Array.Clear(prk, 0, prk.Length);
            }
        }

        /// <summary>
        /// Encrypts with AES-256-CBC and authenticates with HMAC-SHA256 (encrypt-then-MAC).
        /// Separate encryption and MAC subkeys are derived from <paramref name="key"/>.
        /// </summary>
        /// <param name="plaintext">The data to encrypt</param>
        /// <param name="key">A 32-byte key</param>
        /// <returns>IV || ciphertext || tag</returns>
        public static byte[] EncryptAuthenticated(byte[] plaintext, byte[] key)
        {
            if (plaintext == null)
                throw new ArgumentNullException(nameof(plaintext));
            CheckAuthenticatedKey(key);

            DeriveSubkeys(key, out byte[] encKey, out byte[] macKey);
            try
            {
                byte[] iv = GetRandomBytes(AES_BLOCK_LENGTH);
                byte[] cipher;

                using (var aes = new AesCryptoServiceProvider { Key = encKey, IV = iv, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
                using (var encryptor = aes.CreateEncryptor())
                    cipher = encryptor.TransformFinalBlock(plaintext, 0, plaintext.Length);

                var result = new byte[iv.Length + cipher.Length + HMAC_TAG_LENGTH];
                Buffer.BlockCopy(iv, 0, result, 0, iv.Length);
                Buffer.BlockCopy(cipher, 0, result, iv.Length, cipher.Length);

                using (var hmac = new HMACSHA256(macKey))
                {
                    byte[] tag = hmac.ComputeHash(result, 0, iv.Length + cipher.Length);
                    Buffer.BlockCopy(tag, 0, result, iv.Length + cipher.Length, HMAC_TAG_LENGTH);
                }

                return result;
            }
            finally
            {
                Array.Clear(encKey, 0, encKey.Length);
                Array.Clear(macKey, 0, macKey.Length);
            }
        }

        /// <summary>
        /// Verifies and decrypts data produced by <see cref="EncryptAuthenticated"/>.
        /// Returns false if the data is malformed, was tampered with, or the key is wrong.
        /// </summary>
        public static bool TryDecryptAuthenticated(byte[] data, byte[] key, out byte[] plaintext)
        {
            plaintext = null;

            if (data == null || key == null || key.Length != AUTHENTICATED_KEY_LENGTH)
                return false;

            int cipherLength = data.Length - AES_BLOCK_LENGTH - HMAC_TAG_LENGTH;
            if (cipherLength < AES_BLOCK_LENGTH || cipherLength % AES_BLOCK_LENGTH != 0)
                return false;

            DeriveSubkeys(key, out byte[] encKey, out byte[] macKey);
            try
            {
                int signedLength = AES_BLOCK_LENGTH + cipherLength;

                byte[] expectedTag;
                using (var hmac = new HMACSHA256(macKey))
                    expectedTag = hmac.ComputeHash(data, 0, signedLength);

                if (!FixedTimeEquals(expectedTag, data, signedLength))
                    return false;

                var iv = new byte[AES_BLOCK_LENGTH];
                Buffer.BlockCopy(data, 0, iv, 0, AES_BLOCK_LENGTH);

                using (var aes = new AesCryptoServiceProvider { Key = encKey, IV = iv, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
                using (var decryptor = aes.CreateDecryptor())
                    plaintext = decryptor.TransformFinalBlock(data, AES_BLOCK_LENGTH, cipherLength);

                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
            finally
            {
                Array.Clear(encKey, 0, encKey.Length);
                Array.Clear(macKey, 0, macKey.Length);
            }
        }

        public static bool IsAuthenticatedString(string data)
        {
            return data != null && data.StartsWith(AUTHENTICATED_PREFIX, StringComparison.Ordinal);
        }

        /// <summary>
        /// Encrypts a string with <see cref="EncryptAuthenticated"/>.
        /// </summary>
        /// <returns>"2$" followed by the Base64 encoded IV, ciphertext and tag</returns>
        public static string EncryptStringAuthenticated(string clearString, byte[] key)
        {
            if (clearString == null)
                throw new ArgumentNullException(nameof(clearString));

            byte[] data = EncryptAuthenticated(Encoding.UTF8.GetBytes(clearString), key);
            return AUTHENTICATED_PREFIX + Convert.ToBase64String(data);
        }

        /// <summary>
        /// Decrypts a string produced by <see cref="EncryptStringAuthenticated"/>.
        /// </summary>
        /// <exception cref="CryptographicException">The data was tampered with or the key is wrong.</exception>
        /// <exception cref="FormatException">The string is not in the authenticated format.</exception>
        public static string DecryptStringAuthenticated(string cipherString, byte[] key)
        {
            if (!IsAuthenticatedString(cipherString))
                throw new FormatException("The string is not in the authenticated encryption format.");

            byte[] data = Convert.FromBase64String(cipherString.Substring(AUTHENTICATED_PREFIX.Length));

            if (!TryDecryptAuthenticated(data, key, out byte[] plaintext))
                throw new CryptographicException("Authentication of the encrypted data failed.");

            return Encoding.UTF8.GetString(plaintext);
        }

        private static void CheckAuthenticatedKey(byte[] key)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (key.Length != AUTHENTICATED_KEY_LENGTH)
                throw new ArgumentException($"Key must be {AUTHENTICATED_KEY_LENGTH} bytes.", nameof(key));
        }

        private static void DeriveSubkeys(byte[] key, out byte[] encKey, out byte[] macKey)
        {
            using (var hmac = new HMACSHA256(key))
            {
                encKey = hmac.ComputeHash(EncryptionSubkeyLabel);
                macKey = hmac.ComputeHash(MacSubkeyLabel);
            }
        }

        /// <summary>
        /// Compares <paramref name="expected"/> with the bytes of <paramref name="data"/> starting
        /// at <paramref name="offset"/>, taking the same time wherever the first difference is.
        /// </summary>
        private static bool FixedTimeEquals(byte[] expected, byte[] data, int offset)
        {
            int diff = 0;
            for (int i = 0; i < expected.Length; i++)
                diff |= expected[i] ^ data[offset + i];
            return diff == 0;
        }
    }
}
