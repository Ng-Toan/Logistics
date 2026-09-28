namespace Logistics.Application.Common.Exceptions;

public sealed class ValidationException : Exception
{
    public ValidationException(
        IReadOnlyDictionary<string, string[]> errors)
        : base("Dữ liệu đầu vào không hợp lệ.")
    {
        Errors = errors;
    }

    public IReadOnlyDictionary<string, string[]> Errors { get; }
}