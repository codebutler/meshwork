//
// ChatRoom.cs: A Meshwork chat room
//
// Author:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2005-2006 FileFind.net (http://filefind.net)
//

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Common;

namespace Meshwork.Backend.Core
{
	public class ChatRoom
	{
	    private string password;
	    private byte[] cachedMasterKey;
	    private readonly object usersLock = new object();
	    private readonly Dictionary<string, Node> users = new Dictionary<string, Node>();

	    public ChatRoom (Network network, string id, string name)
		{
			Network = network;
			Id = id ?? string.Empty;
			Name = name ?? string.Empty;
		}

		internal ChatRoom (Network network, ChatRoomInfo info)
		{
			Network = network;
			Id = info.Id ?? string.Empty;
			Name = info.Name ?? string.Empty;
		}

	    [Obsolete]
	    public Dictionary<string, object> Properties { get; } = new Dictionary<string, object>();

		public Network Network { get; }

	    public string Id { get; }

	    public string Name { get; }

	    public IDictionary<string, Node> Users {
			get {
				lock (usersLock) {
					return new ReadOnlyDictionary<string, Node>(new Dictionary<string, Node>(users));
				}
			}
		}

	    internal void AddUser (Node node)
		{
			lock (usersLock) {
				users[node.NodeID] = node;
			}
		}

		internal void RemoveUser (Node node)
		{
			lock (usersLock) {
				users.Remove(node.NodeID);
			}
		}

		internal byte[] MasterKey => cachedMasterKey;

		public string Password {
			get {
				return password;
			}
			internal set {
				if (!string.IsNullOrEmpty(value)) {
					var derived = Encryption.DeriveRoomMasterKey(Name, value);
					if (!TestPasswordWithMasterKey(value, derived)) {
						throw new ArgumentException("Invalid password");
					}
					password = value;
					cachedMasterKey = derived;
				} else {
					password = null;
					cachedMasterKey = null;
				}
			}
		}

		public bool HasPassword => !string.Equals(Id, Common.Utils.SHA512Str(Name), StringComparison.OrdinalIgnoreCase);

	    public bool InRoom {
			get {
				lock (usersLock) {
					return users.ContainsKey(Network.Core.MyNodeID);
				}
			}
		}

	    public bool TestPassword (string candidatePassword)
		{
			if (!HasPassword)
				return true;
			if (string.IsNullOrEmpty(candidatePassword))
				return false;

			var derived = Encryption.DeriveRoomMasterKey(Name, candidatePassword);
			return TestPasswordWithMasterKey(candidatePassword, derived);
		}

		private bool TestPasswordWithMasterKey(string candidatePassword, byte[] derivedMasterKey)
		{
			if (!HasPassword) {
				return true;
			}
			return string.Equals(Id, Encryption.ComputeProtectedRoomId(Name, derivedMasterKey), StringComparison.OrdinalIgnoreCase);
		}
	}
}
