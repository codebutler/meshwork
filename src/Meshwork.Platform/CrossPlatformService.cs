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

                    var index = 0;
                    try {
                        if (ni.Supports(NetworkInterfaceComponent.IPv4)) {
                            index = props.GetIPv4Properties()?.Index ?? 0;
                        } else if (ni.Supports(NetworkInterfaceComponent.IPv6)) {
                            index = props.GetIPv6Properties()?.Index ?? 0;
                        }
                    } catch {
                        index = 0;
                    }

                    foreach (var ua in props.UnicastAddresses) {
                        if (ua.Address == null || IPAddress.IsLoopback(ua.Address)) {
                            continue;
                        }

                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork) {
                            var mask = ua.IPv4Mask;
                            if (mask == null || mask.Equals(IPAddress.Any)) {
                                mask = IPAddress.Parse("255.255.255.0");
                            }
                            result.Add(new InterfaceAddress(index, ni.Name, ua.Address, mask));
                        } else if (ua.Address.AddressFamily == AddressFamily.InterNetworkV6) {
                            var prefixLength = ua.PrefixLength > 0 ? ua.PrefixLength : 64;
                            result.Add(new InterfaceAddress(index, ni.Name, ua.Address, prefixLength));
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
