namespace Logistics.Application.Reports;

public static class ReportCsvSanitizer
{
    public static string SanitizeFormulaCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var firstChar = value[0];
        if (firstChar is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n' or '\0')
        {
            return "'" + value;
        }

        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                continue;
            }

            if (ch is '=' or '+' or '-' or '@')
            {
                return "'" + value;
            }

            break;
        }

        return value;
    }

    public static string EscapeCsvField(string? value)
    {
        var sanitized = SanitizeFormulaCell(value);
        if (sanitized.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return sanitized;
        }

        return "\"" + sanitized.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
