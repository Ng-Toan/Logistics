using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.TransportRequests;
using Logistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Logistics.Infrastructure.TransportRequests;

// Explicit deployment maintenance command; never invoked by GET, application startup or a timer.
public static class FulfillmentMaintenanceCommands
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){WriteIndented=true};
    public static async Task<int> ExecuteAsync(IConfiguration config,TextWriter output,TextWriter error,CancellationToken ct=default)
    {
        try
        {
            var mode=config["fulfillment-maintenance"];
            if(mode is not ("preview" or "apply"))throw new BadRequestException("Dùng --fulfillment-maintenance preview|apply.");
            if(!long.TryParse(config["maintenance-admin-id"],out var actor)||actor<=0)throw new BadRequestException("Cần --maintenance-admin-id của chính Admin được phép nâng cấp; không tự chọn tài khoản.");
            var expected=config["Migrations:ExpectedDatabase"];
            if(string.IsNullOrWhiteSpace(expected))throw new BadRequestException("Phải xác nhận Migrations:ExpectedDatabase trước khi kết nối.");
            var connection=config.GetConnectionString("DefaultConnection")??throw new BadRequestException("Thiếu DefaultConnection.");
            var settings=new NpgsqlConnectionStringBuilder(connection){Pooling=false,Multiplexing=false,IncludeErrorDetail=false,SearchPath="public,pg_catalog"};
            if(settings.Database!=expected)throw new BadRequestException("Database cấu hình khác tên đích đã xác nhận.");
            await using var verified=new NpgsqlConnection(settings.ConnectionString);await verified.OpenAsync(ct);
            if((string?)await new NpgsqlCommand("SELECT current_database()",verified).ExecuteScalarAsync(ct)!=expected)throw new BadRequestException("Database thực tế khác tên đích đã xác nhận.");
            await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(verified).Options);
            var service=new RequestFulfillmentMaintenanceService(db);
            var path=config["maintenance-plan"];
            if(string.IsNullOrWhiteSpace(path))throw new BadRequestException("Cần --maintenance-plan là đường dẫn file preview.");
            if(mode=="preview")
            {
                var rows=new List<FulfillmentMaintenanceFamily>();long after=0;
                do
                {
                    var page=await service.PreviewAsync(actor,after,100,ct);rows.AddRange(page.Families);
                    if(page.NextAfterId is not {} next)break;
                    after=next;
                }while(true);
                var plan=new FulfillmentMaintenancePlan(1,Guid.NewGuid(),expected,actor,DateTimeOffset.UtcNow,rows);
                await using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))await JsonSerializer.SerializeAsync(file,plan,Json,ct);
                output.WriteLine(JsonSerializer.Serialize(new{plan.PlanId,database=expected,unchanged=rows.Count(r=>r.Group=="A"),proposed=rows.Count(r=>r.Group=="B"),blocked=rows.Count(r=>r.Group=="C"),plan=path},Json));
                return 0;
            }
            var reason=config["maintenance-reason"];
            if(string.IsNullOrWhiteSpace(reason)||reason.Trim().Length>1000)throw new BadRequestException("Apply cần --maintenance-reason rõ ràng, tối đa 1000 ký tự.");
            var reportPath=config["maintenance-report"];
            if(string.IsNullOrWhiteSpace(reportPath))throw new BadRequestException("Apply cần --maintenance-report là file kết quả mới.");
            FulfillmentMaintenancePlan supplied;
            await using(var input=File.OpenRead(path))supplied=await JsonSerializer.DeserializeAsync<FulfillmentMaintenancePlan>(input,Json,ct)??throw new BadRequestException("File plan không hợp lệ.");
            // Fail before any database writes if the evidence report cannot be created.
            await using var reportFile=new FileStream(reportPath,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            var report=await service.ApplyAsync(supplied,actor,reason,ct);
            await JsonSerializer.SerializeAsync(reportFile,report,Json,ct);
            var failed=report.Families.Count(r=>r.Outcome is "Conflict" or "Failed" or "Forbidden");
            output.WriteLine(JsonSerializer.Serialize(new{report.PlanId,applied=report.Families.Count(r=>r.Outcome=="Applied"),failed,report=reportPath},Json));
            return failed==0?0:1;
        }
        catch(Exception e) when(e is BadRequestException or ForbiddenException or ConflictException)
        {error.WriteLine(e.Message);return 2;}
        catch(OperationCanceledException) when(ct.IsCancellationRequested)
        {error.WriteLine("Đã dừng maintenance. Các family đã commit vẫn giữ kết quả; preview lại trước khi xác nhận tiếp.");return 130;}
        catch
        {error.WriteLine("Không xác nhận được kết quả toàn lệnh maintenance. Các family đã commit vẫn giữ kết quả; kiểm tra cấu hình, migration, audit và preview mới trước khi xác nhận lại, không tự gửi lại thao tác ghi hoặc sửa chứng cứ.");return 2;}
    }
}
