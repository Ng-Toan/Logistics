using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Application.TransportRequests;

public static class TransportRequestDraftValidator
{
    public static IReadOnlyDictionary<string, string[]> Validate(
        TransportRequestDraftInput request, TimeProvider? clock = null, bool requireHandling = true)
    {
        ArgumentNullException.ThrowIfNull(request);

        var errors = new Dictionary<string, List<string>>();

        void AddError(string field, string message)
        {
            if (!errors.TryGetValue(field, out var messages))
            {
                messages = [];
                errors[field] = messages;
            }

            if (!messages.Contains(message))
            {
                messages.Add(message);
            }
        }

        void ValidateObject(object value, string prefix)
        {
            var results = new List<ValidationResult>();

            Validator.TryValidateObject(
                value,
                new ValidationContext(value),
                results,
                validateAllProperties: true);

            foreach (var result in results)
            {
                var members = result.MemberNames.ToArray();

                if (members.Length == 0)
                {
                    AddError(
                        prefix,
                        result.ErrorMessage ?? "Dữ liệu không hợp lệ.");

                    continue;
                }

                foreach (var member in members)
                {
                    var field = string.IsNullOrEmpty(prefix)
                        ? member
                        : $"{prefix}.{member}";

                    AddError(
                        field,
                        result.ErrorMessage ?? "Dữ liệu không hợp lệ.");
                }
            }
        }

        ValidateObject(request, string.Empty);

        if (request.Stops is not null)
        {
            for (var index = 0; index < request.Stops.Count; index++)
            {
                var stop = request.Stops[index];

                if (stop is null)
                {
                    continue;
                }

                var prefix = $"Stops[{index}]";

                ValidateObject(stop, prefix);
                if (Logistics.Contracts.Quotations.HandlingProviderValidation.Error(stop.HandlingProvider, requireHandling || stop.Id is null) is { } handlingError)
                    AddError($"{prefix}.HandlingProvider", handlingError);

                // SQL lưu tọa độ dạng numeric(9,6).
                // Không âm thầm làm tròn vị trí người dùng chọn.
                if (stop.Latitude is decimal latitude
                    && decimal.Round(latitude, 6) != latitude)
                {
                    AddError(
                        $"{prefix}.Latitude",
                        "Vĩ độ tối đa 6 chữ số thập phân.");
                }

                if (stop.Longitude is decimal longitude
                    && decimal.Round(longitude, 6) != longitude)
                {
                    AddError(
                        $"{prefix}.Longitude",
                        "Kinh độ tối đa 6 chữ số thập phân.");
                }
            }
        }

        if (request.CargoLots is not null)
        {
            for (var index = 0; index < request.CargoLots.Count; index++)
            {
                var lot = request.CargoLots[index];

                if (lot is null)
                {
                    continue;
                }

                ValidateObject(lot, $"CargoLots[{index}]");
            }
        }

        if (clock is not null)
            foreach (var error in TransportRequestTimeRules.Validate(request, clock))
                foreach (var message in error.Value) AddError(error.Key, message);

        return errors.ToDictionary(
            entry => entry.Key,
            entry => entry.Value.ToArray());
    }
}
