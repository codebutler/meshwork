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
				transport.Encryptor ??= new AESTransportEncryptor();

				lock (syncLock) {
					if (!transports.Contains(transport)) {
						transports.Add(transport);
					}
				}

				NewTransportAdded?.Invoke(transport);
				LoggingService.LogInfo($"Transport {transport} added");

				if (transport.Incoming) {
					if (connectCallback != null) {
						throw new ArgumentException("You can only specify a ConnectCallback for outgoing connections!");
					}

					if (transport.Encryptor != null) {
						var ourKeyx = transport.Encryptor.CreateKeyExchange();
						transport.Send(ourKeyx, 0, ourKeyx.Length);

						var remoteKeyx = new byte[transport.Encryptor.KeyExchangeLength];
						var received = transport.Receive(remoteKeyx, 0, remoteKeyx.Length);
						if (received != remoteKeyx.Length) {
							throw new Exception($"Incomplete key exchange received ({received}/{remoteKeyx.Length} bytes).");
						}

						transport.Encryptor.CompleteKeyExchange(remoteKeyx);
					}

					// Receive connection type (8 bytes)
					var connTypeBuf = new byte[8];
					if (transport.Receive(connTypeBuf, 0, 8) != 8) {
						throw new Exception("Failed to read connection type.");
					}
					var connectionType = BinaryPrimitives.ReadUInt64LittleEndian(connTypeBuf);

					// Receive network ID (64 bytes SHA-512)
					var networkIdBuf = new byte[64];
					if (transport.Receive(networkIdBuf, 0, 64) != 64) {
						throw new Exception("Failed to read network ID.");
					}
					var networkId = Convert.ToHexString(networkIdBuf);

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
				transport.Disconnect(ex);
				RaiseTransportError(transport, ex);
			}
		}

		public void Remove(ITransport transport)
		{
			transport.Disconnect();

			lock (syncLock) {
				transports.Remove(transport);
				connectCallbacks.Remove(transport);
			}

			TransportRemoved?.Invoke(transport);
			LoggingService.LogInfo("Transport {0} removed", transport);
		}

		private void OnConnected(ITransport transport)
		{
			try {
				LoggingService.LogInfo("Transport {0} connected.", transport);

				if (transport.Encryptor != null) {
					var ourKeyx = transport.Encryptor.CreateKeyExchange();
					transport.Send(ourKeyx, 0, ourKeyx.Length);

					var remoteKeyx = new byte[transport.Encryptor.KeyExchangeLength];
					var received = transport.Receive(remoteKeyx, 0, remoteKeyx.Length);
					if (received != remoteKeyx.Length) {
						throw new Exception($"Incomplete key exchange received ({received}/{remoteKeyx.Length} bytes).");
					}

					transport.Encryptor.CompleteKeyExchange(remoteKeyx);
				}

				var connectionType = new byte[8];
				BinaryPrimitives.WriteUInt64LittleEndian(connectionType, transport.ConnectionType);
				transport.Send(connectionType, 0, connectionType.Length);

				var networkId = Common.Utils.SHA512(transport.Network.NetworkName);
				transport.Send(networkId, 0, networkId.Length);

				TransportCallback callback = null;
				lock (syncLock) {
					if (connectCallbacks.TryGetValue(transport, out callback)) {
						connectCallbacks.Remove(transport);
					}
				}
				callback?.Invoke(transport);
			} catch (Exception ex) {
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
