using System.Globalization;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Services.Maps;

public static class RequestMapCoordinates
{
    public static bool TryRead(string lat, string lon, out decimal latitude, out decimal longitude)
    {
        longitude = default;
        return ExactDecimalInput.TryParse(lat, 6, out latitude) && latitude is >= -90 and <= 90
            && ExactDecimalInput.TryParse(lon, 6, out longitude) && longitude is >= -180 and <= 180;
    }
    public static (decimal Latitude, decimal Longitude) Normalize(double latitude, double longitude)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude)
            || latitude is < -90 or > 90 || longitude is < -180 or > 180)
            throw new ArgumentOutOfRangeException(nameof(latitude));
        decimal Convert(double value)
        {
            var parsed = decimal.Parse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
            var rounded = decimal.Round(parsed, 6, MidpointRounding.AwayFromZero);
            return rounded == 0 ? 0m : rounded;
        }
        return (Convert(latitude), Convert(longitude));
    }
}
