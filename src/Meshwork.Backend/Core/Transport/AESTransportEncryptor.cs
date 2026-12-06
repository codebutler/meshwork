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
		private static readonly byte[] HkdfInfo = Encoding.UTF8.GetBytes("meshwork-transport-v3");

		private readonly byte[] noncePrefix = RandomNumberGenerator.GetBytes(4);
		private long sendCounter;

		private X25519PrivateKeyParameters ephemeralPrivateKey;
		private byte[] keyBytes;

		public int KeySize => CryptoIdentity.SymmetricKeySize;

		public int IvSize => CryptoIdentity.NonceSize;

		public int KeyExchangeLength => CryptoIdentity.KeyExchangePublicKeySize;

		public byte[] CreateKeyExchange()
		{
			ephemeralPrivateKey ??= CryptoIdentity.GenerateEphemeralKeyPair();
			return ephemeralPrivateKey.GeneratePublicKey().GetEncoded();
		}

		public void CompleteKeyExchange(byte[] remotePublicKeyBytes)
		{
			if (ephemeralPrivateKey == null) {
				throw new InvalidOperationException("CreateKeyExchange must be called before CompleteKeyExchange.");
			}
			var sharedSecret = CryptoIdentity.ComputeX25519SharedSecret(ephemeralPrivateKey, remotePublicKeyBytes);
			var derivedKey = CryptoIdentity.DeriveKeyHkdf(sharedSecret, null, HkdfInfo, KeySize);
			SetKey(derivedKey, Array.Empty<byte>());
		}

		public void SetKey(byte[] keyBytes, byte[] ivBytes)
		{
			if (keyBytes == null || keyBytes.Length != KeySize) {
				throw new ArgumentException($"Transport key must be {KeySize} bytes.", nameof(keyBytes));
			}
			this.keyBytes = (byte[])keyBytes.Clone();
		}

		public byte[] Encrypt(byte[] buffer)
		{
			if (keyBytes == null) {
				throw new InvalidOperationException("No key configured on transport encryptor.");
			}
			if (buffer == null) {
				throw new ArgumentNullException(nameof(buffer));
			}

			var counter = (ulong)Interlocked.Increment(ref sendCounter);
			var nonce = new byte[CryptoIdentity.NonceSize];
			Buffer.BlockCopy(noncePrefix, 0, nonce, 0, 4);
			BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4, 8), counter);

			var ciphertext = CryptoIdentity.EncryptChaChaPoly(keyBytes, nonce, buffer);
			var result = new byte[CryptoIdentity.NonceSize + ciphertext.Length];
			Buffer.BlockCopy(nonce, 0, result, 0, CryptoIdentity.NonceSize);
			Buffer.BlockCopy(ciphertext, 0, result, CryptoIdentity.NonceSize, ciphertext.Length);
			return result;
		}

		public byte[] Decrypt(byte[] buffer)
		{
			if (keyBytes == null) {
				throw new InvalidOperationException("No key configured on transport encryptor.");
			}
			if (buffer == null || buffer.Length < CryptoIdentity.NonceSize + CryptoIdentity.TagSize) {
				throw new UnableToDecryptException();
			}

			var nonce = new byte[CryptoIdentity.NonceSize];
			var ciphertext = new byte[buffer.Length - CryptoIdentity.NonceSize];
			Buffer.BlockCopy(buffer, 0, nonce, 0, CryptoIdentity.NonceSize);
			Buffer.BlockCopy(buffer, CryptoIdentity.NonceSize, ciphertext, 0, ciphertext.Length);

			return CryptoIdentity.DecryptChaChaPoly(keyBytes, nonce, ciphertext);
		}

		public bool Ready => keyBytes != null;
	}
}
