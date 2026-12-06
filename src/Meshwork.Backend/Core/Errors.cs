using System;
using MessagePack;

namespace Meshwork.Backend.Core
{
	[Union(0, typeof(MeshworkError))]
	[Union(1, typeof(InvalidNetworkNameError))]
	[Union(2, typeof(VersionMismatchError))]
	[Union(3, typeof(InvalidNicknameError))]
	[Union(4, typeof(FileTransferFirewallError))]
	[Union(5, typeof(FileTransferNoTransfersError))]
	[Union(6, typeof(DirectoryNotFoundError))]
	[Union(7, typeof(FileNotFoundError))]
	[Union(8, typeof(NotTrustedError))]
	[Union(9, typeof(ChunkTransferError))]
	public interface IMeshworkError
	{
		string Message { get; }
	}

	[MessagePackObject(true)]
	public class MeshworkError : IMeshworkError
	{
		public string MessageText { get; set; }

		public MeshworkError()
		{
		}

		public MeshworkError(string message)
		{
			MessageText = message;
		}

		public MeshworkError(string message, string[] format)
		{
			MessageText = string.Format(message, format);
		}

		[IgnoreMember]
		public virtual string Message => MessageText;

		public override string ToString() => Message ?? string.Empty;

		public Exception ToException() => new Exception(Message);
	}

	public abstract class FileTransferError : MeshworkError
	{
		public string TransferId { get; set; }

		protected FileTransferError()
		{
		}

		protected FileTransferError(string transferId)
		{
			TransferId = transferId;
		}
	}

	[MessagePackObject(true)]
	public class InvalidNetworkNameError : MeshworkError
	{
		public string TheirName { get; set; }
		public string OurName { get; set; }

		public InvalidNetworkNameError()
		{
		}

		public InvalidNetworkNameError(string theirName, string ourName)
		{
			TheirName = theirName;
			OurName = ourName;
		}

		[IgnoreMember]
		public override string Message =>
			$"Connection was closed because remote node is configured with a different network name ('{TheirName}' != '{OurName}').";
	}

	[MessagePackObject(true)]
	public class VersionMismatchError : MeshworkError
	{
		public string OtherVersion { get; set; } = string.Empty;

		public VersionMismatchError()
		{
		}

		public VersionMismatchError(string otherVersion)
		{
			OtherVersion = otherVersion ?? string.Empty;
		}

		[IgnoreMember]
		public override string Message {
			get {
				if (!string.IsNullOrEmpty(OtherVersion))
					return $"Incompatible Version ({OtherVersion})";
				return "Incompatible Version";
			}
		}
	}

	[MessagePackObject(true)]
	public class InvalidNicknameError : MeshworkError
	{
		[IgnoreMember]
		public override string Message => "Connection was closed because remote node supplied an invalid nickname.";
	}

	[MessagePackObject(true)]
	public class FileTransferFirewallError : MeshworkError
	{
		[IgnoreMember]
		public override string Message => "You cannot receive files because you are behind a firewall.";
	}

	[MessagePackObject(true)]
	public class FileTransferNoTransfersError : MeshworkError
	{
		[IgnoreMember]
		public override string Message =>
			"You cannot receive files because this node is configured not to allow incoming file transfer connections.";
	}

	[MessagePackObject(true)]
	public class DirectoryNotFoundError : MeshworkError
	{
		public string DirPath { get; set; }

		public DirectoryNotFoundError()
		{
		}

		public DirectoryNotFoundError(string notFoundDirPath)
		{
			DirPath = notFoundDirPath;
		}

		[IgnoreMember]
		public override string Message => $"The specified directory does not exist ({DirPath}).";
	}

	[MessagePackObject(true)]
	public class FileNotFoundError : FileTransferError
	{
		public string FilePath { get; set; }

		public FileNotFoundError()
		{
		}

		public FileNotFoundError(string filePath)
		{
			FilePath = filePath;
		}

		public FileNotFoundError(string filePath, string transferId) : base(transferId)
		{
			FilePath = filePath;
		}

		[IgnoreMember]
		public override string Message => $"The specified file does not exist ({FilePath}).";
	}

	[MessagePackObject(true)]
	public class NotTrustedError : MeshworkError
	{
		[IgnoreMember]
		public override string Message =>
			"I ignored a message from you because you are not in my trusted nodes list.";
	}

	[MessagePackObject(true)]
	public class ChunkTransferError : FileTransferError
	{
		public ChunkTransferError()
		{
		}

		public ChunkTransferError(string message, string transferId) : base(transferId)
		{
			MessageText = message;
		}
	}
}
