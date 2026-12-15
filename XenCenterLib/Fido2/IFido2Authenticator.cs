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
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace XenCenterLib.Fido2
{
    /// <summary>
    /// Talks to FIDO2 security keys for <see cref="Fido2Unlock"/>. One implementation per
    /// platform; see <see cref="Fido2Authenticators.ForCurrentPlatform"/>.
    /// </summary>
    /// <remarks>
    /// Every operation requires user verification (the key's PIN) as well as user presence.
    /// The hmac-secret output differs with and without user verification, so it must be the
    /// same for enrolment and unlock: implementations check the user-verified flag in the
    /// authenticator data and throw <see cref="Fido2Error.NoUserVerification"/> without it.
    /// Only roaming security keys are accepted, not phones or platform authenticators.
    /// Calls block until the user finishes or cancels; call them off the UI thread.
    /// </remarks>
    public interface IFido2Authenticator
    {
        /// <summary>
        /// Whether security keys can be used on this system right now.
        /// </summary>
        bool IsAvailable { get; }

        /// <summary>
        /// Creates a non-resident ES256 credential with the hmac-secret extension enabled
        /// and credProtect requiring user verification.
        /// </summary>
        /// <param name="excludeCredentialIds">Credentials already enrolled; a key holding one
        /// of them is refused with <see cref="Fido2Error.AlreadyEnrolled"/></param>
        /// <param name="ownerWindow">Window handle to parent any platform UI to, or IntPtr.Zero</param>
        /// <param name="cancellationToken">Closes the platform UI and returns null</param>
        /// <returns>The credential ID, or null if the user cancelled</returns>
        /// <exception cref="Fido2Exception"/>
        byte[] MakeCredential(string rpId, byte[] userId, string userName, IList<byte[]> excludeCredentialIds,
            IntPtr ownerWindow, CancellationToken cancellationToken);

        /// <summary>
        /// Gets an assertion from whichever of <paramref name="credentialIds"/> the user's key
        /// holds, evaluating the WebAuthn PRF extension with <paramref name="prfInput"/>.
        /// </summary>
        /// <param name="prfInput">The PRF input; the hmac-secret salt is
        /// <see cref="Fido2Prf.ToHmacSecretSalt"/> of it</param>
        /// <param name="cancellationToken">Closes the platform UI and returns null</param>
        /// <returns>The credential used and the 32-byte PRF output, or null if the user cancelled</returns>
        /// <exception cref="Fido2Exception"/>
        Fido2PrfResult GetPrfOutput(string rpId, IList<byte[]> credentialIds, byte[] prfInput,
            IntPtr ownerWindow, CancellationToken cancellationToken);
    }

    public sealed class Fido2PrfResult
    {
        public Fido2PrfResult(byte[] credentialId, byte[] output)
        {
            CredentialId = credentialId;
            Output = output;
        }

        public byte[] CredentialId { get; }
        public byte[] Output { get; }
    }

    public enum Fido2Error
    {
        /// <summary>Security keys cannot be used on this system.</summary>
        NotSupported,
        /// <summary>The key does not support the hmac-secret extension.</summary>
        NoHmacSecret,
        /// <summary>The key answered, but its output opens no slot in the vault.</summary>
        NoMatchingSlot,
        /// <summary>The key did not verify the user (PIN), so its output cannot be used.</summary>
        NoUserVerification,
        /// <summary>The key already holds a credential enrolled in the vault.</summary>
        AlreadyEnrolled,
        /// <summary>The authenticator is a phone or built into the computer, not a security key.</summary>
        NotSecurityKey,
        /// <summary>The user did not respond before the platform's timeout.</summary>
        TimedOut,
        /// <summary>The platform or key reported an error; see the message.</summary>
        Failed
    }

    public class Fido2Exception : Exception
    {
        public Fido2Exception(Fido2Error error, string message = null)
            : base(message ?? error.ToString())
        {
            Error = error;
        }

        public Fido2Error Error { get; }
    }

    /// <summary>
    /// The WebAuthn PRF extension's mapping from PRF input to CTAP2 hmac-secret salt.
    /// Windows applies it inside webauthn.dll; a backend that talks CTAP2 directly (libfido2)
    /// must apply it itself, so a slot enrolled on one platform unlocks on the other.
    /// </summary>
    public static class Fido2Prf
    {
        private static readonly byte[] Label = Encoding.UTF8.GetBytes("WebAuthn PRF");

        /// <returns>SHA-256("WebAuthn PRF" || 0x00 || input)</returns>
        public static byte[] ToHmacSecretSalt(byte[] prfInput)
        {
            var data = new byte[Label.Length + 1 + prfInput.Length];
            Buffer.BlockCopy(Label, 0, data, 0, Label.Length);
            Buffer.BlockCopy(prfInput, 0, data, Label.Length + 1, prfInput.Length);

            using (var sha = SHA256.Create())
                return sha.ComputeHash(data);
        }
    }

    public static class Fido2Authenticators
    {
        /// <summary>
        /// The authenticator for the running OS: webauthn.dll on Windows, libfido2 elsewhere.
        /// </summary>
        public static IFido2Authenticator ForCurrentPlatform()
        {
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? (IFido2Authenticator)new WebAuthnAuthenticator()
                : new LibFido2Authenticator();
        }
    }
}
