//
// MessageContentClasses.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2006 FileFind.net (http://filefind.net)
//

using System;
using System.Collections.Generic;
using MessagePack;
using Meshwork.Backend.Core.Destination;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Common;

namespace Meshwork.Backend.Core.Protocol
{
	public struct NodeInfo
	{
		public string NodeID;
		public string NickName;
		public string RealName;
		public string Email;
		public string ClientName;
		public string ClientVersion;
		public long Bytes;
		public long Files;
		public long AvatarSize;
		public ConnectionInfo[] KnownConnections;
		public ChatRoomInfo[] KnownChatRooms;
		public MemoInfo[] KnownMemos;
		public DestinationInfo[] DestinationInfos;
		public bool? CanRelay;
	}

	public struct HelloInfo
	{
		public string MyNickName;
		public ConnectionInfo[] KnownConnections;
		public ChatRoomInfo[] KnownChatRooms;
		public MemoInfo[] KnownMemos;
	}

	public struct ChatAction
	{
		public string RoomId;
		public string RoomName;
	}

	public struct KeyInfo
	{
		public string Info;
		public string Key;
	}

	public struct ChatMessage
	{
		public string RoomId;
		public string RoomName;
		public string Message;
	}

	public struct AuthInfo
	{
		public int ProtocolVersion;
		public string NetworkName;
		public string NickName;
		public byte[] TransportTranscriptHash;
		public byte[] ChallengeNonce;
		public byte[] EchoedChallengeNonce;
	}

	public class SharedDirectoryInfo : ISharedListing
	{
		public string Name { get; set; }

		public string FullPath { get; set; }

		public string[] Directories { get; set; }

		public SharedFileListing[] Files { get; set; }

		[IgnoreMember]
		public long Size => Files == null ? 0 : Files.Length;

		public SharedDirectoryInfo()
		{
		}

		public SharedDirectoryInfo(LocalDirectory dir)
		{
			Name = dir.Name;
			FullPath = "/" + string.Join("/", dir.FullPath.Split('/').Slice(2));
		}
	}

	public struct SearchRequestInfo
	{
		public int Id;
		public string Query;
		public int Page;

		public SearchRequestInfo()
		{
		}

		public SearchRequestInfo(int id, string query, int page)
		{
			Id = id;
			Query = query;
			Page = page;
		}
	}

	public interface ISharedListing
	{
		string Name { get; }
		string FullPath { get; }
		long Size { get; }
	}

	public class SharedFileListing : ISharedListing
	{
		public string Name { get; set; }

		public string FullPath { get; set; }

		public long Size { get; set; }

		public string InfoHash { get; set; }

		public string SHA1 { get; set; }

		public FileType Type { get; set; }

		public int PieceLength { get; set; }

		public string[] Pieces { get; set; }

		public Dictionary<string, string> Metadata { get; set; }

		public SharedFileListing()
		{
		}

		public SharedFileListing(LocalFile file, bool includePieces)
		{
			if (string.IsNullOrEmpty(file.InfoHash)) {
				throw new ArgumentException("File must have InfoHash");
			}

			Name = file.Name;
			FullPath = "/" + string.Join("/", file.FullPath.Split('/').Slice(2));
			Size = file.Size;
			InfoHash = file.InfoHash;
			SHA1 = file.SHA1;
			Type = ClassifyFileType(file.Name);
			PieceLength = file.PieceLength;

			if (includePieces) {
				Pieces = file.Pieces;
			}
		}

		public static FileType ClassifyFileType(string fileName)
		{
			if (string.IsNullOrWhiteSpace(fileName)) {
				return FileType.Other;
			}

			var ext = System.IO.Path.GetExtension(fileName).ToLowerInvariant();
			return ext switch {
				".mp3" or ".flac" or ".wav" or ".ogg" or ".aac" or ".m4a" or ".opus" or ".wma" => FileType.Audio,
				".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".wmv" or ".m4v" or ".mpg" or ".mpeg" => FileType.Video,
				".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".tif" or ".tiff" or ".heic" => FileType.Image,
				".pdf" or ".txt" or ".md" or ".doc" or ".docx" or ".rtf" or ".odt" or ".csv" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".epub" => FileType.Document,
				_ => FileType.Other
			};
		}
	}

	public struct ConnectionInfo
	{
		public ConnectionInfo()
		{
		}

		public ConnectionInfo(string SourceNodeID, string SourceNodeNickname, string DestNodeID, string DestNodeNickname)
		{
			this.SourceNodeID = SourceNodeID;
			this.SourceNodeNickname = SourceNodeNickname;
			this.DestNodeID = DestNodeID;
			this.DestNodeNickname = DestNodeNickname;
		}

		public string SourceNodeID;
		public string SourceNodeNickname;
		public string DestNodeID;
		public string DestNodeNickname;
	}

	public struct ChatInviteInfo
	{
		public string RoomId;
		public string RoomName;
		public string Message;
		public string Password;
	}

	public struct ChatRoomInfo
	{
		public string Id;
		public string Name;
		public string[] Users;
	}

	public struct TransportDataInfo
	{
		public string ConnectionID;
		public byte[] Data;

		public TransportDataInfo()
		{
		}

		public TransportDataInfo(string connectionId, byte[] data)
		{
			ConnectionID = connectionId;
			Data = data;
		}
	}

	public struct RequestFileInfo
	{
		public string FullPath;
		public string TransferId;

		public RequestFileInfo()
		{
		}

		public RequestFileInfo(string fullPath, string transferId)
		{
			FullPath = fullPath;
			TransferId = transferId;
		}
	}

	public struct RequestFileChunkInfo
	{
		public string TransferId;
		public string FullPath;
		public int PieceIndex;

		public RequestFileChunkInfo()
		{
		}

		public RequestFileChunkInfo(string transferId, string fullPath, int pieceIndex)
		{
			TransferId = transferId;
			FullPath = fullPath;
			PieceIndex = pieceIndex;
		}
	}

	public struct FileChunkDataInfo
	{
		public string TransferId;
		public int PieceIndex;
		public byte[] Data;

		public FileChunkDataInfo()
		{
		}

		public FileChunkDataInfo(string transferId, int pieceIndex, byte[] data)
		{
			TransferId = transferId;
			PieceIndex = pieceIndex;
			Data = data;
		}
	}
}
