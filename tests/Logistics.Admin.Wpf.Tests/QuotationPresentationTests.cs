using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.Quotes;
using Logistics.Contracts.Quotations;

namespace Logistics.Admin.Wpf.Tests;

public sealed class QuotationPresentationTests
{
    [Fact]
    public void New_quote_shows_fee_inputs_and_explains_default_validity_without_fake_dates()
    {
        RunSta(() =>
        {
            var editor = new QuotationEditorViewModel(new Client());
            var line = new QuotationEditorLine();
            editor.Lines.Add(line);
            var window = new QuotationEditorWindow(editor);
            var customExpiry = (FrameworkElement)window.FindName("CustomExpiryControls");
            var content = (FrameworkElement)window.Content;
            content.DataContext = editor;
            content.Resources.MergedDictionaries.Add(window.Resources);
            window.Content = null;
            Render(content, 1100, 1000, "editor-clear-inputs");
            Assert.Equal(Visibility.Collapsed, customExpiry.Visibility);
            Assert.Null(editor.ValidDate);
            Assert.Null(editor.Hour);
            Assert.Null(editor.Minute);
            var fields = Descendants<TextBox>(content).Where(t => ReferenceEquals(t.DataContext, line)).ToArray();
            Assert.Equal(3, fields.Length);
            Assert.All(fields, field => { field.ApplyTemplate(); Assert.NotNull(field.Template.FindName("Field", field)); });
            Assert.Contains(Descendants<TextBlock>(content), t => t.Text == "Nhập mô tả khoản phí" && t.Visibility == Visibility.Visible);
            foreach(var input in fields)
            {
                input.Text = input.Name == "DescriptionField" ? "Phí vận chuyển" : "125";
            }
            Render(content, 1100, 1000, "editor-entered-inputs");
            Assert.DoesNotContain(Descendants<TextBlock>(content), t =>
                (t.Text == "Nhập mô tả khoản phí" || t.Text == "VD: 1 hoặc 0.125" || t.Text == "VD: 100000")
                && t.Visibility == Visibility.Visible);
            foreach(var input in fields) input.Text = "";
            Render(content, 1100, 1000, "editor-cleared-inputs");
            Assert.Equal(3, Descendants<TextBlock>(content).Count(t =>
                (t.Text == "Nhập mô tả khoản phí" || t.Text == "VD: 1 hoặc 0.125" || t.Text == "VD: 100000")
                && t.Visibility == Visibility.Visible));
            editor.UseDefaultValidity = false;
            Render(content, 1100, 1000, "editor-custom-expiry");
            Assert.Equal(Visibility.Visible, customExpiry.Visibility);
            Assert.True(customExpiry.IsEnabled);
            Assert.Equal("", line.Description);
            Assert.Equal("", line.Quantity);
            Assert.Equal("", line.UnitPrice);
        });
    }

    private sealed class Client : IQuotationApiClient
    {
        public bool Fail;
        public bool Empty;
        public QuotationDetailResponse? Current;
        public TaskCompletionSource<QuotationPageResponse>? Pending;
        public TaskCompletionSource<QuotationDetailResponse>? WritePending;
        public Task<QuotationPageResponse> GetPageAsync(QuotationListQuery query)
            => Fail ? throw new AuthenticationApiException("Không kết nối được máy chủ. Vui lòng thử lại.")
                : Pending?.Task ?? Task.FromResult(new QuotationPageResponse(Empty ? [] : [(Current ?? Detail()).Quotation], Empty ? 0 : 1, 1, 25));
        public Task<QuotationDetailResponse> GetByIdAsync(long id) => Task.FromResult(Current ?? Detail());
        public Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input) => throw new NotSupportedException();
        public Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input) => WritePending?.Task ?? throw new NotSupportedException();
        public Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search, int page) => Task.FromResult(new QuotationEligibleRequestPage([], 0, 1));
    }
    private static QuotationDetailResponse Detail() => new(
        new(1, "QUO-000128", 2, "REQ000002", "Công ty vận chuyển Thành Phố Hồ Chí Minh", 2, "Draft",
            1500025m, 0, 1500025m, new DateTimeOffset(2030, 10, 28, 16, 30, 0, TimeSpan.FromHours(7)), null, 4),
        null, null, "khachhang@example.invalid", "0901234567", true, true,
        new DateTimeOffset(2030, 10, 20, 0, 0, 0, TimeSpan.Zero), DateTimeOffset.MinValue,
        Enumerable.Range(1, 12).Select(i => new QuotationChargeResponse(i, "Adjustment",
            i == 1 ? "Phí vận chuyển hàng dễ vỡ, đóng kiện và bốc xếp tại kho khách hàng — nội dung dài cần xuống dòng hợp lý" : $"Phí vận chuyển đợt {i}",
            2.5m, 125000m, 312500m, i)).ToArray(), null);

    [Fact]
    public void Selected_request_shows_label_instead_of_record_debug_text()
    {
        RunSta(() =>
        {
            var editor = new QuotationEditorViewModel(new Client());
            var request = new QuotationEligibleRequest(2, "REQ000002", "Khách kiểm thử", "test@example.invalid", "0901234567");
            editor.Requests.Add(request);
            editor.SelectedRequest = request;
            var window = new QuotationEditorWindow(editor);
            var content = (FrameworkElement)window.Content;
            content.DataContext = editor;
            content.Resources.MergedDictionaries.Add(window.Resources);
            window.Content = null;
            Render(content, 1100, 740, "request-selected-label");
            var combo = Descendants<ComboBox>(content).Single(c => ReferenceEquals(c.ItemsSource, editor.Requests));
            var text = Descendants<TextBlock>(combo).Select(t => t.Text).ToArray();
            Assert.Contains(request.Label, text);
            Assert.DoesNotContain(text, t => t.Contains("QuotationEligibleRequest") || t.Contains("ClientKey") || t.Contains("Id ="));
            Assert.Same(request, combo.SelectedItem);
        });
    }

    [Fact]
    public async Task Loading_empty_and_failure_have_distinct_presentation_without_false_zero_count()
    {
        var api = new Client { Pending = new() };
        var vm = new QuotationListViewModel(api);
        var loading = vm.LoadAsync();
        Assert.True(vm.ListLoading); Assert.Contains("Đang tải", vm.PageLabel); Assert.DoesNotContain("0 báo giá", vm.PageLabel);
        api.Pending.SetResult(new([], 0, 1, 25)); await loading;
        Assert.False(vm.ListLoading); Assert.False(vm.ListFailed); Assert.Contains("0 báo giá", vm.PageLabel);
        api.Fail = true;
        await vm.LoadAsync();
        Assert.True(vm.ListFailed); Assert.DoesNotContain("0 báo giá", vm.PageLabel);
    }

    [Fact]
    public void Quote_views_render_with_local_resources_and_keep_footer_visible_at_small_size()
    {
        RunSta(() =>
        {
            var api = new Client(); var vm = new QuotationListViewModel(api) { Search = "QUO-000128" };
            vm.LoadAsync().GetAwaiter().GetResult(); vm.Selected = vm.Items[0]; vm.DetailCommand.Execute(null);
            var view = new QuoteView(vm);
            Render(view, 1120, 900, "list");
            Assert.Equal("Segoe UI", view.FontFamily.Source);
            var session = (IAuthenticationSession)Activator.CreateInstance(
                typeof(QuotationListViewModel).Assembly.GetType("Logistics.Admin.Wpf.Services.AuthenticationSession", throwOnError: true)!)!;
            session.Update(new(1, "fixture", "Staff", false) { StaffWorkflowEnabled = true });
            var draft = Detail();
            api.Current = draft with
            {
                Quotation = draft.Quotation with
                {
                    InternalReview = new("NOT_SUBMITTED", 1, null, null, null, null, null, false)
                }
            };
            var staff = new QuotationListViewModel(api, session);
            staff.LoadAsync().GetAwaiter().GetResult();
            staff.Selected = staff.Items[0];
            staff.LoadDetailAsync().GetAwaiter().GetResult();
            var detailWindow = new QuotationDetailWindow(staff);
            var detailContent = (FrameworkElement)detailWindow.Content;
            detailContent.DataContext = staff;
            detailContent.Resources.MergedDictionaries.Add(detailWindow.Resources);
            detailWindow.Content = null;
            Render(detailContent, 1000, 700, "detail-window");
            Assert.Contains(Descendants<TextBlock>(detailContent), text => text.Text == staff.Detail!.Quotation.QuotationNumber);
            var edit = Descendants<Button>(detailContent).Single(button => Equals(button.Content, "Sửa nháp"));
            var submit = Descendants<Button>(detailContent).Single(button => Equals(button.Content, "Gửi duyệt"));
            Assert.Equal(Visibility.Visible, edit.Visibility);
            Assert.Equal(Visibility.Visible, submit.Visibility);
            Assert.True(edit.IsEnabled && submit.IsEnabled);
            Assert.True(edit.ActualHeight > 0 && submit.ActualHeight > 0);
            var editPosition = edit.TranslatePoint(new Point(), detailContent);
            var submitPosition = submit.TranslatePoint(new Point(), detailContent);
            Assert.Equal(editPosition.Y, submitPosition.Y);
            Assert.True(editPosition.X > detailContent.ActualWidth / 2 && submitPosition.X > editPosition.X);
            Assert.DoesNotContain(Descendants<Button>(detailContent), button => Equals(button.Content, "Tải lại chi tiết"));
            var submitted = api.Current.Quotation;
            api.Current = api.Current with
            {
                Quotation = submitted with { InternalReview = submitted.InternalReview! with { Status = "PENDING_REVIEW" } }
            };
            staff.LoadAsync().GetAwaiter().GetResult();
            var pendingReview = new QuoteView(staff);
            Render(pendingReview, 1120, 700, "list-pending-review");
            Assert.Contains(Descendants<TextBlock>(pendingReview), text => text.Text == "Bản nháp");
            Assert.Contains(Descendants<TextBlock>(pendingReview), text => text.Text == "Chờ duyệt nội bộ");
            api.Empty = true;
            var empty = new QuotationListViewModel(api); empty.LoadAsync().GetAwaiter().GetResult();
            Render(new QuoteView(empty), 920, 650, "list-empty");
            api.Fail = true; empty.LoadAsync().GetAwaiter().GetResult();
            Render(new QuoteView(empty), 920, 650, "list-error");
            var pendingApi = new Client { Pending = new() };
            var pendingVm = new QuotationListViewModel(pendingApi); var pendingLoad = pendingVm.LoadAsync();
            Render(new QuoteView(pendingVm), 920, 650, "list-loading");
            pendingApi.Pending.SetResult(new([], 0, 1, 25)); pendingLoad.GetAwaiter().GetResult();

            var editor = new QuotationEditorViewModel(api, Detail());
            editor.Lines[0].Quantity = "1,25"; editor.BuildInput();
            var window = new QuotationEditorWindow(editor);
            var content = (FrameworkElement)window.Content;
            var save = (Button)window.FindName("SaveButton");
            content.DataContext = editor;
            content.Resources.MergedDictionaries.Add(window.Resources);
            window.Content = null; // Render offscreen; never open or control a desktop window.
            Render(content, 1100, 740, "editor-validation");
            Render(content, 760, 500, "editor-small");
            var origin = save.TranslatePoint(new Point(), content);
            Assert.Equal(Visibility.Visible, save.Visibility);
            Assert.InRange(origin.Y, 0, 499);
            Assert.True(origin.Y + save.ActualHeight <= 500);
            Assert.True(origin.X + save.ActualWidth <= 760);
            Assert.NotEmpty(editor.Lines[0].Error);

            var combo = Descendants<ComboBox>(content).First(c => c.ItemsSource == editor.Hours);
            Assert.NotNull(combo.Template.FindName("PART_Popup", combo));
            var date = Descendants<DatePicker>(content).Single();
            Assert.NotNull(date.Template.FindName("PART_Button", date));
            Assert.NotNull(date.Template.FindName("PART_Popup", date));
            editor.Lines[0].Quantity = "2.5";
            api.WritePending = new(); var saving = editor.SaveAsync();
            Render(content, 1100, 740, "editor-saving");
            Assert.False(save.IsEnabled);
            api.WritePending.SetException(new AuthenticationApiException("Lỗi thử nghiệm, dữ liệu được giữ lại."));
            saving.GetAwaiter().GetResult();
        });
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var item in Descendants<T>(child)) yield return item;
        }
    }
    private static void Render(FrameworkElement element, int width, int height, string name)
    {
        element.Measure(new Size(width, height)); element.Arrange(new Rect(0, 0, width, height)); element.UpdateLayout();
        element.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(element);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var directory = Path.Combine(Path.GetTempPath(), "log25-ui-preview"); Directory.CreateDirectory(directory);
        using var stream = File.Create(Path.Combine(directory, name + ".png")); encoder.Save(stream);
    }
    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { action(); } catch (Exception e) { failure = e; } });
        thread.IsBackground = true; thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Offscreen WPF rendering timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
