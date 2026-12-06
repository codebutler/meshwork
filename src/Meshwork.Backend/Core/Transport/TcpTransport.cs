//
// TcpTransport.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2006-2008 FileFind.net (http://filefind.net)
//

using System;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Meshwork.Backend.Core.Transport
{
	public class TcpTransport : TransportBase
	{
		public static readonly int DefaultPort = 7332;

		private readonly Core core;
		private Socket socket;
		private readonly IPAddress address = IPAddress.Any;
		private readonly int port;
		private TransportCallback connectCallback;

		private readonly object sendLock = new object();
		private readonly object receiveLock = new object();
		private readonly object disconnectLock = new object();

		internal TcpTransport(Core core, Socket socket)
		{
			this.core = core;
			this.socket = socket;
			var ep = socket.RemoteEndPoint as IPEndPoint;
			address = ep?.Address ?? IPAddress.Any;
			port = ep?.Port ?? 0;
			incoming = true;
			transportState = TransportState.Connected;
			RaiseConnected();
		}

		public TcpTransport(IPAddress address, int port, ulong connectionType)
		{
			this.address = address;
			this.port = port;
			this.connectionType = connectionType;
			incoming = false;
			transportState = TransportState.Waiting;
		}

		public override void Connect(TransportCallback callback)
		{
			if (socket != null) {
				throw new InvalidOperationException("This socket is already connected.");
			}

			if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.None) || port == 0) {
				throw new Exception("Invalid IP Address/Port");
			}

			transportState = TransportState.Connecting;
			connectCallback = callback;

			var resolvedCore = core ?? Network?.Core;
			if (address.IsIPv6LinkLocal && resolvedCore != null && resolvedCore.Settings.IPv6LinkLocalInterfaceIndex >= 0) {
				address.ScopeId = resolvedCore.Settings.IPv6LinkLocalInterfaceIndex;
			}

			var remoteEndpoint = new IPEndPoint(address, port);
			socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
			socket.BeginConnect(remoteEndpoint, OnConnected, null);
		}

		public override int Send(byte[] buffer, int offset, int size)
		{
			lock (sendLock) {
				var s = socket;
				if (s == null) {
					throw new SocketException((int)SocketError.NotConnected);
				}

				var totalSent = 0;
				while (totalSent < size) {
					var sent = s.Send(buffer, offset + totalSent, size - totalSent, SocketFlags.None);
					if (sent == 0) {
						throw new Exception("No data was sent.");
					}
					totalSent += sent;
				}
				return totalSent;
			}
		}

		public override int Receive(byte[] buffer, int offset, int size)
		{
			if (size <= 0) {
				throw new ArgumentException("Cannot receive <= 0 bytes");
			}

			var totalReceived = 0;
			while (totalReceived < size) {
				var s = socket;
				if (s == null) {
					return 0;
				}

				int count;
				lock (receiveLock) {
					count = s.Receive(buffer, offset + totalReceived, size - totalReceived, SocketFlags.None);
				}

				if (count == 0) {
					Disconnect();
					return 0;
				}
				totalReceived += count;
			}
			return totalReceived;
		}

		public override EndPoint RemoteEndPoint {
			get {
				var s = socket;
				if (s != null && s.Connected) {
					try {
						return s.RemoteEndPoint;
					} catch {
						return new IPEndPoint(address, port);
					}
				}
				return new IPEndPoint(address, port);
			}
		}

		public override string ToString()
		{
			var builder = new StringBuilder();
			builder.Append("TCP/");
			builder.Append(Incoming ? "INCOMING/" : "OUTGOING/");

			var addr = address;
			var s = socket;
			if (s != null) {
				try {
					if (s.RemoteEndPoint is IPEndPoint ep) {
						addr = ep.Address;
					}
				} catch {
					// Ignore disposed socket
				}
			}

			if (addr.AddressFamily == AddressFamily.InterNetworkV6) {
				builder.Append('[').Append(addr).Append(']');
			} else {
				builder.Append(addr);
			}

			builder.Append(':').Append(port);
			return builder.ToString();
		}

		public override void Disconnect()
		{
			Disconnect(null);
		}

		public override void Disconnect(Exception ex)
		{
			lock (disconnectLock) {
				if (transportState == TransportState.Disconnected) {
					return;
				}

				transportState = TransportState.Disconnected;

				var s = socket;
				socket = null;
				if (s != null) {
					try {
						s.Close();
					} catch {
						// Ignore close errors
					}
				}
			}

			if (ex != null) {
				if (ex is SocketException) {
					LoggingService.LogInfo("Transport {0} disconnected ({1}).", ToString(), ex.Message);
				} else {
					LoggingService.LogInfo("Transport {0} disconnected with error: {1}", ToString(), ex.ToString());
				}
			} else {
				LoggingService.LogInfo("Transport {0} disconnected", ToString());
			}

			RaiseDisconnected(ex);
		}

		private void OnConnected(IAsyncResult result)
		{
			try {
				var s = socket;
				if (s == null) {
					return;
				}
				s.EndConnect(result);
				transportState = TransportState.Connected;
				RaiseConnected();
				connectCallback?.Invoke(this);
			} catch (Exception ex) {
				Disconnect(ex);
			}
		}
	}
}
