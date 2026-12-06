//
// TrustedNodeInfo.cs: A trusted node
//
// Author:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2005 FileFind.net (http://filefind.net)
//

using System;
using System.Collections.Generic;
using Meshwork.Backend.Core.Destination;
using Meshwork.Backend.Core.Protocol;

namespace Meshwork.Backend.Core
{
	public class TrustedNodeInfo
	{
	    public TrustedNodeInfo()
	    {
	    }

	    public TrustedNodeInfo(PublicKey publicKey)
	    {
	        Identifier = publicKey.Nickname;
	        NodeId = publicKey.Fingerprint;
	        PublicKey = publicKey.Fingerprint;
	    }

	    public TrustedNodeInfo(
	        string identifier,
	        string nodeId,
	        string publicKey)
	    {
	        Identifier = identifier;
	        NodeId = nodeId?.ToUpperInvariant();
	        PublicKey = string.IsNullOrWhiteSpace(publicKey) ? NodeId : publicKey.Trim().ToUpperInvariant();
	    }

	    public string Identifier { get; set; }

	    public string NodeId { get; set; }

	    public bool AllowProfile { get; set; } = true;

	    public bool AllowNetworkInfo { get; set; } = true;

	    public bool AllowSharedFiles { get; set; } = true;

	    public bool AllowAutoConnect { get; set; } = true;

	    public bool AllowConnect { get; set; } = true;

	    public string PublicKey { get; set; }

	    public DateTime? LastConnected { get; set; }

	    public IList<DestinationInfo> DestinationInfos { get; set; } = new List<DestinationInfo>();

	    public byte[] GetPublicKeyBytes()
	    {
	        var hex = CryptoIdentity.IsValidNodeId(PublicKey) ? PublicKey : NodeId;
	        if (!CryptoIdentity.IsValidNodeId(hex)) {
	            throw new InvalidOperationException($"Trusted node '{Identifier}' does not have a valid Ed25519 public key.");
	        }
	        return Convert.FromHexString(hex);
	    }

	    public bool VerifySignature(byte[] data, byte[] signature)
	    {
	        var keyHex = CryptoIdentity.IsValidNodeId(PublicKey) ? PublicKey : NodeId;
	        return CryptoIdentity.Verify(keyHex, data, signature);
	    }

	    public IDestination[] GetDestinations(Core core)
	    {
            var result = new List<IDestination>();
            if (DestinationInfos == null) {
                return result.ToArray();
            }
            foreach (var info in DestinationInfos) {
                if (info.IsSupported(core)) {
                    info.CreateAndAddDestination(core, result);
                }
            }
            return result.ToArray();
		}

		public IDestination GetFirstConnectableDestination(Core core)
		{
            var destinations = GetConnectableDestinations(core);
            return destinations.Length == 0 ? null : destinations[0];
		}

		/// <summary>Get a list of destinations that we can connect to.</summary>
		public IDestination[] GetConnectableDestinations(Core core)
		{
            return DestinationManager.GetConnectableDestinations(GetDestinations(core));
		}

	    public void Update(NodeInfo nodeInfo)
	    {
	        Identifier = nodeInfo.NickName;
	        DestinationInfos = nodeInfo.DestinationInfos != null
	            ? new List<DestinationInfo>(nodeInfo.DestinationInfos).AsReadOnly()
	            : new List<DestinationInfo>().AsReadOnly();
	    }
	}
}
