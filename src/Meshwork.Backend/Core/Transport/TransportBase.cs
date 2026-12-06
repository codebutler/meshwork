//
// TransportBase.cs: Handles stuff common to all transport implementations.
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2006-2008 FileFind.net (http://filefind.net)
//

using System;
using System.Buffers.Binary;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Meshwork.Backend.Core.Transport
{
	public abstract class TransportBase : ITransport
	{
		public const int MaxFrameSize = 4 * 1024 * 1024; // 4 MB

		private IMeshworkOperation operation;
		private Network network;
		private ITransportEncryptor encryptor;
		private readonly object receiveLock = new object();
		private readonly object sendMessageLock = new object();

		protected ulong connectionType;
		protected bool incoming;
		protected TransportState transportState;

		public abstract int Send(byte[] buffer, int offset, int size);
		public abstract int Receive(byte[] buffer, int offset, int size);

		public abstract void Connect(TransportCallback callback);

		public abstract void Disconnect();
		public abstract void Disconnect(Exception ex);

		public event TransportEventHandler Connected;
		public event TransportErrorEventHandler Disconnected;

		public IMeshworkOperation Operation {
			get => operation;
			set => operation = value;
		}

		public abstract EndPoint RemoteEndPoint { get; }

		public ulong ConnectionType {
			get => connectionType;
			set => connectionType = value;
		}

		public bool Incoming => incoming;

		public TransportState State {
			get {
				if (transportState == TransportState.Connected && encryptor != null && !encryptor.Ready) {
					return TransportState.Securing;
				}
				return transportState;
			}
		}

		public ITransportEncryptor Encryptor {
			get => encryptor;
			set => encryptor = value;
		}

		protected void RaiseConnected()
		{
			Connected?.Invoke(this);
		}

		protected void RaiseDisconnected(Exception ex)
		{
			Disconnected?.Invoke(this, ex);
		}

		public Network Network {
			get => network;
			set => network = value;
		}

		public int Send(byte[] buffer)
		{
			return Send(buffer, 0, buffer.Length);
		}

		public int Receive(byte[] buffer)
		{
			return Receive(buffer, 0, buffer.Length);
		}

		public void SendMessage(byte[] buffer)
		{
			if (buffer == null) {
				throw new ArgumentNullException(nameof(buffer));
			}
			if (buffer.Length > MaxFrameSize) {
				throw new ProtocolViolationException($"Outbound message size {buffer.Length} exceeds max frame size {MaxFrameSize}.");
			}

			lock (sendMessageLock) {
				if (encryptor != null) {
					buffer = encryptor.Encrypt(buffer);
				}

				if (buffer.Length > MaxFrameSize + 64) {
					throw new ProtocolViolationException($"Encrypted frame size {buffer.Length} exceeds max limit.");
				}

				var realBuffer = new byte[4 + buffer.Length];
				BinaryPrimitives.WriteInt32LittleEndian(realBuffer.AsSpan(0, 4), buffer.Length);
				Buffer.BlockCopy(buffer, 0, realBuffer, 4, buffer.Length);

				Send(realBuffer, 0, realBuffer.Length);
			}
		}

		public Task SendMessageAsync(byte[] buffer, CancellationToken ct = default)
		{
			return Task.Run(() => SendMessage(buffer), ct);
		}

		public byte[] ReceiveMessage()
		{
			try {
				lock (receiveLock) {
					var messageSizeBytes = new byte[4];
					var count = Receive(messageSizeBytes, 0, 4);
					if (count != 4) {
						if (count == 0) {
							return null;
						}
						throw new Exception($"Received wrong amount in message size! Got: {count}, Expected: 4");
					}

					var dataLength = BinaryPrimitives.ReadInt32LittleEndian(messageSizeBytes);
					if (dataLength <= 0 || dataLength > MaxFrameSize + 64) {
						throw new ProtocolViolationException($"Invalid transport frame size: {dataLength} (max {MaxFrameSize}).");
					}

					var messageBytes = new byte[dataLength];
					count = Receive(messageBytes, 0, dataLength);
					if (count != dataLength) {
						throw new Exception($"Received wrong amount! Got: {count}, Expected: {dataLength}");
					}

					if (encryptor != null) {
						messageBytes = encryptor.Decrypt(messageBytes);
					}

					return messageBytes;
				}
			} catch (Exception ex) {
				Disconnect(ex);
				return null;
			}
		}

		public Task<byte[]> ReceiveMessageAsync(CancellationToken ct = default)
		{
			return Task.Run(() => ReceiveMessage(), ct);
		}

		public IAsyncResult BeginReceive(byte[] buffer, int offset, int size, AsyncCallback callback, object state)
		{
			return ToApm(Task.Run(() => Receive(buffer, offset, size)), callback, state);
		}

		public int EndReceive(IAsyncResult asyncResult)
		{
			return ((Task<int>)asyncResult).GetAwaiter().GetResult();
		}

		public IAsyncResult BeginSend(byte[] buffer, int offset, int size, AsyncCallback callback, object state)
		{
			return ToApm(Task.Run(() => Send(buffer, offset, size)), callback, state);
		}

		public int EndSend(IAsyncResult asyncResult)
		{
			return ((Task<int>)asyncResult).GetAwaiter().GetResult();
		}

		public IAsyncResult BeginSendMessage(byte[] buffer, AsyncCallback callback, object state)
		{
			if (buffer == null) {
				throw new ArgumentNullException(nameof(buffer));
			}
			return ToApm(Task.Run(() => SendMessage(buffer)), callback, state);
		}

		public void EndSendMessage(IAsyncResult asyncResult)
		{
			((Task)asyncResult).GetAwaiter().GetResult();
		}

		public IAsyncResult BeginReceiveMessage(AsyncCallback callback, object state)
		{
			return ToApm(Task.Run(() => ReceiveMessage()), callback, state);
		}

		public byte[] EndReceiveMessage(IAsyncResult asyncResult)
		{
			return ((Task<byte[]>)asyncResult).GetAwaiter().GetResult();
		}

		private static Task ToApm(Task task, AsyncCallback callback, object state)
		{
			var tcs = new TaskCompletionSource<object>(state);
			task.ContinueWith(t => {
				if (t.IsFaulted && t.Exception != null) {
					tcs.TrySetException(t.Exception.InnerExceptions);
				} else if (t.IsCanceled) {
					tcs.TrySetCanceled();
				} else {
					tcs.TrySetResult(null);
				}
				callback?.Invoke(tcs.Task);
			}, TaskScheduler.Default);
			return tcs.Task;
		}

		private static Task<T> ToApm<T>(Task<T> task, AsyncCallback callback, object state)
		{
			var tcs = new TaskCompletionSource<T>(state);
			task.ContinueWith(t => {
				if (t.IsFaulted && t.Exception != null) {
					tcs.TrySetException(t.Exception.InnerExceptions);
				} else if (t.IsCanceled) {
					tcs.TrySetCanceled();
				} else {
					tcs.TrySetResult(t.Result);
				}
				callback?.Invoke(tcs.Task);
			}, TaskScheduler.Default);
			return tcs.Task;
		}
	}
}
