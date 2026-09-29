using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Logistics.Infrastructure.Persistence.Converters;

internal sealed class UpperSnakeCaseEnumConverter<TEnum>
    : ValueConverter<TEnum, string>
    where TEnum : struct, Enum
{
    public UpperSnakeCaseEnumConverter()
        : base(ToDatabaseExpression, FromDatabaseExpression)
    {
    }

    private static readonly Expression<Func<TEnum, string>> ToDatabaseExpression =
        value => EnumDatabaseValue.ToDatabase(value);

    private static readonly Expression<Func<string, TEnum>> FromDatabaseExpression =
        value => EnumDatabaseValue.FromDatabase<TEnum>(value);
}

internal static partial class EnumDatabaseValue
{
    public static string ToDatabase<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        return PascalCaseBoundaryRegex()
            .Replace(value.ToString(), "$1_$2")
            .ToUpperInvariant();
    }

    public static TEnum FromDatabase<TEnum>(string value)
        where TEnum : struct, Enum
    {
        var enumName = string.Concat(
            value.Split('_', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant()));

        return Enum.Parse<TEnum>(enumName, ignoreCase: true);
    }

    [GeneratedRegex("([a-z0-9])([A-Z])")]
    private static partial Regex PascalCaseBoundaryRegex();
}
