//
// Node.cs: A node on the network.
//
// Author:
//   Eric Butler <eric@filefind.net>
//
//   (C) 2005-2008 FileFind.net (http://filefind.net/)
//

using System;
using System.Collections.Generic;
using System.Text;
using Meshwork.Backend.Core.Destination;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Common.Serialization;
using Org.BouncyCastle.Crypto.Parameters;

namespace Meshwork.Backend.Core
{
	public class Node
	{
		private static readonly byte[] E2ELowToHighInfo = Encoding.UTF8.GetBytes("meshwork-e2e-v3-low-to-high");
		private static readonly byte[] E2EHighToLowInfo = Encoding.UTF8.GetBytes("meshwork-e2e-v3-high-to-low");

		private readonly object keyLock = new object();
		private X25519PrivateKeyParameters ephemeralPrivateKey;
		private byte[] sendSessionKeyBytes;
		private byte[] recvSessionKeyBytes;
		private ulong e2eSendCounter;

		string nickName = string.Empty;
		bool verified;
		long sharedFiles;
		long sharedBytes;

		public Node(Network network, string nodeId)
		{
			if (network == null) {
				throw new ArgumentNullException(nameof(network));
			}

			if (!CryptoIdentity.IsValidNodeId(nodeId)) {
				throw new ArgumentException("Invalid NodeID specified.", nameof(nodeId));
			}

			NodeID = nodeId.ToUpperInvariant();
			Network = network;

			ephemeralPrivateKey = CryptoIdentity.GenerateEphemeralKeyPair();

			if (NodeID != Network.Core.MyNodeID) {
				Directory = new NodeDirectory(Network.Core, this);
			}
		}

		[Obsolete]
		public Dictionary<string, object> Properties { get; } = new Dictionary<string, object>();

		public string NickName {
			get => nickName;
			internal set {
				if (string.IsNullOrEmpty(value)) {
					throw new ArgumentException("You must specify a nickname.");
				}
				nickName = value;
			}
		}

		public long AvatarSize { get; set; } = 0;

		public string Email { get; internal set; } = string.Empty;

		public string RealName { get; internal set; } = string.Empty;

		public long Files {
			get {
				if (NodeID == Network.Core.MyNodeID) {
					return Network.Core.FileSystem.YourTotalFiles;
				}
				return sharedFiles;
			}
			internal set {
				if (NodeID == Network.Core.MyNodeID) {
					throw new InvalidOperationException();
				}
				sharedFiles = value;
			}
		}

		public long Bytes {
			get {
				if (NodeID == Network.Core.MyNodeID) {
					return Network.Core.FileSystem.YourTotalBytes;
				}
				return sharedBytes;
			}
			internal set {
				if (NodeID == Network.Core.MyNodeID) {
					throw new InvalidOperationException();
				}
				sharedBytes = value;
			}
		}

		public NodeDirectory Directory { get; }

		public string ClientName { get; internal set; } = string.Empty;

		public string ClientVersion { get; internal set; } = string.Empty;

		public string OperatingSystem { get; internal set; } = string.Empty;

		public bool RemotelyUntrusted { get; internal set; } = false;

		/// <summary>
		/// MeshCore-inspired node role: desktop/daemon peers relay multi-hop traffic (true),
		/// while browser/leaf peers advertise false so Dijkstra avoids transiting through them unless no other path exists.
		/// </summary>
		public bool CanRelay { get; set; } = !System.OperatingSystem.IsBrowser();

		public bool SentKeyExchange { get; internal set; }

		public bool RemoteHasKey { get; internal set; }

		public bool LocalHasKey { get; private set; }

		public bool Verified {
			get {
				if (Network.Core.IsLocalNode(this))
					return true;
				return verified;
			}
			internal set => verified = value;
		}

		public string SessionKeyDataHash { get; internal set; } = string.Empty;

		public bool FinishedKeyExchange => RemoteHasKey && LocalHasKey;

		public string NodeID { get; }

		public TrustedNodeInfo GetTrustedNode()
		{
			if (Network.TrustedNodes.TryGetValue(NodeID, out var trustedNode)) {
				return trustedNode;
			}
			return null;
		}

		public string GetAmountSharedString()
		{
			return $"{Common.Utils.FormatNumber(Files)} Files ({Common.Utils.FormatBytes(Bytes)})";
		}

		public override string ToString()
		{
			return !string.IsNullOrEmpty(NickName) ? NickName : NodeID;
		}

		public Network Network { get; }

		public bool IsMe => NodeID == Network.Core.MyNodeID;

		public void CreateNewSessionKey()
		{
			byte[] keyExchange;
			lock (keyLock) {
				if (FinishedKeyExchange) {
					LoggingService.LogWarning("Why are we trying to CreateNewSessionKey for {0} when FinishedKeyExchange=True?", ToString());
					return;
				}
				if (SentKeyExchange) {
					return;
				}
				SentKeyExchange = true;
				ephemeralPrivateKey ??= CryptoIdentity.GenerateEphemeralKeyPair();
				keyExchange = ephemeralPrivateKey.GeneratePublicKey().GetEncoded();
			}

			try {
				LoggingService.LogInfo("Creating secure communication channel to {0}...", ToString());

				var m = Network.MessageBuilder.CreateNewSessionKeyMessage(this, keyExchange);
				var c = new AckMethod {
					MessageID = m.MessageID,
					ExpectedFromNodeId = NodeID,
					args = new object[] { this }
				};
				c.Method += Network.NewSessionKeyReady;
				Network.RegisterAckMethod(m.MessageID, c);
				Network.SendRoutedMessage(m);
			} catch (Exception) {
				LoggingService.LogError("Failed to create key exchange! Hopefully we will retry...");
				lock (keyLock) {
					SentKeyExchange = false;
				}
				throw;
			}
		}

		internal void DecryptKeyExchange(byte[] keyExchangeBytes)
		{
			if (keyExchangeBytes == null || keyExchangeBytes.Length != CryptoIdentity.KeyExchangePublicKeySize) {
				throw new ArgumentException($"Invalid X25519 public key length ({keyExchangeBytes?.Length ?? 0}).", nameof(keyExchangeBytes));
			}

			lock (keyLock) {
				ephemeralPrivateKey ??= CryptoIdentity.GenerateEphemeralKeyPair();
				var sharedSecret = CryptoIdentity.ComputeX25519SharedSecret(ephemeralPrivateKey, keyExchangeBytes);

				var myId = Network.Core.MyNodeID;
				var peerId = NodeID;
				var iAmLower = string.CompareOrdinal(myId, peerId) <= 0;
				var saltStr = iAmLower ? $"{myId}|{peerId}" : $"{peerId}|{myId}";
				var salt = Encoding.UTF8.GetBytes(saltStr);

				var lowToHigh = CryptoIdentity.DeriveKeyHkdf(sharedSecret, salt, E2ELowToHighInfo, CryptoIdentity.SymmetricKeySize);
				var highToLow = CryptoIdentity.DeriveKeyHkdf(sharedSecret, salt, E2EHighToLowInfo, CryptoIdentity.SymmetricKeySize);

				sendSessionKeyBytes = iAmLower ? lowToHigh : highToLow;
				recvSessionKeyBytes = iAmLower ? highToLow : lowToHigh;
				e2eSendCounter = 0;
				LocalHasKey = true;
			}
		}

		internal byte[] NextE2ENonce()
		{
			lock (keyLock) {
				var counter = ++e2eSendCounter;
				var nonce = new byte[CryptoIdentity.NonceSize];
				// First 4 random bytes + 8-byte monotonic counter -> collision-free even across session restarts
				var prefix = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4);
				Buffer.BlockCopy(prefix, 0, nonce, 0, 4);
				System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4, 8), counter);
				return nonce;
			}
		}

		public byte[] EncryptSessionData(byte[] plaintext, byte[] nonce12, byte[] associatedData)
		{
			byte[] key;
			lock (keyLock) {
				key = sendSessionKeyBytes;
			}
			if (key == null) {
				throw new InvalidOperationException("No E2E session key established for " + ToString());
			}
			return CryptoIdentity.EncryptChaChaPoly(key, nonce12, plaintext, associatedData);
		}

		public byte[] DecryptSessionData(byte[] ciphertextWithTag, byte[] nonce12, byte[] associatedData)
		{
			byte[] key;
			lock (keyLock) {
				key = recvSessionKeyBytes;
			}
			if (key == null) {
				throw new InvalidOperationException("No E2E session key established for " + ToString());
			}
			return CryptoIdentity.DecryptChaChaPoly(key, nonce12, ciphertextWithTag, associatedData);
		}

		public void ClearSessionKey()
		{
			lock (keyLock) {
				LocalHasKey = false;
				RemoteHasKey = false;
				SentKeyExchange = false;
				SessionKeyDataHash = string.Empty;
				sendSessionKeyBytes = null;
				recvSessionKeyBytes = null;
				e2eSendCounter = 0;
				ephemeralPrivateKey = CryptoIdentity.GenerateEphemeralKeyPair();

				sharedBytes = 0;
				sharedFiles = 0;
			}
		}

		public bool IsConnectedLocally {
			get {
				foreach (var connection in Network.Connections) {
					if (connection is LocalNodeConnection) {
						if (connection.NodeLocal == Network.LocalNode && connection.NodeRemote == this)
							return true;
						if (connection.NodeRemote == Network.LocalNode && connection.NodeLocal == this)
							return true;
					}
				}
				return false;
			}
		}

		internal INodeConnection[] GetConnections()
		{
			var result = new List<INodeConnection>();
			foreach (var connection in Network.Connections) {
				if (connection.NodeLocal == this || connection.NodeRemote == this) {
					result.Add(connection);
				}
			}
			return result.ToArray();
		}

		public IList<DestinationInfo> DestinationInfos {
			get {
				if (IsMe) {
					return Network.Core.DestinationManager.DestinationInfos;
				}
				return GetTrustedNode()?.DestinationInfos;
			}
		}

		[DontSerialize]
		public IDestination[] Destinations {
			get {
				if (IsMe) {
					return Network.Core.DestinationManager.Destinations;
				}
				return GetTrustedNode()?.GetDestinations(Network.Core);
			}
		}

		[DontSerialize]
		public IDestination FirstConnectableDestination {
			get {
				var destinations = ConnectableDestinations;
				return destinations.Length == 0 ? null : destinations[0];
			}
		}

		/// <summary>Get a list of destinations that we can connect to.</summary>
		[DontSerialize]
		public IDestination[] ConnectableDestinations => DestinationManager.GetConnectableDestinations(Destinations);
	}
}
