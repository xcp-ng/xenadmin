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
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Windows.Security.Credentials;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using XenCenterLib;

namespace XenAdmin.Core
{
    /// <summary>
    /// Unlocks the <see cref="MainKeyVault"/> with Windows Hello.
    /// </summary>
    /// <remarks>
    /// Each slot has its own Windows Hello key credential. Unlocking asks Windows Hello to
    /// sign the slot's random challenge, and the signature is the slot's secret. This
    /// relies on the signature being the same every time, which holds for the RSA PKCS#1
    /// v1.5 keys Windows Hello creates; enrolment refuses any other key type.
    /// The secret only exists after the user passes Windows Hello verification, and the
    /// private key never leaves the device's key storage (normally the TPM).
    /// </remarks>
    internal static class WindowsHello
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const string SLOT_TYPE = "hello";

        private const string CREDENTIAL_NAME_PREFIX = "XCP-ng Center main key ";

        /// <summary>
        /// DER encoding of the rsaEncryption OID (1.2.840.113549.1.1.1) as it appears in a
        /// SubjectPublicKeyInfo.
        /// </summary>
        private static readonly byte[] RsaEncryptionOid = { 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x01 };

        /// <summary>
        /// Window class of the Windows Hello prompt. The prompt is shown by a separate process
        /// and often opens behind a desktop app's window, so it is brought to the front.
        /// </summary>
        private const string PROMPT_WINDOW_CLASS = "Credential Dialog Xaml Host";

        public static async Task<bool> IsSupportedAsync()
        {
            try
            {
                return await KeyCredentialManager.IsSupportedAsync();
            }
            catch (Exception e)
            {
                log.Warn("Could not determine whether Windows Hello is supported", e);
                return false;
            }
        }

        /// <summary>
        /// Creates a Windows Hello credential and adds a slot for it to <paramref name="vault"/>.
        /// Prompts the user.
        /// </summary>
        /// <returns>False if the user cancelled</returns>
        /// <exception cref="WindowsHelloException">Windows Hello failed or is unsuitable</exception>
        public static async Task<bool> EnrollAsync(MainKeyVault vault, byte[] mainKey)
        {
            string name = CREDENTIAL_NAME_PREFIX + BitConverter.ToString(EncryptionUtils.GetRandomBytes(8)).Replace("-", "");

            KeyCredentialRetrievalResult created = await BringPromptToFront(
                KeyCredentialManager.RequestCreateAsync(name, KeyCredentialCreationOption.FailIfExists).AsTask());

            if (created.Status == KeyCredentialStatus.UserCanceled || created.Status == KeyCredentialStatus.UserPrefersPassword)
                return false;
            if (created.Status != KeyCredentialStatus.Success)
                throw new WindowsHelloException(created.Status);

            bool enrolled = false;
            try
            {
                if (!IsRsaKey(created.Credential))
                    throw new WindowsHelloException(UnlockStrings.Get("WINDOWS_HELLO_KEY_TYPE_UNSUPPORTED"));

                byte[] challenge = MainKeyVault.NewChallenge();
                byte[] secret = await SignAsync(created.Credential, challenge);
                if (secret == null)
                    return false;

                vault.AddSecretSlot(SLOT_TYPE, Encoding.UTF8.GetBytes(name), challenge, secret, mainKey);
                Array.Clear(secret, 0, secret.Length);
                enrolled = true;
                return true;
            }
            finally
            {
                if (!enrolled)
                    await DeleteCredentialAsync(name);
            }
        }

        /// <summary>
        /// Recovers the main key through the vault's Windows Hello slots. Prompts the user.
        /// </summary>
        /// <returns>The main key, or null if the user cancelled</returns>
        /// <exception cref="WindowsHelloException">Windows Hello failed or no slot matched</exception>
        public static async Task<byte[]> UnlockAsync(MainKeyVault vault)
        {
            WindowsHelloException lastError = null;

            foreach (SecretSlot slot in vault.GetSecretSlots(SLOT_TYPE))
            {
                string name = Encoding.UTF8.GetString(slot.CredentialId);

                KeyCredentialRetrievalResult opened = await KeyCredentialManager.OpenAsync(name);
                if (opened.Status != KeyCredentialStatus.Success)
                {
                    lastError = new WindowsHelloException(opened.Status);
                    continue;
                }

                byte[] secret = await SignAsync(opened.Credential, slot.Challenge);
                if (secret == null)
                    return null;

                bool unlocked = vault.TryUnlockWithSecret(slot, secret, out byte[] mainKey);
                Array.Clear(secret, 0, secret.Length);
                if (unlocked)
                    return mainKey;

                lastError = new WindowsHelloException(UnlockStrings.Get("WINDOWS_HELLO_NO_MATCH"));
            }

            throw lastError ?? new WindowsHelloException(KeyCredentialStatus.NotFound);
        }

        /// <summary>
        /// Deletes the Windows Hello credentials of any Hello slots in <paramref name="oldSlots"/>
        /// that are not in <paramref name="newSlots"/>. Does not prompt the user.
        /// </summary>
        public static async Task DeleteRemovedCredentialsAsync(string[] oldSlots, string[] newSlots)
        {
            var oldVault = MainKeyVault.Deserialize(oldSlots);
            if (oldVault == null)
                return;

            var kept = MainKeyVault.Deserialize(newSlots)?.GetSecretSlots(SLOT_TYPE)
                           .Select(s => Encoding.UTF8.GetString(s.CredentialId)).ToList()
                       ?? new System.Collections.Generic.List<string>();

            foreach (var slot in oldVault.GetSecretSlots(SLOT_TYPE))
            {
                string name = Encoding.UTF8.GetString(slot.CredentialId);
                if (!kept.Contains(name))
                    await DeleteCredentialAsync(name);
            }
        }

        private static async Task<byte[]> SignAsync(KeyCredential credential, byte[] challenge)
        {
            KeyCredentialOperationResult signed = await BringPromptToFront(
                credential.RequestSignAsync(CryptographicBuffer.CreateFromByteArray(challenge)).AsTask());

            if (signed.Status == KeyCredentialStatus.UserCanceled || signed.Status == KeyCredentialStatus.UserPrefersPassword)
                return null;
            if (signed.Status != KeyCredentialStatus.Success)
                throw new WindowsHelloException(signed.Status);

            CryptographicBuffer.CopyToByteArray(signed.Result, out byte[] signature);
            return signature;
        }

        private static bool IsRsaKey(KeyCredential credential)
        {
            CryptographicBuffer.CopyToByteArray(
                credential.RetrievePublicKey(CryptographicPublicKeyBlobType.X509SubjectPublicKeyInfo),
                out byte[] spki);

            for (int i = 0; i + RsaEncryptionOid.Length <= spki.Length; i++)
            {
                if (spki.Skip(i).Take(RsaEncryptionOid.Length).SequenceEqual(RsaEncryptionOid))
                    return true;
            }

            return false;
        }

        private static async Task DeleteCredentialAsync(string name)
        {
            try
            {
                await KeyCredentialManager.DeleteAsync(name);
            }
            catch (Exception e)
            {
                log.Warn($"Could not delete Windows Hello credential '{name}'", e);
            }
        }

        private static async Task<T> BringPromptToFront<T>(Task<T> operation)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);

            while (!operation.IsCompleted && DateTime.UtcNow < deadline)
            {
                IntPtr prompt = FindWindow(PROMPT_WINDOW_CLASS, null);
                if (prompt != IntPtr.Zero)
                {
                    SetForegroundWindow(prompt);
                    break;
                }

                await Task.WhenAny(operation, Task.Delay(100));
            }

            return await operation;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
    }

    internal class WindowsHelloException : Exception
    {
        public WindowsHelloException(string message)
            : base(message)
        {
        }

        public WindowsHelloException(KeyCredentialStatus status)
            : base(MessageFor(status))
        {
            Status = status;
        }

        public KeyCredentialStatus? Status { get; }

        private static string MessageFor(KeyCredentialStatus status)
        {
            switch (status)
            {
                case KeyCredentialStatus.NotFound:
                    return UnlockStrings.Get("WINDOWS_HELLO_KEY_NOT_FOUND");
                case KeyCredentialStatus.SecurityDeviceLocked:
                    return UnlockStrings.Get("WINDOWS_HELLO_DEVICE_LOCKED");
                default:
                    return string.Format(UnlockStrings.Get("WINDOWS_HELLO_ERROR_STATUS"), status);
            }
        }
    }

    /// <summary>
    /// Strings for the main key unlock UI. They are in Messages.resx but read by name, as
    /// Messages.Designer.cs has no typed properties for them.
    /// </summary>
    internal static class UnlockStrings
    {
        public static string Get(string name)
        {
            return Messages.ResourceManager.GetString(name, Messages.Culture) ?? name;
        }
    }
}
