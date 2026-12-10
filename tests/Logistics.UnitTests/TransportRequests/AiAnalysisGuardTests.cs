using Logistics.Application.AiAssistant;
using System.Text.Json;

namespace Logistics.UnitTests.TransportRequests;

public sealed class AiAnalysisGuardTests
{
    [Theory]
    [InlineData("Xin chào")]
    [InlineData("Tra cứu khách hàng Tuấn")]
    [InlineData("Không tính tuyến, tôi muốn xác nhận nháp")]
    [InlineData("Soạn yêu cầu lấy hàng tại kho của tài xế Tuyến, giao tại tỉnh Đồng Nai")]
    public void GreetingsLookupsAndNegatedAnalysisDoNotBecomeAnalysisTasks(string question)
    {
        var guard = new AiAnalysisTurn(question, true);
        Assert.False(guard.Expected); Assert.False(guard.WrongDraftTool("present_request_result"));
    }
    [Fact]
    public void StructuredToolSelectionWorksOutsideHintVocabularyAndNeverGrantsWrites()
    {
        var guard = new AiAnalysisTurn("rà khả năng đáp ứng giúp mình", true);
        Assert.False(guard.Expected);
        guard.Observe("analyze_transport", JsonSerializer.SerializeToElement(new { action = "Drivers" }),
            JsonSerializer.SerializeToElement(new { plan = new { outcome = "Calculated" } }));
        Assert.Equal("Drivers", guard.Task); Assert.True(guard.HasResult);
        Assert.False(guard.RejectText("Không cần mã yêu cầu để phân tích đề xuất."));
    }
    [Fact]
    public void HintsOnlyRejectInconsistentCompletionAndAllowConcreteMissingDataQuestions()
    {
        var guard = new AiAnalysisTurn("có tài xế nào phù hợp không", true);
        Assert.True(guard.Expected); Assert.True(guard.WrongDraftTool("present_request_result"));
        Assert.True(guard.RejectText("Bạn phải tạo bản nháp trước để có mã yêu cầu."));
        Assert.True(guard.RejectText("Đã kiểm tra tài xế xong."));
        Assert.False(guard.RejectText("Bạn muốn kiểm phương án lấy lúc 8 giờ hay lúc 9 giờ?"));
        Assert.False(guard.RejectText("Bạn bổ sung khối lượng của lô thứ hai nhé."));
        Assert.True(guard.Repair()); Assert.False(guard.Repair());
    }
    [Fact]
    public void IncompleteBackendPlanCannotSupportAClaimThatCalculationCompleted()
    {
        var guard = new AiAnalysisTurn("Tính tuyến", true);
        guard.Observe("analyze_transport", JsonSerializer.SerializeToElement(new { action = "Calculate" }),
            JsonSerializer.SerializeToElement(new { plan = new { outcome = "InsufficientData" } }));
        Assert.True(guard.HasResult); Assert.True(guard.RejectText("Đã tính tuyến tối ưu."));
        Assert.False(guard.RejectText("Còn thiếu khối lượng tại điểm lấy, bạn bổ sung giúp mình nhé."));
    }
    [Theory]
    [InlineData("[]")]
    [InlineData("{\"action\":12,\"source\":false}")]
    [InlineData("{\"action\":\"untrusted metadata\",\"source\":\"untrusted metadata\"}")]
    public void InvalidToolArgumentsRemainAReportedErrorRatherThanBreakingTheGuard(string json)
    {
        var guard = new AiAnalysisTurn("Tính tuyến", true);
        guard.Observe("analyze_transport", JsonDocument.Parse(json).RootElement,
            JsonSerializer.SerializeToElement(new { error = "InvalidArguments" }));
        Assert.True(guard.Attempted); Assert.False(guard.HasResult);
        Assert.Equal("Calculate", guard.Task);
    }
    [Theory]
    [InlineData("InsufficientData", true)]
    [InlineData("NotChecked", true)]
    [InlineData("NoEligibleDrivers", false)]
    [InlineData("NoDrivers", false)]
    public void MissingDriverEvidenceDoesNotBecomeNoEligibleDrivers(string outcome, bool reject)
    {
        var guard = new AiAnalysisTurn("Có tài xế nào phù hợp không?", true);
        guard.Observe("analyze_transport", JsonSerializer.SerializeToElement(new { action = "Drivers" }),
            JsonSerializer.SerializeToElement(new { plan = new { outcome = "Calculated" }, assessment = new { driverOutcome = outcome, drivers = Array.Empty<object>() } }));
        Assert.Equal(reject, guard.RejectText("Đã kiểm tra tài xế; không có tài xế nào phù hợp."));
        Assert.False(guard.RejectText("Chưa đủ căn cứ Kho để đánh giá tài xế, bạn kiểm tra vị trí Kho nhé."));
    }
    [Fact]
    public void ACompletedAnalysisCannotBeReplacedByADraftReminderOrAProposalWrite()
    {
        var guard = new AiAnalysisTurn("Tính tuyến", true);
        guard.Observe("analyze_transport", JsonSerializer.SerializeToElement(new { action = "Calculate" }),
            JsonSerializer.SerializeToElement(new { plan = new { outcome = "Calculated" } }));
        Assert.True(guard.HasResult); Assert.True(guard.WrongDraftTool("prepare_request_draft"));
        Assert.True(guard.WrongDraftTool("present_request_result"));
        Assert.True(guard.RejectText("Bạn xem nội dung trên thẻ và xác nhận riêng nếu muốn tạo bản nháp."));
        Assert.False(guard.RejectText("Đã tính tuyến theo dữ kiện hiện hành. Bạn có thể xác nhận tạo nháp riêng sau khi kiểm tra."));
    }
}
