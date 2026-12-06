using System;
using System.IO;
using Meshwork.Backend.Core;

namespace Meshwork.Client.Console
{
 	public class SettingsCreator
	{
		public SettingsCreator (string fileName)
		{
			// Create settings file
			var settings = new Settings ();
			settings.FileName = fileName;

			System.Console.Write("NickName = ");
			var nickName = System.Console.ReadLine()?.Trim();
			settings.NickName = string.IsNullOrEmpty(nickName) ? Environment.UserName : nickName;

			System.Console.Write("\nReal Name = ");
			var realName = System.Console.ReadLine()?.Trim();
			settings.RealName = string.IsNullOrEmpty(realName) ? settings.NickName : realName;

			System.Console.Write("\nGenerating Ed25519 keypair....");

		    var identity = CryptoIdentity.Generate();
		    settings.PrivateKey = identity.ExportPrivateKeyBase64();

			System.Console.Write("Done!\n\nNow you need to define a network.\n\n");

			var networkInfo = new NetworkInfo();

			System.Console.Write("Network Name = ");
			var networkName = System.Console.ReadLine()?.Trim();
			networkInfo.NetworkName = string.IsNullOrEmpty(networkName) ? "Default Network" : networkName;

			settings.Networks.Add(networkInfo);

			System.Console.WriteLine("All done, saving settings now!");

			if (fileName.IndexOf(Path.DirectorySeparatorChar) > -1) {
				settings.DataPath = fileName.Substring(0, fileName.LastIndexOf(Path.DirectorySeparatorChar));
			} else {
				settings.DataPath = Environment.CurrentDirectory;
			}

			settings.SaveSettings();

			System.Console.WriteLine("WARNING: The first person who connects to me will become the admin!");
		}
	}
}
