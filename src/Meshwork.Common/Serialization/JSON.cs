//
// Serialization.cs:
//
// Authors:
//   Eric Butler <eric@extremeboredom.net>
//
// (C) 2006 FileFind.net (http://filefind.net)
//

using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using MessagePack;
using MessagePack.Resolvers;

namespace Meshwork.Common.Serialization
{
	public static class MeshworkSerializer
	{
		private static readonly MessagePackSerializerOptions StandardOptions =
			ContractlessStandardResolver.Options;

		private static readonly MessagePackSerializerOptions Lz4Options =
			ContractlessStandardResolver.Options.WithCompression(MessagePackCompression.Lz4BlockArray);

		public static byte[] Serialize<T>(T value, bool compress = false)
		{
			return MessagePackSerializer.Serialize(value, compress ? Lz4Options : StandardOptions);
		}

		public static byte[] Serialize(object value, Type type, bool compress = false)
		{
			return MessagePackSerializer.Serialize(type, value, compress ? Lz4Options : StandardOptions);
		}

		public static T Deserialize<T>(ReadOnlyMemory<byte> data, bool compressed = false)
		{
			return MessagePackSerializer.Deserialize<T>(data, compressed ? Lz4Options : StandardOptions);
		}

		public static object Deserialize(ReadOnlyMemory<byte> data, Type type, bool compressed = false)
		{
			return MessagePackSerializer.Deserialize(type, data, compressed ? Lz4Options : StandardOptions);
		}

		public static string ToJsonForDebug(ReadOnlyMemory<byte> data, bool compressed = false)
		{
			return MessagePackSerializer.ConvertToJson(data, compressed ? Lz4Options : StandardOptions);
		}
	}

	public static class Json
	{
		private static readonly JsonSerializerOptions DefaultOptions = CreateOptions(writeIndented: false);
		private static readonly JsonSerializerOptions IndentedOptions = CreateOptions(writeIndented: true);

		private static JsonSerializerOptions CreateOptions(bool writeIndented)
		{
			var resolver = new DefaultJsonTypeInfoResolver();
			resolver.Modifiers.Add(typeInfo => {
				if (typeInfo.Kind != JsonTypeInfoKind.Object) {
					return;
				}
				for (var i = typeInfo.Properties.Count - 1; i >= 0; i--) {
					var prop = typeInfo.Properties[i];
					if (prop.AttributeProvider != null &&
					    prop.AttributeProvider.GetCustomAttributes(typeof(DontSerializeAttribute), inherit: true).Any()) {
						typeInfo.Properties.RemoveAt(i);
					}
				}
			});

			return new JsonSerializerOptions {
				IncludeFields = true,
				WriteIndented = writeIndented,
				PropertyNameCaseInsensitive = true,
				PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
				DefaultIgnoreCondition = JsonIgnoreCondition.Never,
				TypeInfoResolver = resolver
			};
		}

		public static string Serialize(object obj, bool indented = false)
		{
			if (obj == null) {
				return "null";
			}
			return JsonSerializer.Serialize(obj, obj.GetType(), indented ? IndentedOptions : DefaultOptions);
		}

		public static string Serialize<T>(T obj, bool indented = false)
		{
			return JsonSerializer.Serialize(obj, indented ? IndentedOptions : DefaultOptions);
		}

		public static object Deserialize(string json, Type type)
		{
			return JsonSerializer.Deserialize(json, type, DefaultOptions);
		}

		public static T Deserialize<T>(string json)
		{
			return JsonSerializer.Deserialize<T>(json, DefaultOptions);
		}
	}
}
