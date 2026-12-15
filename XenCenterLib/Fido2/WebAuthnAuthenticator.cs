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
    /// FIDO2 security keys through the Windows WebAuthn API (webauthn.dll), which since
    /// Windows 10 1903 is the only way for a non-elevated process to reach FIDO devices.
    /// Windows shows its own dialog for the PIN and touch, parented to the owner window,
    /// and handles USB, NFC, BLE and hybrid transports.
    /// </summary>
    /// <remarks>
    /// The PRF output at assertion needs WEBAUTHN_AUTHENTICATOR_GET_ASSERTION_OPTIONS
    /// version 6 (pHmacSecretSaltValues) and WEBAUTHN_ASSERTION version 3 (pHmacSecret),
    /// both from WEBAUTHN_API_VERSION_4; older Windows builds report unavailable.
    /// Salts are passed as PRF inputs (WEBAUTHN_AUTHENTICATOR_HMAC_SECRET_VALUES_FLAG is not
    /// set), so Windows converts them as described on <see cref="Fido2Prf"/>.
    /// Struct layouts follow webauthn.h; only the versions used here are declared.
    /// </remarks>
    public sealed class WebAuthnAuthenticator : IFido2Authenticator
    {
        private const uint MIN_API_VERSION = 4;
        private const uint TIMEOUT_MS = 120000;

        private const uint MAKE_CREDENTIAL_OPTIONS_VERSION_3 = 3;
        private const uint GET_ASSERTION_OPTIONS_VERSION_6 = 6;
        private const uint CREDENTIAL_ATTESTATION_VERSION_3 = 3;
        private const uint ASSERTION_VERSION_3 = 3;

        private const uint AUTHENTICATOR_ATTACHMENT_CROSS_PLATFORM = 2;
        private const uint USER_VERIFICATION_REQUIREMENT_REQUIRED = 1;
        private const uint ATTESTATION_CONVEYANCE_PREFERENCE_NONE = 1;
        private const uint CRED_PROTECT_USER_VERIFICATION_REQUIRED = 3;
        private const int COSE_ALGORITHM_ECDSA_P256_WITH_SHA256 = -7;
        private const int HMAC_SECRET_LENGTH = 32;

        private const uint CTAP_TRANSPORT_INTERNAL = 0x10;
        private const uint CTAP_TRANSPORT_HYBRID = 0x20;

        /// <summary>Authenticator data: SHA-256 of the RP ID, then the flags byte.</summary>
        private const int AUTHENTICATOR_DATA_FLAGS_OFFSET = 32;
        private const int AUTHENTICATOR_DATA_MIN_LENGTH = 37;
        private const byte FLAG_USER_PRESENT = 0x01;
        private const byte FLAG_USER_VERIFIED = 0x04;

        private const string CREDENTIAL_TYPE_PUBLIC_KEY = "public-key";
        private const string HASH_ALGORITHM_SHA_256 = "SHA-256";
        private const string EXTENSION_HMAC_SECRET = "hmac-secret";
        private const string EXTENSION_CRED_PROTECT = "credProtect";

        /// <summary>NTE_USER_CANCELLED: the user closed the Windows Security dialog.</summary>
        private const int NTE_USER_CANCELLED = unchecked((int)0x80090036);
        /// <summary>HRESULT_FROM_WIN32(ERROR_CANCELLED): the operation was cancelled.</summary>
        private const int HR_ERROR_CANCELLED = unchecked((int)0x800704C7);
        /// <summary>HRESULT_FROM_WIN32(ERROR_TIMEOUT): the user did not respond in time.</summary>
        private const int HR_ERROR_TIMEOUT = unchecked((int)0x800705B4);
        /// <summary>NTE_EXISTS: the key holds a credential from the exclude list.</summary>
        private const int NTE_EXISTS = unchecked((int)0x8009000F);
        /// <summary>NTE_NOT_FOUND: the key holds none of the allowed credentials.</summary>
        private const int NTE_NOT_FOUND = unchecked((int)0x80090011);

        private bool? _isAvailable;

        public bool IsAvailable
        {
            get
            {
                if (_isAvailable == null)
                {
                    try
                    {
                        _isAvailable = WebAuthNGetApiVersionNumber() >= MIN_API_VERSION;
                    }
                    catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
                    {
                        _isAvailable = false;
                    }
                }

                return _isAvailable.Value;
            }
        }

        public byte[] MakeCredential(string rpId, byte[] userId, string userName, IList<byte[]> excludeCredentialIds,
            IntPtr ownerWindow, CancellationToken cancellationToken)
        {
            CheckAvailable();
            if (cancellationToken.IsCancellationRequested)
                return null;

            using (var mem = new NativeMemory())
            {
                var rp = new RpEntityInformation
                {
                    dwVersion = 1,
                    pwszId = mem.String(rpId),
                    pwszName = mem.String(userName)
                };

                var user = new UserEntityInformation
                {
                    dwVersion = 1,
                    cbId = (uint)userId.Length,
                    pbId = mem.Bytes(userId),
                    pwszName = mem.String(userName),
                    pwszDisplayName = mem.String(userName)
                };

                var coseParameter = new CoseCredentialParameter
                {
                    dwVersion = 1,
                    pwszCredentialType = mem.String(CREDENTIAL_TYPE_PUBLIC_KEY),
                    lAlg = COSE_ALGORITHM_ECDSA_P256_WITH_SHA256
                };
                var coseParameters = new CoseCredentialParameters
                {
                    cCredentialParameters = 1,
                    pCredentialParameters = mem.Struct(coseParameter)
                };

                var extensions = new[]
                {
                    new Extension
                    {
                        pwszExtensionIdentifier = mem.String(EXTENSION_HMAC_SECRET),
                        cbExtension = sizeof(int),
                        pvExtension = mem.Bytes(BitConverter.GetBytes(1)) // BOOL TRUE
                    },
                    // The key itself then refuses to use the credential without the PIN. Not
                    // required, so keys without credProtect still enrol: GetPrfOutput checks
                    // user verification on every assertion regardless.
                    new Extension
                    {
                        pwszExtensionIdentifier = mem.String(EXTENSION_CRED_PROTECT),
                        cbExtension = (uint)Marshal.SizeOf<CredProtectExtensionIn>(),
                        pvExtension = mem.Struct(new CredProtectExtensionIn
                        {
                            dwCredProtect = CRED_PROTECT_USER_VERIFICATION_REQUIRED,
                            bRequireCredProtect = 0
                        })
                    }
                };

                var options = new MakeCredentialOptionsV3
                {
                    dwVersion = MAKE_CREDENTIAL_OPTIONS_VERSION_3,
                    dwTimeoutMilliseconds = TIMEOUT_MS,
                    CredentialList = CredentialsFor(mem, excludeCredentialIds),
                    Extensions = new Extensions { cExtensions = (uint)extensions.Length, pExtensions = mem.StructArray(extensions) },
                    dwAuthenticatorAttachment = AUTHENTICATOR_ATTACHMENT_CROSS_PLATFORM,
                    bRequireResidentKey = 0,
                    dwUserVerificationRequirement = USER_VERIFICATION_REQUIREMENT_REQUIRED,
                    dwAttestationConveyancePreference = ATTESTATION_CONVEYANCE_PREFERENCE_NONE
                };

                var clientData = ClientData(mem, "webauthn.create");

                int hr;
                IntPtr attestationPtr;
                using (RegisterCancellation(mem, cancellationToken, out options.pCancellationId))
                {
                    hr = WebAuthNAuthenticatorMakeCredential(ownerWindow,
                        mem.Struct(rp), mem.Struct(user), mem.Struct(coseParameters),
                        mem.Struct(clientData), mem.Struct(options), out attestationPtr);
                }

                try
                {
                    if (IsCancelled(hr))
                        return null;
                    if (hr == NTE_EXISTS)
                        throw new Fido2Exception(Fido2Error.AlreadyEnrolled);
                    CheckResult(hr);

                    if (attestationPtr == IntPtr.Zero)
                        throw new Fido2Exception(Fido2Error.Failed, "Windows returned no credential.");

                    uint version = (uint)Marshal.ReadInt32(attestationPtr);
                    if (version < CREDENTIAL_ATTESTATION_VERSION_3)
                    {
                        var v1 = Marshal.PtrToStructure<CredentialAttestationV1>(attestationPtr);
                        return Copy(v1.pbCredentialId, v1.cbCredentialId);
                    }

                    var attestation = Marshal.PtrToStructure<CredentialAttestationV3>(attestationPtr);

                    if ((attestation.dwUsedTransport & (CTAP_TRANSPORT_INTERNAL | CTAP_TRANSPORT_HYBRID)) != 0)
                        throw new Fido2Exception(Fido2Error.NotSecurityKey);

                    // Reported before the second prompt, so an unsuitable key costs one touch, not two
                    if (ExtensionResult(attestation.Extensions, EXTENSION_HMAC_SECRET) == 0)
                        throw new Fido2Exception(Fido2Error.NoHmacSecret);

                    return Copy(attestation.pbCredentialId, attestation.cbCredentialId);
                }
                finally
                {
                    if (attestationPtr != IntPtr.Zero)
                        WebAuthNFreeCredentialAttestation(attestationPtr);
                }
            }
        }

        public Fido2PrfResult GetPrfOutput(string rpId, IList<byte[]> credentialIds, byte[] prfInput,
            IntPtr ownerWindow, CancellationToken cancellationToken)
        {
            CheckAvailable();
            if (cancellationToken.IsCancellationRequested)
                return null;

            using (var mem = new NativeMemory())
            {
                var salt = new HmacSecretSalt
                {
                    cbFirst = (uint)prfInput.Length,
                    pbFirst = mem.Bytes(prfInput)
                };
                var saltValues = new HmacSecretSaltValues
                {
                    pGlobalHmacSalt = mem.Struct(salt)
                };

                var options = new GetAssertionOptionsV6
                {
                    dwVersion = GET_ASSERTION_OPTIONS_VERSION_6,
                    dwTimeoutMilliseconds = TIMEOUT_MS,
                    CredentialList = CredentialsFor(mem, credentialIds),
                    dwAuthenticatorAttachment = AUTHENTICATOR_ATTACHMENT_CROSS_PLATFORM,
                    dwUserVerificationRequirement = USER_VERIFICATION_REQUIREMENT_REQUIRED,
                    pHmacSecretSaltValues = mem.Struct(saltValues)
                };

                var clientData = ClientData(mem, "webauthn.get");

                int hr;
                IntPtr assertionPtr;
                using (RegisterCancellation(mem, cancellationToken, out options.pCancellationId))
                {
                    hr = WebAuthNAuthenticatorGetAssertion(ownerWindow, rpId,
                        mem.Struct(clientData), mem.Struct(options), out assertionPtr);
                }

                try
                {
                    if (IsCancelled(hr))
                        return null;
                    if (hr == NTE_NOT_FOUND)
                        throw new Fido2Exception(Fido2Error.NoMatchingSlot);
                    CheckResult(hr);

                    if (assertionPtr == IntPtr.Zero)
                        throw new Fido2Exception(Fido2Error.Failed, "Windows returned no assertion.");

                    uint version = (uint)Marshal.ReadInt32(assertionPtr);
                    if (version < ASSERTION_VERSION_3)
                        throw new Fido2Exception(Fido2Error.NoHmacSecret);

                    var assertion = Marshal.PtrToStructure<AssertionV3>(assertionPtr);
                    CheckAuthenticatorData(assertion.pbAuthenticatorData, assertion.cbAuthenticatorData, rpId);

                    if (assertion.pHmacSecret == IntPtr.Zero)
                        throw new Fido2Exception(Fido2Error.NoHmacSecret);

                    var secret = Marshal.PtrToStructure<HmacSecretSalt>(assertion.pHmacSecret);
                    if (secret.pbFirst == IntPtr.Zero || secret.cbFirst != HMAC_SECRET_LENGTH)
                        throw new Fido2Exception(Fido2Error.NoHmacSecret);

                    return new Fido2PrfResult(
                        Copy(assertion.Credential.pbId, assertion.Credential.cbId),
                        Copy(secret.pbFirst, secret.cbFirst));
                }
                finally
                {
                    if (assertionPtr != IntPtr.Zero)
                        WebAuthNFreeAssertion(assertionPtr);
                }
            }
        }

        private void CheckAvailable()
        {
            if (!IsAvailable)
                throw new Fido2Exception(Fido2Error.NotSupported);
        }

        private static bool IsCancelled(int hr)
        {
            return hr == NTE_USER_CANCELLED || hr == HR_ERROR_CANCELLED;
        }

        private static void CheckResult(int hr)
        {
            if (hr >= 0)
                return;

            if (hr == HR_ERROR_TIMEOUT)
                throw new Fido2Exception(Fido2Error.TimedOut);

            string name = null;
            try
            {
                name = Marshal.PtrToStringUni(WebAuthNGetErrorName(hr));
            }
            catch (Exception)
            {
            }

            throw new Fido2Exception(Fido2Error.Failed, $"{name ?? "WebAuthn error"} (0x{hr:X8})");
        }

        /// <summary>
        /// The client data is required by the API, but nothing verifies the resulting
        /// signatures, so it only needs to be well-formed; the challenge is random.
        /// </summary>
        private static ClientDataStruct ClientData(NativeMemory mem, string type)
        {
            string challenge = Convert.ToBase64String(EncryptionUtils.GetRandomBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            byte[] json = Encoding.UTF8.GetBytes(
                $"{{\"type\":\"{type}\",\"challenge\":\"{challenge}\",\"origin\":\"{Fido2Unlock.RP_ID}\",\"crossOrigin\":false}}");

            return new ClientDataStruct
            {
                dwVersion = 1,
                cbClientDataJSON = (uint)json.Length,
                pbClientDataJSON = mem.Bytes(json),
                pwszHashAlgId = mem.String(HASH_ALGORITHM_SHA_256)
            };
        }

        /// <summary>
        /// Lets <paramref name="cancellationToken"/> close the Windows Security dialog of the
        /// operation that is given <paramref name="cancellationId"/>.
        /// </summary>
        /// <returns>The registration, to dispose once the operation returns; null if the token
        /// cannot be cancelled or Windows gave no cancellation ID</returns>
        private static IDisposable RegisterCancellation(NativeMemory mem, CancellationToken cancellationToken, out IntPtr cancellationId)
        {
            cancellationId = IntPtr.Zero;
            if (!cancellationToken.CanBeCanceled || WebAuthNGetCancellationId(out Guid id) < 0)
                return null;

            cancellationId = mem.Struct(id);
            return cancellationToken.Register(() => WebAuthNCancelCurrentOperation(ref id));
        }

        private static Credentials CredentialsFor(NativeMemory mem, IList<byte[]> credentialIds)
        {
            if (credentialIds == null || credentialIds.Count == 0)
                return new Credentials();

            var credentials = new Credential[credentialIds.Count];
            for (int i = 0; i < credentials.Length; i++)
            {
                credentials[i] = new Credential
                {
                    dwVersion = 1,
                    cbId = (uint)credentialIds[i].Length,
                    pbId = mem.Bytes(credentialIds[i]),
                    pwszCredentialType = mem.String(CREDENTIAL_TYPE_PUBLIC_KEY)
                };
            }

            return new Credentials { cCredentials = (uint)credentials.Length, pCredentials = mem.StructArray(credentials) };
        }

        /// <summary>
        /// The BOOL or DWORD output of the named extension, or null if Windows did not report it.
        /// </summary>
        private static int? ExtensionResult(Extensions extensions, string identifier)
        {
            int size = Marshal.SizeOf<Extension>();
            for (int i = 0; i < extensions.cExtensions && extensions.pExtensions != IntPtr.Zero; i++)
            {
                var extension = Marshal.PtrToStructure<Extension>(extensions.pExtensions + i * size);
                if (extension.pwszExtensionIdentifier != IntPtr.Zero &&
                    Marshal.PtrToStringUni(extension.pwszExtensionIdentifier) == identifier &&
                    extension.pvExtension != IntPtr.Zero && extension.cbExtension >= sizeof(int))
                {
                    return Marshal.ReadInt32(extension.pvExtension);
                }
            }

            return null;
        }

        /// <summary>
        /// Checks the assertion is for <paramref name="rpId"/> and that the key verified the
        /// user. Without user verification the key's hmac-secret output is a different value,
        /// one that anyone holding the key can obtain without its PIN.
        /// </summary>
        private static void CheckAuthenticatorData(IntPtr data, uint length, string rpId)
        {
            if (data == IntPtr.Zero || length < AUTHENTICATOR_DATA_MIN_LENGTH)
                throw new Fido2Exception(Fido2Error.Failed, "The security key returned invalid authenticator data.");

            byte[] authenticatorData = Copy(data, length);

            byte[] rpIdHash;
            using (var sha = SHA256.Create())
                rpIdHash = sha.ComputeHash(Encoding.UTF8.GetBytes(rpId));

            for (int i = 0; i < rpIdHash.Length; i++)
            {
                if (authenticatorData[i] != rpIdHash[i])
                    throw new Fido2Exception(Fido2Error.Failed, "The security key answered for a different relying party.");
            }

            byte flags = authenticatorData[AUTHENTICATOR_DATA_FLAGS_OFFSET];
            if ((flags & (FLAG_USER_PRESENT | FLAG_USER_VERIFIED)) != (FLAG_USER_PRESENT | FLAG_USER_VERIFIED))
                throw new Fido2Exception(Fido2Error.NoUserVerification);
        }

        private static byte[] Copy(IntPtr source, uint length)
        {
            var bytes = new byte[length];
            if (length > 0)
                Marshal.Copy(source, bytes, 0, (int)length);
            return bytes;
        }

        #region Native memory

        /// <summary>
        /// Unmanaged allocations for one call, freed together.
        /// </summary>
        private sealed class NativeMemory : IDisposable
        {
            private readonly List<IntPtr> _allocations = new List<IntPtr>();

            public IntPtr String(string value)
            {
                return Track(Marshal.StringToHGlobalUni(value));
            }

            public IntPtr Bytes(byte[] value)
            {
                IntPtr ptr = Track(Marshal.AllocHGlobal(Math.Max(value.Length, 1)));
                Marshal.Copy(value, 0, ptr, value.Length);
                return ptr;
            }

            public IntPtr Struct<T>(T value) where T : struct
            {
                IntPtr ptr = Track(Marshal.AllocHGlobal(Marshal.SizeOf<T>()));
                Marshal.StructureToPtr(value, ptr, false);
                return ptr;
            }

            public IntPtr StructArray<T>(T[] values) where T : struct
            {
                int size = Marshal.SizeOf<T>();
                IntPtr ptr = Track(Marshal.AllocHGlobal(Math.Max(size * values.Length, 1)));
                for (int i = 0; i < values.Length; i++)
                    Marshal.StructureToPtr(values[i], ptr + i * size, false);
                return ptr;
            }

            private IntPtr Track(IntPtr ptr)
            {
                _allocations.Add(ptr);
                return ptr;
            }

            public void Dispose()
            {
                foreach (IntPtr ptr in _allocations)
                    Marshal.FreeHGlobal(ptr);
                _allocations.Clear();
            }
        }

        #endregion

        #region webauthn.h

        [StructLayout(LayoutKind.Sequential)]
        private struct RpEntityInformation
        {
            public uint dwVersion;
            public IntPtr pwszId;
            public IntPtr pwszName;
            public IntPtr pwszIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UserEntityInformation
        {
            public uint dwVersion;
            public uint cbId;
            public IntPtr pbId;
            public IntPtr pwszName;
            public IntPtr pwszIcon;
            public IntPtr pwszDisplayName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ClientDataStruct
        {
            public uint dwVersion;
            public uint cbClientDataJSON;
            public IntPtr pbClientDataJSON;
            public IntPtr pwszHashAlgId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CoseCredentialParameter
        {
            public uint dwVersion;
            public IntPtr pwszCredentialType;
            public int lAlg;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CoseCredentialParameters
        {
            public uint cCredentialParameters;
            public IntPtr pCredentialParameters;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Credential
        {
            public uint dwVersion;
            public uint cbId;
            public IntPtr pbId;
            public IntPtr pwszCredentialType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Credentials
        {
            public uint cCredentials;
            public IntPtr pCredentials;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Extension
        {
            public IntPtr pwszExtensionIdentifier;
            public uint cbExtension;
            public IntPtr pvExtension;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Extensions
        {
            public uint cExtensions;
            public IntPtr pExtensions;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HmacSecretSalt
        {
            public uint cbFirst;
            public IntPtr pbFirst;
            public uint cbSecond;
            public IntPtr pbSecond;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HmacSecretSaltValues
        {
            public IntPtr pGlobalHmacSalt;
            public uint cCredWithHmacSecretSaltList;
            public IntPtr pCredWithHmacSecretSaltList;
        }

        /// <summary>WEBAUTHN_AUTHENTICATOR_MAKE_CREDENTIAL_OPTIONS up to VERSION_3.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct MakeCredentialOptionsV3
        {
            public uint dwVersion;
            public uint dwTimeoutMilliseconds;
            public Credentials CredentialList;
            public Extensions Extensions;
            public uint dwAuthenticatorAttachment;
            public int bRequireResidentKey;
            public uint dwUserVerificationRequirement;
            public uint dwAttestationConveyancePreference;
            public uint dwFlags;
            // VERSION_2
            public IntPtr pCancellationId;
            // VERSION_3
            public IntPtr pExcludeCredentialList;
        }

        /// <summary>WEBAUTHN_AUTHENTICATOR_GET_ASSERTION_OPTIONS up to VERSION_6.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct GetAssertionOptionsV6
        {
            public uint dwVersion;
            public uint dwTimeoutMilliseconds;
            public Credentials CredentialList;
            public Extensions Extensions;
            public uint dwAuthenticatorAttachment;
            public uint dwUserVerificationRequirement;
            public uint dwFlags;
            // VERSION_2
            public IntPtr pwszU2fAppId;
            public IntPtr pbU2fAppId;
            // VERSION_3
            public IntPtr pCancellationId;
            // VERSION_4
            public IntPtr pAllowCredentialList;
            // VERSION_5
            public uint dwCredLargeBlobOperation;
            public uint cbCredLargeBlob;
            public IntPtr pbCredLargeBlob;
            // VERSION_6
            public IntPtr pHmacSecretSaltValues;
            public int bBrowserInPrivateMode;
        }

        /// <summary>The VERSION_1 fields of WEBAUTHN_CREDENTIAL_ATTESTATION.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct CredentialAttestationV1
        {
            public uint dwVersion;
            public IntPtr pwszFormatType;
            public uint cbAuthenticatorData;
            public IntPtr pbAuthenticatorData;
            public uint cbAttestation;
            public IntPtr pbAttestation;
            public uint dwAttestationDecodeType;
            public IntPtr pvAttestationDecode;
            public uint cbAttestationObject;
            public IntPtr pbAttestationObject;
            public uint cbCredentialId;
            public IntPtr pbCredentialId;
        }

        /// <summary>WEBAUTHN_CREDENTIAL_ATTESTATION up to VERSION_3; read only when dwVersion &gt;= 3.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct CredentialAttestationV3
        {
            public uint dwVersion;
            public IntPtr pwszFormatType;
            public uint cbAuthenticatorData;
            public IntPtr pbAuthenticatorData;
            public uint cbAttestation;
            public IntPtr pbAttestation;
            public uint dwAttestationDecodeType;
            public IntPtr pvAttestationDecode;
            public uint cbAttestationObject;
            public IntPtr pbAttestationObject;
            public uint cbCredentialId;
            public IntPtr pbCredentialId;
            // VERSION_2
            public Extensions Extensions;
            // VERSION_3
            public uint dwUsedTransport;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CredProtectExtensionIn
        {
            public uint dwCredProtect;
            public int bRequireCredProtect;
        }

        /// <summary>WEBAUTHN_ASSERTION up to VERSION_3; read only when dwVersion &gt;= 3.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct AssertionV3
        {
            public uint dwVersion;
            public uint cbAuthenticatorData;
            public IntPtr pbAuthenticatorData;
            public uint cbSignature;
            public IntPtr pbSignature;
            public Credential Credential;
            public uint cbUserId;
            public IntPtr pbUserId;
            // VERSION_2
            public Extensions Extensions;
            public uint cbCredLargeBlob;
            public IntPtr pbCredLargeBlob;
            public uint dwCredLargeBlobStatus;
            // VERSION_3
            public IntPtr pHmacSecret;
        }

        [DllImport("webauthn.dll")]
        private static extern uint WebAuthNGetApiVersionNumber();

        [DllImport("webauthn.dll")]
        private static extern int WebAuthNAuthenticatorMakeCredential(
            IntPtr hWnd, IntPtr pRpInformation, IntPtr pUserInformation, IntPtr pPubKeyCredParams,
            IntPtr pWebAuthNClientData, IntPtr pWebAuthNMakeCredentialOptions, out IntPtr ppWebAuthNCredentialAttestation);

        [DllImport("webauthn.dll", CharSet = CharSet.Unicode)]
        private static extern int WebAuthNAuthenticatorGetAssertion(
            IntPtr hWnd, string pwszRpId, IntPtr pWebAuthNClientData, IntPtr pWebAuthNGetAssertionOptions,
            out IntPtr ppWebAuthNAssertion);

        [DllImport("webauthn.dll")]
        private static extern void WebAuthNFreeCredentialAttestation(IntPtr pWebAuthNCredentialAttestation);

        [DllImport("webauthn.dll")]
        private static extern void WebAuthNFreeAssertion(IntPtr pWebAuthNAssertion);

        [DllImport("webauthn.dll")]
        private static extern IntPtr WebAuthNGetErrorName(int hr);

        [DllImport("webauthn.dll")]
        private static extern int WebAuthNGetCancellationId(out Guid pCancellationId);

        [DllImport("webauthn.dll")]
        private static extern int WebAuthNCancelCurrentOperation(ref Guid pCancellationId);

        #endregion
    }
}
