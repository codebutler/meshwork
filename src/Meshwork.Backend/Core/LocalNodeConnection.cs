//
// LocalNodeConnection.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2006 FileFind.net (http://filefind.net)
//

using System;
using System.Net;
using System.Threading;
using System.Timers;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Core.Transport;
using Meshwork.Common.Serialization;
using Timer = System.Timers.Timer;

namespace Meshwork.Backend.Core
{
	public delegate void LocalNodeConnectionEventHandler(LocalNodeConnection connection);
	public delegate void LocalNodeConnectionErrorEventHandler(LocalNodeConnection connection, Exception ex);

	public class LocalNodeConnection : INodeConnection, IMeshworkOperation
	{
		private TrustedNodeInfo remoteNodeInfo;
		private Node thisNodeRemote;
		private bool readySent;
		private bool authVerified;
		private byte[] expectedAuthChallenge;

		private Timer pingTimer;
		private Timer timeoutTimer;

		private DateTime pingSent;
		private double latency;

		private readonly ITransport transport;
		private ConnectionState connectionState;

		internal bool AuthVerified {
			get => authVerified;
			set => authVerified = value;
		}

		internal byte[] ExpectedAuthChallenge {
			get => expectedAuthChallenge;
			set => expectedAuthChallenge = value;
		}

		internal byte[] TransportTranscriptHash => (transport.Encryptor as AESTransportEncryptor)?.TranscriptHash;

		public ConnectionState ConnectionState {
			get => connectionState;
			set => connectionState = value;
		}

		public string RemoteAddress {
			get {
				var ep = transport.RemoteEndPoint;
				if (ep is IPEndPoint ipEp) {
					return ipEp.Address.ToString();
				}
				return ep?.ToString() ?? "unknown";
			}
		}

		public bool Incoming => transport.Incoming;

		public ITransport Transport => transport;

		public bool ReadySent => readySent;

		public double Latency {
			get => latency;
			internal set => latency = value;
		}

		public Node NodeLocal {
			get => transport.Network.LocalNode;
			set => throw new InvalidOperationException("You cannot set this property.");
		}

		public TrustedNodeInfo RemoteNodeInfo => remoteNodeInfo;

		public Node NodeRemote {
			get => thisNodeRemote;
			set => thisNodeRemote = value;
		}

		public LocalNodeConnection(ITransport transport)
		{
			if (transport == null) {
				throw new ArgumentNullException(nameof(transport));
			}

			if (transport.Network == null) {
				throw new ArgumentException("transport.Network cannot be null");
			}

			this.transport = transport;
			transport.Connected += OnTransportConnected;
			transport.Disconnected += OnTransportDisconnected;
			Construct();
		}

		private void Construct()
		{
			// Ping every 30 seconds
			pingTimer = new Timer(30000);
			pingTimer.Enabled = false;
			pingTimer.AutoReset = false;
			pingTimer.Elapsed += PingTimerElapsed;

			// Timeout if no pong after a minute
			timeoutTimer = new Timer(60000);
			timeoutTimer.Enabled = false;
			timeoutTimer.AutoReset = false;
			timeoutTimer.Elapsed += TimeOutTimerElapsed;
		}

		internal void SendMessage(Message message)
		{
			if (connectionState == ConnectionState.Disconnected) {
				throw new InvalidOperationException("Not connected");
			}

			if (message.From == transport.Network.LocalNode.NodeID &&
			    message.To != Network.BroadcastNodeID &&
			    !Network.InsecureMessageTypes.Contains(message.Type)) {
				if (!transport.Network.TrustedNodes.ContainsKey(message.To)) {
					throw new Exception("You cannot send messages to untrusted nodes." +
					                    Environment.NewLine + "   Type: " + message.Type +
					                    Environment.NewLine + "   From: " + message.From +
					                    Environment.NewLine + "   To: " + message.To +
					                    Environment.NewLine + "   MessageID: " + message.MessageID);
				}
			}

			var info = new SentMessageInfo {
				Connection = this,
				Message = message
			};

			var messageBytes = message.GetAssembledData();
			transport.BeginSendMessage(messageBytes, MessageSent, info);

			LoggingService.LogDebug("SEND: " + message.Type + " -> " + message.To);

			transport.Network.Core.RaiseMessageSent(info);
		}

		private void MessageSent(IAsyncResult asyncResult)
		{
			try {
				transport.EndSendMessage(asyncResult);

				var info = (SentMessageInfo)asyncResult.AsyncState;
				info.Sent = true;
			} catch (Exception ex) {
				if (connectionState != ConnectionState.Disconnected) {
					Disconnect(ex);
				} else {
					LoggingService.LogWarning("Tried to send a message after being disconnected");
				}
			}
		}

		public void Start()
		{
			ReceiveMessage();

			if (!transport.Incoming) {
				SendMessage(transport.Network.MessageBuilder.CreateMyKeyMessage(null));
			}
		}

		private void ReceiveMessage()
		{
			transport.BeginReceiveMessage(ReceivedMessage, null);
		}

		private void OnTransportConnected(ITransport t)
		{
			ConnectionConnected?.Invoke(this);
		}

		private void OnTransportDisconnected(ITransport t, Exception ex)
		{
			Disconnect(ex);
		}

		public void Disconnect()
		{
			Disconnect(null);
		}

		public void Disconnect(Exception ex)
		{
			try {
				if (connectionState == ConnectionState.Disconnected) {
					return;
				}

				LoggingService.LogDebug("Local Node Connection Disconnect.");

				pingTimer?.Stop();
				timeoutTimer?.Stop();
				pingTimer?.Dispose();
				timeoutTimer?.Dispose();
				pingTimer = null;
				timeoutTimer = null;

				connectionState = ConnectionState.Disconnected;
				transport.Connected -= OnTransportConnected;
				transport.Disconnected -= OnTransportDisconnected;
				transport.Disconnect();

				transport.Network.RemoveConnection(this);

				if (ex != null) {
					LoggingService.LogError("Error in connection with " + RemoteAddress, ex);
					ConnectionError?.Invoke(this, ex);
				}

				LoggingService.LogInfo("Connection to {0} closed.", RemoteAddress);

				ConnectionClosed?.Invoke(this);

				transport.Network.Cleanup();

				if (NodeRemote != null) {
					transport.Network.SendBroadcast(
						transport.Network.MessageBuilder.CreateConnectionDownMessage(NodeLocal, NodeRemote),
						NodeRemote);
				}
			} catch (Exception exx) {
				LoggingService.LogError(exx);
			}
		}

		public event LocalNodeConnectionEventHandler ConnectionReady;
		public event LocalNodeConnectionEventHandler PongReceived;
		public event LocalNodeConnectionEventHandler ConnectionInfoChanged;
		public event LocalNodeConnectionEventHandler ConnectionClosed;
		public event LocalNodeConnectionEventHandler ConnectionConnected;
		public event LocalNodeConnectionErrorEventHandler ConnectionError;

		public void SendReady()
		{
			if (!readySent) {
				SendMessage(transport.Network.MessageBuilder.CreateReadyMessage(NodeRemote));
				readySent = true;
			} else {
				throw new Exception("`Ready' was already sent.");
			}
		}

		public void RaiseConnectionInfoChanged()
		{
			ConnectionInfoChanged?.Invoke(this);
		}

		internal void RaiseConnectionReady()
		{
			connectionState = ConnectionState.Ready;
			transport.Network.InvalidateRoutingTable();
			LoggingService.LogInfo("Connection to {0} is ready.", NodeRemote.NickName);
			ConnectionReady?.Invoke(this);
			Ping();
		}

		private void PingTimerElapsed(object o, ElapsedEventArgs args)
		{
			if (connectionState == ConnectionState.Ready) {
				try {
					Ping();
				} catch (InvalidOperationException) {
					// Disconnected concurrently
				} catch (Exception ex) {
					LoggingService.LogWarning("Ping send failed: {0}", ex.Message);
				}
			}
		}

		private void Ping()
		{
			if (connectionState != ConnectionState.Ready || NodeRemote == null) {
				return;
			}
			pingSent = DateTime.UtcNow;
			SendMessage(transport.Network.MessageBuilder.CreatePingMessage(NodeRemote, (ulong)pingSent.Ticks));
			timeoutTimer?.Start();
		}

		private void TimeOutTimerElapsed(object o, ElapsedEventArgs args)
		{
			Disconnect(new Exception("Ping Timeout"));
		}

		internal void ReceivedPong(ulong timestamp)
		{
			timeoutTimer.Stop();

			if (timestamp == (ulong)pingSent.Ticks) {
				var previousLatency = latency;
				latency = DateTime.UtcNow.Subtract(pingSent).TotalMilliseconds;
				if (previousLatency <= 0 || Math.Abs(latency - previousLatency) > Math.Max(5.0, previousLatency * 0.2)) {
					transport.Network.InvalidateRoutingTable();
				}
				PongReceived?.Invoke(this);
				if (connectionState == ConnectionState.Ready) {
					pingTimer.Start();
				}
			} else {
				Disconnect(new Exception("Invalid PONG received!"));
			}
		}

		private void ReceivedMessage(IAsyncResult result)
		{
			var shouldContinueReading = false;
			try {
				if (connectionState == ConnectionState.Disconnected) {
					LoggingService.LogWarning("LocalNodeConnection: Ignored message received after connection was closed.");
					return;
				}

				var messageData = transport.EndReceiveMessage(result);
				if (messageData == null) {
					return;
				}

				shouldContinueReading = true;

				Message message;
				string messageFrom = null;
				try {
					message = Message.Parse(transport.Network, messageData, out messageFrom);
				} catch (Exception parseEx) {
					// If this is a forwarded packet from a remote node (not our direct peer), drop it without killing our direct link
					if (remoteNodeInfo != null &&
					    !string.IsNullOrEmpty(messageFrom) &&
					    !string.Equals(messageFrom, remoteNodeInfo.NodeId, StringComparison.OrdinalIgnoreCase)) {
						LoggingService.LogWarning("Dropped invalid forwarded packet from {0}: {1}", messageFrom, parseEx.Message);
						return;
					}
					throw;
				}

				var info = new ReceivedMessageInfo {
					Connection = this,
					Message = message
				};
				transport.Network.Core.RaiseMessageReceived(info);

				if (remoteNodeInfo == null) {
					if (message.Type != MessageType.MyKey || !(message.Content is KeyInfo keyInfo)) {
						throw new Exception($"Expected MyKey handshake packet, got {message.Type}.");
					}

					var publicKey = new PublicKey(keyInfo.Info, keyInfo.Key);
					var nodeId = publicKey.Fingerprint;

					if (!string.Equals(nodeId, messageFrom, StringComparison.OrdinalIgnoreCase)) {
						throw new InvalidSignatureException();
					}

					if (string.Equals(nodeId, transport.Network.LocalNode.NodeID, StringComparison.OrdinalIgnoreCase)) {
						throw new Exception("You cannot connect to yourself!");
					}

					if (!transport.Network.TryGetTrustedNode(nodeId, out var existingTrusted)) {
						var acceptKey = transport.Network.RaiseReceivedKey(this, keyInfo);
						if (acceptKey) {
							var nick = string.IsNullOrWhiteSpace(keyInfo.Info) ? $"[{nodeId[..12]}]" : keyInfo.Info;
							var trustedNode = new TrustedNodeInfo(nick, nodeId, publicKey.Fingerprint);
							transport.Network.AddTrustedNode(trustedNode);
							transport.Network.Core.Settings.SyncNetworkInfoAndSave(transport.Network.Core);
							existingTrusted = trustedNode;
						} else {
							throw new ConnectNotTrustedException();
						}
					}

					if (!existingTrusted.AllowConnect) {
						throw new ConnectNotAllowedException(nodeId);
					}

					foreach (var connection in transport.Network.LocalConnections) {
						if (connection != this && connection.NodeRemote != null && connection.NodeRemote.NodeID == nodeId) {
							throw new Exception("Already connected!");
						}
					}

					remoteNodeInfo = existingTrusted;
					if (!transport.Network.TryGetNode(RemoteNodeInfo.NodeId, out var existingNode)) {
						existingNode = new Node(transport.Network, RemoteNodeInfo.NodeId) {
							NickName = string.IsNullOrWhiteSpace(RemoteNodeInfo.Identifier)
								? RemoteNodeInfo.NodeId[..12]
								: RemoteNodeInfo.Identifier,
							Verified = true
						};
						transport.Network.AddNode(existingNode);
					}
					NodeRemote = existingNode;

					if (transport.Incoming) {
						ConnectionState = ConnectionState.Authenticating;
						SendMessage(transport.Network.MessageBuilder.CreateMyKeyMessage(null));
					} else {
						ConnectionState = ConnectionState.Authenticating;
						RaiseConnectionInfoChanged();

						var m = transport.Network.MessageBuilder.CreateAuthMessage(this, RemoteNodeInfo);
						SendMessage(m);
					}
				} else {
					// Enforce strict handshake state machine before Ready
					if (connectionState != ConnectionState.Ready) {
						var allowedBeforeReady = message.Type == MessageType.Auth ||
						                         message.Type == MessageType.AuthReply ||
						                         message.Type == MessageType.CriticalError ||
						                         (message.Type == MessageType.Ready && authVerified);
						if (!allowedBeforeReady) {
							throw new Exception($"Unexpected {message.Type} before connection handshake completed.");
						}
					}

					transport.Network.ProcessMessage(info);
				}
			} catch (Exception ex) {
				shouldContinueReading = false;
				Disconnect(ex);
			} finally {
				if (shouldContinueReading && connectionState != ConnectionState.Disconnected) {
					ReceiveMessage();
				}
			}
		}
	}

	public class SentMessageInfo : MessageInfo
	{
		bool sent;

		public bool Sent {
			get => sent;
			set {
				sent = value;
				OnChanged();
			}
		}
	}

	public class ReceivedMessageInfo : MessageInfo
	{
	}

	public class MessageInfo
	{
		public LocalNodeConnection Connection;
		public Message Message;

		public event EventHandler Changed;

		public MessageInfo()
		{
		}

		public MessageInfo(Message message, LocalNodeConnection connection)
		{
			Message = message;
			Connection = connection;
		}

		protected void OnChanged()
		{
			Changed?.Invoke(this, EventArgs.Empty);
		}
	}
}
