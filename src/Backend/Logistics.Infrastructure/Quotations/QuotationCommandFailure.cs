using Logistics.Application.Common.Exceptions;

namespace Logistics.Infrastructure.Quotations;

// Only known business errors are cached. Transport/configuration/unknown commit failures
// roll back and are not turned into a false completed business result.
public sealed record QuotationCommandFailure(string Kind, string Message, Dictionary<string, string[]>? Errors)
{
    public int Status => Kind switch { "not_found" => 404, "conflict" => 409, "business" => 422, _ => 400 };
    public static QuotationCommandFailure? From(Exception error) => error switch
    {
        ValidationException validation => new("validation", validation.Message, validation.Errors.ToDictionary(p => p.Key, p => p.Value)),
        BadRequestException => new("bad_request", error.Message, null),
        ConflictException => new("conflict", error.Message, null),
        NotFoundException => new("not_found", error.Message, null),
        BusinessRuleException => new("business", error.Message, null),
        _ => null
    };
    public Exception Restore() => Kind switch
    {
        "validation" => new ValidationException(Errors ?? []),
        "bad_request" => new BadRequestException(Message),
        "conflict" => new ConflictException(Message),
        "not_found" => new NotFoundException(Message),
        "business" => new BusinessRuleException(Message),
        _ => new ConflictException("Kết quả command cần đối soát; không được thực thi lại.")
    };
}
