using System;
using System.Collections.Generic;
using Meshwork.Backend.Core;

namespace Meshwork.Backend.Feature.FileBrowsing.Filesystem
{
	public static class PathUtil
	{
		public static string GetDirectoryName(string path)
		{
			path = CleanPath(path);
			var last = path.LastIndexOf('/');
			if (last == 0) {
				last++;
			}
			if (last > 0) {
				return path.Substring(0, last);
			}
			return path;
		}

		public static string GetBaseName(string path)
		{
			path = CleanPath(path);
			var i = path.LastIndexOf('/');
			return path.Substring(i + 1);
		}

		public static string GetParentPath(string path)
		{
			path = CleanPath(path);
			if (path == "/") return "/";
			var i = path.LastIndexOf('/');
			return i <= 0 ? "/" : path.Substring(0, i);
		}

		public static string Join(string path1, string path2)
		{
			if (path1 == null)
				throw new ArgumentNullException(nameof(path1));
			if (path2 == null)
				throw new ArgumentNullException(nameof(path2));

			var clean1 = CleanPath(path1);
			var clean2 = CleanPath(path2);
			if (clean2 == "/") {
				return clean1;
			}
			if (clean1 == "/") {
				return clean2;
			}
			return CleanPath($"{clean1}{clean2}");
		}

		public static bool AreEqual(string path1, string path2)
		{
			return CleanPath(path1) == CleanPath(path2);
		}

		public static Network GetNetwork(Core.Core core, string path)
		{
			var clean = CleanPath(path);
			var parts = clean.Split('/');
			var network = parts.Length > 1 ? core.GetNetwork(parts[1]) : null;
			if (network == null)
				throw new Exception("Network not found! " + path);
			return network;
		}

		public static Node GetNode(Core.Core core, string path)
		{
			var clean = CleanPath(path);
			var parts = clean.Split('/');
			if (parts.Length < 3)
				throw new Exception("Node not found! " + path);
			var network = core.GetNetwork(parts[1]);
			var node = network?.GetNode(parts[2]);
			if (node == null)
				throw new Exception("Node not found! " + path + " " + parts[2]);
			return node;
		}

		public static string CleanPath(string path)
		{
			if (string.IsNullOrWhiteSpace(path)) {
				return "/";
			}

			var normalized = path.Replace('\\', '/');
			var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
			var safeParts = new List<string>(parts.Length);

			foreach (var segment in parts) {
				if (segment == ".") {
					continue;
				}
				if (segment == "..") {
					throw new UnauthorizedAccessException($"Path traversal segment '..' is not allowed in path '{path}'.");
				}
				safeParts.Add(segment);
			}

			return "/" + string.Join("/", safeParts);
		}
	}
}
