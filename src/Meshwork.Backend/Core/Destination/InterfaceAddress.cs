using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Meshwork.Backend.Core.Destination
{
    public class InterfaceAddress
    {
        private readonly IPAddress subnetMask;

        public InterfaceAddress(int interfaceIndex, string name, IPAddress address, int prefixLength)
        {
            if (address.AddressFamily != AddressFamily.InterNetworkV6) {
                throw new ArgumentException("Must be IPv6", nameof(address));
            }

            InterfaceIndex = interfaceIndex;
            Name = name;
            Address = address;
            IPv6PrefixLength = prefixLength;
        }

        public InterfaceAddress(int interfaceIndex, string name, IPAddress address, IPAddress subnetMask)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) {
                throw new ArgumentException("Must be IPv4", nameof(address));
            }

            this.subnetMask = subnetMask ?? throw new ArgumentNullException(nameof(subnetMask));
            InterfaceIndex = interfaceIndex;
            Name = name;
            Address = address;
        }

        public string Name { get; }
        public IPAddress Address { get; }
        public int InterfaceIndex { get; }
        public int IPv6PrefixLength { get; }

        public IPAddress SubnetMask {
            get {
                if (Address.AddressFamily == AddressFamily.InterNetwork) {
                    return subnetMask;
                }
                throw new InvalidOperationException("Subnet mask not supported for this type of address");
            }
        }
    }

    public static class NetworkInterfaceHelper
    {
        public static InterfaceAddress[] GetInterfaceAddresses()
        {
            if (OperatingSystem.IsBrowser()) {
                return Array.Empty<InterfaceAddress>();
            }

            var result = new List<InterfaceAddress>();
            try {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces()) {
                    if (ni.OperationalStatus != OperationalStatus.Up) {
                        continue;
                    }

                    IPInterfaceProperties props;
                    try {
                        props = ni.GetIPProperties();
                    } catch {
                        continue;
                    }

                    var ipv4Index = 0;
                    var ipv6Index = 0;
                    try {
                        if (ni.Supports(NetworkInterfaceComponent.IPv4)) {
                            ipv4Index = props.GetIPv4Properties()?.Index ?? 0;
                        }
                    } catch {
                        ipv4Index = 0;
                    }
                    try {
                        if (ni.Supports(NetworkInterfaceComponent.IPv6)) {
                            ipv6Index = props.GetIPv6Properties()?.Index ?? 0;
                        }
                    } catch {
                        ipv6Index = 0;
                    }

                    foreach (var ua in props.UnicastAddresses) {
                        try {
                            if (ua.Address == null || IPAddress.IsLoopback(ua.Address)) {
                                continue;
                            }

                            if (ua.Address.AddressFamily == AddressFamily.InterNetwork) {
                                var mask = ua.IPv4Mask;
                                if (mask == null || mask.Equals(IPAddress.Any)) {
                                    continue;
                                }
                                result.Add(new InterfaceAddress(ipv4Index, ni.Name, ua.Address, mask));
                            } else if (ua.Address.AddressFamily == AddressFamily.InterNetworkV6) {
                                var prefixLength = ua.PrefixLength > 0 ? ua.PrefixLength : 64;
                                result.Add(new InterfaceAddress(ipv6Index, ni.Name, ua.Address, prefixLength));
                            }
                        } catch {
                            // Skip problematic individual virtual/tunnel addresses
                        }
                    }
                }
            } catch (PlatformNotSupportedException) {
                return Array.Empty<InterfaceAddress>();
            } catch (NetworkInformationException) {
                return Array.Empty<InterfaceAddress>();
            }

            return result.ToArray();
        }
    }
}
