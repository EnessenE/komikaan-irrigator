using System.Globalization;

namespace komikaan.Irrigator.Extensions
{
    public static class DateExtensions
    {
        /// <summary>
        /// Parses a GTFS-RT <c>TripDescriptor.start_date</c> value (YYYYMMDD) into a date.
        /// Returns null for absent or malformed values so a bad feed cannot fail the import.
        /// </summary>
        public static DateOnly? ToServiceDate(this string? yyyymmdd)
        {
            if (string.IsNullOrWhiteSpace(yyyymmdd))
            {
                return null;
            }

            return DateOnly.TryParseExact(
                yyyymmdd,
                "yyyyMMdd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date)
                ? date
                : null;
        }
    }
}
