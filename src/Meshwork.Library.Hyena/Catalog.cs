namespace Meshwork.Library.Hyena
{
    internal static class Catalog
    {
        public static string GetString(string s) => s;

        public static string GetPluralString(string singular, string plural, int n) =>
            n == 1 ? singular : plural;
    }
}
