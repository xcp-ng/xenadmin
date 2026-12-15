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
using System.Threading;

namespace XenCenterLib.Fido2
{
    /// <summary>
    /// FIDO2 security keys through Yubico's libfido2, for Linux. Not implemented: it reports
    /// itself unavailable, so the security key options stay hidden.
    /// </summary>
    /// <remarks>
    /// Implementation notes for the Linux port (P/Invoke to libfido2.so.1):
    /// <list type="bullet">
    /// <item>Find keys with fido_dev_info_manifest; non-root access to /dev/hidraw* needs the
    /// udev rules shipped with libfido2 (or libu2f-udev). Report "no key found" rather than
    /// failing silently when none is visible.</item>
    /// <item>MakeCredential: fido_cred_set_type(COSE_ES256), fido_cred_set_rp, fido_cred_set_user,
    /// fido_cred_set_extensions(FIDO_EXT_HMAC_SECRET | FIDO_EXT_CRED_PROTECT),
    /// fido_cred_set_prot(FIDO_CRED_PROT_UV_REQUIRED), fido_cred_set_rk(FIDO_OPT_FALSE),
    /// fido_cred_set_uv(FIDO_OPT_TRUE), fido_cred_exclude per excluded credential,
    /// fido_cred_set_clientdata_hash, then fido_dev_make_cred with the PIN.</item>
    /// <item>GetPrfOutput: fido_assert_set_rp, fido_assert_allow_cred per credential,
    /// fido_assert_set_extensions(FIDO_EXT_HMAC_SECRET), fido_assert_set_uv(FIDO_OPT_TRUE),
    /// and fido_assert_set_hmac_salt with <see cref="Fido2Prf.ToHmacSecretSalt"/> of the PRF
    /// input, matching what webauthn.dll does on Windows; then fido_dev_get_assert with the
    /// PIN, check fido_assert_flags has FIDO_UV (0x04) set, and read
    /// fido_assert_hmac_secret_ptr / fido_assert_id_ptr.</item>
    /// <item>Cancellation: fido_dev_cancel from the token's callback.</item>
    /// <item>There is no OS dialog: the UI must ask for the PIN (via <see cref="_pinProvider"/>)
    /// and show "touch your security key" while waiting.</item>
    /// </list>
    /// </remarks>
    public sealed class LibFido2Authenticator : IFido2Authenticator
    {
        private readonly Func<string> _pinProvider;

        /// <param name="pinProvider">Asks the user for the key's PIN; returns null if cancelled</param>
        public LibFido2Authenticator(Func<string> pinProvider = null)
        {
            _pinProvider = pinProvider;
        }

        public bool IsAvailable => false;

        public byte[] MakeCredential(string rpId, byte[] userId, string userName, IList<byte[]> excludeCredentialIds,
            IntPtr ownerWindow, CancellationToken cancellationToken)
        {
            throw new Fido2Exception(Fido2Error.NotSupported, "libfido2 support is not implemented yet.");
        }

        public Fido2PrfResult GetPrfOutput(string rpId, IList<byte[]> credentialIds, byte[] prfInput,
            IntPtr ownerWindow, CancellationToken cancellationToken)
        {
            throw new Fido2Exception(Fido2Error.NotSupported, "libfido2 support is not implemented yet.");
        }
    }
}
