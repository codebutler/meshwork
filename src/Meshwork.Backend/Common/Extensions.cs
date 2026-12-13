using System;

namespace Meshwork.Common
{
	public static class Extensions
	{
		public static T[] Slice<T>(this T[] source, int start)
		{
			return Slice(source, start, -1);
		}

		public static T[] Slice<T>(this T[] source, int start, int count)
		{
			if (source == null) {
				throw new ArgumentNullException(nameof(source));
			}

			if (start < 0) {
				start = Math.Max(0, source.Length + start);
			}

			if (start >= source.Length) {
				return Array.Empty<T>();
			}

			if (count < 0) {
				count = source.Length - Math.Abs(count) - start + 1;
			}

			if (count > source.Length - start) {
				count = source.Length - start;
			}

			if (count <= 0) {
				return Array.Empty<T>();
			}

			var result = new T[count];
			Array.Copy(source, start, result, 0, count);
			return result;
		}
	}
}
