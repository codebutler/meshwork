//
// AESTransportEncryptor.cs: Authenticated transport frame encryptor (X25519 + HKDF-SHA256 + ChaCha20-Poly1305)
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2008 FileFind.net (http://filefind.net)
//

using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Org.BouncyCastle.Crypto.Parameters;

namespace Meshwork.Backend.Core.Transport
{
	public class AESTransportEncryptor : ITransportEncryptor
	{
		private static readonly byte[] C2SInfo = Encoding.UTF8.GetBytes("meshwork-transport-v3-c2s");
		private static readonly byte[] S2CInfo = Encoding.UTF8.GetBytes("meshwork-transport-v3-s2c");

		private readonly bool isResponder;
		private readonly object sendLock = new object();
		private readonly object recvLock = new object();
		private ulong sendCounter;
		private ulong lastReceivedCounter;

		private X25519PrivateKeyParameters ephemeralPrivateKey;
		private byte[] localPublicKeyBytes;
		private byte[] sendKeyBytes;
		private byte[] recvKeyBytes;
		private byte[] transcriptHash;

		public AESTransportEncryptor()
			: this(isResponder: false)
		{
		}

		public AESTransportEncryptor(bool isResponder)
		{
			this.isResponder = isResponder;
		}

		public int KeySize => CryptoIdentity.SymmetricKeySize;

		public int IvSize => CryptoIdentity.NonceSize;

		public int KeyExchangeLength => CryptoIdentity.KeyExchangePublicKeySize;

		/// <summary>
		/// SHA-256 hash of [initiatorEphemeralPubKey || responderEphemeralPubKey] used to bind higher-level Ed25519 auth to this transport session.
		/// </summary>
		public byte[] TranscriptHash => transcriptHash != null ? (byte[])transcriptHash.Clone() : null;

		public byte[] CreateKeyExchange()
		{
			ephemeralPrivateKey ??= CryptoIdentity.GenerateEphemeralKeyPair();
			localPublicKeyBytes ??= ephemeralPrivateKey.GeneratePublicKey().GetEncoded();
			return (byte[])localPublicKeyBytes.Clone();
		}

		public void CompleteKeyExchange(byte[] remotePublicKeyBytes)
		{
			if (ephemeralPrivateKey == null || localPublicKeyBytes == null) {
				throw new InvalidOperationException("CreateKeyExchange must be called before CompleteKeyExchange.");
			}
			if (remotePublicKeyBytes == null || remotePublicKeyBytes.Length != KeyExchangeLength) {
				throw new ArgumentException($"Remote ephemeral public key must be {KeyExchangeLength} bytes.", nameof(remotePublicKeyBytes));
			}

			var sharedSecret = CryptoIdentity.ComputeX25519SharedSecret(ephemeralPrivateKey, remotePublicKeyBytes);

			// Bind both ephemeral public keys in canonical [initiator || responder] order
			var transcript = new byte[KeyExchangeLength * 2];
			if (isResponder) {
				Buffer.BlockCopy(remotePublicKeyBytes, 0, transcript, 0, KeyExchangeLength);
				Buffer.BlockCopy(localPublicKeyBytes, 0, transcript, KeyExchangeLength, KeyExchangeLength);
			} else {
				Buffer.BlockCopy(localPublicKeyBytes, 0, transcript, 0, KeyExchangeLength);
				Buffer.BlockCopy(remotePublicKeyBytes, 0, transcript, KeyExchangeLength, KeyExchangeLength);
			}

			var salt = SHA256.HashData(transcript);
			transcriptHash = salt;

			var c2sKey = CryptoIdentity.DeriveKeyHkdf(sharedSecret, salt, C2SInfo, KeySize);
			var s2cKey = CryptoIdentity.DeriveKeyHkdf(sharedSecret, salt, S2CInfo, KeySize);

			lock (sendLock)
			lock (recvLock) {
				sendKeyBytes = isResponder ? s2cKey : c2sKey;
				recvKeyBytes = isResponder ? c2sKey : s2cKey;
				sendCounter = 0;
				lastReceivedCounter = 0;
			}
		}

		public void SetKey(byte[] keyBytes, byte[] ivBytes)
		{
			if (keyBytes == null || keyBytes.Length != KeySize) {
				throw new ArgumentException($"Transport key must be {KeySize} bytes.", nameof(keyBytes));
			}
			lock (sendLock)
			lock (recvLock) {
				sendKeyBytes = (byte[])keyBytes.Clone();
				recvKeyBytes = (byte[])keyBytes.Clone();
				sendCounter = 0;
				lastReceivedCounter = 0;
			}
		}

		public byte[] Encrypt(byte[] buffer)
		{
			if (buffer == null) {
				throw new ArgumentNullException(nameof(buffer));
			}

			lock (sendLock) {
				if (sendKeyBytes == null) {
					throw new InvalidOperationException("No key configured on transport encryptor.");
				}
				if (sendCounter == ulong.MaxValue) {
					throw new InvalidOperationException("Transport send nonce counter exhausted.");
				}

				var counter = ++sendCounter;
				var nonce = new byte[CryptoIdentity.NonceSize];
				nonce[0] = (byte)(isResponder ? 0x02 : 0x01);
				BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4, 8), counter);

				var ciphertext = CryptoIdentity.EncryptChaChaPoly(sendKeyBytes, nonce, buffer);
				var result = new byte[CryptoIdentity.NonceSize + ciphertext.Length];
				Buffer.BlockCopy(nonce, 0, result, 0, CryptoIdentity.NonceSize);
				Buffer.BlockCopy(ciphertext, 0, result, CryptoIdentity.NonceSize, ciphertext.Length);
				return result;
			}
		}

		public byte[] Decrypt(byte[] buffer)
		{
			if (buffer == null || buffer.Length < CryptoIdentity.NonceSize + CryptoIdentity.TagSize) {
				throw new UnableToDecryptException();
			}

			lock (recvLock) {
				if (recvKeyBytes == null) {
					throw new InvalidOperationException("No key configured on transport encryptor.");
				}

				var nonce = new byte[CryptoIdentity.NonceSize];
				var ciphertext = new byte[buffer.Length - CryptoIdentity.NonceSize];
				Buffer.BlockCopy(buffer, 0, nonce, 0, CryptoIdentity.NonceSize);
				Buffer.BlockCopy(buffer, CryptoIdentity.NonceSize, ciphertext, 0, ciphertext.Length);

				var counter = BinaryPrimitives.ReadUInt64LittleEndian(nonce.AsSpan(4, 8));
				if (counter == 0 || counter <= lastReceivedCounter) {
					throw new UnableToDecryptException();
				}

				var plaintext = CryptoIdentity.DecryptChaChaPoly(recvKeyBytes, nonce, ciphertext);
				lastReceivedCounter = counter;
				return plaintext;
			}
		}

		public bool Ready => sendKeyBytes != null && recvKeyBytes != null;
	}
}
