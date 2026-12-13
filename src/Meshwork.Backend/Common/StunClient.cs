#nullable enable

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Meshwork.Common;

/// <summary>
/// Minimal RFC 5389 STUN Binding Request client supporting both
/// XOR-MAPPED-ADDRESS (0x0020) and legacy MAPPED-ADDRESS (0x0001).
/// </summary>
public static class StunClient
{
	private const ushort BindingRequest = 0x0001;
	private const ushort BindingSuccessResponse = 0x0101;
	private const uint MagicCookie = 0x2112A442;
	private const ushort AttrMappedAddress = 0x0001;
	private const ushort AttrXorMappedAddress = 0x0020;

	public static string StunServer { get; set; } = "stun.l.google.com:19302";

	public static async Task<IPAddress?> GetExternalAddressAsync(CancellationToken ct = default)
	{
		var host = StunServer;
		var port = 3478;
		var colonIndex = host.LastIndexOf(':');
		if (colonIndex > 0 && int.TryParse(host[(colonIndex + 1)..], out var parsedPort)) {
			port = parsedPort;
			host = host[..colonIndex];
		}

		using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

		var entry = await Dns.GetHostEntryAsync(host, timeoutCts.Token).ConfigureAwait(false);
		if (entry.AddressList.Length == 0) {
			return null;
		}

		var endPoint = new IPEndPoint(entry.AddressList[0], port);
		using var client = new UdpClient(endPoint.AddressFamily);
		client.Connect(endPoint);

		var request = BuildBindingRequest(out var transactionId);
		await client.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);

		var response = await client.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
		return ParseBindingResponse(response.Buffer, transactionId);
	}

	public static byte[] BuildBindingRequest(out byte[] transactionId)
	{
		transactionId = new byte[12];
		RandomNumberGenerator.Fill(transactionId);

		var packet = new byte[20];
		BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), BindingRequest);
		BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0);
		BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), MagicCookie);
		transactionId.CopyTo(packet, 8);
		return packet;
	}

	public static IPAddress? ParseBindingResponse(ReadOnlySpan<byte> buffer, ReadOnlySpan<byte> expectedTransactionId)
	{
		if (buffer.Length < 20) {
			return null;
		}

		var msgType = BinaryPrimitives.ReadUInt16BigEndian(buffer[..2]);
		var msgLength = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(2, 2));
		var cookie = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(4, 4));
		if (msgType != BindingSuccessResponse || cookie != MagicCookie) {
			return null;
		}
		if (!buffer.Slice(8, 12).SequenceEqual(expectedTransactionId)) {
			return null;
		}

		IPAddress? fallbackMapped = null;
		var offset = 20;
		var end = Math.Min(buffer.Length, 20 + msgLength);
		while (offset + 4 <= end) {
			var attrType = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(offset, 2));
			var attrLen = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(offset + 2, 2));
			offset += 4;
			if (offset + attrLen > end) {
				break;
			}

			var val = buffer.Slice(offset, attrLen);
			if (attrType == AttrXorMappedAddress && TryParseAddress(val, xor: true, buffer.Slice(4, 16), out var xorAddr)) {
				return xorAddr;
			}
			if (attrType == AttrMappedAddress && TryParseAddress(val, xor: false, default, out var mappedAddr)) {
				fallbackMapped = mappedAddr;
			}

			// STUN attributes are padded to 4-byte boundaries
			offset += (attrLen + 3) & ~3;
		}

		return fallbackMapped;
	}

	private static bool TryParseAddress(ReadOnlySpan<byte> val, bool xor, ReadOnlySpan<byte> xorMask, out IPAddress? address)
	{
		address = null;
		if (val.Length < 4) {
			return false;
		}

		var family = val[1];
		if (family == 0x01 && val.Length >= 8) {
			Span<byte> ipBytes = stackalloc byte[4];
			val.Slice(4, 4).CopyTo(ipBytes);
			if (xor) {
				for (int i = 0; i < 4; i++) {
					ipBytes[i] ^= xorMask[i];
				}
			}
			address = new IPAddress(ipBytes);
			return true;
		}
		if (family == 0x02 && val.Length >= 20) {
			Span<byte> ipBytes = stackalloc byte[16];
			val.Slice(4, 16).CopyTo(ipBytes);
			if (xor) {
				for (int i = 0; i < 16; i++) {
					ipBytes[i] ^= xorMask[i];
				}
			}
			address = new IPAddress(ipBytes);
			return true;
		}
		return false;
	}
}
