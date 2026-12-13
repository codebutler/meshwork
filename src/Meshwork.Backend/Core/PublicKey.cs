//
// PublicKey.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2006 FileFind.net (http://filefind.net)
//

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Meshwork.Common.Serialization;

namespace Meshwork.Backend.Core
{
	public class PublicKey
	{
		public const string BEGIN_LINE = "-----BEGIN MESHWORK PUBLIC KEY BLOCK-----";
		public const string END_LINE = "-----END MESHWORK PUBLIC KEY BLOCK-----";
		public const string InviteUriPrefix = "meshwork://invite/";

		private static byte[] ComputeCrc24(byte[] data)
		{
			uint crc = 0xB704CE;
			foreach (var b in data) {
				crc ^= (uint)b << 16;
				for (int i = 0; i < 8; i++) {
					crc <<= 1;
					if ((crc & 0x1000000) != 0) {
						crc ^= 0x1864CFB;
					}
				}
			}
			crc &= 0xFFFFFF;
			return [(byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
		}

		public static PublicKey ParseInviteOrArmored(string input)
		{
			if (string.IsNullOrWhiteSpace(input)) {
				throw new ArgumentException("Key input cannot be empty.", nameof(input));
			}

			var trimmed = input.Trim();
			if (trimmed.StartsWith(InviteUriPrefix, StringComparison.OrdinalIgnoreCase)) {
				return ParseInviteUri(trimmed);
			}
			return Parse(trimmed);
		}

		public static PublicKey ParseInviteUri(string uriString)
		{
			if (string.IsNullOrWhiteSpace(uriString)) {
				throw new ArgumentException("Invite URI cannot be empty.", nameof(uriString));
			}

			var trimmed = uriString.Trim();
			if (!trimmed.StartsWith(InviteUriPrefix, StringComparison.OrdinalIgnoreCase)) {
				throw new FormatException("Not a valid meshwork://invite/ URI.");
			}

			var payloadPart = trimmed.Substring(InviteUriPrefix.Length);
			var queryIndex = payloadPart.IndexOf('?');
			if (queryIndex >= 0) {
				payloadPart = payloadPart.Substring(0, queryIndex);
			}
			payloadPart = payloadPart.TrimEnd('/');

			var base64 = payloadPart.Replace('-', '+').Replace('_', '/');
			switch (base64.Length % 4) {
				case 2: base64 += "=="; break;
				case 3: base64 += "="; break;
			}

			var json = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
			var invite = Json.Deserialize<InvitePayload>(json);
			if (invite == null || string.IsNullOrWhiteSpace(invite.Key)) {
				throw new FormatException("Invite URI payload is missing a public key.");
			}

			return new PublicKey(invite.Nickname ?? "Peer", invite.Key) {
				NetworkName = invite.Network,
				EndpointHint = invite.Endpoint
			};
		}

		public static PublicKey Parse(string armoredText)
		{
			var headers = new Dictionary<string, string>();
			string line = null;
			string crc = null;
			var data = new StringBuilder();
			var state = ParseState.Start;
			using (var reader = new StringReader(armoredText)) {
				while ((line = reader.ReadLine()) != null) {
					line = line.Trim();
					switch (state) {
					case ParseState.Start:
						if (line != BEGIN_LINE)
							goto done;
						state = ParseState.Header;
						break;
					case ParseState.Header:
						if (line == string.Empty)
							state = ParseState.Body;
						else {
							var i = line.IndexOf(": ", StringComparison.Ordinal);
							if (i <= 0)
								goto done;
							var name = line.Substring(0, i).Trim();
							var val = line.Substring(i + 2).Trim();
							headers[name] = val;
						}
						break;
					case ParseState.Body:
						var match = Regex.Match(line, "^=(....)$");
						if (match.Success) {
							crc = match.Groups[1].Captures[0].Value;
							state = ParseState.End;
						} else if (line == END_LINE) {
							state = ParseState.End;
						} else {
							data.Append(line);
						}
						break;
					case ParseState.End:
						goto done;
					}
				}
			}
			done:

			if (state != ParseState.End)
				throw new Exception($"Malformed/missing {Enum.GetName(typeof(ParseState), state)?.ToLower()}");

			if (string.IsNullOrEmpty(crc))
				throw new Exception("Missing checksum");

			byte[] dataBytes;
			string dataString;
			try {
				dataBytes = Convert.FromBase64String(data.ToString());
				dataString = Encoding.UTF8.GetString(dataBytes);
				dataBytes = Encoding.UTF8.GetBytes(dataString);
			} catch (Exception) {
				throw new Exception("Invalid key data");
			}

			byte[] expectedHash;
			byte[] actualHash;
			try {
				expectedHash = Convert.FromBase64String(crc);
				actualHash = ComputeCrc24(dataBytes);
			} catch (Exception) {
				throw new Exception("Invalid checksum");
			}

			if (!expectedHash.SequenceEqual(actualHash)) {
				throw new Exception("Checksum does not match");
			}

			var nick = headers.TryGetValue("Nickname", out var nicknameValue) ? nicknameValue : "Peer";
			var key = new PublicKey(nick, dataString);
			if (headers.TryGetValue("Network", out var netName)) {
				key.NetworkName = netName;
			}
			if (headers.TryGetValue("Endpoint", out var endpoint)) {
				key.EndpointHint = endpoint;
			}
			return key;
		}

		public PublicKey()
		{
		}

		public PublicKey(string nickName, string key)
		{
			Nickname = nickName;
			Key = key?.Trim();
		}

		public string Nickname { get; set; }

		public string Key { get; set; }

		public string NetworkName { get; set; }

		public string EndpointHint { get; set; }

		public string Fingerprint {
			get {
				if (CryptoIdentity.IsValidNodeId(Key)) {
					return Key.ToUpperInvariant();
				}
				throw new FormatException("Invalid Ed25519 public key (expected 64-character hex NodeID).");
			}
		}

		public byte[] GetPublicKeyBytes()
		{
			return Convert.FromHexString(Fingerprint);
		}

		public string ToInviteUri(string networkName = null, string endpointHint = null)
		{
			var payload = new InvitePayload {
				Nickname = Nickname,
				Key = Fingerprint,
				Network = networkName ?? NetworkName,
				Endpoint = endpointHint ?? EndpointHint
			};
			var json = Json.Serialize(payload);
			var base64Url = Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
				.TrimEnd('=')
				.Replace('+', '-')
				.Replace('/', '_');
			return InviteUriPrefix + base64Url;
		}

		public string ToArmoredString()
		{
			var keyText = Fingerprint;
			var keyBytes = Encoding.UTF8.GetBytes(keyText);
			var builder = new StringBuilder();
			builder.AppendLine(BEGIN_LINE);
			builder.AppendLine($"Nickname: {Nickname}");
			if (!string.IsNullOrEmpty(NetworkName)) {
				builder.AppendLine($"Network: {NetworkName}");
			}
			if (!string.IsNullOrEmpty(EndpointHint)) {
				builder.AppendLine($"Endpoint: {EndpointHint}");
			}
			builder.AppendLine();
			builder.AppendLine(Common.Utils.AddLineBreaks(Convert.ToBase64String(keyBytes)));
			builder.Append("=");
			builder.AppendLine(Convert.ToBase64String(ComputeCrc24(keyBytes)));
			builder.AppendLine(END_LINE);
			return builder.ToString();
		}

		private sealed class InvitePayload
		{
			public string Nickname { get; set; }
			public string Key { get; set; }
			public string Network { get; set; }
			public string Endpoint { get; set; }
		}

		private enum ParseState
		{
			Start,
			Header,
			Body,
			End
		}
	}
}
