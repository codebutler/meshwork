using System;
using System.Security.Cryptography;
using Meshwork.Common;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Meshwork.Backend.Core
{
    public sealed class CryptoIdentity
    {
        public const int PublicKeySize = 32;
        public const int PrivateKeySize = 32;
        public const int SignatureSize = 64;
        public const int KeyExchangePublicKeySize = 32;
        public const int SymmetricKeySize = 32;
        public const int NonceSize = 12;
        public const int TagSize = 16;

        private static readonly SecureRandom SharedRandom = new SecureRandom();

        public Ed25519PrivateKeyParameters PrivateKey { get; }
        public Ed25519PublicKeyParameters PublicKey { get; }
        public byte[] PrivateKeyBytes { get; }
        public byte[] PublicKeyBytes { get; }
        public string NodeId { get; }

        public CryptoIdentity(byte[] privateKeySeed)
        {
            if (privateKeySeed == null) {
                throw new ArgumentNullException(nameof(privateKeySeed));
            }
            if (privateKeySeed.Length != PrivateKeySize) {
                throw new ArgumentException($"Ed25519 private key seed must be {PrivateKeySize} bytes.", nameof(privateKeySeed));
            }

            PrivateKeyBytes = (byte[])privateKeySeed.Clone();
            PrivateKey = new Ed25519PrivateKeyParameters(PrivateKeyBytes, 0);
            PublicKey = PrivateKey.GeneratePublicKey();
            PublicKeyBytes = PublicKey.GetEncoded();
            NodeId = Convert.ToHexString(PublicKeyBytes);
        }

        public static CryptoIdentity Generate()
        {
            var seed = RandomNumberGenerator.GetBytes(PrivateKeySize);
            return new CryptoIdentity(seed);
        }

        public static CryptoIdentity FromPrivateKeyBase64(string base64Seed)
        {
            if (string.IsNullOrWhiteSpace(base64Seed)) {
                throw new ArgumentException("Private key cannot be empty.", nameof(base64Seed));
            }
            return new CryptoIdentity(Convert.FromBase64String(base64Seed.Trim()));
        }

        public string ExportPrivateKeyBase64() => Convert.ToBase64String(PrivateKeyBytes);

        public byte[] Sign(byte[] data)
        {
            if (data == null) {
                throw new ArgumentNullException(nameof(data));
            }
            return Sign(data, 0, data.Length);
        }

        public byte[] Sign(byte[] data, int offset, int count)
        {
            var signer = new Ed25519Signer();
            signer.Init(true, PrivateKey);
            signer.BlockUpdate(data, offset, count);
            return signer.GenerateSignature();
        }

        public static bool Verify(string nodeIdHex, byte[] data, byte[] signature)
        {
            if (string.IsNullOrEmpty(nodeIdHex) || nodeIdHex.Length != PublicKeySize * 2) {
                return false;
            }
            try {
                var pubBytes = Convert.FromHexString(nodeIdHex);
                return Verify(pubBytes, data, signature);
            } catch {
                return false;
            }
        }

        public static bool Verify(byte[] publicKeyBytes, byte[] data, byte[] signature)
        {
            if (publicKeyBytes == null || publicKeyBytes.Length != PublicKeySize ||
                data == null || signature == null || signature.Length != SignatureSize) {
                return false;
            }

            try {
                var pubKey = new Ed25519PublicKeyParameters(publicKeyBytes, 0);
                var verifier = new Ed25519Signer();
                verifier.Init(false, pubKey);
                verifier.BlockUpdate(data, 0, data.Length);
                return verifier.VerifySignature(signature);
            } catch {
                return false;
            }
        }

        public static X25519PrivateKeyParameters GenerateEphemeralKeyPair()
        {
            return new X25519PrivateKeyParameters(SharedRandom);
        }

        public static byte[] ComputeX25519SharedSecret(X25519PrivateKeyParameters localPrivate, byte[] remotePublicBytes)
        {
            if (localPrivate == null) {
                throw new ArgumentNullException(nameof(localPrivate));
            }
            if (remotePublicBytes == null || remotePublicBytes.Length != KeyExchangePublicKeySize) {
                throw new ArgumentException($"X25519 public key must be {KeyExchangePublicKeySize} bytes.", nameof(remotePublicBytes));
            }

            var remotePublic = new X25519PublicKeyParameters(remotePublicBytes, 0);
            var agreement = new X25519Agreement();
            agreement.Init(localPrivate);
            var secret = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(remotePublic, secret, 0);
            return secret;
        }

        public static byte[] DeriveKeyHkdf(byte[] ikm, byte[] salt, byte[] info, int outputLength = SymmetricKeySize)
        {
            var hkdf = new HkdfBytesGenerator(new Sha256Digest());
            hkdf.Init(new HkdfParameters(ikm, salt, info));
            var output = new byte[outputLength];
            hkdf.GenerateBytes(output, 0, outputLength);
            return output;
        }

        public static byte[] EncryptChaChaPoly(byte[] key32, byte[] nonce12, byte[] plaintext, byte[] associatedData = null)
        {
            if (key32 == null || key32.Length != SymmetricKeySize) {
                throw new ArgumentException($"Key must be {SymmetricKeySize} bytes.", nameof(key32));
            }
            if (nonce12 == null || nonce12.Length != NonceSize) {
                throw new ArgumentException($"Nonce must be {NonceSize} bytes.", nameof(nonce12));
            }
            if (plaintext == null) {
                throw new ArgumentNullException(nameof(plaintext));
            }

            var cipher = new Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305();
            cipher.Init(true, new AeadParameters(new KeyParameter(key32), TagSize * 8, nonce12, associatedData));
            var output = new byte[cipher.GetOutputSize(plaintext.Length)];
            var len = cipher.ProcessBytes(plaintext, 0, plaintext.Length, output, 0);
            len += cipher.DoFinal(output, len);
            if (len != output.Length) {
                Array.Resize(ref output, len);
            }
            return output;
        }

        public static byte[] DecryptChaChaPoly(byte[] key32, byte[] nonce12, byte[] ciphertextWithTag, byte[] associatedData = null)
        {
            if (key32 == null || key32.Length != SymmetricKeySize) {
                throw new ArgumentException($"Key must be {SymmetricKeySize} bytes.", nameof(key32));
            }
            if (nonce12 == null || nonce12.Length != NonceSize) {
                throw new ArgumentException($"Nonce must be {NonceSize} bytes.", nameof(nonce12));
            }
            if (ciphertextWithTag == null || ciphertextWithTag.Length < TagSize) {
                throw new UnableToDecryptException();
            }

            try {
                var cipher = new Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305();
                cipher.Init(false, new AeadParameters(new KeyParameter(key32), TagSize * 8, nonce12, associatedData));
                var output = new byte[cipher.GetOutputSize(ciphertextWithTag.Length)];
                var len = cipher.ProcessBytes(ciphertextWithTag, 0, ciphertextWithTag.Length, output, 0);
                len += cipher.DoFinal(output, len);
                if (len != output.Length) {
                    Array.Resize(ref output, len);
                }
                return output;
            } catch (Exception) {
                throw new UnableToDecryptException();
            }
        }

        public static bool IsValidNodeId(string nodeId)
        {
            if (string.IsNullOrEmpty(nodeId) || nodeId.Length != PublicKeySize * 2) {
                return false;
            }
            try {
                Convert.FromHexString(nodeId);
                return true;
            } catch {
                return false;
            }
        }
    }
}
