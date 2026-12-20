using Logistics.Application.Common.Exceptions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.Infrastructure.Trips;

internal static class PlanningConcurrency
{
    internal static async Task<T> ExecuteAsync<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (DbUpdateConcurrencyException ex)
        { throw new ConflictException("Kế hoạch hoặc phân công đã thay đổi. Hãy tải lại.", ex); }
        catch (Exception ex) when (IsConflict(ex))
        { throw new ConflictException("Điều kiện phân công đã thay đổi hoặc đang được xử lý đồng thời. Hãy tải lại; không tự gửi lại thao tác ghi.", ex); }
    }

    private static bool IsConflict(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is PostgresException { SqlState: "55P03" or "40P01" or "40001" or "23505" or "P1051" or "P1301" or "P1302" or "P1082" or "P1282" or "P3101" or "P3102" or "P3103" or "P3104" or "P3105" or "P3106" or "P3107" or "P3108" or "P3109" }) return true;
        return false;
    }
}
