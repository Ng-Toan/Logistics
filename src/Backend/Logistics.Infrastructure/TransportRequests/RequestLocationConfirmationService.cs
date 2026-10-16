using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Logistics.Infrastructure.Authentication;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Geospatial;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.ValueObjects;
using Microsoft.Extensions.Options;

namespace Logistics.Infrastructure.TransportRequests;

// This is an authenticated Admin acknowledgement, not a claim that a provider verified
// a physical place. Area status is independently recomputed server-side.
public sealed class RequestLocationConfirmationService(
    IOptions<JwtOptions> options, IServiceAreaValidator area, TimeProvider clock)
    : IRequestLocationConfirmationService
{
    private sealed record Receipt(Guid Key, string Address, decimal Latitude, decimal Longitude, DateTimeOffset At);
    private byte[] Sign(byte[] payload) => HMACSHA256.HashData(
        SHA256.HashData(Encoding.UTF8.GetBytes("Logistics.LOG21.Location.v1\0" + options.Value.SigningKey)), payload);

    public RequestLocationConfirmationResponse Confirm(ConfirmRequestLocationRequest request)
    {
        var validation = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        if (!System.ComponentModel.DataAnnotations.Validator.TryValidateObject(request,
                new(request), validation, true))
            throw new BadRequestException("Địa chỉ hoặc tọa độ xác nhận không hợp lệ.");
        var check = area.Validate(new GeoCoordinate((double)request.Latitude!.Value, (double)request.Longitude!.Value));
        if (!check.IsInServiceArea.HasValue) throw new GeoProviderException(GeoFailure.ServiceAreaUnavailable);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Receipt(request.ClientKey, request.Address.Trim(),
            request.Latitude.Value, request.Longitude.Value, clock.GetUtcNow()));
        return new(Convert.ToBase64String(payload) + "." + Convert.ToBase64String(Sign(payload)), check.IsInServiceArea.Value);
    }

    public DateTimeOffset Validate(RequestStopInput stop)
    {
        try
        {
            var parts = stop.LocationConfirmationToken?.Split('.') ?? [];
            if (parts.Length != 2) throw new FormatException();
            var payload = Convert.FromBase64String(parts[0]);
            if (!CryptographicOperations.FixedTimeEquals(Sign(payload), Convert.FromBase64String(parts[1])))
                throw new FormatException();
            var receipt = JsonSerializer.Deserialize<Receipt>(payload) ?? throw new FormatException();
            if (receipt.Key != stop.ClientKey || receipt.Address != stop.Address.Trim()
                || receipt.Latitude != stop.Latitude || receipt.Longitude != stop.Longitude
                || receipt.At > clock.GetUtcNow()) throw new FormatException();
            return receipt.At;
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException)
        {
            throw new BadRequestException("Xác nhận vị trí không hợp lệ hoặc không còn khớp với điểm. Hãy xác nhận lại trên Map.");
        }
    }
}
