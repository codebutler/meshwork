//
// NodeConnectionCollection.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2006-2008 FileFind.net (http://filefind.net)
//

using System;
using System.Collections.Generic;

namespace Meshwork.Backend.Core.Collections
{
	public class NodeConnectionCollection : List<INodeConnection>
	{
		Network network;

		public NodeConnectionCollection (Network network)
		{
			this.network = network;
		}

		public new void Add (INodeConnection c)
		{
			if (c.NodeLocal == null) {
				throw new Exception("Trying to add a connection with no NodeLocal object!!");
			}
			if (c is RemoteNodeConnection && c.NodeRemote == null) {
				throw new Exception("Trying to add a connection with no NodeRemote object!!");
			}
			base.Add(c);
		}
	}
}
