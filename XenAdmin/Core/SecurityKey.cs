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
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using XenCenterLib;
using XenCenterLib.Fido2;

namespace XenAdmin.Core
{
    /// <summary>
    /// UI-facing wrapper around <see cref="Fido2Unlock"/>: runs the blocking authenticator
    /// calls off the UI thread and turns <see cref="Fido2Exception"/> into localized messages.
    /// </summary>
    internal static class SecurityKey
    {
        private static readonly IFido2Authenticator Authenticator = Fido2Authenticators.ForCurrentPlatform();

        public static bool IsAvailable => Authenticator.IsAvailable;

        /// <summary>
        /// Enrols a security key into <paramref name="vault"/>. Windows prompts for the PIN and
        /// a touch twice. The vault must not be used elsewhere until this completes.
        /// </summary>
        /// <returns>False if the user cancelled</returns>
        /// <exception cref="SecurityKeyException">With a message for the user</exception>
        public static async Task<bool> EnrollAsync(MainKeyVault vault, byte[] mainKey, IWin32Window owner,
            CancellationToken cancellationToken = default)
        {
            IntPtr hwnd = owner?.Handle ?? IntPtr.Zero;
            try
            {
                return await Task.Run(() => Fido2Unlock.Enroll(Authenticator, vault, mainKey, hwnd, cancellationToken));
            }
            catch (Fido2Exception e)
            {
                throw new SecurityKeyException(Describe(e), e);
            }
        }

        /// <returns>The main key, or null if the user cancelled or <paramref name="cancellationToken"/> was cancelled</returns>
        /// <exception cref="SecurityKeyException">With a message for the user</exception>
        public static async Task<byte[]> UnlockAsync(MainKeyVault vault, IWin32Window owner,
            CancellationToken cancellationToken = default)
        {
            IntPtr hwnd = owner?.Handle ?? IntPtr.Zero;
            try
            {
                return await Task.Run(() => Fido2Unlock.Unlock(Authenticator, vault, hwnd, cancellationToken));
            }
            catch (Fido2Exception e)
            {
                throw new SecurityKeyException(Describe(e), e);
            }
        }

        private static string Describe(Fido2Exception e)
        {
            switch (e.Error)
            {
                case Fido2Error.NotSupported:
                    return UnlockStrings.Get("FIDO2_NOT_SUPPORTED");
                case Fido2Error.NoHmacSecret:
                    return UnlockStrings.Get("FIDO2_NO_HMAC_SECRET");
                case Fido2Error.NoMatchingSlot:
                    return UnlockStrings.Get("FIDO2_NO_MATCH");
                case Fido2Error.NoUserVerification:
                    return UnlockStrings.Get("FIDO2_NO_USER_VERIFICATION");
                case Fido2Error.AlreadyEnrolled:
                    return UnlockStrings.Get("FIDO2_ALREADY_ENROLLED");
                case Fido2Error.NotSecurityKey:
                    return UnlockStrings.Get("FIDO2_NOT_SECURITY_KEY");
                case Fido2Error.TimedOut:
                    return UnlockStrings.Get("FIDO2_TIMED_OUT");
                default:
                    return string.Format(UnlockStrings.Get("FIDO2_ERROR"), e.Message);
            }
        }
    }

    internal class SecurityKeyException : Exception
    {
        public SecurityKeyException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }
}
