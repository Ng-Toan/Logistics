using Logistics.Application.Common.Exceptions;
using Logistics.Application.TransportRequests;
using Logistics.Contracts.TransportRequests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Logistics.Api.Controllers;

[ApiController]
[Route("api/transport-requests/import/excel")]
public sealed class TransportRequestExcelController(ITransportRequestExcelImportService importer) : ControllerBase
{
    [Authorize(Policy = AuthorizationPolicies.AdminOrStaff)]
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(5 * 1024 * 1024 + 65536)]
    [RequestFormLimits(MultipartBodyLengthLimit = 5 * 1024 * 1024 + 65536, ValueCountLimit = 8)]
    public async Task<ActionResult<TransportRequestImportResult>> Import([FromForm] ExcelUpload input,
        CancellationToken cancellationToken)
    {
        if (Request.Form.Files.Count != 1 || Request.Form.Files.GetFiles("file").Count != 1)
            throw new BadRequestException("Chọn đúng một file trong trường file.");
        if (input.File.Length > 5 * 1024 * 1024)
            throw new ExcelImportFileException("ExcelFileTooLarge", "File Excel tối đa 5 MiB.", true);
        if (!string.Equals(Path.GetExtension(input.File.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ExcelImportFileException("UnsupportedExcelFile", "Chỉ hỗ trợ file .xlsx không có mật khẩu.");
        await using var stream = input.File.OpenReadStream();
        return Ok(await importer.ImportAsync(stream, cancellationToken));
    }

    public sealed class ExcelUpload
    {
        [System.ComponentModel.DataAnnotations.Required]
        public IFormFile File { get; init; } = null!;
    }
}
