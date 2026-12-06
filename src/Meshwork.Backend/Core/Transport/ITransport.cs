//
// ITransport.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2006-2008 FileFind.net (http://filefind.net)
//

using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Meshwork.Backend.Core.Transport
{
	public delegate void TransportCallback(ITransport transport);
	public delegate void TransportErrorEventHandler(ITransport transport, Exception ex);

	public interface ITransport
	{
		int Send(byte[] buffer);
		int Send(byte[] buffer, int offset, int size);
		int Receive(byte[] buffer);
		int Receive(byte[] buffer, int offset, int size);
		Task<int> ReceiveAsync(byte[] buffer, int offset, int size, CancellationToken ct = default);

		IAsyncResult BeginSend(byte[] buffer, int offset, int size, AsyncCallback callback, object state);
		IAsyncResult BeginReceive(byte[] buffer, int offset, int size, AsyncCallback callback, object state);

		int EndSend(IAsyncResult asyncResult);
		int EndReceive(IAsyncResult asyncResult);

		void SendMessage(byte[] buffer);
		byte[] ReceiveMessage();

		Task SendMessageAsync(byte[] buffer, CancellationToken ct = default);
		Task<byte[]> ReceiveMessageAsync(CancellationToken ct = default);

		IAsyncResult BeginSendMessage(byte[] buffer, AsyncCallback callback, object state);
		IAsyncResult BeginReceiveMessage(AsyncCallback callback, object state);

		void EndSendMessage(IAsyncResult asyncResult);
		byte[] EndReceiveMessage(IAsyncResult asyncResult);

		void Connect(TransportCallback callback);

		void Disconnect();
		void Disconnect(Exception ex);

		event TransportEventHandler Connected;
		event TransportErrorEventHandler Disconnected;

		ITransportEncryptor Encryptor { get; set; }

		Network Network { get; set; }

		ulong ConnectionType { get; set; }

		bool Incoming { get; }

		EndPoint RemoteEndPoint { get; }

		TransportState State { get; }

		IMeshworkOperation Operation { get; set; }
	}
}
