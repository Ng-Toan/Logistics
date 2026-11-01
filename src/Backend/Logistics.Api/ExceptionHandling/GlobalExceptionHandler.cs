using Logistics.Application.TransportRequests;
using Logistics.Application.Common.Exceptions;
using Microsoft.AspNetCore.Diagnostics;
using Logistics.Application.Geospatial;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.ExceptionHandling;

public sealed class GlobalExceptionHandler(
    IProblemDetailsService problemDetailsService,
    ILogger<GlobalExceptionHandler> logger)
    : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException && httpContext.RequestAborted.IsCancellationRequested)
        {
            httpContext.Response.StatusCode = 499;
            return true;
        }
        var (statusCode, title) = exception switch
        {
            ExcelImportFileException { TooLarge: true } => (StatusCodes.Status413PayloadTooLarge, "File Excel quá lớn"),
            ExcelImportFileException => (StatusCodes.Status400BadRequest, "File Excel không sử dụng được"),
            BadHttpRequestException badHttp => (badHttp.StatusCode, "Yêu cầu HTTP không hợp lệ"),
            Logistics.Application.Contracts.ContractUnavailableException => (StatusCodes.Status503ServiceUnavailable, "Hợp đồng chưa sẵn sàng"),
            Logistics.Application.Contracts.ContractFileTooLargeException => (StatusCodes.Status413PayloadTooLarge, "Bằng chứng vượt giới hạn"),
            Logistics.Application.Quotations.QuotationDeliveryUnavailableException =>
                (StatusCodes.Status503ServiceUnavailable, "Gửi báo giá chưa sẵn sàng"),
            Logistics.Application.Quotations.QuotationReplayExpiredException =>
                (StatusCodes.Status410Gone, "Kết quả command đã hết hạn replay"),
            GeoProviderException { Failure: GeoFailure.NoRoute } =>
                (StatusCodes.Status422UnprocessableEntity, "Không có tuyến đường"),
            GeoProviderException { Failure: GeoFailure.Timeout } =>
                (StatusCodes.Status504GatewayTimeout, "Dịch vụ bản đồ hết thời gian"),
            GeoProviderException { Failure: GeoFailure.ServiceAreaUnavailable } =>
                (StatusCodes.Status503ServiceUnavailable, "Chưa xác minh vùng phục vụ"),
            GeoProviderException =>
                (StatusCodes.Status502BadGateway, "Lỗi dịch vụ bản đồ"),
            RequestReviewAcknowledgmentException => (StatusCodes.Status400BadRequest, "Cần xác nhận cảnh báo"),
            RequestReviewStorageException => (StatusCodes.Status503ServiceUnavailable, "Chưa xác định được kết quả dữ liệu"),
            ValidationException =>
                (StatusCodes.Status400BadRequest,
                    "Dữ liệu không hợp lệ"),

            BadRequestException =>
                (StatusCodes.Status400BadRequest,
                    "Yêu cầu không hợp lệ"),

            UnauthorizedAccessException =>
                (StatusCodes.Status401Unauthorized,
                    "Chưa được xác thực"),

            ForbiddenException =>
                (StatusCodes.Status403Forbidden,
                    "Không có quyền truy cập"),

            NotFoundException =>
                (StatusCodes.Status404NotFound,
                    "Không tìm thấy dữ liệu"),

            ConflictException =>
                (StatusCodes.Status409Conflict,
                    "Dữ liệu bị xung đột"),

            BusinessRuleException =>
                (StatusCodes.Status422UnprocessableEntity,
                    "Vi phạm quy tắc nghiệp vụ"),

            _ =>
                (StatusCodes.Status500InternalServerError,
                    "Lỗi hệ thống")
        };

        if (statusCode >= 500)
        {
            logger.LogError(
                exception,
                "Unhandled exception occurred. TraceId: {TraceId}",
                httpContext.TraceIdentifier);
        }
        else
        {
            logger.LogWarning(
                "Request failed with status {StatusCode}: {Message}. TraceId: {TraceId}",
                statusCode,
                exception.Message,
                httpContext.TraceIdentifier);
        }

        httpContext.Response.StatusCode = statusCode;

        var problemDetails = new ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Detail = statusCode == StatusCodes.Status500InternalServerError
                ? "Đã xảy ra lỗi trong quá trình xử lý yêu cầu."
                : exception.Message,
            Instance = httpContext.Request.Path
        };

        if (exception is ValidationException validationException)
        {
            problemDetails.Extensions["errors"] =
                validationException.Errors;
        }
        if (exception is ExcelImportFileException excel)
        {
            problemDetails.Extensions["code"] = excel.Code;
            problemDetails.Extensions["canPopulateForm"] = false;
        }

        if (exception is RequestReviewAcknowledgmentException acknowledgment)
        {
            problemDetails.Extensions["code"] = "OutsideWarningAcknowledgmentRequired";
            problemDetails.Extensions["warnings"] = acknowledgment.Warnings;
            problemDetails.Extensions["errors"] = new Dictionary<string, string[]>
                { ["AcknowledgeOutsideWarning"] = [acknowledgment.Message] };
        }
        if (exception is RequestReviewStorageException storage)
        {
            problemDetails.Extensions["code"] = storage.OutcomeUnknown ? "RequestOutcomeUnknown" : "RequestStorageUnavailable";
            problemDetails.Extensions["outcomeUnknown"] = storage.OutcomeUnknown;
        }
        if (exception is GeoProviderException geoException)
            problemDetails.Extensions["code"] = geoException.Failure.ToString();

        return await problemDetailsService.TryWriteAsync(
            new ProblemDetailsContext
            {
                HttpContext = httpContext,
                ProblemDetails = problemDetails
            });
    }
}
