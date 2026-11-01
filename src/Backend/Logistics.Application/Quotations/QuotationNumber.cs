using System.Globalization;
namespace Logistics.Application.Quotations;
public static class QuotationNumber
{
    public static string Format(long reservedIdentity)
        => reservedIdentity > 0 ? "QUO-" + reservedIdentity.ToString("D6", CultureInfo.InvariantCulture)
            : throw new ArgumentOutOfRangeException(nameof(reservedIdentity));
}
