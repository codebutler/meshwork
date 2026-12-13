using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Meshwork.Common
{
	public static class Utils
	{
		public static ulong GetUnixTimestamp()
		{
			return (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		}

		public static long GetUnixTimestampMs()
		{
			return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		}

		public static bool SupportsIPv6 {
			get {
				try {
					using var tmp = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
					return true;
				} catch {
					return false;
				}
			}
		}

		public static byte[] SHA256(byte[] bytesIn)
		{
			return System.Security.Cryptography.SHA256.HashData(bytesIn);
		}

		public static byte[] SHA256(string stringIn)
		{
			return System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(stringIn));
		}

		public static string SHA256Str(byte[] bytesIn)
		{
			return Convert.ToHexString(SHA256(bytesIn));
		}

		public static string SHA256Str(string stringIn)
		{
			return Convert.ToHexString(SHA256(stringIn));
		}

		public static byte[] SHA512(string stringIn)
		{
			return System.Security.Cryptography.SHA512.HashData(Encoding.UTF8.GetBytes(stringIn));
		}

		public static string SHA512Str(string stringIn)
		{
			return Convert.ToHexString(SHA512(stringIn));
		}

		public static string SHA512Str(byte[] bytesIn)
		{
			return Convert.ToHexString(System.Security.Cryptography.SHA512.HashData(bytesIn));
		}

		public static string AddLineBreaks(string strIn)
		{
			var sb = new StringBuilder();
			for (var i = 0; i < strIn.Length; i += 65) {
				if (i + 65 <= strIn.Length) {
					sb.Append(strIn, i, 65).Append(Environment.NewLine);
				} else {
					sb.Append(strIn, i, strIn.Length - i);
				}
			}
			return sb.ToString();
		}

		public static bool IsInternalIP(IPAddress address)
		{
			if (address.AddressFamily == AddressFamily.InterNetwork) {
				var bytes = address.GetAddressBytes();
				return bytes[0] == 10 ||
				       (bytes[0] == 192 && bytes[1] == 168) ||
				       (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
				       (bytes[0] == 169 && bytes[1] == 254);
			}
			if (address.AddressFamily == AddressFamily.InterNetworkV6) {
				return address.IsIPv6LinkLocal;
			}
			throw new ArgumentException("address must be IPv4 or IPv6");
		}

		public static string FormatBytes(decimal bytes)
		{
			if (bytes >= 1099511627776)
				return Math.Round(bytes / 1024 / 1024 / 1024 / 1024, 2) + " TB";
			if (bytes >= 1073741824)
				return Math.Round(bytes / 1024 / 1024 / 1024, 2) + " GB";
			if (bytes >= 1048576)
				return Math.Round(bytes / 1024 / 1024, 2) + " MB";
			if (bytes >= 1024)
				return Math.Round(bytes / 1024, 2) + " KB";
			if (bytes < 1024)
				return bytes + " Bytes";
			return "0 Bytes";
		}

		public static string FormatNumber(long number)
		{
			var nfi = new CultureInfo("en-US", false).NumberFormat;
			nfi.NumberDecimalDigits = 0;
			return number.ToString("N", nfi);
		}

		public static bool ParseSizeString(string str, out ulong num, out string unitName)
		{
			str = Regex.Replace(str, @"\s+", "");
			unitName = null;
			num = 0;

			var suffixes = new Dictionary<string, string> {
				["b"] = "bit",
				["B"] = "byte",
				["Kb"] = "kilobit",
				["KB"] = "kilobyte",
				["Mb"] = "megabit",
				["MB"] = "megabyte",
				["Gb"] = "gigabit",
				["GB"] = "gigabyte",
				["mb"] = "megabyte",
				["m"] = "megabyte",
				["M"] = "megabyte",
				["k"] = "kilobyte",
				["K"] = "kilobyte",
				["kb"] = "kilobyte",
				["gb"] = "gigabyte",
				["G"] = "gigabyte",
				["g"] = "gigabyte"
			};

			var match = Regex.Match(str, @"^(\d+)([A-Za-z]+)$");
			if (match.Success) {
				if (ulong.TryParse(match.Groups[1].Captures[0].Value.Trim(), out num)) {
					unitName = match.Groups[2].Captures[0].Value.Trim();
				}
			} else {
				match = Regex.Match(str, @"^(\d+)$");
				if (match.Success && ulong.TryParse(match.Groups[1].Captures[0].Value, out num)) {
					unitName = "mb";
				}
			}

			if (unitName != null && suffixes.TryGetValue(unitName, out var normalized)) {
				unitName = normalized;
				return true;
			}

			unitName = null;
			return false;
		}

		public static bool ValidateSizeStr(string str)
		{
			return ParseSizeString(str, out _, out _);
		}

		public static ulong SizeStringToBytes(string str)
		{
			if (ParseSizeString(str, out var num, out var unitName)) {
				return unitName switch {
					"byte" => num,
					"kilobyte" => num * 1024,
					"megabyte" => num * 1048576,
					"gigabyte" => num * 1073741824,
					_ => 0
				};
			}
			return 0;
		}
	}
}
