using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Logistics.Admin.Wpf.Views.Customers;
using Logistics.Contracts.Customers;

namespace Logistics.Admin.Wpf.Tests;

public sealed class CustomerCreatedWindowTests
{
    private static CreateCustomerResponse Result(bool emailSent) => new(
        new(42, "CUS000042", "Khách hàng kiểm thử", "INDIVIDUAL", null, "0901234567",
            "test@gmail.com", null, true, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
        emailSent, "API result");

    private static T Find<T>(Window window, string name) where T : FrameworkElement => (T)window.FindName(name);

    [Fact]
    public void NativeTitleBarReplacesTheContentDragHandleAndDuplicateCloseButton() => TripPlanningWorkflowTests.Sta(() =>
    {
        var window = new CustomerCreatedWindow(Result(true)) { Left = 100, Top = 150 };
        try
        {
            Assert.Equal(WindowStyle.SingleBorderWindow, window.WindowStyle);
            Assert.False(window.AllowsTransparency);
            Assert.Equal(ResizeMode.NoResize, window.ResizeMode);
            Assert.Equal("Khách hàng CUS000042", window.Title);
            Assert.Null(window.FindName("HeaderDragHandle"));
            Assert.Null(window.FindName("CloseButton"));
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void CreationSuccessAndEmailDeliveryArePresentedSeparately(bool emailSent) => TripPlanningWorkflowTests.Sta(() =>
    {
        var window = new CustomerCreatedWindow(Result(emailSent));
        try
        {
            Assert.Equal("Tạo khách hàng thành công", Find<TextBlock>(window, "HeadingText").Text);
            Assert.Equal("Khách hàng CUS000042", Find<TextBlock>(window, "CustomerCodeText").Text);
            var status = Find<TextBlock>(window, "EmailStatusText").Text;
            var description = Find<TextBlock>(window, "EmailDescriptionText").Text;
            var color = ((SolidColorBrush)Find<Border>(window, "EmailStatusPanel").Background).Color;
            if (emailSent)
            {
                Assert.Equal("Đã gửi email xác minh", status);
                Assert.Contains("bấm liên kết", description);
                Assert.Equal(Color.FromRgb(239, 246, 255), color);
            }
            else
            {
                Assert.Equal("Chưa gửi được email xác minh", status);
                Assert.Contains("gửi lại email xác minh từ danh sách", description);
                Assert.Equal(Color.FromRgb(255, 251, 235), color);
            }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true, 560)] [InlineData(false, 560)] [InlineData(true, 420)] [InlineData(false, 420)]
    public void DialogKeepsWrappedStatusAndStyledCloseActionsInsideSurface(bool emailSent, double width) => TripPlanningWorkflowTests.Sta(() =>
    {
        var window = new CustomerCreatedWindow(Result(emailSent));
        try
        {
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(width, double.PositiveInfinity));
            root.Arrange(new Rect(0, 0, width, root.DesiredSize.Height)); root.UpdateLayout();
            Rect Bounds(FrameworkElement element) => element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
            var status = Find<Border>(window, "EmailStatusPanel");
            var confirm = Find<Button>(window, "ConfirmButton");
            Assert.True(Bounds(status).Bottom < Bounds(confirm).Top);
            Assert.InRange(Bounds(confirm).Bottom, 0, root.ActualHeight);
            Assert.True(Bounds(Find<TextBlock>(window, "EmailDescriptionText")).Bottom <= Bounds(status).Bottom);
            Assert.Same(window.FindResource("WorkspacePrimaryButton"), confirm.Style);
            Assert.NotNull(confirm.Template.FindName("Surface", confirm));
            Assert.Equal(new CornerRadius(12), Find<Border>(window, "DialogSurface").CornerRadius);
            Assert.Equal("Đã hiểu", confirm.Content);
            Assert.True(confirm.IsDefault); Assert.True(confirm.IsCancel);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("ConfirmButton")] [InlineData("TitleBarClose")]
    public void EitherCloseActionDismissesTheModal(string buttonName) => TripPlanningWorkflowTests.Sta(() =>
    {
        var window = new CustomerCreatedWindow(Result(true)) { Opacity = 0, ShowActivated = false };
        var clicked = false;
        window.Loaded += (_, _) => window.Dispatcher.BeginInvoke(new Action(() =>
        {
            clicked = true;
            if (buttonName == "TitleBarClose") SystemCommands.CloseWindow(window);
            else Find<Button>(window, buttonName).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }));
        try
        {
            window.ShowDialog();
            Assert.True(clicked); Assert.False(window.IsVisible);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });
}
