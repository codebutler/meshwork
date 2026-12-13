using System;
using System.Net;

namespace Meshwork.Common
{
	public static class IPv6Util
	{
		public static string GetNetworkPrefix(int prefixLength, IPAddress address)
		{
			var bytes = address.GetAddressBytes();
			var prefix = "";
			for (var y = 0; y < (prefixLength / 8); y += 2) {
				if (y > 0) prefix += ":";
				prefix += Convert.ToHexString(bytes, y, 2);
			}

			for (var y = (prefixLength / 8); y < bytes.Length; y += 2) {
				prefix += ":0000";
			}

			prefix += "/" + prefixLength;
			return prefix.ToLowerInvariant();
		}
	}
}
