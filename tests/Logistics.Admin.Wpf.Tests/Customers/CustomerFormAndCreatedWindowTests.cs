using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Customers;
using Logistics.Contracts.Customers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows;

namespace Logistics.Admin.Wpf.Tests;

public sealed class CustomerFormValidationTests
{
    private sealed class Api : ICustomerApiClient
    {
        public int Writes;
        public Func<CreateCustomerRequest, Task<CreateCustomerResponse>>? Create;
        public Task<CreateCustomerResponse> CreateAsync(CreateCustomerRequest request, CancellationToken ct = default)
        { Writes++; return Create?.Invoke(request) ?? throw new InvalidOperationException("No writes allowed in form validation test."); }
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest request, CancellationToken ct = default)
        { Writes++; throw new InvalidOperationException("No writes allowed in form validation test."); }
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task SendVerificationEmailAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long version, CancellationToken ct = default) => throw new NotSupportedException();
    }
    private static CustomerResponse Existing(string phone = "0901234567") => new(42, "CUS000042", "Khách hàng", "INDIVIDUAL", null, phone,
        "abcde@gmail.com", null, true, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    private static T Find<T>(Window window, string name) where T : FrameworkElement => (T)window.FindName(name);
    private static void Save(Window window) => Find<Button>(window, "SaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Theory]
    [InlineData(false,"b@gmail.com")][InlineData(true,"b@gmail.com")]
    [InlineData(false,"123@gmail.com")][InlineData(true,"123@gmail.com")]
    [InlineData(false,"abcd@company.vn")][InlineData(true,"abcd@company.vn")]
    public void ShortEmailCannotBeSubmittedByEitherCustomerForm(bool update,string email) => TripPlanningWorkflowTests.Sta(() => {
        var api=new Api();Window window=update?new UpdateCustomerWindow(Existing(),api):new CreateCustomerWindow(api);
        try {
            Find<TextBox>(window,"CustomerNameBox").Text="Khách hàng";Find<TextBox>(window,"PhoneBox").Text="0901234567";
            Find<TextBox>(window,"EmailBox").Text=email;Save(window);
            Assert.Contains("ít nhất 5",Find<TextBlock>(window,"EmailErrorText").Text);Assert.Equal(0,api.Writes);
            Find<TextBox>(window,"EmailBox").Text="abcde@company.vn";Assert.Empty(Find<TextBlock>(window,"EmailErrorText").Text);
        }finally {window.Close();}return Task.CompletedTask;
    });

    [Fact]
    public void DuplicateEmailIsShownInlineWithoutLosingInputOrResubmittingUnchangedEmail() => TripPlanningWorkflowTests.Sta(() =>
    {
        var api = new Api { Create = _ => Task.FromException<CreateCustomerResponse>(new InvalidOperationException("Email đã được sử dụng.")) };
        var window = new CreateCustomerWindow(api);
        try
        {
            var email = Find<TextBox>(window, "EmailBox");
            Find<TextBox>(window, "CustomerNameBox").Text = "Khách hàng kiểm thử";
            Find<TextBox>(window, "PhoneBox").Text = "+84 901 234 567";
            email.Text = "existing@gmail.com";
            Save(window);
            var error = Find<TextBlock>(window, "EmailErrorText");
            Assert.Contains("khách hàng khác", error.Text);
            Assert.Equal(Visibility.Visible, error.Visibility);
            Assert.Equal("existing@gmail.com", email.Text);
            Assert.Equal("Khách hàng kiểm thử", Find<TextBox>(window, "CustomerNameBox").Text);
            Assert.Equal("+84 901 234 567", Find<TextBox>(window, "PhoneBox").Text);
            Assert.Null(window.CreatedCustomer); Assert.Equal(1, api.Writes);
            Assert.True(Find<Button>(window, "SaveButton").IsEnabled);
            Assert.Equal("Tạo khách hàng", Find<Button>(window, "SaveButton").Content);
            Assert.True(Find<StackPanel>(window, "FormPanel").IsEnabled);
            email.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            Assert.Contains("khách hàng khác", error.Text);
            email.Text = "EXISTING@gmail.com"; Save(window);
            Assert.Equal(1, api.Writes);
            email.Text = "different@gmail.com";
            Assert.Empty(error.Text); Assert.Equal(Visibility.Collapsed, error.Visibility);
            Assert.Equal(1, api.Writes);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void FormsShowAllInvalidFieldsInlineWithoutCallingApiAndClearErrorsAfterCorrection(bool update) => TripPlanningWorkflowTests.Sta(() =>
    {
        var api = new Api(); Window window = update ? new UpdateCustomerWindow(Existing(), api) : new CreateCustomerWindow(api);
        try
        {
            Find<TextBox>(window, "CustomerNameBox").Text = "123";
            Find<ComboBox>(window, "CustomerTypeBox").SelectedIndex = 1;
            Find<TextBox>(window, "TaxCodeBox").Text = "123";
            Find<TextBox>(window, "PhoneBox").Text = "0101234567";
            Find<TextBox>(window, "EmailBox").Text = "";
            Save(window);
            Assert.Contains("chữ cái", Find<TextBlock>(window, "CustomerNameErrorText").Text);
            Assert.Contains("10 hoặc 13", Find<TextBlock>(window, "TaxCodeErrorText").Text);
            Assert.Contains("03, 05, 07, 08 hoặc 09", Find<TextBlock>(window, "PhoneErrorText").Text);
            Assert.Equal("Vui lòng nhập email khách hàng.", Find<TextBlock>(window, "EmailErrorText").Text);
            Assert.Equal(0, api.Writes);
            Find<TextBox>(window, "CustomerNameBox").Text = "Tuấn Anh 123";
            Find<TextBox>(window, "TaxCodeBox").Text = "1234567890";
            Find<TextBox>(window, "PhoneBox").Text = "0901234567";
            Find<TextBox>(window, "EmailBox").Text = "abcde@gmail.com";
            foreach (var name in new[] { "CustomerNameErrorText", "TaxCodeErrorText", "PhoneErrorText", "EmailErrorText" })
                Assert.Equal("", Find<TextBlock>(window, name).Text);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    public void UpdateFormKeepsFieldAndButtonPositionsWhenAllErrorsAppearWithoutFormScrolling(bool update) => TripPlanningWorkflowTests.Sta(() =>
    {
        Window window = update ? new UpdateCustomerWindow(Existing(), new Api()) : new CreateCustomerWindow(new Api());
        try
        {
            var root = (FrameworkElement)window.Content;
            void Layout()
            { root.Measure(new Size(480, window.Height - 32)); root.Arrange(new Rect(0, 0, 480, window.Height - 32)); root.UpdateLayout(); }
            Rect Bounds(FrameworkElement e) => e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
            Layout();
            var fieldNames = new[] { "CustomerNameBox", "TaxCodeBox", "PhoneBox", "EmailBox" };
            var positions = fieldNames.Select(n => Bounds(Find<TextBox>(window, n))).ToArray();
            foreach (var name in new[] { "CustomerNameBox", "TaxCodeBox", "PhoneBox", "EmailBox" })
            {
                var box = Find<TextBox>(window, name); Assert.Equal(VerticalAlignment.Center, box.VerticalContentAlignment);
                Assert.Equal(10, box.Padding.Left); Assert.True(box.ActualHeight >= 30);
            }
            var viewport = Find<ScrollViewer>(window, "FormViewport");
            Assert.Same(viewport, Find<StackPanel>(window, "FormPanel").Parent);
            Assert.Equal(0, viewport.ScrollableHeight);
            Assert.Equal(Visibility.Collapsed, viewport.ComputedVerticalScrollBarVisibility);
            var save = Find<Button>(window, "SaveButton");
            var bounds = Bounds(save);
            Assert.InRange(bounds.Bottom, 0, root.ActualHeight);
            Find<ComboBox>(window, "CustomerTypeBox").SelectedIndex = 1;
            foreach (var name in fieldNames) Find<TextBox>(window, name).Text = "";
            Save(window); Layout();
            Assert.Equal(0, viewport.ScrollableHeight);
            Assert.Equal(Visibility.Collapsed, viewport.ComputedVerticalScrollBarVisibility);
            Assert.Equal(bounds, Bounds(save));
            for (var i = 0; i < fieldNames.Length; i++) Assert.Equal(positions[i], Bounds(Find<TextBox>(window, fieldNames[i])));
            foreach (var name in new[] { "CustomerNameErrorText", "TaxCodeErrorText", "PhoneErrorText", "EmailErrorText" })
            {
                var error = Find<TextBlock>(window, name); Assert.NotEmpty(error.Text); Assert.Equal(30, error.ActualHeight);
                Assert.True(Bounds(error).Bottom <= bounds.Top);
            }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public void EmailLostFocusExplainsMissingOrShortMailboxAndAcceptsDifferentProviders() => TripPlanningWorkflowTests.Sta(() =>
    {
        var window = new CreateCustomerWindow(new Api());
        try
        {
            var email = Find<TextBox>(window, "EmailBox"); email.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            Assert.Equal("Vui lòng nhập email khách hàng.", Find<TextBlock>(window, "EmailErrorText").Text);
            email.Text = "a@gmail.com"; Assert.Contains("ít nhất 5",Find<TextBlock>(window, "EmailErrorText").Text);
            email.Text = "abc12@gmail.com"; email.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            Assert.Empty(Find<TextBlock>(window, "EmailErrorText").Text);
            email.Text = "abcde@outlook.com"; email.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            Assert.Empty(Find<TextBlock>(window, "EmailErrorText").Text);
            email.Text = "abcde@gmail.com"; Assert.Empty(Find<TextBlock>(window, "EmailErrorText").Text);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    public void SmallUpdateWindowScrollsOnlyTheFormAndKeepsButtonsVisibleEvenWithErrors(bool update) => TripPlanningWorkflowTests.Sta(() =>
    {
        Window window = update ? new UpdateCustomerWindow(Existing(), new Api()) : new CreateCustomerWindow(new Api());
        try
        {
            var root = (FrameworkElement)window.Content;
            void Layout()
            { root.Measure(new Size(420, 388)); root.Arrange(new Rect(0, 0, 420, 388)); root.UpdateLayout(); }
            Rect Bounds(FrameworkElement e) => e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
            Layout();
            var viewport = Find<ScrollViewer>(window, "FormViewport");
            Assert.True(viewport.ScrollableHeight > 0);
            var extent = viewport.ExtentHeight;
            var save = Find<Button>(window, "SaveButton"); var cancel = Find<Button>(window, "CancelButton");
            var saveBounds = Bounds(save);
            Assert.InRange(saveBounds.Bottom, 0, root.ActualHeight);
            Assert.InRange(Bounds(cancel).Bottom, 0, root.ActualHeight);
            Assert.True(Bounds(viewport).Bottom <= saveBounds.Top);
            Find<ComboBox>(window, "CustomerTypeBox").SelectedIndex = 1;
            foreach (var name in new[] { "CustomerNameBox", "TaxCodeBox", "PhoneBox", "EmailBox" }) Find<TextBox>(window, name).Text = "";
            Save(window); Layout();
            Assert.Equal(saveBounds, Bounds(save));
            Assert.Equal(extent, viewport.ExtentHeight);
            viewport.ScrollToBottom(); Layout();
            Assert.True(viewport.VerticalOffset > 0);
            Assert.Equal(saveBounds, Bounds(save));
            Assert.True(Bounds(Find<TextBox>(window, "EmailBox")).Bottom <= Bounds(viewport).Bottom);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(480, 14)] [InlineData(500, 14)] [InlineData(500, 16)]
    public void CreateFormHasNoScrollerAndGrowsOnlyForVisibleErrorsWithMatchingToolbarButtons(double width, double fontSize) => TripPlanningWorkflowTests.Sta(() =>
    {
        var api = new Api(); var window = new CreateCustomerWindow(api) { FontSize = fontSize };
        try
        {
            var root = (FrameworkElement)window.Content;
            void Layout()
            {
                root.Measure(new Size(width, double.PositiveInfinity));
                root.Arrange(new Rect(0, 0, width, root.DesiredSize.Height)); root.UpdateLayout();
            }
            Rect Bounds(FrameworkElement e) => e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
            var errorNames = new[] { "CustomerNameErrorText", "TaxCodeErrorText", "PhoneErrorText", "EmailErrorText" };
            Layout();
            Assert.Equal(SizeToContent.Height, window.SizeToContent);
            Assert.Null(window.FindName("FormViewport"));
            Assert.Same(root, Find<StackPanel>(window, "FormPanel").Parent);
            var compactHeight = root.DesiredSize.Height;
            foreach (var name in errorNames)
            {
                var error = Find<TextBlock>(window, name);
                Assert.Equal(Visibility.Collapsed, error.Visibility); Assert.Equal(0, error.ActualHeight);
            }
            var save = Find<Button>(window, "SaveButton"); var cancel = Find<Button>(window, "CancelButton");
            Assert.Same(window.FindResource("WorkspacePrimaryButton"), save.Style);
            Assert.Same(window.FindResource("WorkspaceToolbarButton"), cancel.Style);
            Assert.NotNull(save.Template.FindName("Surface", save));
            Assert.NotNull(cancel.Template.FindName("Surface", cancel));
            Assert.Equal("Add24", save.Tag); Assert.Equal("Dismiss24", cancel.Tag);
            Assert.True(save.ActualWidth >= save.DesiredSize.Width);

            Find<ComboBox>(window, "CustomerTypeBox").SelectedIndex = 1;
            Save(window); Layout();
            Assert.True(root.DesiredSize.Height > compactHeight);
            Assert.Equal(0, api.Writes);
            var saveBounds = Bounds(save);
            Assert.InRange(saveBounds.Bottom, 0, root.ActualHeight);
            Assert.True(Bounds(Find<StackPanel>(window, "FormPanel")).Bottom <= saveBounds.Top);
            foreach (var name in errorNames)
            {
                var error = Find<TextBlock>(window, name);
                Assert.NotEmpty(error.Text); Assert.Equal(Visibility.Visible, error.Visibility);
                Assert.True(error.ActualHeight > 0); Assert.True(Bounds(error).Bottom <= saveBounds.Top);
            }
            Find<TextBox>(window, "CustomerNameBox").Text = "Tuấn Anh";
            Find<TextBox>(window, "TaxCodeBox").Text = "1234567890";
            Find<TextBox>(window, "PhoneBox").Text = "+84 901 234 567";
            Find<TextBox>(window, "EmailBox").Text = "tuanh@gmail.com";
            Layout();
            Assert.Equal(compactHeight, root.DesiredSize.Height);
            foreach (var name in errorNames) Assert.Equal(Visibility.Collapsed, Find<TextBlock>(window, name).Visibility);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void InternationalVietnamPhonePassesFormValidationWhileMissingEmailPreventsWrites(bool update) => TripPlanningWorkflowTests.Sta(() =>
    {
        var api = new Api(); Window window = update ? new UpdateCustomerWindow(Existing(), api) : new CreateCustomerWindow(api);
        try
        {
            Find<TextBox>(window, "CustomerNameBox").Text = "Khách hàng";
            Find<TextBox>(window, "PhoneBox").Text = "+84 901 234 567";
            Find<TextBox>(window, "EmailBox").Text = "";
            Save(window);
            Assert.Empty(Find<TextBlock>(window, "PhoneErrorText").Text);
            Assert.Equal("Vui lòng nhập email khách hàng.", Find<TextBlock>(window, "EmailErrorText").Text);
            Assert.Equal(0, api.Writes);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public void UpdatePreservesUnchangedLegacyPhoneWhileShowingErrorsForChangedInvalidPhone() => TripPlanningWorkflowTests.Sta(() =>
    {
        var api = new Api(); var window = new UpdateCustomerWindow(Existing("+84901234567"), api);
        try
        {
            Find<TextBox>(window, "EmailBox").Text = ""; Save(window);
            Assert.Empty(Find<TextBlock>(window, "PhoneErrorText").Text);
            Find<TextBox>(window, "PhoneBox").Text = "0101234567"; Save(window);
            Assert.NotEmpty(Find<TextBlock>(window, "PhoneErrorText").Text); Assert.Equal(0, api.Writes);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });
}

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
