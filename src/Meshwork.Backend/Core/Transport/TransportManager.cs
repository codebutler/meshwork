//
// TransportManager.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2006-2008 FileFind.net (http://filefind.net)
//

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Meshwork.Backend.Core.Transport
{
	public delegate void TransportEventHandler(ITransport transport);

	public class TransportManager
	{
		public event TransportEventHandler NewTransportAdded;
		public event TransportEventHandler TransportRemoved;
		public event TransportErrorEventHandler TransportError;

		private readonly List<ITransport> transports = new List<ITransport>();
		private readonly Dictionary<Type, string> friendlyNames = new Dictionary<Type, string>();
		private readonly Dictionary<ITransport, TransportCallback> connectCallbacks = new Dictionary<ITransport, TransportCallback>();
		private readonly object syncLock = new object();

		private readonly Core core;

		public TransportManager(Core core)
		{
			this.core = core;
			friendlyNames.Add(typeof(TcpTransport), "TCP");
		}

		public void RegisterFriendlyName(Type transportType, string friendlyName)
		{
			lock (syncLock) {
				friendlyNames[transportType] = friendlyName;
			}
		}

		public string GetFriendlyName(Type type)
		{
			lock (syncLock) {
				return friendlyNames.TryGetValue(type, out var name) ? name : type.Name;
			}
		}

		public ITransport[] Transports {
			get {
				lock (syncLock) {
					return transports.ToArray();
				}
			}
		}

		public int TransportCount {
			get {
				lock (syncLock) {
					return transports.Count;
				}
			}
		}

		public void Add(ITransport transport)
		{
			Add(transport, null);
		}

		internal void Add(ITransport transport, TransportCallback connectCallback)
		{
			try {
				transport.Encryptor ??= new AESTransportEncryptor(transport.Incoming);

				lock (syncLock) {
					if (!transports.Contains(transport)) {
						transports.Add(transport);
						transport.Disconnected += OnTransportDisconnected;
					}
				}

				NewTransportAdded?.Invoke(transport);
				LoggingService.LogInfo($"Transport {transport} added");

				if (transport.Incoming) {
					if (connectCallback != null) {
						throw new ArgumentException("You can only specify a ConnectCallback for outgoing connections!");
					}

					_ = HandleIncomingTransportAsync(transport);
				} else {
					if (connectCallback == null) {
						throw new ArgumentNullException(nameof(connectCallback));
					}

					lock (syncLock) {
						connectCallbacks[transport] = connectCallback;
					}

					LoggingService.LogInfo("Transport {0} connecting...", transport);
					transport.Connect(OnConnected);
				}
			} catch (Exception ex) {
				CleanupTransportEntry(transport);
				transport.Disconnect(ex);
				RaiseTransportError(transport, ex);
			}
		}

		private async Task HandleIncomingTransportAsync(ITransport transport)
		{
			try {
				if (transport.Encryptor != null) {
					var ourKeyx = transport.Encryptor.CreateKeyExchange();
					transport.Send(ourKeyx, 0, ourKeyx.Length);

					var remoteKeyx = new byte[transport.Encryptor.KeyExchangeLength];
					var received = await transport.ReceiveAsync(remoteKeyx, 0, remoteKeyx.Length).ConfigureAwait(false);
					if (received != remoteKeyx.Length) {
						throw new Exception($"Incomplete key exchange received ({received}/{remoteKeyx.Length} bytes).");
					}

					transport.Encryptor.CompleteKeyExchange(remoteKeyx);
				}

				// Receive connection type (8B) + network ID (64B) inside an encrypted transport frame
				var headerFrame = await transport.ReceiveMessageAsync().ConfigureAwait(false);
				if (headerFrame == null || headerFrame.Length != 72) {
					throw new Exception($"Invalid encrypted transport prelude length ({headerFrame?.Length ?? 0} bytes).");
				}

				var connectionType = BinaryPrimitives.ReadUInt64LittleEndian(headerFrame.AsSpan(0, 8));
				var networkId = Convert.ToHexString(headerFrame, 8, 64);

				foreach (var network in core.Networks) {
					if (string.Equals(network.NetworkID, networkId, StringComparison.OrdinalIgnoreCase)) {
						transport.Network = network;
						break;
					}
				}

				if (transport.Network == null) {
					throw new Exception($"Unknown network: {networkId}.");
				}

				transport.ConnectionType = connectionType;

				if (connectionType == ConnectionType.NodeConnection) {
					var connection = new LocalNodeConnection(transport);
					transport.Operation = connection;
					transport.Network.AddConnection(connection);
					connection.Start();
				} else if (connectionType == ConnectionType.TransferConnection) {
					core.FileTransferManager.NewIncomingConnection(transport);
				} else {
					throw new Exception($"Unknown connection type: {connectionType}.");
				}
			} catch (Exception ex) {
				CleanupTransportEntry(transport);
				transport.Disconnect(ex);
				RaiseTransportError(transport, ex);
			}
		}

		private void OnTransportDisconnected(ITransport transport, Exception ex)
		{
			CleanupTransportEntry(transport);
		}

		private void CleanupTransportEntry(ITransport transport)
		{
			if (transport == null) {
				return;
			}

			bool removed;
			lock (syncLock) {
				transport.Disconnected -= OnTransportDisconnected;
				removed = transports.Remove(transport);
				connectCallbacks.Remove(transport);
			}

			if (removed) {
				TransportRemoved?.Invoke(transport);
				LoggingService.LogInfo("Transport {0} removed", transport);
			}
		}

		public void Remove(ITransport transport)
		{
			if (transport == null) {
				return;
			}
			CleanupTransportEntry(transport);
			transport.Disconnect();
		}

		private void OnConnected(ITransport transport)
		{
			_ = HandleOutgoingTransportConnectedAsync(transport);
		}

		private async Task HandleOutgoingTransportConnectedAsync(ITransport transport)
		{
			try {
				LoggingService.LogInfo("Transport {0} connected.", transport);

				if (transport.Encryptor != null) {
					var ourKeyx = transport.Encryptor.CreateKeyExchange();
					transport.Send(ourKeyx, 0, ourKeyx.Length);

					var remoteKeyx = new byte[transport.Encryptor.KeyExchangeLength];
					var received = await transport.ReceiveAsync(remoteKeyx, 0, remoteKeyx.Length).ConfigureAwait(false);
					if (received != remoteKeyx.Length) {
						throw new Exception($"Incomplete key exchange received ({received}/{remoteKeyx.Length} bytes).");
					}

					transport.Encryptor.CompleteKeyExchange(remoteKeyx);
				}

				// Send connection type (8B) + network ID (64B) inside an encrypted transport frame
				var prelude = new byte[72];
				BinaryPrimitives.WriteUInt64LittleEndian(prelude.AsSpan(0, 8), transport.ConnectionType);
				var networkId = Common.Utils.SHA512(transport.Network.NetworkName);
				Buffer.BlockCopy(networkId, 0, prelude, 8, 64);
				transport.SendMessage(prelude);

				TransportCallback callback = null;
				lock (syncLock) {
					if (connectCallbacks.TryGetValue(transport, out callback)) {
						connectCallbacks.Remove(transport);
					}
				}
				callback?.Invoke(transport);
			} catch (Exception ex) {
				CleanupTransportEntry(transport);
				transport.Disconnect(ex);
				RaiseTransportError(transport, ex);
			}
		}

		private void RaiseTransportError(ITransport transport, Exception ex)
		{
			if (ex != null) {
				LoggingService.LogError("Transport disconnected with error.", ex);
			} else {
				LoggingService.LogError("Transport disconnected.");
			}

			TransportError?.Invoke(transport, ex);
		}
	}
}
