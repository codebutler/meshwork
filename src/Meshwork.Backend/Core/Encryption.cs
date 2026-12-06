//
// Encryption.cs: Cryptography helper methods
//
// Author:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2005 FileFind.net (http://filefind.net)
//

using System;
using System.Security.Cryptography;
using System.Text;

namespace Meshwork.Backend.Core
{
	public static class Encryption
	{
		private const int Pbkdf2Iterations = 100_000;
		private const int SaltSize = 16;
		private const string FormatPrefix = "v2:";
		private const string RoomKeyPrefix = "v3:";
		private static readonly byte[] RoomMasterInfo = Encoding.UTF8.GetBytes("meshwork-chatroom-master-v3");
		private static readonly byte[] RoomMessageInfo = Encoding.UTF8.GetBytes("meshwork-chatroom-msg-v3");

		public static byte[] DeriveRoomMasterKey(string roomName, string password)
		{
			if (string.IsNullOrEmpty(password)) {
				throw new ArgumentException("Password cannot be empty.", nameof(password));
			}
			var nameSalt = SHA256.HashData(Encoding.UTF8.GetBytes("meshwork-room-salt:" + (roomName ?? string.Empty)));
			return Rfc2898DeriveBytes.Pbkdf2(
				Encoding.UTF8.GetBytes(password),
				nameSalt,
				Pbkdf2Iterations,
				HashAlgorithmName.SHA256,
				CryptoIdentity.SymmetricKeySize);
		}

		public static string ComputeProtectedRoomId(string roomName, byte[] masterKey)
		{
			var data = Encoding.UTF8.GetBytes("meshwork-room-id:" + (roomName ?? string.Empty));
			var mac = HMACSHA256.HashData(masterKey, data);
			return Convert.ToHexString(mac);
		}

		public static string EncryptWithMasterKey(byte[] masterKey, string text, byte[] contextSalt)
		{
			if (masterKey == null || masterKey.Length != CryptoIdentity.SymmetricKeySize) {
				throw new ArgumentException("Invalid room master key.", nameof(masterKey));
			}
			var msgSalt = RandomNumberGenerator.GetBytes(SaltSize);
			var msgKey = CryptoIdentity.DeriveKeyHkdf(masterKey, msgSalt, RoomMessageInfo, CryptoIdentity.SymmetricKeySize);
			var nonce = RandomNumberGenerator.GetBytes(CryptoIdentity.NonceSize);
			var plaintext = Encoding.UTF8.GetBytes(text ?? string.Empty);
			var ciphertext = CryptoIdentity.EncryptChaChaPoly(msgKey, nonce, plaintext, contextSalt);

			var combined = new byte[SaltSize + CryptoIdentity.NonceSize + ciphertext.Length];
			Buffer.BlockCopy(msgSalt, 0, combined, 0, SaltSize);
			Buffer.BlockCopy(nonce, 0, combined, SaltSize, CryptoIdentity.NonceSize);
			Buffer.BlockCopy(ciphertext, 0, combined, SaltSize + CryptoIdentity.NonceSize, ciphertext.Length);

			return RoomKeyPrefix + Convert.ToBase64String(combined);
		}

		public static string DecryptWithMasterKey(byte[] masterKey, string text, byte[] contextSalt)
		{
			if (masterKey == null || masterKey.Length != CryptoIdentity.SymmetricKeySize) {
				throw new UnableToDecryptException();
			}
			if (string.IsNullOrEmpty(text) || !text.StartsWith(RoomKeyPrefix, StringComparison.Ordinal)) {
				throw new UnableToDecryptException();
			}
			byte[] combined;
			try {
				combined = Convert.FromBase64String(text.Substring(RoomKeyPrefix.Length));
			} catch (FormatException) {
				throw new UnableToDecryptException();
			}
			if (combined.Length < SaltSize + CryptoIdentity.NonceSize + CryptoIdentity.TagSize) {
				throw new UnableToDecryptException();
			}

			var msgSalt = new byte[SaltSize];
			var nonce = new byte[CryptoIdentity.NonceSize];
			var ciphertext = new byte[combined.Length - SaltSize - CryptoIdentity.NonceSize];
			Buffer.BlockCopy(combined, 0, msgSalt, 0, SaltSize);
			Buffer.BlockCopy(combined, SaltSize, nonce, 0, CryptoIdentity.NonceSize);
			Buffer.BlockCopy(combined, SaltSize + CryptoIdentity.NonceSize, ciphertext, 0, ciphertext.Length);

			var msgKey = CryptoIdentity.DeriveKeyHkdf(masterKey, msgSalt, RoomMessageInfo, CryptoIdentity.SymmetricKeySize);
			var plaintext = CryptoIdentity.DecryptChaChaPoly(msgKey, nonce, ciphertext, contextSalt);
			return Encoding.UTF8.GetString(plaintext);
		}

		public static string PasswordEncrypt(string password, string text, byte[] contextSalt)
		{
			if (string.IsNullOrEmpty(password)) {
				throw new ArgumentException("Password cannot be empty.", nameof(password));
			}
			if (text == null) {
				throw new ArgumentNullException(nameof(text));
			}

			var randomSalt = RandomNumberGenerator.GetBytes(SaltSize);
			var key = DerivePasswordKey(password, randomSalt, contextSalt);
			var nonce = RandomNumberGenerator.GetBytes(CryptoIdentity.NonceSize);
			var plaintext = Encoding.UTF8.GetBytes(text);
			var ciphertext = CryptoIdentity.EncryptChaChaPoly(key, nonce, plaintext, contextSalt);

			var combined = new byte[SaltSize + CryptoIdentity.NonceSize + ciphertext.Length];
			Buffer.BlockCopy(randomSalt, 0, combined, 0, SaltSize);
			Buffer.BlockCopy(nonce, 0, combined, SaltSize, CryptoIdentity.NonceSize);
			Buffer.BlockCopy(ciphertext, 0, combined, SaltSize + CryptoIdentity.NonceSize, ciphertext.Length);

			return FormatPrefix + Convert.ToBase64String(combined);
		}

		public static string PasswordDecrypt(string password, string text, byte[] contextSalt)
		{
			if (string.IsNullOrEmpty(password)) {
				throw new ArgumentException("Password cannot be empty.", nameof(password));
			}
			if (string.IsNullOrEmpty(text) || !text.StartsWith(FormatPrefix, StringComparison.Ordinal)) {
				throw new UnableToDecryptException();
			}

			byte[] combined;
			try {
				combined = Convert.FromBase64String(text.Substring(FormatPrefix.Length));
			} catch (FormatException) {
				throw new UnableToDecryptException();
			}

			if (combined.Length < SaltSize + CryptoIdentity.NonceSize + CryptoIdentity.TagSize) {
				throw new UnableToDecryptException();
			}

			var randomSalt = new byte[SaltSize];
			var nonce = new byte[CryptoIdentity.NonceSize];
			var ciphertext = new byte[combined.Length - SaltSize - CryptoIdentity.NonceSize];

			Buffer.BlockCopy(combined, 0, randomSalt, 0, SaltSize);
			Buffer.BlockCopy(combined, SaltSize, nonce, 0, CryptoIdentity.NonceSize);
			Buffer.BlockCopy(combined, SaltSize + CryptoIdentity.NonceSize, ciphertext, 0, ciphertext.Length);

			var key = DerivePasswordKey(password, randomSalt, contextSalt);
			var plaintext = CryptoIdentity.DecryptChaChaPoly(key, nonce, ciphertext, contextSalt);
			return Encoding.UTF8.GetString(plaintext);
		}

		private static byte[] DerivePasswordKey(string password, byte[] randomSalt, byte[] contextSalt)
		{
			var effectiveSalt = new byte[randomSalt.Length + (contextSalt?.Length ?? 0)];
			Buffer.BlockCopy(randomSalt, 0, effectiveSalt, 0, randomSalt.Length);
			if (contextSalt != null && contextSalt.Length > 0) {
				Buffer.BlockCopy(contextSalt, 0, effectiveSalt, randomSalt.Length, contextSalt.Length);
			}

			return Rfc2898DeriveBytes.Pbkdf2(
				Encoding.UTF8.GetBytes(password),
				effectiveSalt,
				Pbkdf2Iterations,
				HashAlgorithmName.SHA256,
				CryptoIdentity.SymmetricKeySize);
		}
	}
}
