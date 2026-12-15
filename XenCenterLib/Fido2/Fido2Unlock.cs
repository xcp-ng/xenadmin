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
using System.Threading;

namespace XenCenterLib.Fido2
{
    /// <summary>
    /// Unlocks the <see cref="MainKeyVault"/> with FIDO2 security keys, through "fido2"
    /// secret slots whose secret is the key's WebAuthn PRF (hmac-secret) output.
    /// </summary>
    /// <remarks>
    /// Each enrolled key has its own slot holding its credential ID. All fido2 slots share
    /// one PRF input (the slot challenge), so a single prompt can offer every enrolled
    /// credential and whichever key the user presents answers. Credentials are non-resident,
    /// so enrolling uses no storage on the key and removing a slot needs nothing deleted
    /// from it.
    /// </remarks>
    public static class Fido2Unlock
    {
        public const string SLOT_TYPE = "fido2";

        /// <summary>
        /// The relying party ID for all credentials. It is not a registrable domain, so no
        /// website can ask a browser for assertions from these credentials.
        /// </summary>
        public const string RP_ID = "xcp-ng-center";

        private const string USER_NAME = "XCP-ng Center main key";
        private const int USER_ID_LENGTH = 16;

        public static bool HasSlots(MainKeyVault vault)
        {
            return vault != null && vault.GetSecretSlots(SLOT_TYPE).Count > 0;
        }

        /// <summary>
        /// Creates a credential on the user's key and adds a slot for it. Prompts the user
        /// twice: once to create the credential, once to read its PRF output.
        /// </summary>
        /// <returns>False if the user cancelled</returns>
        /// <exception cref="Fido2Exception"/>
        public static bool Enroll(IFido2Authenticator authenticator, MainKeyVault vault, byte[] mainKey,
            IntPtr ownerWindow, CancellationToken cancellationToken = default)
        {
            if (!authenticator.IsAvailable)
                throw new Fido2Exception(Fido2Error.NotSupported);

            var existing = vault.GetSecretSlots(SLOT_TYPE);
            byte[] prfInput = existing.Select(s => s.Challenge).FirstOrDefault() ?? MainKeyVault.NewChallenge();

            byte[] credentialId = authenticator.MakeCredential(RP_ID, EncryptionUtils.GetRandomBytes(USER_ID_LENGTH), USER_NAME,
                existing.Select(s => s.CredentialId).ToList(), ownerWindow, cancellationToken);
            if (credentialId == null)
                return false;

            Fido2PrfResult result = authenticator.GetPrfOutput(RP_ID, new[] { credentialId }, prfInput, ownerWindow, cancellationToken);
            if (result == null)
                return false;

            try
            {
                if (!result.CredentialId.SequenceEqual(credentialId))
                    throw new Fido2Exception(Fido2Error.Failed, "The security key answered with a different credential.");

                vault.AddSecretSlot(SLOT_TYPE, credentialId, prfInput, result.Output, mainKey);
                return true;
            }
            finally
            {
                Array.Clear(result.Output, 0, result.Output.Length);
            }
        }

        /// <summary>
        /// Recovers the main key with any enrolled security key. Prompts the user.
        /// </summary>
        /// <returns>The main key, or null if the user cancelled</returns>
        /// <exception cref="Fido2Exception"/>
        public static byte[] Unlock(IFido2Authenticator authenticator, MainKeyVault vault,
            IntPtr ownerWindow, CancellationToken cancellationToken = default)
        {
            if (!authenticator.IsAvailable)
                throw new Fido2Exception(Fido2Error.NotSupported);

            var slots = vault.GetSecretSlots(SLOT_TYPE);

            // Slots normally share one PRF input; one prompt per distinct input otherwise
            foreach (var group in slots.GroupBy(s => Convert.ToBase64String(s.Challenge)))
            {
                var groupSlots = group.ToList();

                Fido2PrfResult result = authenticator.GetPrfOutput(RP_ID,
                    groupSlots.Select(s => s.CredentialId).ToList(), groupSlots[0].Challenge, ownerWindow, cancellationToken);
                if (result == null)
                    return null;

                try
                {
                    var slot = groupSlots.FirstOrDefault(s => s.CredentialId.SequenceEqual(result.CredentialId));
                    if (slot != null && vault.TryUnlockWithSecret(slot, result.Output, out byte[] mainKey))
                        return mainKey;
                }
                finally
                {
                    Array.Clear(result.Output, 0, result.Output.Length);
                }
            }

            throw new Fido2Exception(Fido2Error.NoMatchingSlot);
        }
    }
}
