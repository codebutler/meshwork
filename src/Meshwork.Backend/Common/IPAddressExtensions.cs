using System;
using System.Net;

namespace Meshwork.Common
{
	public static class IPAddressExtensions
	{
		public static IPAddress GetNetworkAddress(this IPAddress address, IPAddress subnetMask)
		{
			var ipAddressBytes = address.GetAddressBytes();
			var subnetMaskBytes = subnetMask.GetAddressBytes();

			if (ipAddressBytes.Length != subnetMaskBytes.Length) {
				throw new ArgumentException("Lengths of IP address and subnet mask do not match.");
			}

			var networkAddress = new byte[ipAddressBytes.Length];
			for (var i = 0; i < networkAddress.Length; i++) {
				networkAddress[i] = (byte)(ipAddressBytes[i] & subnetMaskBytes[i]);
			}
			return new IPAddress(networkAddress);
		}

		public static bool IsInSameSubnet(this IPAddress address2, IPAddress address, IPAddress subnetMask)
		{
			var network1 = address.GetNetworkAddress(subnetMask);
			var network2 = address2.GetNetworkAddress(subnetMask);
			return network1.Equals(network2);
		}
	}
}
