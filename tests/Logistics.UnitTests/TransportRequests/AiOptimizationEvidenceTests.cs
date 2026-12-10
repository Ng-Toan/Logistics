using System.Text.Json;
using Logistics.Application.AiAssistant;

namespace Logistics.UnitTests.TransportRequests;

public sealed class AiOptimizationEvidenceTests
{
    [Theory]
    [InlineData("Incomplete", true)]
    [InlineData("NotRequested", true)]
    [InlineData("Completed", false)]
    public void CalculatedRouteAloneCannotSupportAnOptimizationClaim(string outcome, bool reject)
    {
        var guard = new AiAnalysisTurn("Tối ưu tuyến đã chọn", true);
        guard.Observe("analyze_transport", JsonSerializer.SerializeToElement(new { action = "Optimize", source = "Proposal" }),
            JsonSerializer.SerializeToElement(new { plan = new { outcome = "Calculated" }, assessment = new
            { optimizationOutcome = outcome, route = new { improved = false } } }));
        Assert.Equal(reject, guard.RejectText("Đã tối ưu phương án."));
        Assert.Equal(reject, guard.RejectText("Giữ thứ tự hiện tại."));
        Assert.Equal(!reject, guard.RequestedTaskCompleted);
        Assert.False(guard.RejectText("Chưa hoàn tất tối ưu do thiếu căn cứ provider. Dữ liệu vẫn được giữ."));
    }
    [Fact]
    public void CombinedTaskNeedsBothOptimizationAndDriverEvidence()
    {
        var guard = new AiAnalysisTurn("Tối ưu tuyến và kiểm tra tài xế", true);
        guard.Observe("analyze_transport", JsonSerializer.SerializeToElement(new { action = "Optimize", checkDrivers = true }),
            JsonSerializer.SerializeToElement(new { plan = new { outcome = "Calculated" }, assessment = new
            { optimizationOutcome = "Completed", route = new { improved = true }, driverOutcome = "NotChecked" } }));
        Assert.False(guard.RequestedTaskCompleted); Assert.True(guard.RejectText("Đã kiểm tra tài xế."));
    }
}
