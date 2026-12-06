//
// TcpListener.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2006 FileFind.net (http://filefind.net)
//

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Meshwork.Backend.Core.Transport
{
	public class TcpTransportListener : ITransportListener
	{
		private int port;
		private TcpListener listener;
		private CancellationTokenSource cts;
		private Task listenTask;
		private readonly Core core;

		public TcpTransportListener(Core core, int port)
		{
			this.core = core;
			this.port = port;
		}

		public int LocalPort {
			get {
				if (listener?.LocalEndpoint is IPEndPoint ep) {
					return ep.Port;
				}
				return port;
			}
		}

		public void StartListening()
		{
			if (listener != null) {
				throw new InvalidOperationException("Already started");
			}

			if (Common.Utils.SupportsIPv6) {
				listener = new TcpListener(IPAddress.IPv6Any, port);
				try {
					listener.Server.DualMode = true;
				} catch {
					// Fallback if dual mode is unsupported
				}
			} else {
				listener = new TcpListener(IPAddress.Any, port);
			}

			listener.Start();
			cts = new CancellationTokenSource();
			listenTask = Task.Run(() => ListenAsync(cts.Token));
		}

		public void StopListening()
		{
			try {
				cts?.Cancel();
			} catch {
				// Ignore
			}

			if (listener != null) {
				try {
					listener.Stop();
				} catch {
					// Ignore
				}
				listener = null;
			}

			try {
				listenTask?.Wait(TimeSpan.FromSeconds(2));
			} catch {
				// Ignore
			}

			cts?.Dispose();
			cts = null;
			listenTask = null;
		}

		public int Port {
			get => port;
			set {
				if (port == value) {
					return;
				}
				port = value;
				if (Listening) {
					StopListening();
					StartListening();
				}
			}
		}

		public bool Listening => listener != null;

		private async Task ListenAsync(CancellationToken ct)
		{
			try {
				while (!ct.IsCancellationRequested && listener != null) {
					var socket = await listener.AcceptSocketAsync(ct).ConfigureAwait(false);
					_ = Task.Run(() => {
						try {
							ITransport transport = new TcpTransport(core, socket);
							LoggingService.LogInfo("New incoming transport: {0}.", transport.ToString());
							core.TransportManager.Add(transport);
						} catch (Exception ex) {
							LoggingService.LogError(ex.ToString());
						}
					}, ct);
				}
			} catch (OperationCanceledException) {
				// Expected on StopListening()
			} catch (ObjectDisposedException) {
				// Expected on StopListening()
			} catch (SocketException) when (ct.IsCancellationRequested) {
				// Expected on StopListening()
			} catch (Exception ex) {
				LoggingService.LogError("Error in TcpTransportListener.ListenAsync()", ex);
			}
		}

		public override string ToString()
		{
			return $"TCP listener on port {LocalPort}";
		}
	}
}
