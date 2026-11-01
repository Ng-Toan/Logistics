using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.Quotations;

namespace Logistics.Application.Quotations;

public static class QuotationDraftValidator
{
    public static IReadOnlyDictionary<string, string[]> Validate(QuotationDraftInput input)
    {
        var errors = new Dictionary<string, List<string>>();
        void Check(object item, string prefix)
        {
            var results = new List<ValidationResult>();
            Validator.TryValidateObject(item, new(item), results, true);
            foreach (var error in results)
                foreach (var field in error.MemberNames.DefaultIfEmpty(""))
                {
                    var key = string.IsNullOrEmpty(prefix) ? field : $"{prefix}.{field}";
                    if (!errors.TryGetValue(key, out var messages)) errors[key] = messages = [];
                    messages.Add(error.ErrorMessage ?? "Dữ liệu không hợp lệ.");
                }
        }
        Check(input, "");
        if (input.Items is not null)
            for (var i = 0; i < input.Items.Count; i++)
                if (input.Items[i] is { } item) Check(item, $"Items[{i}]");
        return errors.ToDictionary(p => p.Key, p => p.Value.Distinct().ToArray());
    }
}
