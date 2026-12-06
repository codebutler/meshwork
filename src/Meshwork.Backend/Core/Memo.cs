//
// Memo.cs: A memo
//
// Author:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2005-2006 FileFind.net (http://filefind.net)
//

using System;
using System.Text;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Common.Serialization;

namespace Meshwork.Backend.Core
{
	public class Memo
	{
		bool unread = true;
		byte[] signature;
		Node node;
		string id;
		string subject;
		string text;
		Network network;
		DateTime createdOn;

		public Memo (Network network, MemoInfo memoInfo)
		{
			this.network = network;
			id = memoInfo.ID;
			if (!string.IsNullOrEmpty(memoInfo.FromNodeID) && CryptoIdentity.IsValidNodeId(memoInfo.FromNodeID)) {
				var normalizedId = memoInfo.FromNodeID.ToUpperInvariant();
				if (network.TryGetNode(normalizedId, out var existing)) {
					node = existing;
				} else {
					node = new Node(network, normalizedId);
				}
			}
			createdOn = memoInfo.CreatedOn;
			signature = memoInfo.Signature;
			subject = memoInfo.Subject;
			text = memoInfo.Text;
		}

		public Memo (Network network)
		{
			this.network = network;
			node = network.LocalNode;
			createdOn = DateTime.UtcNow;
		}

		public string Subject {
			get => subject;
			set => subject = value;
		}

		public string Text {
			get {
				unread = false;
				return text;
			}
			set {
				text = value;
				unread = true;
			}
		}

		internal void UpdateFromVerified(Memo incoming)
		{
			subject = incoming.subject;
			text = incoming.text;
			signature = incoming.signature != null ? (byte[])incoming.signature.Clone() : null;
			createdOn = incoming.createdOn;
			unread = true;
		}

		public DateTime CreatedOn => createdOn;

		public Node Node => node;

		public string ID => id;

		public byte[] Signature => signature;

		public bool Unread => unread;

		public Network Network => network;

		public void Sign ()
		{
			if (id == null) {
				id = Guid.NewGuid().ToString();
			}
			var buf = Encoding.UTF8.GetBytes(CreateSignString());
			signature = Network.Core.Identity.Sign(buf);
		}

		public bool Verify ()
		{
			if (node == null || signature == null || string.IsNullOrEmpty(id)) {
				return false;
			}
			var buf = Encoding.UTF8.GetBytes(CreateSignString());
			if (network.TryGetTrustedNode(node.NodeID, out var trustedNode)) {
				return trustedNode.VerifySignature(buf, signature);
			}
			return CryptoIdentity.Verify(node.NodeID, buf, signature);
		}

		private string CreateSignString()
		{
			// Read backing fields directly so Verify() does not mutate Unread, and serialize canonically to prevent delimiter ambiguity
			return Json.Serialize(new object[] {
				node.NodeID,
				id ?? string.Empty,
				subject ?? string.Empty,
				createdOn.ToUniversalTime().ToString("O"),
				text ?? string.Empty
			});
		}
	}
}
