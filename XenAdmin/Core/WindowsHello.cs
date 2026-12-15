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
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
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
    /// Each slot has its own Windows Hello key credential, named after this application.
    /// Unlocking asks Windows Hello to sign the slot's random challenge, and the signature is
    /// the slot's secret. This relies on the signature being the same every time, which holds
    /// only for RSA PKCS#1 v1.5 signatures; enrolment verifies the signature it gets against
    /// the credential's public key with that scheme and refuses the credential otherwise.
    /// The secret only exists after the user passes Windows Hello verification, and the
    /// private key never leaves the device's key storage (normally the TPM).
    /// Hello credentials belong to one Windows user on one machine, so a settings folder used
    /// on several machines can hold one Hello slot per machine; only the slots whose
    /// credentials exist here are used or shown as enabled.
    /// </remarks>
    internal static class WindowsHello
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const string SLOT_TYPE = "hello";

        private const string CREDENTIAL_NAME_PREFIX = "XCP-ng Center main key ";

        /// <summary>
        /// Names this application creates. Credential names come from the settings file, which
        /// may have been tampered with, so nothing else is ever opened or deleted.
        /// </summary>
        private static readonly Regex OwnCredentialName = new Regex("^" + Regex.Escape(CREDENTIAL_NAME_PREFIX) + "[0-9A-F]{16}$");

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
        /// The vault's Hello slots whose credentials exist for this user on this machine.
        /// Does not prompt the user.
        /// </summary>
        public static async Task<IList<SecretSlot>> GetLocalSlotsAsync(MainKeyVault vault)
        {
            var local = new List<SecretSlot>();
            if (vault == null)
                return local;

            foreach (SecretSlot slot in vault.GetSecretSlots(SLOT_TYPE))
            {
                string name = CredentialName(slot);
                if (name == null)
                    continue;

                try
                {
                    KeyCredentialRetrievalResult opened = await KeyCredentialManager.OpenAsync(name);
                    if (opened.Status == KeyCredentialStatus.Success)
                        local.Add(slot);
                }
                catch (Exception e)
                {
                    log.Warn($"Could not open Windows Hello credential '{name}'", e);
                }
            }

            return local;
        }

        /// <summary>
        /// Whether Windows Hello is usable now and the vault has a slot for it on this machine.
        /// Does not prompt the user.
        /// </summary>
        public static async Task<bool> CanUnlockAsync(MainKeyVault vault)
        {
            return vault != null && vault.GetSecretSlots(SLOT_TYPE).Count > 0 &&
                   await IsSupportedAsync() && (await GetLocalSlotsAsync(vault)).Count > 0;
        }

        /// <summary>
        /// Creates a Windows Hello credential and adds a slot for it to <paramref name="vault"/>.
        /// Prompts the user.
        /// </summary>
        /// <returns>The new credential's name, or null if the user cancelled</returns>
        /// <exception cref="WindowsHelloException">Windows Hello failed or is unsuitable</exception>
        public static async Task<string> EnrollAsync(MainKeyVault vault, byte[] mainKey)
        {
            string name = CREDENTIAL_NAME_PREFIX + BitConverter.ToString(EncryptionUtils.GetRandomBytes(8)).Replace("-", "");

            KeyCredentialRetrievalResult created = await BringPromptToFront(
                KeyCredentialManager.RequestCreateAsync(name, KeyCredentialCreationOption.FailIfExists).AsTask());

            if (created.Status == KeyCredentialStatus.UserCanceled || created.Status == KeyCredentialStatus.UserPrefersPassword)
                return null;
            if (created.Status != KeyCredentialStatus.Success)
                throw new WindowsHelloException(created.Status);

            bool enrolled = false;
            try
            {
                byte[] challenge = MainKeyVault.NewChallenge();
                byte[] secret = await SignAsync(created.Credential, challenge, CancellationToken.None);
                if (secret == null)
                    return null;

                try
                {
                    if (!IsDeterministicSignature(created.Credential, challenge, secret))
                        throw new WindowsHelloException(UnlockStrings.Get("WINDOWS_HELLO_KEY_TYPE_UNSUPPORTED"));

                    vault.AddSecretSlot(SLOT_TYPE, Encoding.UTF8.GetBytes(name), challenge, secret, mainKey);
                }
                finally
                {
                    Array.Clear(secret, 0, secret.Length);
                }

                enrolled = true;
                return name;
            }
            finally
            {
                if (!enrolled)
                    await DeleteCredentialAsync(name);
            }
        }

        /// <summary>
        /// Recovers the main key through the vault's Windows Hello slot for this machine.
        /// Prompts the user once.
        /// </summary>
        /// <returns>The main key, or null if the user cancelled or <paramref name="cancellationToken"/> was cancelled</returns>
        /// <exception cref="WindowsHelloException">Windows Hello failed or no slot matched</exception>
        public static async Task<byte[]> UnlockAsync(MainKeyVault vault, CancellationToken cancellationToken = default)
        {
            KeyCredentialStatus? lastStatus = null;

            foreach (SecretSlot slot in vault.GetSecretSlots(SLOT_TYPE))
            {
                string name = CredentialName(slot);
                if (name == null)
                    continue;

                KeyCredentialRetrievalResult opened = await KeyCredentialManager.OpenAsync(name);
                if (opened.Status != KeyCredentialStatus.Success)
                {
                    lastStatus = opened.Status;
                    continue;
                }

                // Only the first credential found here is tried, so the user sees one prompt
                byte[] secret = await SignAsync(opened.Credential, slot.Challenge, cancellationToken);
                if (secret == null)
                    return null;

                bool unlocked = vault.TryUnlockWithSecret(slot, secret, out byte[] mainKey);
                Array.Clear(secret, 0, secret.Length);
                if (unlocked)
                    return mainKey;

                throw new WindowsHelloException(UnlockStrings.Get("WINDOWS_HELLO_NO_MATCH"));
            }

            throw new WindowsHelloException(lastStatus ?? KeyCredentialStatus.NotFound);
        }

        /// <summary>
        /// Deletes the Windows Hello credentials of Hello slots in <paramref name="oldSlots"/>,
        /// and the credentials named in <paramref name="createdNames"/>, that are not in
        /// <paramref name="newSlots"/>. Does not prompt the user.
        /// </summary>
        public static async Task DeleteRemovedCredentialsAsync(string[] oldSlots, string[] newSlots, IEnumerable<string> createdNames = null)
        {
            var kept = new HashSet<string>(SlotCredentialNames(MainKeyVault.Deserialize(newSlots)));

            var removed = SlotCredentialNames(MainKeyVault.Deserialize(oldSlots))
                .Concat(createdNames ?? Enumerable.Empty<string>())
                .Where(name => !kept.Contains(name))
                .Distinct()
                .ToList();

            await DeleteCredentialsAsync(removed);
        }

        /// <summary>
        /// Deletes the named Windows Hello credentials, ignoring names this application does
        /// not create. Does not prompt the user.
        /// </summary>
        public static async Task DeleteCredentialsAsync(IEnumerable<string> names)
        {
            foreach (string name in names.Where(n => n != null && OwnCredentialName.IsMatch(n)).ToList())
                await DeleteCredentialAsync(name);
        }

        private static IEnumerable<string> SlotCredentialNames(MainKeyVault vault)
        {
            return vault == null
                ? Enumerable.Empty<string>()
                : vault.GetSecretSlots(SLOT_TYPE).Select(CredentialName).Where(n => n != null);
        }

        /// <returns>The slot's credential name, or null if it is not one this application creates</returns>
        private static string CredentialName(SecretSlot slot)
        {
            string name = Encoding.UTF8.GetString(slot.CredentialId);
            return OwnCredentialName.IsMatch(name) ? name : null;
        }

        private static async Task<byte[]> SignAsync(KeyCredential credential, byte[] challenge, CancellationToken cancellationToken)
        {
            KeyCredentialOperationResult signed;
            try
            {
                signed = await BringPromptToFront(
                    credential.RequestSignAsync(CryptographicBuffer.CreateFromByteArray(challenge)).AsTask(cancellationToken));
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            if (signed.Status == KeyCredentialStatus.UserCanceled || signed.Status == KeyCredentialStatus.UserPrefersPassword)
                return null;
            if (signed.Status != KeyCredentialStatus.Success)
                throw new WindowsHelloException(signed.Status);

            CryptographicBuffer.CopyToByteArray(signed.Result, out byte[] signature);
            return signature;
        }

        /// <summary>
        /// Whether <paramref name="signature"/> is an RSA PKCS#1 v1.5 SHA-256 signature of
        /// <paramref name="data"/> by the credential's key. That scheme has no random input, so
        /// signing the same challenge always gives the same secret; a randomized scheme such
        /// as RSA-PSS, or a non-RSA key, fails this check.
        /// </summary>
        private static bool IsDeterministicSignature(KeyCredential credential, byte[] data, byte[] signature)
        {
            try
            {
                var provider = AsymmetricKeyAlgorithmProvider.OpenAlgorithm(AsymmetricAlgorithmNames.RsaSignPkcs1Sha256);
                CryptographicKey publicKey = provider.ImportPublicKey(
                    credential.RetrievePublicKey(CryptographicPublicKeyBlobType.X509SubjectPublicKeyInfo),
                    CryptographicPublicKeyBlobType.X509SubjectPublicKeyInfo);

                return CryptographicEngine.VerifySignature(publicKey,
                    CryptographicBuffer.CreateFromByteArray(data),
                    CryptographicBuffer.CreateFromByteArray(signature));
            }
            catch (Exception e)
            {
                log.Warn("Could not verify the Windows Hello signature as RSA PKCS#1 v1.5", e);
                return false;
            }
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

        /// <summary>
        /// Brings the Windows Hello prompt that <paramref name="operation"/> opens to the front.
        /// Prompts that were already open, e.g. another application's, are left alone.
        /// </summary>
        private static async Task<T> BringPromptToFront<T>(Task<T> operation)
        {
            var existingPrompts = FindPromptWindows();
            AllowSetForegroundWindow(ASFW_ANY);

            DateTime deadline = DateTime.UtcNow.AddSeconds(10);

            while (!operation.IsCompleted && DateTime.UtcNow < deadline)
            {
                IntPtr prompt = FindPromptWindows().FirstOrDefault(w => !existingPrompts.Contains(w));
                if (prompt != IntPtr.Zero)
                {
                    SetForegroundWindow(prompt);
                    break;
                }

                await Task.WhenAny(operation, Task.Delay(100));
            }

            return await operation;
        }

        private static HashSet<IntPtr> FindPromptWindows()
        {
            var windows = new HashSet<IntPtr>();
            IntPtr window = IntPtr.Zero;
            while ((window = FindWindowEx(IntPtr.Zero, window, PROMPT_WINDOW_CLASS, null)) != IntPtr.Zero)
            {
                if (!windows.Add(window))
                    break;
            }

            return windows;
        }

        private const int ASFW_ANY = -1;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);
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
