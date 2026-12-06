using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Meshwork.Library.Stun
{
	public class StunClient
	{
		static string stunServer = "stun.l.google.com:19302";
		public static string StunServer {
			get {
				return stunServer;
			}
			set {
				stunServer = value;
			}
		}

		public static IPAddress GetExternalAddress ()
		{
			return GetExternalAddressAsync().GetAwaiter().GetResult();
		}

		public static async Task<IPAddress> GetExternalAddressAsync (CancellationToken ct = default)
		{
			var host = stunServer;
			var port = 3478;
			var colonIndex = host.LastIndexOf(':');
			if (colonIndex > 0 && int.TryParse(host.Substring(colonIndex + 1), out var parsedPort)) {
				port = parsedPort;
				host = host.Substring(0, colonIndex);
			}

			using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

			var entry = await Dns.GetHostEntryAsync(host, timeoutCts.Token).ConfigureAwait(false);
			if (entry.AddressList.Length == 0) {
				throw new Exception($"Unable to resolve STUN server: {host}");
			}

			var endPoint = new IPEndPoint(entry.AddressList[0], port);
			using var client = new UdpClient(endPoint.AddressFamily);
			client.Connect(endPoint);

			var header = new MessageHeader {
				MessageType = MessageType.BindingRequest
			};

			var bytes = header.GetBytes();
			await client.SendAsync(bytes, timeoutCts.Token).ConfigureAwait(false);

			var result = await client.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
			header = new MessageHeader(result.Buffer);
			if (header.MessageType == MessageType.BindingResponse) {
				foreach (var attribute in header.MessageAttributes) {
					if (attribute is MappedAddressAttribute mapped) {
						return mapped.Address;
					}
				}
				throw new Exception("Response was missing Mapped-address!");
			}
			throw new Exception("Wrong response message!");
		}
	}
}
