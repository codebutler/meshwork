//
// Network.cs: Maintains the state of the network.
//
// Author:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2005 FileFind.net (http://filefind.net/)
// 

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Meshwork.Backend.Core.Collections;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Core.Transport;
using Meshwork.Backend.Core.Transport.WebRtc;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileSearch;
using Meshwork.Backend.Feature.FileTransfer;
using Meshwork.Common;

namespace Meshwork.Backend.Core
{
	// Public delegates for events
	public delegate void ErrorEventHandler (object sender, Exception ex);
	public delegate void NetworkEventHandler (Network network);
	public delegate bool ReceivedKeyEventHandler (Network network, ReceivedKeyEventArgs args);
	public delegate void MemoEventHandler (Network network, Memo memo);
	public delegate void JoinPartChatEventHandler (Network network, ChatEventArgs args);
	public delegate void UpdateNodeInfoEventHandler (Network network, string oldNick, Node theNode);
	public delegate void NodeOnlineOfflineEventHandler (Network network, Node theNode);
	public delegate void PrivateMessageEventHandler (Network network, Node messageFrom, string messageText);
	public delegate void NetworkLocalNodeConnectionEventHandler (Network network, LocalNodeConnection connection);
	public delegate void ConnectionUpDownEventHandler (INodeConnection c);
	public delegate void ReceivedChatInviteEventHandler (Network network, Node inviteFrom, ChatRoom room, ChatInviteInfo invitation);
	public delegate void ChatMessageEventHandler (ChatRoom room, Node messageFromNode, string messageText);
	public delegate void ReceivedDirListingEventHandler (Network network, Node node, RemoteDirectory directory);
	public delegate void ReceivedSearchResultEventHandler (Network network, SearchResultInfoEventArgs args);
	public delegate void ReceivedNonCriticalErrorEventHandler (Network network, Node from, MeshworkError error);
	public delegate void ReceivedCriticalErrorEventHandler (INodeConnection errorFrom, MeshworkError error);
	public delegate void AvatarEventHandler (Network network, Node node, byte[] avatarData);
	public delegate void RemoteFileEventHandler (Network network, RemoteFile remoteFile);
	//public delegate void FileOfferedEventHandler (Network network, FileOfferedEventArgs args);

	/// <summary>
	/// Represents a lowest-cost route computed by Dijkstra from <see cref="Network.LocalNode"/> to a target node.
	/// </summary>
	public sealed class RoutePath
	{
		public IReadOnlyList<string> NodeIds { get; }
		public LocalNodeConnection FirstHop { get; }
		public double TotalCost { get; }
		public int HopCount => Math.Max(0, NodeIds.Count - 1);

		public RoutePath(IReadOnlyList<string> nodeIds, LocalNodeConnection firstHop, double totalCost)
		{
			NodeIds = nodeIds ?? throw new ArgumentNullException(nameof(nodeIds));
			FirstHop = firstHop;
			TotalCost = totalCost;
		}
	}

	public class Network
	{
		// Public variables
		public static readonly string BroadcastNodeID = new string('0', 64);
		public bool AllowUploading = true;
		public int MaxSimltaniousUploads = 2;
		public int MaxSimltaniousUploadsPerUser = 1;
		public bool NoConnectionChecking = false;

		// Routing cost constants for weighted Dijkstra
		private const double DefaultDirectTcpCostMs = 10.0;
		private const double DefaultDirectWebRtcCostMs = 35.0;
		private const double WebRtcTransportPenaltyMs = 15.0;
		private const double DefaultRemoteHopCostMs = 50.0;
		private const double LeafTransitPenaltyMs = 1000.0;

		// Private Variables
	    readonly AutoconnectManager autoConnect;
	    readonly NodeConnectionCollection connections;
	    readonly List<Node> seenNodes = new List<Node>();
	    readonly string networkName;
	    readonly string networkId;
	    readonly Node localNode;
	    readonly NetworkDirectory directory;
	    readonly AutoResetEvent reset = new AutoResetEvent (false);
	    readonly MessageIdCollection processedMessages = new MessageIdCollection();
	    readonly MessageIdCollection routedMessages = new MessageIdCollection();
	    readonly MessageProcessor processor;
	    readonly Dictionary<string, TrustedNodeInfo> trustedNodes = new Dictionary<string, TrustedNodeInfo>();
	    readonly Dictionary<string, Node>            nodes        = new Dictionary<string, Node>();
	    readonly Dictionary<string, ChatRoom>        chatRooms    = new Dictionary<string, ChatRoom>();
	    readonly Dictionary<string, Memo>            memos        = new Dictionary<string, Memo>();
	    readonly Dictionary<string, AckMethod>       ackMethods   = new Dictionary<string, AckMethod>();
	    readonly object routingLock = new object();
	    volatile Dictionary<string, RoutePath> cachedRoutes;

		// Internal static variables
		internal static List<MessageType> UnencryptedMessageTypes = new List<MessageType>();
		internal static List<MessageType> InsecureMessageTypes    = new List<MessageType>();
		internal static List<MessageType> LocalOnlyMessageTypes   = new List<MessageType>();
		internal static List<MessageType> MessageTypesToAck       = new List<MessageType>();

		// Internal variables
		internal MessageBuilder MessageBuilder;

		// Public Events
		public event JoinPartChatEventHandler JoinedChat;
		public event JoinPartChatEventHandler LeftChat;
		public event NetworkLocalNodeConnectionEventHandler ConnectingTo;
		public event NetworkLocalNodeConnectionEventHandler NewIncomingConnection;
		public event NodeOnlineOfflineEventHandler UserOnline;
		public event NodeOnlineOfflineEventHandler UserOffline;
		public event UpdateNodeInfoEventHandler UpdateNodeInfo;
		public event EventHandler CleanupFinished;
		public event MemoEventHandler MemoAdded;
		public event MemoEventHandler MemoDeleted;
		public event MemoEventHandler MemoUpdated;
		public event ConnectionUpDownEventHandler ConnectionUp;
		public event ConnectionUpDownEventHandler ConnectionDown;
		public event ReceivedChatInviteEventHandler ReceivedChatInvite;
		public event ChatMessageEventHandler ChatMessage;
		public event PrivateMessageEventHandler PrivateMessage;
		public event ReceivedKeyEventHandler ReceivedKey;
		public event ReceivedDirListingEventHandler ReceivedDirListing;
		public event ReceivedNonCriticalErrorEventHandler ReceivedNonCriticalError;
		public event ReceivedCriticalErrorEventHandler ReceivedCriticalError;
		public event AvatarEventHandler ReceivedAvatar;
		public event RemoteFileEventHandler ReceivedFileDetails;

		// Internal Events
		internal event ReceivedSearchResultEventHandler ReceivedSearchResult;

		static Network ()
		{
			// Only send ACKs for these types.
			MessageTypesToAck.Add(MessageType.PrivateMessage);
			MessageTypesToAck.Add(MessageType.RequestFile);
			MessageTypesToAck.Add(MessageType.NewSessionKey);
			MessageTypesToAck.Add(MessageType.Test);
			MessageTypesToAck.Add(MessageType.RequestFileChunk);

			// These message types may only be sent to people
			// we are directly connected to. They are not encrypted.
			LocalOnlyMessageTypes.Add(MessageType.Auth);
			LocalOnlyMessageTypes.Add(MessageType.AuthReply);
			LocalOnlyMessageTypes.Add(MessageType.CriticalError);
			LocalOnlyMessageTypes.Add(MessageType.Ping);
			LocalOnlyMessageTypes.Add(MessageType.Pong);
			LocalOnlyMessageTypes.Add(MessageType.Ready);

			// These message types are not encrypted,
			// and they can be received by people who dont trust you.
			// (or who you don't trust)
			InsecureMessageTypes.Add(MessageType.Hello);
			InsecureMessageTypes.Add(MessageType.Auth);
			InsecureMessageTypes.Add(MessageType.AuthReply);
			InsecureMessageTypes.Add(MessageType.JoinChat);
			InsecureMessageTypes.Add(MessageType.LeaveChat);
			InsecureMessageTypes.Add(MessageType.ChatroomMessage);
			InsecureMessageTypes.Add(MessageType.ConnectionDown);
			InsecureMessageTypes.Add(MessageType.AddMemo);
			InsecureMessageTypes.Add(MessageType.DeleteMemo);
			InsecureMessageTypes.Add(MessageType.RequestKey);
			InsecureMessageTypes.Add(MessageType.MyKey);
			InsecureMessageTypes.Add(MessageType.Ack);
			InsecureMessageTypes.Add(MessageType.NonCriticalError);
			InsecureMessageTypes.Add(MessageType.SearchRequest);
			InsecureMessageTypes.Add(MessageType.SearchResult);
			
			// These message types are not encrypted,
			// but you still have to have a mutual trust relationship.
			UnencryptedMessageTypes.Add(MessageType.NewSessionKey);
		}

		internal static Network FromNetworkInfo (Core core, NetworkInfo networkInfo)
		{
			var network = new Network (core, networkInfo.NetworkName);

			foreach (var node in networkInfo.TrustedNodes.Values) {
				network.AddTrustedNode(node);
			}
			
			foreach (var m in networkInfo.Memos) {
				var memoInfo = m;
				memoInfo.FromNodeID = core.MyNodeID;
				network.PostMemo(new Memo(network, memoInfo));
			}

			return network;
		}

		private Network (Core core, string networkName)
		{
			if (networkName == null) {
			    throw new ArgumentNullException(nameof(networkName));
			}

		    Core = core;

		    this.networkName = networkName;
			networkId = Common.Utils.SHA512Str(networkName);

			localNode = Core.CreateLocalNode(this);
			AddNode(localNode);
			
			connections = new NodeConnectionCollection(this);
			MessageBuilder = new MessageBuilder(this);
			processor = new MessageProcessor(this);
			autoConnect = new AutoconnectManager(this, Core.Settings.AutoConnectCount);
			
			directory = new NetworkDirectory(this);
		}

	    [Obsolete]
	    public Dictionary<string, object> Properties { get; } = new Dictionary<string, object>();

	    public Core Core { get; }

		public string NetworkName {
			get {
				return networkName;
			}
		}

		public string NetworkID {
			get {
				return networkId;
			}
		}

		public NetworkDirectory Directory {
			get {
				return directory;
			}
		}
		
		internal AutoResetEvent Reset {
			get {
				return reset;
			}
		}
		
		public Node LocalNode {
			get {
				return localNode;
			}
		}

		public IDictionary<string, Node> Nodes {
			get {
				lock (nodes) {
					return new Dictionary<string, Node>(nodes);
				}
			}
		}

		internal void AddNode (Node node)
		{
			lock (nodes) {
				if (nodes.ContainsKey(node.NodeID)) {
					return;
				}
				nodes.Add(node.NodeID, node);
			}
			
			LoggingService.LogInfo("User online: " + node.NickName);
					
			UserOnline?.Invoke(this, node);
		}

		internal void RemoveNode (Node node)
		{
			lock (nodes) {
				nodes.Remove(node.NodeID);
			}
		}

		public Node GetNode(string nodeId)
		{
			if (string.IsNullOrEmpty(nodeId)) {
				return null;
			}
			lock (nodes) {
				return nodes.TryGetValue(nodeId, out var n) ? n : null;
			}
		}

		public bool TryGetNode(string nodeId, out Node node)
		{
			if (string.IsNullOrEmpty(nodeId)) {
				node = null;
				return false;
			}
			lock (nodes) {
				return nodes.TryGetValue(nodeId, out node);
			}
		}

		public bool TryGetTrustedNode(string nodeId, out TrustedNodeInfo trustedNode)
		{
			if (string.IsNullOrEmpty(nodeId)) {
				trustedNode = null;
				return false;
			}
			lock (trustedNodes) {
				return trustedNodes.TryGetValue(nodeId, out trustedNode);
			}
		}

		public void InvalidateRoutingTable()
		{
			cachedRoutes = null;
		}

		public IDictionary<string, TrustedNodeInfo> TrustedNodes {
			get {
				lock (trustedNodes) {
					return new Dictionary<string, TrustedNodeInfo>(trustedNodes);
				}
			}
		}

		public void AddTrustedNode(TrustedNodeInfo info)
		{
			if (info.NodeId == Core.MyNodeID)
				throw new InvalidOperationException("Cannot add a TrustedNodeInfo with your own key!");

			Node existingNode = null;
			lock (trustedNodes) {
				trustedNodes[info.NodeId] = info;
			}
			
			lock (nodes) {
				nodes.TryGetValue(info.NodeId, out existingNode);
			}
			if (existingNode != null && !existingNode.FinishedKeyExchange) {
				existingNode.CreateNewSessionKey();
			}

			if (info.AllowAutoConnect &&
			    !LocalConnections.Any(c => string.Equals(c.NodeRemote?.NodeID, info.NodeId, StringComparison.OrdinalIgnoreCase))) {
				if (Core.SignalingService.Relays.Length > 0) {
					Core.SignalingService.TriggerPeerDiscovery(this, info.NodeId);
				}

				if (!System.OperatingSystem.IsBrowser() && Core.LanDiscovery.IsRunning) {
					var nearby = Core.LanDiscovery.DiscoveredPeers
						.FirstOrDefault(p => string.Equals(p.NodeId, info.NodeId, StringComparison.OrdinalIgnoreCase));
					if (nearby != null && nearby.Port > 0) {
						try {
							var transport = new TcpTransport(nearby.Address, nearby.Port, ConnectionType.NodeConnection);
							ConnectTo(transport);
						} catch (Exception ex) {
							LoggingService.LogDebug("Immediate LAN auto-connect failed: {0}", ex.Message);
						}
					}
				}
			}
		}

		public bool RemoveTrustedNode(string nodeId)
		{
			if (string.IsNullOrEmpty(nodeId))
				return false;

			bool removed;
			lock (trustedNodes) {
				removed = trustedNodes.Remove(nodeId);
			}

			Node node = null;
			lock (nodes) {
				nodes.TryGetValue(nodeId, out node);
			}
			node?.ClearSessionKey();

			foreach (var connection in LocalConnections) {
				if (connection.NodeRemote != null && connection.NodeRemote.NodeID == nodeId) {
					connection.Disconnect(new Exception("Remote node is no longer trusted."));
				}
			}

			return removed;
		}

		internal void UpdateTrustedNodes(IDictionary<string, TrustedNodeInfo> newNodes)
		{
			List<string> existingKeys;
			lock (trustedNodes) {
				existingKeys = trustedNodes.Keys.ToList();
			}
			var toRemove = new List<string>();
			foreach (var nodeId in existingKeys) {
				if (!newNodes.ContainsKey(nodeId)) {
					toRemove.Add(nodeId);
				}
			}
			foreach (var nodeId in toRemove) {
				RemoveTrustedNode(nodeId);
			}

			foreach (var pair in newNodes) {
				if (!TryGetTrustedNode(pair.Key, out _)) {
					AddTrustedNode(pair.Value);
				}
			}
		}

		public void Start ()
		{
			autoConnect.Start();
		}

		public void Stop ()
		{
			autoConnect.Stop();

			foreach (var connection in LocalConnections) {
				connection.Disconnect();
			}
		}

		public long CountTotalSharedFiles()
		{
			long result = 0;
			lock (nodes) {
				foreach (var node in nodes.Values) {
					result += node.Files;
				}
			}
			return result;
		}

		public long CountTotalSharedBytes()
		{
			long result = 0;
			lock (nodes) {
				foreach (var node in nodes.Values) {
					result += node.Bytes;
				}
			}
			return result;
		}
		
		internal void AddConnection (INodeConnection connection)
		{
			if (connection.NodeLocal == null) {
				throw new Exception("Trying to add a connection with no NodeLocal object!!");
			}
			if (connection is RemoteNodeConnection && connection.NodeRemote == null) {
				throw new Exception("Trying to add a connection with no NodeRemote object!!");
			}
			if (connection is RemoteNodeConnection && !TryGetNode(connection.NodeRemote.NodeID, out _)) {
				throw new Exception("Trying to add a connection with a NodeRemote thats not in network collection!! ('" + connection.NodeRemote.NodeID + "')");
			}
			if (!TryGetNode(connection.NodeLocal.NodeID, out _)) {
				throw new Exception("Trying to add a connection with a NodeLocal thats not in network collection!!");
			}

			lock (connections)
				connections.Add(connection);
			InvalidateRoutingTable();
		
			if (connection is LocalNodeConnection) {
				var localConnection = (LocalNodeConnection)connection;
				if (localConnection.Incoming) {
					LoggingService.LogInfo("New incoming connection from {0}.", localConnection.RemoteAddress);
					if (NewIncomingConnection != null)
						NewIncomingConnection(this, localConnection);
				} else {					
					LoggingService.LogInfo("New outgoing connection to {0}.", localConnection.RemoteAddress);
					if (ConnectingTo != null)
						ConnectingTo(this, localConnection);
				}
			} else if (connection is RemoteNodeConnection) {
				LoggingService.LogInfo("Added new connection between {0} and {1}.", connection.NodeLocal.NickName, connection.NodeRemote.NickName);
				if (ConnectionUp != null)
					ConnectionUp(connection);
			}
		}
		
		internal void RemoveConnection (INodeConnection connection)
		{
			lock (connections)
				connections.Remove(connection);
			InvalidateRoutingTable();
			
			if (connection is RemoteNodeConnection) {
				LoggingService.LogInfo("Removed connection between {0} and {1}.", connection.NodeLocal.NickName, connection.NodeRemote.NickName);			
				if (ConnectionDown != null)
					ConnectionDown(connection);
			}
		}
		
		public INodeConnection FindConnection (string firstNodeID, string secondNodeID)
		{
			lock (connections) {
				foreach (var connection in connections) {
					if (connection.NodeLocal != null && connection.NodeRemote != null)
					{
					    if (connection.NodeLocal.NodeID == firstNodeID && connection.NodeRemote.NodeID == secondNodeID)
							return connection;
					    if (connection.NodeRemote.NodeID == firstNodeID && connection.NodeLocal.NodeID == secondNodeID)
					        return connection;
					}
				}
			}
			return null;
		}
		
		public INodeConnection[] Connections {
			get {
				lock (connections) {
					return connections.ToArray();
				}
			}
		}

		public LocalNodeConnection[] LocalConnections {
			get {
				lock (connections) {
					return connections
						.FindAll(c => c is LocalNodeConnection)
						.Cast<LocalNodeConnection>()
						.ToArray();
				}
			}
		}
		
		public LocalNodeConnection[] ReadyLocalConnections { 
			get {
				lock (connections) {
					return connections
						.FindAll(c => c is LocalNodeConnection &&
						         ((LocalNodeConnection)c).ConnectionState == ConnectionState.Ready)
						.Cast<LocalNodeConnection>()
						.ToArray();
				}
			}
		}

		internal AutoconnectManager AutoconnectManager {
			get {
				return autoConnect;
			}
		}

		/*
		public INodeConnection GetNodeConnection(string FirstNodeID, string SecondNodeID) {
			if (FirstNodeID != null & SecondNodeID != null) {
				IDictionaryEnumerator e = Connections.Clone().GetEnumerator();
				while (e.MoveNext()) {
					INodeConnection c = (INodeConnection)e.Value;
					if (c.NodeLocal != null & c.NodeRemote != null) {
						if (c.NodeLocal.NodeID == FirstNodeID & c.NodeRemote.NodeID == SecondNodeID) {
							return c;
						} else if (c.NodeRemote.NodeID == FirstNodeID & c.NodeLocal.NodeID == SecondNodeID) {
							return c;
						}
					} else {
						Console.WriteLine("Error -2 in FromIDs: Can we ignore this??");
					}
				}
			} else {
				throw new Exception("Error -1 in FromIDs");
			}
			return null;
		}
		*/

		public Message SendPrivateMessage(Node SendTo, string MessageText)
		{
			var m = MessageBuilder.CreateMessageMessage(SendTo, MessageText);
			SendRoutedMessage(m);
			return m;
		}

		public void FileSearch (FileSearch search)
		{
			// XXX: Add support for paganation.
			var m = MessageBuilder.CreateSearchRequestMessage(search.Id, search.Query, 0);
			SendBroadcast(m, null);
		}

		public void SendChatMessage(ChatRoom room, string messageText)
		{
			if (room.InRoom) {
				if (room.HasPassword) {
					var saltBytes = Encoding.UTF8.GetBytes(room.Id);
					var encrypted = room.MasterKey != null
						? Encryption.EncryptWithMasterKey(room.MasterKey, messageText, saltBytes)
						: Encryption.PasswordEncrypt(room.Password, messageText, saltBytes);
					SendBroadcast(MessageBuilder.CreateChatMessageMessage(room, encrypted), LocalNode);
				} else {
					SendBroadcast(MessageBuilder.CreateChatMessageMessage(room, messageText), LocalNode);
				}
			} else {
				throw new Exception("You cannot send messages to chatrooms that you are not in");
			}
		}
		
		public void JoinOrCreateChat (string name, string password)	
		{
			var roomId = string.IsNullOrEmpty(password)
				? Common.Utils.SHA512Str(name)
				: Encryption.ComputeProtectedRoomId(name, Encryption.DeriveRoomMasterKey(name, password));
			lock (chatRooms) {
				ChatRoom room = null;
				if (chatRooms.ContainsKey(roomId)) {
					room = chatRooms[roomId];
				} else {
					room = new ChatRoom(this, roomId, name);
					AddChatRoom(room);
				}
				JoinChat(room, password);
			}
		}		

		public void JoinChat (ChatRoom room, string password)
		{
			if (!room.TestPassword(password))
				throw new ArgumentException("Incorrect password");
			
			room.Password = password;
			
			JoinChat(room);
		}
		
		public void JoinChat (ChatRoom room)
		{
			if (room == null) {
				throw new ArgumentNullException ("room");
			}

			lock (chatRooms) {
				if (!room.Users.ContainsKey(LocalNode.NodeID)) {
					room.AddUser(LocalNode);
					SendBroadcast(MessageBuilder.CreateJoinChatMessage(room), LocalNode);
					OnJoinedChat(new ChatEventArgs(LocalNode, room));
				} else {
					throw new Exception("Already in room");
				}
			}
		}
		
		/*

		internal void JoinChat(string roomId, string roomName)
		{
			JoinChat(roomId, roomName, null);
		}

		internal void JoinChat(string roomName, string roomId, string password)
		{
			lock (chatRooms) {
				ChatRoom room;
				if (!chatRooms.ContainsKey(roomId)) {
					room = new ChatRoom (this, roomId, roomName);
					AddChatRoom(c);
				} else {
					c = chatRooms[roomId];
					if (c.PasswordTest == "") {
						throw new Exception("That chatroom is not password-protected.");
					}
					if (c.TestPassword(password) == false) {
						throw new PasswordIncorrectException();
					}
				}
			}

			c.Password = password;
			if (!c.Users.ContainsKey(LocalNode.NodeID)) {
				c.AddUser(LocalNode);
				SendBroadcast(MessageBuilder.CreateJoinChatMessage(c.Name), LocalNode);
				OnJoinedChat (new ChatEventArgs (LocalNode, c));
			}
		}
		
		*/

		public void LeaveChat(ChatRoom room)
		{
			SendBroadcast(MessageBuilder.CreateLeaveChatMessage(room), LocalNode);
			room.RemoveUser(LocalNode);
			OnLeftChat (new ChatEventArgs (LocalNode, room));
			if (room.Users.Count == 0) {
				RemoveChatRoom(room);
			}
		}

		public void SendPong (Node node, ulong timestamp)
		{
			SendRoutedMessage(MessageBuilder.CreatePongMessage(node, timestamp));
		}

		internal void SendCriticalError (Node node, MeshworkError error)
		{
			SendRoutedMessage(MessageBuilder.CreateCriticalErrorMessage(node, error));
		}
		
		// XXX : Move this
		internal void SendAuthReply (INodeConnection connection, Node node, byte[] echoedChallenge = null)
		{
			if (TryGetTrustedNode(node.NodeID, out var trusted)) {
				SendRoutedMessage(MessageBuilder.CreateAuthReplyMessage(connection, trusted, echoedChallenge));
			}
		}

		public void SendMyKey (Node sendTo)
		{
			SendRoutedMessage(MessageBuilder.CreateMyKeyMessage(sendTo));
		}

		internal void SendSearchReply(Node node, SearchResultInfo reply)
		{
			SendRoutedMessage(MessageBuilder.CreateSearchReplyMessage(node, reply));
		}

		internal void SendNonCriticalError (Node node, MeshworkError error)
		{
			SendRoutedMessage(MessageBuilder.CreateNonCriticalErrorMessage(node, error));

		}

		/*
		public Message SendFile (Node SendTo, string FilePath, long FileSize)
		{
			Message m = MessageBuilder.CreateSendFileMessage(SendTo, FilePath, FileSize);
			SendRoutedMessage(m);
			return m;
		}
		*/

		public void SendFile (Node node, string filePath)
		{
			throw new NotImplementedException();
			/*
			if (this.LocalNode.ExternalIP != node.ExternalIP) {
				if (this.LocalNode.AcceptsExternalConnections == false & node.AcceptsExternalConnections == false)
					throw new Exception (String.Format ("You cannot send a file to {0} because neither of you can accept incoming connections.", this.ToString()));
			}
			

			Directory directory = Core.FileSystem.RootDirectory.GetSubdirectory(this.LocalNode.NodeID);

			string sendfileDirName = String.Format(".sendfile-{0}", node.NodeID);
			Directory sendfileDir = directory.GetSubdirectory(sendfileDirName);
			if (sendfileDir == null) {
				sendfileDir = directory.CreateSubdirectory(sendfileDirName);
			}
			
			System.IO.FileInfo info = new System.IO.FileInfo (filePath);

			
			File file = sendfileDir.CreateFile(info);
			this.SendRoutedMessage (this.MessageBuilder.CreateSendFileMessage (node, file.FullPath, file.Size));
			*/
		}

		public void SendRoutedMessage(Message message)
		{
			var targetNode = GetNode(message.To);
			if (targetNode != null) {
				if (UnencryptedMessageTypes.IndexOf(message.Type) == -1 &&
				    InsecureMessageTypes.IndexOf(message.Type) == -1 &&
				    LocalOnlyMessageTypes.IndexOf(message.Type) == -1 &&
				    !targetNode.FinishedKeyExchange) {
					throw new KeyNotAvaliableException(targetNode, message.Type);
				}

				// Don't route the same message twice.
				if (!routedMessages.ContainsKey(message.MessageID)) {
					routedMessages.Add(message.MessageID);
				} else {
					return;
				}

				if (message.To == LocalNode.NodeID) {
					throw new Exception("you cannot send messages to yourself!");
				}

				if (message.To == BroadcastNodeID) {
					throw new Exception("Invalid To");
				}

				// Send LocalOnly message types regardless of ConnectionState
				if (LocalOnlyMessageTypes.IndexOf(message.Type) > -1) {
					foreach (var connection in LocalConnections) {
						if (connection.NodeRemote != null && connection.NodeRemote.NodeID == message.To) {
							connection.SendMessage(message);
							return;
						}
					}
					throw new Exception("No connection to " + targetNode);
				}

				// Direct local ready connection or lowest-cost multi-hop route via cached weighted Dijkstra
				var nextHop = FindNextHopConnection(message.To);
				if (nextHop != null) {
					nextHop.SendMessage(message);
					return;
				}

				// Fallback direct ready check if topology table was racing a brand-new connection
				foreach (var c in LocalConnections) {
					if (c.ConnectionState == ConnectionState.Ready && c.NodeRemote != null && c.NodeRemote.NodeID == message.To) {
						c.SendMessage(message);
						return;
					}
				}

				// Only fall back to broadcast for key-exchange/bootstrap when topology hasn't converged yet
				if (message.Type == MessageType.NewSessionKey || message.Type == MessageType.RequestKey || message.Type == MessageType.MyKey) {
					routedMessages.Remove(message.MessageID);
					SendBroadcast(message, null);
					return;
				}

				LoggingService.LogDebug("Dropped unreachable unicast {0} to {1} (no path in routing table).", message.Type, message.To);
			} else {
				throw new Exception("Node " + message.To + " does not exist on the network!");
			}
		}

		/// <summary>
		/// Computes or returns the cached weighted shortest path (Dijkstra) from <see cref="LocalNode"/> to <paramref name="targetNodeId"/>.
		/// Edge weights incorporate measured RTT, transport penalty (TCP vs WebRTC), and a MeshCore-style leaf transit penalty.
		/// </summary>
		public RoutePath GetBestPath(string targetNodeId)
		{
			if (string.IsNullOrEmpty(targetNodeId) || string.Equals(targetNodeId, LocalNode.NodeID, StringComparison.OrdinalIgnoreCase)) {
				return null;
			}

			var table = GetOrBuildRoutingTable();
			return table.TryGetValue(targetNodeId.ToUpperInvariant(), out var path) ? path : null;
		}

		internal LocalNodeConnection FindNextHopConnection(string targetNodeId)
		{
			return GetBestPath(targetNodeId)?.FirstHop;
		}

		private Dictionary<string, RoutePath> GetOrBuildRoutingTable()
		{
			var existing = cachedRoutes;
			if (existing != null) {
				return existing;
			}

			lock (routingLock) {
				if (cachedRoutes != null) {
					return cachedRoutes;
				}
				var built = BuildRoutingTableDijkstra();
				cachedRoutes = built;
				return built;
			}
		}

		private Dictionary<string, RoutePath> BuildRoutingTableDijkstra()
		{
			var snapshot = Connections;
			var adjacency = new Dictionary<string, List<(string Neighbor, double Cost, LocalNodeConnection DirectConn)>>(StringComparer.OrdinalIgnoreCase);

			void AddEdge(string from, string to, double cost, LocalNodeConnection directConn)
			{
				if (!adjacency.TryGetValue(from, out var list)) {
					list = new List<(string, double, LocalNodeConnection)>();
					adjacency[from] = list;
				}
				list.Add((to, Math.Max(0.1, cost), directConn));
			}

			foreach (var conn in snapshot) {
				if (conn.NodeLocal == null || conn.NodeRemote == null) {
					continue;
				}

				var a = conn.NodeLocal.NodeID.ToUpperInvariant();
				var b = conn.NodeRemote.NodeID.ToUpperInvariant();
				if (a == b) {
					continue;
				}

				if (conn is LocalNodeConnection localConn) {
					if (localConn.ConnectionState != ConnectionState.Ready) {
						continue;
					}
					var isWebRtc = localConn.Transport is WebRtcTransport;
					var baseMs = localConn.Latency > 0
						? localConn.Latency
						: (isWebRtc ? DefaultDirectWebRtcCostMs : DefaultDirectTcpCostMs);
					var cost = baseMs + (isWebRtc ? WebRtcTransportPenaltyMs : 0.0);
					AddEdge(LocalNode.NodeID, b, cost, localConn);
					AddEdge(b, LocalNode.NodeID, cost, null);
				} else if (conn.ConnectionState == ConnectionState.Remote) {
					AddEdge(a, b, DefaultRemoteHopCostMs, null);
					AddEdge(b, a, DefaultRemoteHopCostMs, null);
				}
			}

			var startId = LocalNode.NodeID.ToUpperInvariant();
			var dist = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { [startId] = 0.0 };
			var prev = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			var firstHop = new Dictionary<string, LocalNodeConnection>(StringComparer.OrdinalIgnoreCase);
			var pq = new PriorityQueue<string, double>();
			pq.Enqueue(startId, 0.0);

			while (pq.TryDequeue(out var u, out var d)) {
				if (d > dist[u]) {
					continue;
				}
				if (!adjacency.TryGetValue(u, out var edges)) {
					continue;
				}

				// MeshCore-inspired leaf penalty: avoid transiting through CanRelay == false nodes
				// unless there is no alternative path.
				double transitPenalty = 0.0;
				if (!string.Equals(u, startId, StringComparison.OrdinalIgnoreCase) &&
				    TryGetNode(u, out var uNode) && !uNode.CanRelay) {
					transitPenalty = LeafTransitPenaltyMs;
				}

				foreach (var (v, edgeCost, directConn) in edges) {
					var nextCost = d + edgeCost + transitPenalty;
					if (!dist.TryGetValue(v, out var knownDist) || nextCost < knownDist) {
						dist[v] = nextCost;
						prev[v] = u;
						firstHop[v] = string.Equals(u, startId, StringComparison.OrdinalIgnoreCase)
							? directConn
							: firstHop[u];
						pq.Enqueue(v, nextCost);
					}
				}
			}

			var routes = new Dictionary<string, RoutePath>(StringComparer.OrdinalIgnoreCase);
			foreach (var kvp in firstHop) {
				var target = kvp.Key;
				if (kvp.Value == null) {
					continue;
				}

				var chain = new List<string>();
				var cursor = target;
				var guard = 0;
				while (cursor != null && guard++ < 256) {
					chain.Add(cursor);
					if (string.Equals(cursor, startId, StringComparison.OrdinalIgnoreCase)) {
						break;
					}
					prev.TryGetValue(cursor, out cursor);
				}
				chain.Reverse();
				routes[target] = new RoutePath(chain, kvp.Value, dist[target]);
			}

			return routes;
		}

		public void SendBroadcast(Message message)
		{
			SendBroadcast (message, null);
		}

		internal void SendBroadcast(Message message, Node nodeFrom)
		{
			var messageID = message.MessageID;
			if (routedMessages.ContainsKey(messageID) == false) {
				routedMessages.Add(messageID);
				
				var count = 0;

				foreach (var c in LocalConnections) {
					if (c.ConnectionState == ConnectionState.Ready && (nodeFrom == null || c.NodeRemote != nodeFrom)) {
						c.SendMessage(message);
						count ++;
					}
				}
				
				if (count == 0 && message.To != BroadcastNodeID) {
					LoggingService.LogDebug("Dropped unreachable broadcast/fallback message {0} to {1} (no other ready peers).", message.Type, message.To);
				}
			}
		}

		private bool CheckForRoute(Node FirstNode, Node SecondNode) {
			if (FirstNode == SecondNode) {
				return true;
			}
			var visited = new HashSet<Node>();
			return SearchNode(FirstNode, SecondNode, visited);
		}

		private bool SearchNode(Node NodeToSearch, Node NodeToFind, HashSet<Node> visited)
		{
			if (NodeToSearch == null || NodeToFind == null) {
				return false;
			}
			if (visited.Add(NodeToSearch)) {
				foreach (var CurrentConnection in NodeToSearch.GetConnections()) {
					if (NodeToSearch == CurrentConnection.NodeRemote) {
						if (CurrentConnection.NodeLocal == NodeToFind) {
							return true;
						}
					} else {
						if (CurrentConnection.NodeRemote == NodeToFind) {
							return true;
						}
					}
				}

				foreach (var CurrentConnection in NodeToSearch.GetConnections()) {
					if (NodeToSearch == CurrentConnection.NodeRemote) {
						if (SearchNode(CurrentConnection.NodeLocal, NodeToFind, visited)) {
							return true;
						}
					} else {
						if (SearchNode(CurrentConnection.NodeRemote, NodeToFind, visited)) {
							return true;
						}
					}
				}
			}
			return false;
		}

		public ICollection<Memo> Memos {
			get {
				lock (memos)
					return memos.Values.ToArray();
			}
		}

		internal void AddMemo (Memo memo)
		{
			if (memo.ID == null) {
				throw new Exception("Cannot add a memo with no ID");
			}

			lock (memos) {
				memos.Add(memo.ID, memo);
			}

			OnMemoAdded(memo);
		}
		
		internal void RemoveMemo (Memo memo)
		{
			lock (memos) {
				memos.Remove(memo.ID);
			}

			OnMemoDeleted(memo);
		}
		
		internal bool HasMemo (string id)
		{
			lock (memos)
				return memos.ContainsKey(id);
		}
		
		internal Memo GetMemo (string id)
		{
			lock (memos) {
				return memos[id];
			}
		}
		
		internal void AddOrUpdateMemo (Memo memo)
		{
			if (memo == null || string.IsNullOrEmpty(memo.ID) || memo.Node == null) {
				return;
			}
			Memo updated = null;
			bool added = false;
			lock (memos) {
				if (memos.TryGetValue(memo.ID, out var existingMemo)) {
					if (!string.Equals(existingMemo.Node?.NodeID, memo.Node.NodeID, StringComparison.OrdinalIgnoreCase)) {
						LoggingService.LogWarning("Blocked memo overwrite attempt on memo {0} from mismatched author {1}.", memo.ID, memo.Node.NodeID);
						return;
					}
					if (Core.IsLocalNode(existingMemo.Node)) {
						return;
					}
					existingMemo.UpdateFromVerified(memo);
					updated = existingMemo;
				} else {
					memos.Add(memo.ID, memo);
					added = true;
				}
			}

			if (added) {
				OnMemoAdded(memo);
			} else if (updated != null) {
				OnMemoUpdated(updated);
			}
		}

		public ICollection<ChatRoom> ChatRooms {
			get {
				lock (chatRooms) {
					return chatRooms.Values.ToArray();
				}
			}
		}

		internal void AddChatRoom (ChatRoom room)
		{
			lock (chatRooms) {
				chatRooms.Add(room.Id, room);
			}
		}

		internal void RemoveChatRoom (ChatRoom room)
		{
			lock (chatRooms) {
				chatRooms.Remove(room.Id);
			}
		}

		internal bool HasChatRoom (string id)
		{
			lock (chatRooms) {
				return chatRooms.ContainsKey(id);
			}
		}
		
		public ChatRoom GetChatRoom (string id)
		{
			lock (chatRooms)
			{
			    if (!chatRooms.ContainsKey(id)) {
					return null;
				}
			    return chatRooms[id];
			}
		}

		public void PostMemo (Memo memo)
		{
			lock (memos) {
				if (!memos.ContainsKey(memo.ID)) {
					AddMemo(memo);
				} else {
					OnMemoUpdated(memo);
				}
			}
			SendBroadcast(MessageBuilder.CreateAddMemoMessage(memo), LocalNode);
			
			Core.Settings.SyncNetworkInfoAndSave(Core);
		}

		public void DeleteMemo(Memo m)
		{
			if (Core.IsLocalNode(m.Node)) {
				RemoveMemo(m);
				SendBroadcast(MessageBuilder.CreateDelMemoMessage(m), LocalNode);
			} else {
				throw new InvalidOperationException();
			}
			
			Core.Settings.SyncNetworkInfoAndSave(Core);
		}

		public void SendInfoToTrustedNode(Node node)
		{
			SendRoutedMessage(MessageBuilder.CreateMyInfoMessage(node));
		}

		public void SendInfoToTrustedNodes()
		{
			foreach (var n in Nodes.Values) {
				if (n.FinishedKeyExchange) {
					SendInfoToTrustedNode(n);
				}
			}
		}

		internal void SendFileDetails (Node to, LocalFile file)
		{
			var m = MessageBuilder.CreateFileDetailsMessage(to, file);
			SendRoutedMessage(m);
		}

		public void RequestAvatar (Node node)
		{
			var m = MessageBuilder.CreateRequestAvatarMessage(node);
			SendRoutedMessage(m);
		}

		public void SendAvatar (Node node)
		{
			if (localNode.AvatarSize > 0) {
				var data = Core.AvatarManager.GetAvatarBytes(localNode.NodeID);
				var m = MessageBuilder.CreateAvatarMessage(node, data);
				SendRoutedMessage(m);
			} else {
				throw new Exception("You do not have an avatar.");
			}
		}
		
		public void SendChatInvitation (Node node, ChatRoom room, string message, string password)
		{
			var m = MessageBuilder.CreateChatInviteMessage(node, room, message, password);
			SendRoutedMessage (m);
		}

		public void RequestPublicKey(Node node)
		{
			LoggingService.LogInfo("Requesting public key from {0}.", node);
			var m = MessageBuilder.CreateRequestKeyMessage(node);
			SendRoutedMessage(m);
		}
		
		internal void RequestDirectoryListing (string path)
		{
			var node = PathUtil.GetNode(Core, path);
			var remotePath = "/" + string.Join("/", path.Split('/').Slice(3));
			var message = MessageBuilder.CreateRequestDirectoryMessage(node, remotePath);
			SendRoutedMessage(message);
		}
		
		internal void RequestFileDetails (string path)
		{
			var remotePath = "/" + string.Join("/", path.Split('/').Slice(3));
			var message = new Message(this, MessageType.RequestFileDetails);
			message.To = PathUtil.GetNode(Core, path).NodeID;
			message.Content = remotePath;
			SendRoutedMessage(message);
		}

		public IFileTransfer DownloadFile (Node node, RemoteFile file)
		{
			if (node == null)
				throw new ArgumentNullException(nameof(node));
			if (file == null)
				throw new ArgumentNullException(nameof(file));

			return Core.FileTransferManager.StartTransfer(this, node, file);
		}

		internal string CreateMessageID()
		{
			while (true) {
				var id = Guid.NewGuid().ToString();
				if ((!routedMessages.ContainsKey(id)) && (!processedMessages.ContainsKey(id))) {
					return id;
				}
			}
		}

		internal void NewSessionKeyReady(DateTime timeReceived, object[] args)
		{
			try {
				var n = (Node)args[0];
				if (n.FinishedKeyExchange == false & n.RemoteHasKey == false) {
					n.RemoteHasKey = true;

					LoggingService.LogDebug("{0} received our session key request!", n);

					if (n.LocalHasKey) {
						LoggingService.LogInfo("Secure communication channel to {0} is now available", n);
						SendInfoToTrustedNode(n);
					}
				}
			} catch (Exception ex) {
				LoggingService.LogError(ex);
			}
		}

		internal void AppendNetworkState (NetworkState stateObject)
		{
			if (stateObject.KnownConnections != null) {
				foreach (var connection in stateObject.KnownConnections) {
					ProcessNewConnection (connection);
				}
			}

			if (stateObject.KnownChatRooms != null) {
				foreach (var roomInfo in stateObject.KnownChatRooms) {
					lock (chatRooms) {
						if (!chatRooms.ContainsKey(roomInfo.Id)) {
							var newRoom = new ChatRoom(this, roomInfo);
							AddChatRoom(newRoom);
						}
					}

					var realRoom = chatRooms[roomInfo.Id];

					foreach (var nodeId in roomInfo.Users) {
						var currentNode = GetNode(nodeId);
						if (currentNode != null) {
							if (!realRoom.Users.ContainsKey(currentNode.NodeID)) {
								if (currentNode.NodeID == Core.MyNodeID) {
									// err.. but.. i'm not in here!!
									LoggingService.LogWarning("Someone thought I was in {0} but I'm not!!", realRoom.Name);
									LeaveChat(realRoom);

								} else {
									realRoom.AddUser(currentNode);
									OnJoinedChat (new ChatEventArgs (currentNode, realRoom));
								}
							}
						} else {
							LoggingService.LogWarning("TRIED TO ADD NON-EXISTANT NODE {0} TO CHATROOM {1}", nodeId, roomInfo.Name);
						}
					}
				}
			}

			if (stateObject.KnownMemos != null) {
				foreach (var memoInfo in stateObject.KnownMemos) {
					var memo = new Memo(this, memoInfo);
					if (memo.Node == null || Core.IsLocalNode(memo.Node)) {
						continue;
					}
					if (!memo.Verify()) {
						LoggingService.LogWarning("Ignored invalid memo signature during Hello sync.");
						continue;
					}
					AddOrUpdateMemo(memo);
				}
			}
		}

		internal void ForwardMessage(Message m, LocalNodeConnection connection)
		{
			if (m.To == LocalNode.NodeID) {
				throw new InvalidOperationException();
			}

			if (LocalOnlyMessageTypes.IndexOf(m.Type) > -1) {
				LoggingService.LogWarning("Refused to forward LocalOnly message {0} from {1}.", m.Type, m.From);
				return;
			}

			if (m.To == BroadcastNodeID) {
				SendBroadcast(m, connection.NodeRemote);
				return;
			}

			var nextHop = FindNextHopConnection(m.To);
			if (nextHop != null && nextHop != connection) {
				if (!routedMessages.ContainsKey(m.MessageID)) {
					routedMessages.Add(m.MessageID);
					nextHop.SendMessage(m);
				}
				return;
			}

			// Only allow bootstrap key-exchange fallback before topology converges; drop unreachable unicasts cleanly
			if (m.Type == MessageType.NewSessionKey || m.Type == MessageType.RequestKey || m.Type == MessageType.MyKey) {
				SendBroadcast(m, connection.NodeRemote);
				return;
			}

			LoggingService.LogDebug("Dropped unreachable forwarded unicast {0} to {1}.", m.Type, m.To);
		}

		// XXX: Refactor this entire method!
		internal void ProcessMessage (object state)
		{
			Message message = null;
			LocalNodeConnection connection;
			try {
				var info = (MessageInfo)state;

				connection = info.Connection;
				message = info.Message;

				if (Connections.Contains(connection) == false || connection.ConnectionState == ConnectionState.Disconnected) {
					LoggingService.LogWarning("Network.ProcessMessage: Ignored message from disconnected connection.");
					return;
				}

				processedMessages.Purge();
				routedMessages.Purge();

				if (processedMessages.ContainsKey(message.MessageID)) {
					return;
				}

				processedMessages.Add(message.MessageID);

				if (message.To == BroadcastNodeID || message.To != LocalNode.NodeID) {
					if (LocalOnlyMessageTypes.IndexOf(message.Type) > -1) {
						LoggingService.LogWarning("Dropped non-local LocalOnly message {0} from {1}.", message.Type, message.From);
						return;
					}
					if (message.DecrementTtl()) {
						ForwardMessage(message, connection);
					} else {
						LoggingService.LogWarning("Dropped message {0} because TTL reached 0.", message.MessageID);
					}
					if (message.To != BroadcastNodeID)
						return;
				}

				TryGetTrustedNode(message.From, out var trustedNode);

				var content = message.Content;
				if (content == null && message.Type != MessageType.Test) {
					LoggingService.LogWarning("Ignored message {0} with null payload from {1}.", message.Type, message.From);
					return;
				}

				if (message.From == LocalNode.NodeID) {
					if (message.To != BroadcastNodeID) {
						throw new Exception ("Attempt to process our own message. Type: " + message.Type); 
					}
				    return;
				}

				Node messageFrom = null;
				bool createdTrustedNode = false;
				
				if (!TryGetNode(message.From, out messageFrom)) {
					var newNode = new Node(this, message.From);
					if (trustedNode != null) {
						newNode.NickName = string.IsNullOrWhiteSpace(trustedNode.Identifier) ? message.From[..12] : trustedNode.Identifier;
						newNode.Verified = true;
						createdTrustedNode = true;
					} else {
						newNode.NickName = "[" + message.From[..12] + "]";
					}
					AddNode(newNode);
					messageFrom = GetNode(message.From) ?? newNode;
				}

				if (createdTrustedNode && !messageFrom.FinishedKeyExchange) {
					messageFrom.CreateNewSessionKey();
				}

				if (trustedNode == null) {
					if (InsecureMessageTypes.IndexOf(message.Type) == -1) {
						SendNonCriticalError (messageFrom, new NotTrustedError());
						return;
					}
				}

				// Make sure nobody is trying to screw with us
				if (LocalOnlyMessageTypes.IndexOf (message.Type) > -1) {
					if (messageFrom != connection.NodeRemote) {
						SendCriticalError (messageFrom, new MeshworkError ("That message type is only valid for local connections."));
						return;
					}
				}

				// Well, if they sent us something we can assume they trust us 
				if (message.To != BroadcastNodeID) {
					messageFrom.RemotelyUntrusted = false;
				}
				
				if (connection != null && connection.RemoteNodeInfo != null && (message.From == connection.RemoteNodeInfo.NodeId && message.To == LocalNode.NodeID && message.Type == MessageType.CriticalError)) {
					var error = ((MeshworkError)(content));
					LoggingService.LogError("RECIEVED CRITICAL ERROR", error.Message);
					ReceivedCriticalError?.Invoke(connection, error);
					connection.Disconnect (error.ToException ());
					return;
				}

				switch (message.Type) {
					case MessageType.Ping:
						processor.ProcessPingMessage(messageFrom, (ulong)content);
						break;
					case MessageType.Pong:
						connection.ReceivedPong ((ulong)content);
						//processor.ProcessPongMessage(messageFrom, (ulong)content);
						break;
					case MessageType.Auth:
						processor.ProcessAuthMessage(connection, messageFrom, (AuthInfo)content, false);
						break;
					case MessageType.AuthReply:
						processor.ProcessAuthMessage(connection, messageFrom, (AuthInfo)content, true);
						break;
					case MessageType.RequestKey:
						processor.ProcessRequestKeyMessage(messageFrom);
						break;
					case MessageType.MyKey:
						processor.ProcessMyKeyMessage(messageFrom, (KeyInfo)content);
						break;
					case MessageType.RequestInfo:
						processor.ProcessRequestInfoMessage(messageFrom);
						break;
					case MessageType.NewSessionKey:
						processor.ProcessNewSessionKeyMessage(messageFrom, (byte[])content);
						break;
					case MessageType.MyInfo:
						processor.ProcessMyInfoMessage(messageFrom, (NodeInfo)content);
						break;
					case MessageType.NonCriticalError:
						processor.ProcessNonCriticalErrorMessage(messageFrom, 
								(MeshworkError)content);
						break;
					case MessageType.SearchRequest:
						processor.ProcessSearchRequestMessage (messageFrom, (SearchRequestInfo)content);
						break;
					case MessageType.SearchResult:
						processor.ProcessSearchResultMessage (messageFrom, (SearchResultInfo)content);
						break;
					/*
					case MessageType.SendFile:
						processor.ProcessSendFileMessage (messageFrom, (SharedFileInfo)content);
						break;
					*/
					case MessageType.RequestFile:
						processor.ProcessRequestFileMessage(messageFrom, (RequestFileInfo)content);
						break;
					case MessageType.ConnectionDown:
						processor.ProcessConnectionDownMessage (messageFrom, (ConnectionInfo)content);
						break;
					case MessageType.JoinChat:
						processor.ProcessJoinChatMessage (messageFrom, (ChatAction)content);
						break;
					case MessageType.LeaveChat:
						processor.ProcessLeaveChatMessage (messageFrom, (ChatAction)content);
						break;
					case MessageType.ChatInvite:
						processor.ProcessChatInviteMessage (messageFrom, (ChatInviteInfo)content);
						break;
					case MessageType.ChatroomMessage:
						processor.ProcessChatMessage (messageFrom, (ChatMessage)content);
						break;
					case MessageType.PrivateMessage:
						processor.ProcessPrivateMessage (messageFrom, content.ToString());
						break;
					case MessageType.Ready:
						processor.ProcessReadyMessage (connection, messageFrom); //, (NetworkState)content);
						break;	
					case MessageType.AddMemo:
						processor.ProcessAddMemoMessage (messageFrom, (MemoInfo)content);
						break;
					case MessageType.DeleteMemo:
						processor.ProcessDeleteMemoMessage (messageFrom, content.ToString ());
						break;
					case MessageType.RequestDirListing:
						processor.ProcessRequestDirListingMessage (messageFrom, content.ToString());
						break;
					case MessageType.RespondDirListing:
						Core.FileSystem.ProcessRespondDirListingMessage (this, messageFrom, (SharedDirectoryInfo)content);
						break;
					case MessageType.Ack:
						processor.ProcessAckMessage(messageFrom, content.ToString());
						break;
					case MessageType.Hello:
						processor.ProcessHelloMessage (messageFrom, (HelloInfo)content);
						break;
				//	case MessageType.NetworkState:
				//		AppendNetworkState ( content as NetworkState );
				//		//processor.ProcessNetworkStateMessage (
				//		break;
					case MessageType.RequestFileDetails:
						processor.ProcessRequestFileDetails(messageFrom, (string)content);					
						break;
					case MessageType.FileDetails:
						Core.FileSystem.ProcessFileDetailsMessage(this, messageFrom, (SharedFileListing)content);
						break;
					case MessageType.RequestFileChunk:
						processor.ProcessRequestFileChunkMessage(messageFrom, (RequestFileChunkInfo)content);
						break;
					case MessageType.FileChunkData:
						processor.ProcessFileChunkDataMessage(messageFrom, (FileChunkDataInfo)content);
						break;
					case MessageType.RequestAvatar:
						processor.ProcessRequestAvatarMessage(messageFrom);
						break;
					case MessageType.Avatar:
						processor.ProcessAvatarMessage(messageFrom, (byte[])content);
						break;
					case MessageType.Test:
						// Do nothing here.
						break;
					default:
						LoggingService.LogWarning("Received unhandled Message type: {0}, content: {1}", message.Type, content);
						break;
				}

				if (GetNode(message.From) != null) {
					if (TrustedNodes.ContainsKey(message.From) && MessageTypesToAck.IndexOf(message.Type) > -1) {
						SendRoutedMessage((MessageBuilder.CreateAckMessage(message.MessageID, messageFrom)));
					}
				}
			} catch (Exception ex) {
				// XXX: Better error handling!
				var messageType = (message != null) ? message.Type.ToString() : "(Unknown)";
				var messageFrom = (message != null) ? message.From : "(Unknown)";
				LoggingService.LogError("Network.ProcessMessage: Error processing message of type {0} from {1}: {2}", messageType, messageFrom, ex.ToString());
			}
		}

		internal void Cleanup()
		{
			var usersToDelete = new List<Node>();
			var chatRoomsToDelete = new List<ChatRoom>();

			Node[] nodeSnapshot;
			lock (nodes) {
				nodeSnapshot = nodes.Values.ToArray();
			}

			foreach (var n in nodeSnapshot) {
				if (CheckForRoute(LocalNode, n) == false && !(n == LocalNode)) {
					foreach (var r in ChatRooms) {
						var usersInRoomToDelete = new List<Node>();
						foreach (var n1 in r.Users.Values) {
							if (n1 == n) {
								usersInRoomToDelete.Add(n1);
							}
						}

						foreach (var r2 in usersInRoomToDelete) {
							r.RemoveUser(r2);
							OnLeftChat (new ChatEventArgs (r2, r));
						}

						if (r.Users.Count == 0) {
							chatRoomsToDelete.Add(r);
						}
					}
					usersToDelete.Add(n);
				}
			}

			foreach (var room in chatRoomsToDelete) {
				RemoveChatRoom(room);
			}

			foreach (var n in usersToDelete) {
				foreach (var c in n.GetConnections()) {
					if (c != null && Connections.Contains(c)) {
						RemoveConnection(c);
					}
				}
				if (GetNode(n.NodeID) != null) {
					RemoveNode(n);

					lock (memos) {
						var memosToRemove = new List<Memo>();
						foreach (var m in memos.Values) {
							if (m.Node == n) {
								memosToRemove.Add(m);
							}
						}
						memosToRemove.ForEach(delegate (Memo m) { RemoveMemo(m); });
					}

					LoggingService.LogInfo("{0} has disconnected from the network.", n);
					UserOffline?.Invoke(this, n);
				}
			}
			CleanupFinished?.Invoke(this, EventArgs.Empty);
		}

		private void ProcessNewConnection(ConnectionInfo connection)
		{
			if (!CryptoIdentity.IsValidNodeId(connection.SourceNodeID) || !CryptoIdentity.IsValidNodeId(connection.DestNodeID)) {
				LoggingService.LogWarning("Ignored invalid ConnectionInfo with malformed NodeIDs.");
				return;
			}

			var srcId = connection.SourceNodeID.ToUpperInvariant();
			var dstId = connection.DestNodeID.ToUpperInvariant();

			if (srcId == dstId || srcId == LocalNode.NodeID || dstId == LocalNode.NodeID) {
				if (srcId == LocalNode.NodeID || dstId == LocalNode.NodeID) {
					if (FindConnection(srcId, dstId) == null) {
						LoggingService.LogWarning("THAT CONNECTION DOESNT EXIST!!!" + connection.SourceNodeNickname + " <-> " + connection.DestNodeNickname);
						SendBroadcast(MessageBuilder.CreateConnectionDownMessage(srcId, dstId), LocalNode);
					}
				} else {
					LoggingService.LogWarning("Someone told me about an invalid connection - both sides are the same?! " + connection.SourceNodeNickname + " <-> " + connection.DestNodeNickname);
				}
				return;
			}

			// Guard topology growth against flooding
			if (Connections.Length >= 2048) {
				return;
			}

			Node newTrustedSource = null;
			Node newTrustedDest = null;

			if (FindConnection(srcId, dstId) == null) {
				var sourceNode = GetNode(srcId);
				var destNode = GetNode(dstId);

				if (sourceNode == null) {
					sourceNode = new Node(this, srcId) {
						NickName = string.IsNullOrWhiteSpace(connection.SourceNodeNickname) ? srcId[..12] : connection.SourceNodeNickname
					};
					if (TryGetTrustedNode(srcId, out _)) {
						sourceNode.Verified = true;
						newTrustedSource = sourceNode;
					}
					AddNode(sourceNode);
					sourceNode = GetNode(srcId) ?? sourceNode;
				} else if (!sourceNode.Verified && !string.IsNullOrWhiteSpace(connection.SourceNodeNickname)) {
					sourceNode.NickName = connection.SourceNodeNickname;
				}

				if (destNode == null) {
					destNode = new Node(this, dstId) {
						NickName = string.IsNullOrWhiteSpace(connection.DestNodeNickname) ? dstId[..12] : connection.DestNodeNickname
					};
					if (TryGetTrustedNode(dstId, out _)) {
						destNode.Verified = true;
						newTrustedDest = destNode;
					}
					AddNode(destNode);
					destNode = GetNode(dstId) ?? destNode;
				} else if (!destNode.Verified && !string.IsNullOrWhiteSpace(connection.DestNodeNickname)) {
					destNode.NickName = connection.DestNodeNickname;
				}

				if (FindConnection(srcId, dstId) == null) {
					var c = new RemoteNodeConnection(this) {
						NodeLocal = sourceNode,
						NodeRemote = destNode,
						ConnectionState = ConnectionState.Remote
					};
					AddConnection(c);
				}
			} else {
				var sourceNode = GetNode(srcId);
				var destNode = GetNode(dstId);
				if (sourceNode != null && !sourceNode.Verified && !string.IsNullOrWhiteSpace(connection.SourceNodeNickname)) {
					sourceNode.NickName = connection.SourceNodeNickname;
				}
				if (destNode != null && !destNode.Verified && !string.IsNullOrWhiteSpace(connection.DestNodeNickname)) {
					destNode.NickName = connection.DestNodeNickname;
				}
			}

			if (newTrustedSource != null && !newTrustedSource.FinishedKeyExchange) {
				newTrustedSource.CreateNewSessionKey();
			}
			if (newTrustedDest != null && !newTrustedDest.FinishedKeyExchange) {
				newTrustedDest.CreateNewSessionKey();
			}
		}

	
		internal void RaiseUpdateNodeInfo (string oldNickname, Node node)
		{
			if (oldNickname != node.NickName)
				LoggingService.LogInfo("{0} has changed their nickname to {1}.", oldNickname, node.NickName);
				
			if (UpdateNodeInfo != null) {
				UpdateNodeInfo(this, oldNickname, node);
			}
		}

		internal void RaiseReceivedNonCriticalError (Node from, MeshworkError error)
		{
			LoggingService.LogWarning("RECEIVE NONCRITICALERROR: " + error.Message);
			
			if (ReceivedNonCriticalError != null)
				ReceivedNonCriticalError(this, from, error);
		}

		protected virtual void OnMemoDeleted (Memo memo)
		{
			LoggingService.LogInfo("Memo deleted: " + memo.Subject);

			if (MemoDeleted != null) {
				MemoDeleted (this, memo);
			}
		}

		internal void RaiseReceivedDirListing (Node node, RemoteDirectory directory)
		{
			if (ReceivedDirListing != null)
				ReceivedDirListing(this, node, directory);
	    }
		
		internal void RaiseReceivedFileDetails (RemoteFile file)
		{
			if (ReceivedFileDetails != null)
				ReceivedFileDetails(this, file);
		}
	       
		internal void RaiseLeftChat (Node node, ChatRoom room)
		{
			OnLeftChat (new ChatEventArgs (node, room));
		}
			
		protected virtual void OnLeftChat (ChatEventArgs args)
		{
			LoggingService.LogInfo("{0} has left {1}", args.Node.NickName, args.Room.Name);
		    
			if (LeftChat != null) {
				LeftChat (this, args);
			}
		}
		
		protected virtual void OnMemoUpdated (Memo memo)
		{
			LoggingService.LogInfo("Memo updated: {0} by {1}.", memo.Subject, memo.Node);
			
			if (MemoUpdated != null) {
				MemoUpdated (this, memo);
			}
		}

		protected virtual void OnMemoAdded (Memo memo)
		{
			LoggingService.LogInfo("Memo added: {0} by {1}", memo.Subject, memo.Node);
			
			if (MemoAdded != null) {
				MemoAdded(this, memo);
			}
		}

		internal void RaiseJoinedChat (Node node, ChatRoom room)
		{
			OnJoinedChat (new ChatEventArgs (node, room));
		}

		protected virtual void OnJoinedChat (ChatEventArgs args)
		{
			LoggingService.LogInfo("{0} has joined {1}", args.Node.NickName, args.Room.Name);

			if (JoinedChat != null) {
				JoinedChat (this, args);
			}
		}

		internal void RaisePrivateMessage (Node messageFrom, string messageText)
		{
			if (PrivateMessage != null)
				PrivateMessage (this, messageFrom, messageText);
		}
	
		/*
		internal void RaiseFileOffered (Node messageFrom, SharedFileInfo file)
		{
			OnFileOffered (new FileOfferedEventArgs (messageFrom, file));
		}

		protected virtual void OnFileOffered (FileOfferedEventArgs args)
		{
			if (FileOffered != null) {
				FileOffered (this, args);
			}
		}
		*/
		
		internal void RaiseChatMessage (ChatRoom room, Node messageFrom, string messageText)
		{
			if (ChatMessage != null) 
				ChatMessage(room, messageFrom, messageText);
		}

		internal void RaiseReceivedChatInvite (Node from, ChatInviteInfo invitation)
		{
			if (ReceivedChatInvite != null) {
				if (chatRooms.ContainsKey(invitation.RoomId)) {
					var room = chatRooms[invitation.RoomId];
					ReceivedChatInvite(this, from, room, invitation);
				} else {
					LoggingService.LogWarning("Ignored invitation for non-existent chatroom: {0}", invitation.RoomName);
				}
			}
		}

		internal bool RaiseReceivedKey (LocalNodeConnection connection, KeyInfo key)
		{
			return OnReceivedKey(new ReceivedKeyEventArgs(connection, key));
		}
			
		internal bool RaiseReceivedKey (Node node, KeyInfo key)
		{
			return OnReceivedKey(new ReceivedKeyEventArgs(node, key));
		}

		protected virtual bool OnReceivedKey (ReceivedKeyEventArgs args)
		{
		    if (ReceivedKey != null) {
				return ReceivedKey (this, args);
			}
		    return false;
		}

		internal void RaiseReceivedSearchResult (Node node, SearchResultInfo result)
		{
			if (ReceivedSearchResult != null) {
				ReceivedSearchResult(this, new SearchResultInfoEventArgs(node, result));
			}
		}

		internal void RaiseReceivedAvatar (Node node, byte[] avatarData)
		{
			if (ReceivedAvatar != null) {
				ReceivedAvatar(this, node, avatarData);
			}
		}

		public void ConnectTo (ITransport transport)
		{
			ConnectTo(transport, null);
		}

		public void ConnectTo (ITransport transport, TransportCallback callback)
		{
			transport.Network = this;
			Core.ConnectTo(transport, callback);
		}

		/// <summary>
		/// Connects directly to a peer by automatically choosing the best available transport:
		/// 1) Local LAN TCP (if discovered via signed LAN beacon, desktop only)
		/// 2) Advertised direct TCP destination (desktop only, with automatic P2P NAT-traversal fallback on failure)
		/// 3) Peer-to-peer NAT-traversing transport via signaling relays (browser or NAT fallback)
		/// </summary>
		public async System.Threading.Tasks.Task<string> ConnectToPeerAsync(Node target, System.Threading.CancellationToken ct = default)
		{
			if (target == null) {
				throw new ArgumentNullException(nameof(target));
			}
			if (target == LocalNode || string.Equals(target.NodeID, LocalNode.NodeID, StringComparison.OrdinalIgnoreCase)) {
				throw new InvalidOperationException("Cannot connect to your own node.");
			}

			var peerName = target.NickName ?? target.NodeID[..Math.Min(8, target.NodeID.Length)];

			// Already directly connected or connecting?
			if (LocalConnections.Any(c =>
				    c.ConnectionState != ConnectionState.Disconnected &&
				    (string.Equals(c.NodeRemote?.NodeID, target.NodeID, StringComparison.OrdinalIgnoreCase) ||
				     string.Equals(c.RemoteNodeInfo?.NodeId, target.NodeID, StringComparison.OrdinalIgnoreCase)))) {
				return $"Already directly connected to {peerName}.";
			}

			var hasSignaling = Core.WebRtcAdapter != null && Core.SignalingService.Relays.Length > 0;

			async System.Threading.Tasks.Task StartSignalingFallbackAsync()
			{
				await Core.SignalingService.StartAsync(ct).ConfigureAwait(false);
				await Core.SignalingService.RegisterNetworkAsync(this, ct).ConfigureAwait(false);
				await Core.SignalingService.InitiatePeerConnectionAsync(this, target.NodeID, ct).ConfigureAwait(false);
			}

			if (!System.OperatingSystem.IsBrowser()) {
				ITransport directTransport = null;
				string statusText = null;

				// 1. Prefer verified LAN discovery endpoint (lowest latency, works behind NAT on same Wi-Fi/LAN)
				var nearby = Core.LanDiscovery.DiscoveredPeers
					.FirstOrDefault(p => string.Equals(p.NodeId, target.NodeID, StringComparison.OrdinalIgnoreCase));
				if (nearby != null && nearby.Port > 0) {
					directTransport = new TcpTransport(nearby.Address, nearby.Port, ConnectionType.NodeConnection);
					statusText = $"Connecting to {peerName} on local network…";
				} else if (target.FirstConnectableDestination != null) {
					// 2. Direct advertised TCP destination
					directTransport = target.FirstConnectableDestination.CreateTransport(ConnectionType.NodeConnection);
					statusText = $"Connecting directly to {peerName}…";
				}

				if (directTransport != null) {
					if (hasSignaling) {
						// If direct TCP fails before reaching Ready (e.g. peer is behind a NAT/firewall),
						// automatically fall back to NAT-traversing P2P signaling without bothering the user.
						var fallbackTriggered = 0;
						directTransport.Disconnected += (t, ex) => {
							if (ex != null &&
							    System.Threading.Interlocked.Exchange(ref fallbackTriggered, 1) == 0 &&
							    !ReadyLocalConnections.Any(c => string.Equals(c.NodeRemote?.NodeID, target.NodeID, StringComparison.OrdinalIgnoreCase))) {
								LoggingService.LogInfo("Direct TCP to {0} failed ({1}); falling back to P2P NAT traversal.", peerName, ex.Message);
								_ = System.Threading.Tasks.Task.Run(() => StartSignalingFallbackAsync());
							}
						};
					}

					ConnectTo(directTransport);
					return statusText;
				}
			}

			// 3. Browser or no direct address advertised -> NAT-traversing P2P connection
			if (Core.WebRtcAdapter != null) {
				await StartSignalingFallbackAsync().ConfigureAwait(false);
				return $"Connecting to {peerName}…";
			}

			throw new InvalidOperationException($"No reachable address or P2P relay available for {peerName}.");
		}

		internal void RegisterAckMethod(string messageId, AckMethod method)
		{
			lock (ackMethods) {
				// Prune stale un-ACKed entries older than 5 minutes
				if (ackMethods.Count > 64) {
					var cutoff = DateTime.UtcNow.AddMinutes(-5);
					var expired = ackMethods.Where(kv => kv.Value.CreatedAt < cutoff).Select(kv => kv.Key).ToList();
					foreach (var key in expired) {
						ackMethods.Remove(key);
					}
				}
				ackMethods[messageId] = method;
			}
		}

		internal bool TryConsumeAckMethod(string messageId, string fromNodeId, out AckMethod method)
		{
			lock (ackMethods) {
				if (ackMethods.TryGetValue(messageId, out method)) {
					if (!string.IsNullOrEmpty(method.ExpectedFromNodeId) &&
					    !string.Equals(method.ExpectedFromNodeId, fromNodeId, StringComparison.OrdinalIgnoreCase)) {
						LoggingService.LogWarning("Ignored Ack for {0} from unexpected sender {1} (expected {2}).",
							messageId, fromNodeId, method.ExpectedFromNodeId);
						method = null;
						return false;
					}
					ackMethods.Remove(messageId);
					return true;
				}
				method = null;
				return false;
			}
		}

		public IDictionary<string, AckMethod> AckMethods {
			get {
				lock (ackMethods) {
					return new Dictionary<string, AckMethod>(ackMethods);
				}
			}
		}
	}
}
