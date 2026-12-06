//
// Message.cs: Represents a Meshwork binary wire message
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2005 FileFind.net (http://filefind.net)
//

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Common.Serialization;

namespace Meshwork.Backend.Core
{
	public class Message
	{
		public const byte Magic0 = (byte)'M';
		public const byte Magic1 = (byte)'W';
		public const byte WireVersion = 0x03;
		public const byte DefaultTtl = 16;
		public const int HeaderSize = 110;
		public const int MaxPayloadSize = 4 * 1024 * 1024;
		public const int MinPacketSize = HeaderSize + CryptoIdentity.SignatureSize; // 174 bytes
		public const long MaxClockSkewSeconds = 600; // 10-minute replay freshness window

		private const byte FlagEncrypted = 0x01;
		private const byte FlagCompressed = 0x02;

		private static byte[] BuildAad(byte[] packetHeader)
		{
			// Bind Magic, WireVersion [0..3) + Flags..E2ENonce [4..106) (everything except mutable TTL at index 3 and PayloadLength)
			var aad = new byte[3 + 102];
			Buffer.BlockCopy(packetHeader, 0, aad, 0, 3);
			Buffer.BlockCopy(packetHeader, 4, aad, 3, 102);
			return aad;
		}

		private readonly Network network;
		private byte[] data;

		private byte ttl = DefaultTtl;
		private byte flags;
		private string from;
		private string to = Network.BroadcastNodeID;
		private MessageType type;
		private string id;
		private ulong timestamp;
		private object content;

		private Message(Network network, byte[] rawData, out string messageFrom)
		{
			if (network == null) {
				throw new ArgumentNullException(nameof(network));
			}
			if (rawData == null) {
				throw new ArgumentNullException(nameof(rawData));
			}
			if (rawData.Length < MinPacketSize) {
				throw new FormatException($"Message too short ({rawData.Length} bytes; min {MinPacketSize}).");
			}

			this.network = network;
			data = (byte[])rawData.Clone();

			if (data[0] != Magic0 || data[1] != Magic1) {
				throw new FormatException("Invalid Meshwork packet magic.");
			}
			if (data[2] != WireVersion) {
				throw new FormatException($"Unsupported Meshwork wire version: {data[2]}.");
			}

			ttl = data[3];
			flags = data[4];
			type = (MessageType)data[5];

			var idBytes = data.AsSpan(6, 16);
			id = new Guid(idBytes).ToString();

			timestamp = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(22, 8));

			var fromBytes = data.AsSpan(30, 32).ToArray();
			from = Convert.ToHexString(fromBytes);
			messageFrom = from;

			var toBytes = data.AsSpan(62, 32);
			to = Convert.ToHexString(toBytes);

			var e2eNonce = data.AsSpan(94, 12).ToArray();
			var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(106, 4));
			if (payloadLength < 0 || payloadLength > MaxPayloadSize) {
				throw new FormatException($"Invalid payload length: {payloadLength}.");
			}

			var expectedLength = HeaderSize + payloadLength + CryptoIdentity.SignatureSize;
			if (data.Length != expectedLength) {
				throw new Exception($"Message size mismatch! Content length should be {payloadLength}, total length was {data.Length}, expected {expectedLength}");
			}

			// Verify Ed25519 signature over [0..3] + [4..110+N] (excludes mutable TTL byte at index 3 and trailing 64B signature)
			var signedInputLength = 3 + (HeaderSize + payloadLength - 4);
			var signedInput = new byte[signedInputLength];
			Buffer.BlockCopy(data, 0, signedInput, 0, 3);
			Buffer.BlockCopy(data, 4, signedInput, 3, HeaderSize + payloadLength - 4);

			var signature = data.AsSpan(HeaderSize + payloadLength, CryptoIdentity.SignatureSize).ToArray();
			if (!CryptoIdentity.Verify(fromBytes, signedInput, signature)) {
				throw new InvalidSignatureException();
			}

			// Enforce replay freshness window on signed Timestamp
			if (timestamp > 0) {
				var now = Common.Utils.GetUnixTimestamp();
				var skew = now >= timestamp ? now - timestamp : timestamp - now;
				if (skew > (ulong)MaxClockSkewSeconds) {
					throw new FormatException($"Message timestamp outside freshness window (skew {skew}s > {MaxClockSkewSeconds}s).");
				}
			}

			// Deserialize payload only if addressed to us or broadcast
			if (to == network.Core.MyNodeID || to == Network.BroadcastNodeID) {
				var payloadBytes = new byte[payloadLength];
				Buffer.BlockCopy(data, HeaderSize, payloadBytes, 0, payloadLength);

				var isEncrypted = (flags & FlagEncrypted) != 0;
				var isCompressed = (flags & FlagCompressed) != 0;

				if (TypeIsEncrypted(type) && !isEncrypted) {
					throw new UnableToDecryptException();
				}

				if (isEncrypted) {
					var peerNodeId = from != network.Core.MyNodeID ? from : to;
					if (!network.TryGetNode(peerNodeId, out var peerNode)) {
						throw new UnableToDecryptException();
					}
					var aad = BuildAad(data);
					payloadBytes = peerNode.DecryptSessionData(payloadBytes, e2eNonce, aad);
				}

				if (MessageTypeToType.TryGetValue(type, out var targetType)) {
					content = MeshworkSerializer.Deserialize(payloadBytes, targetType, isCompressed);
				}
			}
		}

		public static Message Parse(Network network, byte[] data, out string messageFrom)
		{
			return new Message(network, data, out messageFrom);
		}

		public Message(Network network, MessageType type)
		{
			this.network = network ?? throw new ArgumentNullException(nameof(network));
			from = network.LocalNode.NodeID;
			this.type = type;
			id = network.CreateMessageID();
			timestamp = Common.Utils.GetUnixTimestamp();
		}

		public byte TTL {
			get => ttl;
			set {
				ttl = value;
				if (data != null) {
					data[3] = ttl;
				}
			}
		}

		public bool DecrementTtl()
		{
			if (ttl <= 1) {
				return false;
			}
			TTL = (byte)(ttl - 1);
			return true;
		}

		public string From {
			get => from;
			set {
				if (data != null)
					throw new InvalidOperationException("Message has already been signed");
				if (!CryptoIdentity.IsValidNodeId(value))
					throw new ArgumentException("Invalid NodeID: " + value, nameof(value));
				from = value.ToUpperInvariant();
			}
		}

		public string To {
			get => to ?? Network.BroadcastNodeID;
			set {
				if (data != null)
					throw new InvalidOperationException("Message has already been signed");
				if (value == null)
					throw new ArgumentNullException(nameof(value));
				if (value != Network.BroadcastNodeID && !CryptoIdentity.IsValidNodeId(value))
					throw new ArgumentException("Invalid destination NodeID: " + value, nameof(value));
				to = value.ToUpperInvariant();
			}
		}

		public MessageType Type {
			get => type;
			set {
				if (data != null)
					throw new InvalidOperationException("Message has already been signed");
				type = value;
			}
		}

		public string MessageID {
			get => id;
			set {
				if (data != null)
					throw new InvalidOperationException("Message has already been signed");
				if (!Guid.TryParse(value, out _))
					throw new InvalidOperationException("MessageID must be a valid GUID.");
				id = value;
			}
		}

		public ulong Timestamp {
			get => timestamp;
			set {
				if (data != null)
					throw new InvalidOperationException("Message has already been signed");
				timestamp = value;
			}
		}

		public object Content {
			get => content;
			set {
				if (data != null)
					throw new InvalidOperationException("Message has already been signed");
				content = value;
			}
		}

		public byte[] GetAssembledData()
		{
			if (data != null) {
				data[3] = ttl;
				return data;
			}

			if (!MessageTypeToType.TryGetValue(type, out var serializedType)) {
				throw new InvalidOperationException($"No payload type registered for message type {type}.");
			}

			var rawPayload = MeshworkSerializer.Serialize(content, serializedType, compress: false);
			var useCompression = false;
			var payloadBytes = rawPayload;
			if (rawPayload.Length >= 64) {
				var compressedPayload = MeshworkSerializer.Serialize(content, serializedType, compress: true);
				if (compressedPayload.Length < rawPayload.Length) {
					useCompression = true;
					payloadBytes = compressedPayload;
				}
			}

			var encrypt = TypeIsEncrypted(type);
			byte packetFlags = 0;
			if (encrypt) packetFlags |= FlagEncrypted;
			if (useCompression) packetFlags |= FlagCompressed;
			flags = packetFlags;

			Node targetNode = null;
			if (encrypt && !network.TryGetNode(To, out targetNode)) {
				throw new Exception($"Target node {To} not found for encrypted message {type}.");
			}

			var e2eNonce = encrypt ? targetNode.NextE2ENonce() : new byte[CryptoIdentity.NonceSize];

			// Write fixed header [0..106] first so header fields can serve as AEAD Associated Data
			var headerPrefix = new byte[HeaderSize];
			headerPrefix[0] = Magic0;
			headerPrefix[1] = Magic1;
			headerPrefix[2] = WireVersion;
			headerPrefix[3] = ttl;
			headerPrefix[4] = flags;
			headerPrefix[5] = (byte)type;

			var guidBytes = Guid.Parse(id).ToByteArray();
			Buffer.BlockCopy(guidBytes, 0, headerPrefix, 6, 16);
			BinaryPrimitives.WriteUInt64LittleEndian(headerPrefix.AsSpan(22, 8), timestamp);

			var fromBytes = Convert.FromHexString(from);
			var toBytes = Convert.FromHexString(To);
			Buffer.BlockCopy(fromBytes, 0, headerPrefix, 30, 32);
			Buffer.BlockCopy(toBytes, 0, headerPrefix, 62, 32);
			Buffer.BlockCopy(e2eNonce, 0, headerPrefix, 94, 12);

			if (encrypt) {
				var aad = BuildAad(headerPrefix);
				payloadBytes = targetNode.EncryptSessionData(payloadBytes, e2eNonce, aad);
			}

			if (payloadBytes.Length > MaxPayloadSize) {
				throw new InvalidOperationException($"Payload size {payloadBytes.Length} exceeds max {MaxPayloadSize}.");
			}

			BinaryPrimitives.WriteInt32LittleEndian(headerPrefix.AsSpan(106, 4), payloadBytes.Length);

			var packet = new byte[HeaderSize + payloadBytes.Length + CryptoIdentity.SignatureSize];
			Buffer.BlockCopy(headerPrefix, 0, packet, 0, HeaderSize);
			Buffer.BlockCopy(payloadBytes, 0, packet, HeaderSize, payloadBytes.Length);

			var signedInputLength = 3 + (HeaderSize + payloadBytes.Length - 4);
			var signedInput = new byte[signedInputLength];
			Buffer.BlockCopy(packet, 0, signedInput, 0, 3);
			Buffer.BlockCopy(packet, 4, signedInput, 3, HeaderSize + payloadBytes.Length - 4);

			var signature = network.Core.Identity.Sign(signedInput);
			Buffer.BlockCopy(signature, 0, packet, HeaderSize + payloadBytes.Length, CryptoIdentity.SignatureSize);

			data = packet;
			return data;
		}

		public string ToDebugJson()
		{
			if (content != null) {
				return Json.Serialize(content, indented: true);
			}
			return "{}";
		}

		public static readonly Dictionary<MessageType, Type> MessageTypeToType = new Dictionary<MessageType, Type> {
			{ MessageType.Auth, typeof(AuthInfo) },
			{ MessageType.AuthReply, typeof(AuthInfo) },
			{ MessageType.PrivateMessage, typeof(string) },
			{ MessageType.ChatroomMessage, typeof(ChatMessage) },
			{ MessageType.MyInfo, typeof(NodeInfo) },
			{ MessageType.Ready, typeof(string) },
			{ MessageType.JoinChat, typeof(ChatAction) },
			{ MessageType.LeaveChat, typeof(ChatAction) },
			{ MessageType.ConnectionDown, typeof(ConnectionInfo) },
			{ MessageType.Ping, typeof(ulong) },
			{ MessageType.Pong, typeof(ulong) },
			{ MessageType.RequestDirListing, typeof(string) },
			{ MessageType.RespondDirListing, typeof(SharedDirectoryInfo) },
			{ MessageType.Ack, typeof(string) },
			{ MessageType.SearchResult, typeof(SearchResultInfo) },
			{ MessageType.SearchRequest, typeof(SearchRequestInfo) },
			{ MessageType.RequestFile, typeof(RequestFileInfo) },
			{ MessageType.NonCriticalError, typeof(IMeshworkError) },
			{ MessageType.CriticalError, typeof(IMeshworkError) },
			{ MessageType.RequestInfo, typeof(string) },
			{ MessageType.RequestKey, typeof(string) },
			{ MessageType.MyKey, typeof(KeyInfo) },
			{ MessageType.ChatInvite, typeof(ChatInviteInfo) },
			{ MessageType.AddMemo, typeof(MemoInfo) },
			{ MessageType.DeleteMemo, typeof(string) },
			{ MessageType.Hello, typeof(HelloInfo) },
			{ MessageType.NewSessionKey, typeof(byte[]) },
			{ MessageType.FileDetails, typeof(SharedFileListing) },
			{ MessageType.TransportConnect, typeof(string) },
			{ MessageType.TransportData, typeof(TransportDataInfo) },
			{ MessageType.RequestAvatar, typeof(string) },
			{ MessageType.Avatar, typeof(byte[]) },
			{ MessageType.Test, typeof(string) },
			{ MessageType.RequestFileDetails, typeof(string) },
			{ MessageType.RequestFileChunk, typeof(RequestFileChunkInfo) },
			{ MessageType.FileChunkData, typeof(FileChunkDataInfo) }
		};

		public static bool TypeIsEncrypted(MessageType type)
		{
			if (Network.InsecureMessageTypes.Contains(type) ||
			    Network.LocalOnlyMessageTypes.Contains(type) ||
			    Network.UnencryptedMessageTypes.Contains(type)) {
				return false;
			}
			return true;
		}
	}

	public enum MessageType : byte
	{
		Auth = 0x00,
		AuthReply = 0x01,
		PrivateMessage = 0x02,
		ChatroomMessage = 0x03,
		MyInfo = 0x04,
		Ready = 0x05,
		JoinChat = 0x06,
		LeaveChat = 0x07,
		ConnectionDown = 0x08,
		Ping = 0x09,
		Pong = 0x0A,
		RequestDirListing = 0x0B,
		RespondDirListing = 0x0C,
		Ack = 0x0D,
		SearchResult = 0x0E,
		SearchRequest = 0x0F,
		RequestFile = 0x10,
		NonCriticalError = 0x11,
		CriticalError = 0x12,
		RequestInfo = 0x13,
		RequestKey = 0x14,
		MyKey = 0x15,
		ChatInvite = 0x16,
		AddMemo = 0x18,
		DeleteMemo = 0x19,
		Hello = 0x1A,
		NewSessionKey = 0x1B,
		FileDetails = 0x1C,
		TransportConnect = 0x1D,
		TransportData = 0x1E,
		RequestAvatar = 0x21,
		Avatar = 0x22,
		Test = 0x23,
		RequestFileDetails = 0x24,
		RequestFileChunk = 0x25,
		FileChunkData = 0x26
	}
}
