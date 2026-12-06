// TODO: Check to see if we arent SendReady-ing in too many places...

//
// MessageProcessor.cs: Processes incoming messages
//
// Author:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2005 FileFind.net (http://filefind.net)
//

using System;
using System.Collections.Generic;
using System.Text;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileTransfer;

namespace Meshwork.Backend.Core
{
	internal class MessageProcessor
	{
	    private readonly Dictionary<int, DateTime> SeenSearchRequests = new Dictionary<int, DateTime>();

		Network network;
		internal MessageProcessor (Network network)
		{
			this.network = network;
		}

		internal void ProcessHelloMessage (Node messageFrom, HelloInfo hello)
		{
			messageFrom.NickName = hello.MyNickName;
			network.AppendNetworkState (new NetworkState(hello));
		}

		internal void ProcessPingMessage (Node messageFrom, ulong timestamp)
		{
			network.SendPong(messageFrom, timestamp);
		}
 	
		internal void ProcessRequestAvatarMessage (Node node)
		{
			network.SendAvatar(node);
		}

		internal void ProcessAvatarMessage (Node node, byte[] avatarData)
		{
			network.RaiseReceivedAvatar(node, avatarData);
		}
 
	/*	internal void ProcessPongMessage (Node messageFrom, ulong timestamp)
		{*/
			//TODO: Pinging/ponging is a total mess
		/*	if (timestamp == messageFrom.TimeOfLastPing) {
				messageFrom.PingTime = DateTime.Now.Subtract(messageFrom.TimeOfLastPing).Milliseconds;
				messageFrom.RaisePongReceived(messageFrom.PingTime);
				//messageFrom.TimeOfLastPing = null;
			} else {
				// TODO: Do something?
			}*/
		// }

		/*
		internal void ProcessAuthMessage (LocalNodeConnection connection, Node messageFrom, AuthInfo info)
		{
			ProcessAuthMessage (connection, messageFrom, info, false);
		}
		*/

		internal void ProcessAuthMessage (LocalNodeConnection connection, Node messageFrom, AuthInfo c, bool isReply)
		{
			if (c.NetworkName != network.NetworkName) {
				var error = new InvalidNetworkNameError(c.NetworkName, network.NetworkName);
				network.SendCriticalError (messageFrom, error);
				throw error.ToException();
			}

			if (c.ProtocolVersion != Core.ProtocolVersion) {
				var e = new VersionMismatchError (c.ProtocolVersion.ToString());
				network.SendCriticalError (messageFrom, e);
				throw new VersionMismatchError().ToException();
			}

			// Verify Ed25519-signed Auth binds to the exact X25519 transport session transcript (blocks MITM)
			var expectedTranscript = connection.TransportTranscriptHash;
			if (expectedTranscript != null) {
				if (c.TransportTranscriptHash == null ||
				    !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expectedTranscript, c.TransportTranscriptHash)) {
					var err = new MeshworkError("Transport transcript binding mismatch.");
					network.SendCriticalError(messageFrom, err);
					throw new InvalidSignatureException();
				}
			}

			if (isReply) {
				var expectedChallenge = connection.ExpectedAuthChallenge;
				if (expectedChallenge != null &&
				    (c.EchoedChallengeNonce == null ||
				     !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expectedChallenge, c.EchoedChallengeNonce))) {
					var err = new MeshworkError("Handshake challenge verification failed.");
					network.SendCriticalError(messageFrom, err);
					throw new InvalidSignatureException();
				}
			}

			// Update node details:
			if (network.TryGetNode(messageFrom.NodeID, out var node) && !string.IsNullOrWhiteSpace(c.NickName)) {
				node.NickName = c.NickName;
			}

			connection.AuthVerified = true;

			if (isReply == false) {
				connection.ConnectionState = ConnectionState.Authenticating;
				network.SendAuthReply (connection, messageFrom, c.ChallengeNonce);
			} else {
				connection.SendReady ();
			}
		}

		internal void ProcessRequestKeyMessage (Node messageFrom)
		{
			LoggingService.LogInfo("MessageProcessor: {0} requested public key, sending.", messageFrom.ToString());
			network.SendMyKey(messageFrom);
		}

		internal void ProcessMyKeyMessage (Node node, KeyInfo key)
		{
			PublicKey parsed;
			try {
				parsed = new PublicKey(key.Info, key.Key);
				if (!string.Equals(parsed.Fingerprint, node.NodeID, StringComparison.OrdinalIgnoreCase)) {
					LoggingService.LogWarning("Ignored MyKey packet whose key fingerprint did not match sender {0}.", node.NodeID);
					return;
				}
			} catch (Exception ex) {
				LoggingService.LogWarning("Ignored malformed MyKey packet from {0}: {1}", node.NodeID, ex.Message);
				return;
			}

			// Do not overwrite existing TrustedNodeInfo permission flags if already trusted
			if (network.TryGetTrustedNode(node.NodeID, out _)) {
				return;
			}

			var acceptKey = network.RaiseReceivedKey (node, key);
			if (acceptKey) {
			    network.AddTrustedNode(new TrustedNodeInfo(node.NickName, node.NodeID, parsed.Fingerprint));
				network.Core.Settings.SyncNetworkInfoAndSave(network.Core);
			}
		}
		
		internal void ProcessRequestInfoMessage (Node messageFrom)
		{
			if (messageFrom.FinishedKeyExchange == false)
				network.SendInfoToTrustedNode(messageFrom);
		}

		internal void ProcessNewSessionKeyMessage (Node messageFrom, byte[] key)
		{
			if (key == null || key.Length != CryptoIdentity.KeyExchangePublicKeySize) {
				LoggingService.LogWarning("Ignored invalid NewSessionKey payload from {0}.", messageFrom);
				return;
			}

			var keyHash = Common.Utils.SHA512Str(key);
			
			// Only reset an already-completed session on explicit re-key; avoids ping-pong during simultaneous initial handshakes
			if (messageFrom.FinishedKeyExchange &&
			    messageFrom.SessionKeyDataHash != string.Empty &&
			    keyHash != messageFrom.SessionKeyDataHash) {
				LoggingService.LogInfo("MessageProcessor: Re-keying with: {0}.", messageFrom.ToString());
				messageFrom.ClearSessionKey();
			}
			
			if (messageFrom.FinishedKeyExchange == false) {
				LoggingService.LogInfo("Received secure channel key from: {0}.", messageFrom.ToString());
			
				messageFrom.SessionKeyDataHash = keyHash;
				messageFrom.DecryptKeyExchange(key);

				if (messageFrom.RemoteHasKey) {
					LoggingService.LogInfo("Secure communication channel to {0} now avaliable.", messageFrom.ToString());
					network.SendInfoToTrustedNode(messageFrom);
				} else {
					messageFrom.CreateNewSessionKey();
				}
			} else {
				LoggingService.LogWarning("Received secure communication key from: {0}, but key exchange was already finished!", messageFrom.ToString());
			}
		}

		internal void ProcessMyInfoMessage (Node currentNode, NodeInfo nodeInfo)
		{
			var oldNick = currentNode.NickName;

			currentNode.Bytes         = nodeInfo.Bytes;
			currentNode.ClientName    = nodeInfo.ClientName;
			currentNode.ClientVersion = nodeInfo.ClientVersion;
			currentNode.Email         = nodeInfo.Email;
			currentNode.Files         = nodeInfo.Files;
			//currentNode.HostInfo    = nodeInfo.HostInfo;
			currentNode.NickName      = nodeInfo.NickName;
			currentNode.RealName      = nodeInfo.RealName;
			currentNode.AvatarSize    = nodeInfo.AvatarSize;
			var newCanRelay = nodeInfo.CanRelay ?? true;
			if (currentNode.CanRelay != newCanRelay) {
				currentNode.CanRelay = newCanRelay;
				network.InvalidateRoutingTable();
			}

			if (network.TrustedNodes.TryGetValue(currentNode.NodeID, out var tNode)) {
				tNode.Update(nodeInfo);
			}

			network.Core.Settings.SyncNetworkInfoAndSave(network.Core);

			/*
			IDirectory userDirectory = network.Directory.GetSubdirectory(currentNode.NodeID);
			if (userDirectory != null) {
				userDirectory.Delete();
			}

			network.Directory.CreateSubdirectory(currentNode.NodeID, currentNode);
			*/
			
			network.RaiseUpdateNodeInfo(oldNick, currentNode);

			network.AppendNetworkState(new NetworkState(nodeInfo));
		}

		internal void ProcessNonCriticalErrorMessage (Node messageFrom, MeshworkError error)
		{
			if (error is NotTrustedError) {
				messageFrom.ClearSessionKey();
				messageFrom.RemotelyUntrusted = true;
			} else if (error is FileTransferError) {
				var id = ((FileTransferError)error).TransferId;
				foreach (var transfer in network.Core.FileTransferManager.Transfers) {
					if (transfer.Id == id) {
						((IFileTransferInternal)transfer).ErrorReceived(messageFrom, (FileTransferError)error);
						break;
					}
				}

			} else {
				network.RaiseReceivedNonCriticalError (messageFrom, error);
			}
		}

		internal void ProcessSearchRequestMessage (Node messageFrom, SearchRequestInfo searchRequest)
		{
			lock (SeenSearchRequests) {
				if (SeenSearchRequests.TryGetValue(searchRequest.Id, out var seenAt) &&
				    (DateTime.UtcNow - seenAt).TotalMinutes < 10) {
					return;
				}
				if (SeenSearchRequests.Count >= 5000) {
					SeenSearchRequests.Clear();
				}
				SeenSearchRequests[searchRequest.Id] = DateTime.UtcNow;
			}

			if (!network.TrustedNodes.TryGetValue(messageFrom.NodeID, out var trustedNode) || !trustedNode.AllowSharedFiles) {
				return;
			}

			var reply = network.Core.FileSystem.SearchFiles(searchRequest.Query);
			reply.SearchId = searchRequest.Id;

			if (reply.Files.Length > 0 || reply.Directories.Length > 0) {
				network.SendSearchReply(messageFrom, reply);
			}
		}

		internal void ProcessSearchResultMessage (Node messageFrom, SearchResultInfo result)
		{
			network.RaiseReceivedSearchResult (messageFrom, result);
		}

		internal void ProcessRequestFileMessage (Node messageFrom, RequestFileInfo info)
		{
			if (!network.TrustedNodes.TryGetValue(messageFrom.NodeID, out var trustedNode) || !trustedNode.AllowSharedFiles) {
				network.SendNonCriticalError(messageFrom, new MeshworkError("You are not authorized to download my files."));
				return;
			}

			var filePath = PathUtil.Join("/local", info.FullPath);

			var file = (LocalFile) network.Core.FileSystem.GetFile(filePath);
			if (file != null) {
				network.Core.FileTransferManager.StartTransfer(network, messageFrom, file, info.TransferId);
			} else {
				LoggingService.LogWarning("Invalid file request from: {0}", messageFrom);
				network.SendNonCriticalError(messageFrom, new FileNotFoundError(info.FullPath, info.TransferId));
			}
		}

		internal void ProcessRequestFileChunkMessage (Node messageFrom, RequestFileChunkInfo info)
		{
			if (!network.TrustedNodes.TryGetValue(messageFrom.NodeID, out var trustedNode) || !trustedNode.AllowSharedFiles) {
				network.SendNonCriticalError(messageFrom, new MeshworkError("You are not authorized to download my files."));
				return;
			}
			network.Core.FileTransferManager.HandleChunkRequest(network, messageFrom, info);
		}

		internal void ProcessFileChunkDataMessage (Node messageFrom, FileChunkDataInfo info)
		{
			network.Core.FileTransferManager.HandleChunkData(network, messageFrom, info);
		}
		
		internal void ProcessJoinChatMessage (Node messageFrom, ChatAction action)
		{
			if (action.RoomName != null && action.RoomName.StartsWith("#")) {
				ChatRoom c;
				if (!network.HasChatRoom(action.RoomId)) {
					c = new ChatRoom(network, action.RoomId, action.RoomName);
					network.AddChatRoom(c);
				} else {
					c = network.GetChatRoom(action.RoomId);
				}

				if (!c.Users.ContainsKey(messageFrom.NodeID)) {
					c.AddUser(messageFrom);
					network.RaiseJoinedChat (messageFrom, c);
				}

			//	Node n = network.Nodes[action.NodeID];
			//	if (n != null) {
			//		if (c.Users[n.NodeID] == null) {
			//			c.Users.Add(n);
			//			network.RaiseJoinedChat (n, c);
			//		}
			//	} else {
			//		
			//	}
			}
		}

		internal void ProcessChatInviteMessage (Node messageFrom, ChatInviteInfo invitation)
		{
			if (network.HasChatRoom(invitation.RoomId)) {
				var room = network.GetChatRoom(invitation.RoomId);
				if (room.Users.ContainsKey(messageFrom.NodeID)) {
					network.RaiseReceivedChatInvite (messageFrom, invitation);
				} else {
					network.SendNonCriticalError (messageFrom, new MeshworkError("you tried to invite me to a chatroom that you arent in! shame on you!"));
				}
			} else {
				network.SendNonCriticalError (messageFrom, new MeshworkError("you tried to invite me to a chatroom that doesnt exit! shame on you!"));
			}
		}

		internal void ProcessChatMessage (Node messageFrom, ChatMessage message)
		{
			if (messageFrom == null || string.IsNullOrWhiteSpace(message.RoomId) ||
			    string.IsNullOrWhiteSpace(message.RoomName) || !message.RoomName.StartsWith("#", StringComparison.Ordinal)) {
				LoggingService.LogWarning("Ignored invalid chatroom message.");
				return;
			}

			var c = network.GetChatRoom(message.RoomId);

			if (c == null) {
				if (network.ChatRooms.Count >= 256) {
					LoggingService.LogWarning("Ignored chatroom auto-creation: max room limit reached.");
					return;
				}
				c = new ChatRoom (network, message.RoomId, message.RoomName);
				network.AddChatRoom(c);
				LoggingService.LogWarning("MessageProcessor: Assuming chat room {0} exists and that somebody will be joining it in a moment...", c.Name);
			}

			if (!c.Users.ContainsKey(messageFrom.NodeID)) {
				LoggingService.LogWarning("MessageProcessor: Assuming {0} is in {1}...", messageFrom.NickName, c.Name);
				c.AddUser(messageFrom);

				network.RaiseJoinedChat (messageFrom, c);
			}
			if (c.InRoom) {
				var messageText = message.Message;
				if (c.HasPassword) {
					try {
						var saltBytes = Encoding.UTF8.GetBytes(c.Id);
						messageText = c.MasterKey != null
							? Encryption.DecryptWithMasterKey(c.MasterKey, messageText, saltBytes)
							: Encryption.PasswordDecrypt(c.Password, messageText, saltBytes);
					} catch (Exception) {
						messageText = "<UNABLE TO DECRYPT MESSAGE>";
					}
				}
				network.RaiseChatMessage (c, messageFrom, messageText);
			}
		}

		internal void ProcessPrivateMessage (Node messageFrom, string messageText)
		{
			network.RaisePrivateMessage (messageFrom, messageText);
		}

		/*
		internal void ProcessSendFileMessage (Node messageFrom, SharedFileInfo file)
		{
			throw new NotImplementedException();
			//network.RaiseFileOffered (messageFrom, file);
		}
		*/

		internal void ProcessRequestFileDetails (Node messageFrom, string path)
		{
			if (!network.TrustedNodes.TryGetValue(messageFrom.NodeID, out var trustedNode) || !trustedNode.AllowSharedFiles) {
				network.SendRoutedMessage(network.MessageBuilder.CreateNonCriticalErrorMessage(messageFrom, new MeshworkError("You are not authorized to access my files.")));
				return;
			}
			var directoryPath = PathUtil.Join(network.Core.MyDirectory.FullPath, path);
			var file = (LocalFile)network.Core.FileSystem.GetFile(directoryPath);
			if (file != null)
				network.SendFileDetails(messageFrom, file);
			else
				network.SendRoutedMessage(network.MessageBuilder.CreateNonCriticalErrorMessage(messageFrom, new FileNotFoundError(path)));
		}

		internal void ProcessConnectionDownMessage (Node messageFrom, ConnectionInfo info)
		{
			if (messageFrom == null || string.IsNullOrEmpty(info.SourceNodeID) || string.IsNullOrEmpty(info.DestNodeID)) {
				return;
			}

			// Only an endpoint of the link may report ConnectionDown for that link
			if (!string.Equals(messageFrom.NodeID, info.SourceNodeID, StringComparison.OrdinalIgnoreCase) &&
			    !string.Equals(messageFrom.NodeID, info.DestNodeID, StringComparison.OrdinalIgnoreCase)) {
				LoggingService.LogWarning("Ignored spoofed ConnectionDown from {0} for {1} <-> {2}.",
					messageFrom, info.SourceNodeID, info.DestNodeID);
				return;
			}

			var c = network.FindConnection(info.SourceNodeID, info.DestNodeID);
			if (c is LocalNodeConnection) {
				LoggingService.LogWarning("Ignored remote ConnectionDown targeting active local connection to {0}.", c.NodeRemote);
				return;
			}
			if (c != null) {
				network.RemoveConnection(c);
				network.Cleanup();
			} else {
				LoggingService.LogDebug("MessageProcessor: ConnectionDown received from {0} for an already-removed connection.", messageFrom);
			}
		}

		internal void ProcessLeaveChatMessage (Node messageFrom, ChatAction action)
		{
			if (action.RoomName == null || !action.RoomName.StartsWith("#"))
				return;
			
			var room = network.GetChatRoom(action.RoomId);
			if (room != null) {
				if (room.Users.ContainsKey(messageFrom.NodeID)) {
					room.RemoveUser(messageFrom);
					network.RaiseLeftChat(messageFrom, room);					
					if (room.Users.Count == 0) {
						network.RemoveChatRoom(room);
					}
				}
			} else {				
				LoggingService.LogWarning("Received LeaveChat message for unknown room {0}", action.RoomName);
			}
		}

	
		internal void ProcessReadyMessage (LocalNodeConnection connection, Node messageFrom)
		{
			if (!connection.AuthVerified) {
				var err = new MeshworkError("Received Ready before Auth handshake completed.");
				network.SendCriticalError(messageFrom, err);
				connection.Disconnect(err.ToException());
				return;
			}

			if (connection.ConnectionState != ConnectionState.Ready) {
				connection.NodeRemote.RemotelyUntrusted = false;
				connection.ConnectionState = ConnectionState.Ready;
				connection.RemoteNodeInfo.LastConnected = DateTime.Now;
				network.Core.Settings.SyncNetworkInfoAndSave(network.Core);

				// Send Ready back BEFORE RaiseConnectionReady() (which emits Ping) so Ready always arrives first on the wire
				if (connection.ReadySent == false) {
					connection.SendReady();
				}

				connection.RaiseConnectionReady();

				if (messageFrom.FinishedKeyExchange == false &&
				    messageFrom.SentKeyExchange == false) {
					messageFrom.CreateNewSessionKey();
				}

				// The network needs to know about me this new connection,
				// any nodes I know about, memos, etc... so say hi to
				// everyone and let them know everything that I know.
				var message = network.MessageBuilder.CreateHelloMessage ();
				message.To = Network.BroadcastNodeID;
				network.SendBroadcast (message);

			} else {
				// XXX: Do we need this?
				if (connection.ReadySent == false) {
					connection.SendReady();
				}
			}
		}

		internal void ProcessAddMemoMessage (Node messageFrom, MemoInfo memoInfo)
		{
			if (!string.Equals(memoInfo.FromNodeID, messageFrom.NodeID, StringComparison.OrdinalIgnoreCase)) {
				LoggingService.LogWarning("Ignored a memo whose FromNodeID did not match sender.");
				return;
			}

			var memo = new Memo (network, memoInfo);

			if (!network.Core.IsLocalNode(memo.Node)) {
				if (!memo.Verify()) {
					LoggingService.LogWarning("Ignored a memo with an invalid signature!");
					return;
				}
				network.AddOrUpdateMemo(memo);
			}
		}
		
		internal void ProcessDeleteMemoMessage (Node messageFrom, string memoId)
		{
			if (network.HasMemo(memoId)) {
				var theMemo = network.GetMemo(memoId);
				if (messageFrom == theMemo.Node) {
					network.RemoveMemo(theMemo);
				} else {
					LoggingService.LogWarning("Someone tried to delete someone else's memo!");
				}
			}
		}

		internal void ProcessRequestDirListingMessage (Node messageFrom, string requestedPath)
		{
			try {
				if (!network.TrustedNodes.TryGetValue(messageFrom.NodeID, out var trustedNode) || !trustedNode.AllowSharedFiles) {
					network.SendRoutedMessage(network.MessageBuilder.CreateNonCriticalErrorMessage(messageFrom, new MeshworkError("You are not authorized to browse my files.")));
					return;
				}

				var directoryPath = PathUtil.Join(network.Core.MyDirectory.FullPath, requestedPath);
				var directory = network.Core.FileSystem.GetLocalDirectory(directoryPath);
				if (directory != null) {
					network.SendRoutedMessage(network.MessageBuilder.CreateRespondDirListingMessage(messageFrom, directory));
				} else {
					network.SendRoutedMessage(network.MessageBuilder.CreateNonCriticalErrorMessage(messageFrom, new DirectoryNotFoundError(requestedPath)));
				}
			} catch (Exception) {
				network.SendRoutedMessage(network.MessageBuilder.CreateNonCriticalErrorMessage(messageFrom, new DirectoryNotFoundError(requestedPath)));
			}
		}

		internal void ProcessAckMessage (Node messageFrom, string hash)
		{
			if (messageFrom == null || string.IsNullOrEmpty(hash)) {
				return;
			}
			if (!network.TryGetTrustedNode(messageFrom.NodeID, out _)) {
				LoggingService.LogWarning("Ignored Ack from untrusted node {0}.", messageFrom);
				return;
			}
			if (network.TryConsumeAckMethod(hash, messageFrom.NodeID, out var m)) {
				m.CallMethod(DateTime.Now);
			}
		}
	}
}
