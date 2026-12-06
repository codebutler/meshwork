//
// MessageIdCollection.cs: Bounded thread-safe LRU message ID cache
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
	public class MessageIdCollection
	{
		private const int MaxEntries = 10_000;
		private static readonly TimeSpan EntryTtl = TimeSpan.FromMinutes(5);

		private readonly Dictionary<string, (DateTime AddedAt, LinkedListNode<string> Node)> entries =
			new Dictionary<string, (DateTime, LinkedListNode<string>)>();
		private readonly LinkedList<string> lruOrder = new LinkedList<string>();
		private readonly object syncLock = new object();

		public bool ContainsKey(string messageID)
		{
			if (messageID == null) {
				return false;
			}
			lock (syncLock) {
				return entries.ContainsKey(messageID);
			}
		}

		public void Add(string messageID)
		{
			if (messageID == null) {
				throw new ArgumentNullException(nameof(messageID));
			}

			lock (syncLock) {
				if (entries.TryGetValue(messageID, out var existing)) {
					lruOrder.Remove(existing.Node);
					lruOrder.AddLast(existing.Node);
					entries[messageID] = (DateTime.UtcNow, existing.Node);
					return;
				}

				while (entries.Count >= MaxEntries && lruOrder.First != null) {
					var oldest = lruOrder.First.Value;
					lruOrder.RemoveFirst();
					entries.Remove(oldest);
				}

				var node = lruOrder.AddLast(messageID);
				entries[messageID] = (DateTime.UtcNow, node);
			}
		}

		public void Remove(string messageID)
		{
			if (messageID == null) {
				return;
			}
			lock (syncLock) {
				if (entries.TryGetValue(messageID, out var existing)) {
					lruOrder.Remove(existing.Node);
					entries.Remove(messageID);
				}
			}
		}

		public void Purge()
		{
			var cutoff = DateTime.UtcNow - EntryTtl;
			lock (syncLock) {
				while (lruOrder.First != null) {
					var key = lruOrder.First.Value;
					if (entries.TryGetValue(key, out var entry) && entry.AddedAt <= cutoff) {
						lruOrder.RemoveFirst();
						entries.Remove(key);
					} else {
						break;
					}
				}
			}
		}
	}
}
