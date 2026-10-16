using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Logistics.Contracts.TransportRequests;

public static class ExactDecimalInput
{
    // Check lexical precision before decimal.TryParse can round a long mantissa.
    // Trailing zeros and JSON exponents do not change the SQL numeric value.
    public static bool TryParse(string text, int scale, out decimal value, bool allowExponent = false)
    {
        value = default;
        text = text.Trim();
        var match = Regex.Match(text, @"^[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE]([+-]?[0-9]+))?$");
        if (!match.Success || !allowExponent && match.Groups[1].Success) return false;
        var exponent = 0;
        if (match.Groups[1].Success && !int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out exponent)) return false;
        var mantissa = text.Split('e', 'E')[0].TrimStart('+', '-');
        var dot = mantissa.IndexOf('.');
        var fraction = dot < 0 ? 0 : mantissa.Length - dot - 1;
        var digits = mantissa.Replace(".", "");
        var significant = digits.TrimEnd('0');
        if (significant.Length > 0 && (long)fraction - exponent - (digits.Length - significant.Length) > scale) return false;
        return decimal.TryParse(text, allowExponent ? NumberStyles.Float
            : NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }
}

public abstract class ExactDecimalJsonConverter(int scale) : JsonConverter<decimal?>
{
    public override decimal? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        var text = reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString()!,
            JsonTokenType.Number => reader.HasValueSequence ? Encoding.UTF8.GetString(reader.ValueSequence.ToArray())
                : Encoding.UTF8.GetString(reader.ValueSpan),
            _ => throw new JsonException("Cần nhập một số hợp lệ.")
        };
        if (!ExactDecimalInput.TryParse(text, scale, out var value, allowExponent: true))
            throw new JsonException($"Số không hợp lệ hoặc vượt {scale} chữ số thập phân; không tự làm tròn.");
        return value;
    }
    public override void Write(Utf8JsonWriter writer, decimal? value, JsonSerializerOptions options)
    { if (value.HasValue) writer.WriteNumberValue(value.Value); else writer.WriteNullValue(); }
}
public sealed class ThreeDecimalJsonConverter() : ExactDecimalJsonConverter(3);
public sealed class SixDecimalJsonConverter() : ExactDecimalJsonConverter(6);
public sealed class TwoDecimalJsonConverter() : ExactDecimalJsonConverter(2);
