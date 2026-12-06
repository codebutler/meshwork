using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Meshwork.Platform
{
    public class CrossPlatformService : IPlatform
    {
        public InterfaceAddress[] GetInterfaceAddresses()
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

        public void SetProcessName(string name)
        {
            // No-op on modern cross-platform .NET
        }

        public string OSName {
            get {
                if (OperatingSystem.IsMacOS()) {
                    return "macOS";
                }
                if (OperatingSystem.IsWindows()) {
                    return "Windows";
                }
                if (OperatingSystem.IsLinux()) {
                    return "Linux";
                }
                if (OperatingSystem.IsBrowser()) {
                    return "Browser";
                }
                return RuntimeInformation.OSDescription;
            }
        }

        public string UserName {
            get {
                try {
                    return string.IsNullOrWhiteSpace(Environment.UserName) ? "meshwork" : Environment.UserName;
                } catch {
                    return "meshwork";
                }
            }
        }

        public string RealName => UserName;

        public string VersionInfo => RuntimeInformation.OSDescription;
    }
}
