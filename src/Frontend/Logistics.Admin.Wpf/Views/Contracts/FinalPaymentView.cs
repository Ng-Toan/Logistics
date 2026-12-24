using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.TransportRequests;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf.Views.Contracts;

internal sealed partial class FinalPaymentView : UserControl
{
    private sealed record Row(long RequestId, string? RequestCode, string? ContractNumber, string? CustomerName,
        decimal? TotalAmount, string? State, bool IsFramework = false, long? FrameworkAgreementId = null,
        string? FrameworkAgreementNumber = null)
    {
        public string TotalText => Money(TotalAmount, includeCurrency: false);
        public string ContractDisplay => IsFramework ? $"HĐNT · {ContractNumber}" : ContractNumber ?? "";
        public string StateLabel => State switch
        {
            "paid" => "Đã thanh toán", "pending" => "Đang chờ / kiểm tra", "waiting" => "Chờ thu", _ => "Chưa xác định"
        };
    }

    private sealed record Contract(long? Id, string? ContractNumber, string? CustomerName, string? Email,
        decimal? TotalAmount, decimal? DepositAmount, bool IsFramework = false, long? FrameworkAgreementId = null,
        string? FrameworkAgreementNumber = null);
    private sealed record Entry(string? Provider, decimal? ExpectedAmount, decimal? PaidAmount, DateTimeOffset? CreatedAt,
        DateTimeOffset? PaidAt, long? ConfirmedByAccountId, JsonElement Purpose, JsonElement Status);
    private sealed record ProviderEvent(string? Source, bool ProviderCollected, decimal? Amount, DateTimeOffset? ProviderPaidAt,
        DateTimeOffset? ReceivedAt);
    private sealed record Mail(string? Recipient, string? State, DateTimeOffset? CreatedAt, DateTimeOffset? CompletedAt);
    private sealed record Detail(RequestFulfillment? Evidence, Contract? Contract, decimal? Remaining, decimal? DepositPaid,
        Entry[]? History, Mail[]? Emails, ProviderEvent[]? ProviderEvents, string? EmailBlockedReason, bool CanRecordManual,
        bool CanSendEmail, bool CanCheckVnPay, long? OutsidePaymentAttemptId = null);
    private sealed record ManualCommand(Guid CommandId, long? ContractId, long RootRowVersion, string Basis,
        long? FrameworkAgreementId = null, long? OutsidePaymentAttemptId = null);
    private sealed record PaymentHistoryRow(DateTimeOffset? Timestamp, string Source, string State, decimal? NumericAmount)
    {
        public string Time => LocalTime(Timestamp);
        public string Amount => Money(NumericAmount, includeCurrency: false);
    }
    private sealed record EmailHistoryRow(DateTimeOffset? Timestamp, string Recipient, string State)
    {
        public string Time => LocalTime(Timestamp);
    }
    private sealed class PaymentApiException(HttpStatusCode status) : Exception
    {
        public HttpStatusCode Status { get; } = status;
    }

    private enum PaymentAction { Manual, Email, Check }

    private static readonly CultureInfo Vietnamese = CultureInfo.GetCultureInfo("vi-VN");
    private readonly HttpClient http;
    private readonly IAuthenticationSession session;
    private readonly Func<string, bool>? confirmation;
    private CancellationTokenSource? listLoad;
    private CancellationTokenSource? detailLoad;
    private Row? selected;
    private Detail? snapshot;
    private ManualCommand? unconfirmedManual;
    private bool loaded;
    private bool changingRows;
    private bool working;
    private bool wide;
    private bool clearingSearch;
    private string previousSearch = "";

    public FinalPaymentView() : this(App.Services.GetRequiredService<IHttpClientFactory>().CreateClient("final-payments"),
        App.Services.GetRequiredService<IAuthenticationSession>()) { }

    internal FinalPaymentView(HttpClient client, IAuthenticationSession authentication, Func<string, bool>? confirmManual = null)
    {
        http = client;
        session = authentication;
        confirmation = confirmManual;
        InitializeComponent();
    }

    private async void View_Loaded(object sender, RoutedEventArgs e)
    {
        loaded = true;
        await Reload();
    }

    private void View_Unloaded(object sender, RoutedEventArgs e)
    {
        loaded = false;
        listLoad?.Cancel();
        detailLoad?.Cancel();
        listLoad = detailLoad = null;
        snapshot = null;
    }

    private void View_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var useWide = e.NewSize.Width >= 960;
        if (wide == useWide) return;
        wide = useWide;
        ListColumn.Width = new GridLength(wide ? 1.08 : 1, GridUnitType.Star);
        DetailColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ListRow.MinHeight = wide ? 0 : 200;
        DetailRow.Height = wide ? new GridLength(0) : new GridLength(2, GridUnitType.Star);
        Grid.SetRow(DetailPane, wide ? 0 : 1);
        Grid.SetColumn(DetailPane, wide ? 1 : 0);
        ListPane.Margin = wide ? new Thickness(0, 0, 12, 0) : new Thickness(0, 0, 0, 10);
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await Reload();
    private async void Search_Click(object sender, RoutedEventArgs e) => await Reload();
    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        clearingSearch = true;
        try { SearchBox.Clear(); }
        finally { clearingSearch = false; }
        SearchBox.Focus();
        await Reload();
    }

    private async void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = SearchBox.Text;
        var cleared = !string.IsNullOrWhiteSpace(previousSearch) && string.IsNullOrWhiteSpace(text);
        previousSearch = text;
        if (loaded && cleared && !clearingSearch) await Reload();
    }

    private async void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await Reload();
    }

    private async void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loaded) await Reload();
    }

    private async void Payment_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changingRows || !loaded || working) return;
        ShowActionMessage(null);
        var row = PaymentsGrid.SelectedItem as Row;
        if (selected?.RequestId != row?.RequestId) DetailTabs.SelectedIndex = 0;
        selected = row;
        if (row is null) ClearDetail("Chọn một hồ sơ để xem chi tiết.");
        else await ReadDetail(row);
    }

    private async Task<bool> Reload(Row? afterCommand = null)
    {
        if (!loaded || working && afterCommand is null) return false;
        if (afterCommand is null) ShowActionMessage(null);
        listLoad?.Cancel();
        using var load = new CancellationTokenSource();
        listLoad = load;
        ClearDetail("Đang tải chi tiết…");
        ListStatus.Text = "Đang tải hồ sơ…";
        if (PaymentsGrid.Items.Count == 0) ShowListOverlay("Đang tải danh sách thanh toán…");

        var search = SearchBox.Text.Trim();
        var filter = StatusFilter.SelectedValue as string ?? "";
        var suffix = $"?search={Uri.EscapeDataString(search)}";
        if (filter.Length != 0) suffix += "&state=" + Uri.EscapeDataString(filter);

        try
        {
            using var response = await Send(HttpMethod.Get, suffix, load.Token);
            var rows = await response.Content.ReadFromJsonAsync<Row[]>(load.Token) ?? throw new JsonException();
            if (listLoad != load || !loaded) return false;
            rows = rows.Where(row => row is { RequestId: > 0 }).ToArray();

            var preferred = afterCommand ?? selected;
            var rowInList = rows.FirstOrDefault(row => row.RequestId == preferred?.RequestId);
            var next = rowInList ?? afterCommand ?? rows.FirstOrDefault();
            if (selected?.RequestId != next?.RequestId) DetailTabs.SelectedIndex = 0;
            changingRows = true;
            try
            {
                PaymentsGrid.ItemsSource = rows;
                PaymentsGrid.SelectedItem = afterCommand is null ? next : rowInList;
                if (PaymentsGrid.SelectedItem is Row visible) PaymentsGrid.ScrollIntoView(visible);
            }
            finally { changingRows = false; }

            ListStatus.Text = $"{rows.Length} hồ sơ";
            ShowListOverlay(rows.Length != 0 ? null : search.Length == 0 && filter.Length == 0
                ? "Chưa có hồ sơ đủ điều kiện thu hoặc đã quyết toán."
                : "Không có hồ sơ khớp tìm kiếm và bộ lọc.");
            listLoad = null;
            selected = next;
            if (next is null)
            {
                ClearDetail("Chọn một hồ sơ để xem chi tiết.");
                return false;
            }
            return await ReadDetail(next, afterCommand is not null && rowInList is null);
        }
        catch (Exception error) when (IsLoadFailure(error))
        {
            if (listLoad != load || !loaded) return false;
            listLoad = null;
            ListStatus.Text = error is PaymentApiException { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
                ? "Bạn chưa có quyền xem danh sách." : "Không tải được danh sách. Hãy tải lại.";
            ShowListOverlay(PaymentsGrid.Items.Count == 0 ? ListStatus.Text : null);
            if (afterCommand is not null) return await ReadDetail(afterCommand);
            ClearDetail("Chưa thể làm mới chi tiết. Hãy tải lại.");
            return false;
        }
        finally
        {
            if (listLoad == load) listLoad = null;
        }
    }

    private async Task<bool> ReadDetail(Row row, bool outsideFilter = false)
    {
        ClearDetail("Đang tải chi tiết…");
        using var load = new CancellationTokenSource();
        detailLoad = load;
        try
        {
            using var response = await Send(HttpMethod.Get, $"/{row.RequestId}", load.Token);
            var value = await response.Content.ReadFromJsonAsync<Detail>(load.Token);
            if (detailLoad != load || selected?.RequestId != row.RequestId || !loaded) return false;
            if (value?.Contract is null || value.Evidence?.RootRequestId != row.RequestId)
                throw new JsonException();
            var validContract = value.Contract.Id is > 0 && !value.Contract.IsFramework
                && (value.Evidence.CurrentContractId is null || value.Evidence.CurrentContractId == value.Contract.Id);
            var validFramework = value.Contract.Id is null && value.Contract.IsFramework
                && value.Contract.FrameworkAgreementId is > 0
                && value.Evidence.CurrentContractId is null
                && value.Evidence.FrameworkAgreementId == value.Contract.FrameworkAgreementId;
            if (!validContract && !validFramework)
                throw new JsonException();
            snapshot = value;
            Present(row, value, outsideFilter);
            return true;
        }
        catch (Exception error) when (IsLoadFailure(error))
        {
            if (detailLoad == load && loaded)
                ClearDetail(error is PaymentApiException { Status: HttpStatusCode.NotFound }
                    ? "Hồ sơ không còn hiện hành. Hãy tải lại danh sách."
                    : "Không tải được chi tiết hồ sơ. Hãy tải lại.");
            return false;
        }
        finally
        {
            if (detailLoad == load) detailLoad = null;
            UpdateActions();
        }
    }

    private void ClearDetail(string message)
    {
        detailLoad?.Cancel();
        detailLoad = null;
        snapshot = null;
        DetailTabs.Visibility = Visibility.Hidden;
        DetailPlaceholder.Text = message;
        DetailPlaceholder.Visibility = Visibility.Visible;
        DetailStatus.Text = "";
        EmailBlock.Visibility = Visibility.Collapsed;
        UpdateActions();
    }

    private void ShowListOverlay(string? message)
    {
        ListPlaceholder.Text = message ?? "";
        ListOverlay.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Present(Row row, Detail detail, bool outsideFilter)
    {
        var contract = detail.Contract!;
        var evidence = detail.Evidence!;
        var history = (detail.History ?? []).Where(entry => entry is not null).ToArray();
        var events = (detail.ProviderEvents ?? []).Where(entry => entry is not null).ToArray();
        var mails = (detail.Emails ?? []).Where(mail => mail is not null).ToArray();
        var receipt = history.Where(p => IsCode(p.Purpose, "FinalPayment", 2) && IsCode(p.Status, "Success", 3))
            .OrderByDescending(p => p.PaidAt ?? p.CreatedAt).FirstOrDefault();
        var paid = evidence.RootStatus == "CLOSED" && detail.Remaining is <= 0;
        var pending = detail.CanCheckVnPay || history.Any(p => IsCode(p.Purpose, "FinalPayment", 2) &&
            (IsCode(p.Status, "Pending", 1) || IsCode(p.Status, "Expired", 6)));
        var captured = events.Any(x => x.ProviderCollected);
        var state = paid ? "Đã thanh toán" : pending ? "Đang chờ thanh toán hoặc kiểm tra"
            : detail.CanRecordManual ? "Chờ thu" : "Chưa mở thu";

        var contractLabel = contract.IsFramework ? $"HĐNT · {Text(contract.ContractNumber)}" : Text(contract.ContractNumber);
        IdentityTitle.Text = $"{Text(evidence.RootRequestCode ?? row.RequestCode)}  /  {contractLabel}";
        CustomerTitle.Text = Text(contract.CustomerName);
        CustomerEmail.Text = string.IsNullOrWhiteSpace(contract.Email) ? "Chưa có email" : contract.Email;
        TotalAmount.Text = Money(contract.TotalAmount);
        DepositPaid.Text = Money(detail.DepositPaid);
        DepositInfo.Text = contract.IsFramework
            ? "Miễn cọc (Hợp đồng nguyên tắc)"
            : detail.DepositPaid is decimal deposit && contract.DepositAmount is decimal required
                ? $"{(deposit >= required ? "Đủ cọc" : "Chưa đủ cọc")} · Phải thu {Money(required)}"
                : $"Phải thu {Money(contract.DepositAmount)}";
        RemainingAmount.Text = Money(detail.Remaining);
        ProgressItems.ItemsSource = new[]
        {
            $"Nghĩa vụ hàng hóa · {(evidence.RootObligationsComplete ? "Đã hoàn tất" : "Chưa hoàn tất")}",
            $"Vận hành chuyến · {(evidence.RootTripsCompleted ? "Đã hoàn tất" : "Chưa hoàn tất")}",
            contract.IsFramework
                ? $"Hợp đồng nguyên tắc · {(evidence.FrameworkSettlementReady ? "Sẵn sàng quyết toán" : "Cần kiểm tra")}"
                : $"Hợp đồng hiện hành · {(evidence.CurrentContractActive ? "Có hiệu lực" : "Cần kiểm tra")}"
        };
        OpenContractButton.Visibility = contract.Id is > 0 ? Visibility.Visible : Visibility.Collapsed;
        EligibilityInfo.Text = Eligibility(evidence, detail, paid);
        FinalState.Text = captured ? $"{state} · Có khoản VNPay cần đối soát" : state;
        FinalReceipt.Text = receipt is null
            ? pending && detail.CanRecordManual ? "Có thể ghi nhận thanh toán thủ công." : ""
            : $"{Source(receipt)} · {Money(receipt.PaidAmount)} · {LocalTime(receipt.PaidAt ?? receipt.CreatedAt)}" +
              (receipt.ConfirmedByAccountId is long actor ? $" · Admin #{actor}" : "");

        var payments = history.Select(p => new PaymentHistoryRow(p.PaidAt ?? p.CreatedAt,
                $"{(IsCode(p.Purpose, "Deposit", 1) ? "Cọc" : "Khoản cuối")} / {Source(p)}",
                PaymentState(p.Status) + (p.ConfirmedByAccountId is long actor ? $" · Admin #{actor}" : ""),
                p.PaidAmount ?? p.ExpectedAmount))
            .Concat(events.Select(p => new PaymentHistoryRow(p.ProviderPaidAt ?? p.ReceivedAt,
                p.Source == "IPN" ? "VNPay / IPN" : "VNPay / đối soát",
                p.ProviderCollected ? "VNPay báo đã thu ngoài quyết toán" : "Đã lưu kết quả đối soát",
                p.ProviderCollected ? p.Amount : null))).OrderByDescending(p => p.Timestamp).ToArray();
        var delivery = mails.OrderByDescending(m => m.CompletedAt ?? m.CreatedAt)
            .Select(m => new EmailHistoryRow(m.CompletedAt ?? m.CreatedAt, Text(m.Recipient), MailState(m.State))).ToArray();
        PaymentHistoryGrid.ItemsSource = payments;
        EmailHistoryGrid.ItemsSource = delivery;
        PaymentHistoryEmpty.Visibility = payments.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmailHistoryEmpty.Visibility = delivery.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailPlaceholder.Visibility = Visibility.Collapsed;
        DetailTabs.Visibility = Visibility.Visible;
        DetailStatus.Text = outsideFilter ? "Hồ sơ đã rời bộ lọc hiện tại" : state;
        EmailBlock.Text = EmailReason(detail.EmailBlockedReason);
        EmailBlock.Visibility = EmailBlock.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateActions()
    {
        var contract = snapshot?.Contract;
        var evidence = snapshot?.Evidence;
        var ready = loaded && !working && listLoad is null && detailLoad is null && snapshot is not null;
        var targetMatches = contract is not null && evidence is not null && (contract.IsFramework
            ? evidence.CurrentContractId is null && evidence.FrameworkSettlementReady && evidence.FrameworkAgreementId == contract.FrameworkAgreementId
            : contract.Id is > 0 && evidence.CurrentContractId == contract.Id);
        var allowed = ready && evidence is { RootRowVersion: > 0 } && !string.IsNullOrWhiteSpace(evidence.Basis) &&
            targetMatches && snapshot!.Remaining is > 0;
        ManualButton.IsEnabled = allowed && snapshot!.CanRecordManual;
        EmailButton.IsEnabled = allowed && snapshot!.CanSendEmail && !string.IsNullOrWhiteSpace(contract?.Email);
        CheckButton.IsEnabled = ready && snapshot!.CanCheckVnPay;
        OpenRequestButton.IsEnabled = ready;
        OpenContractButton.IsEnabled = ready && contract?.Id is > 0;
        OpenContractButton.Visibility = contract?.Id is > 0 ? Visibility.Visible : Visibility.Collapsed;
        PaymentsGrid.IsEnabled = !working;
        ReloadButton.IsEnabled = SearchBox.IsEnabled = SearchButton.IsEnabled = ClearButton.IsEnabled = StatusFilter.IsEnabled = !working;
    }

    private async void Manual_Click(object sender, RoutedEventArgs e) => await Execute(PaymentAction.Manual);
    private async void Email_Click(object sender, RoutedEventArgs e) => await Execute(PaymentAction.Email);
    private async void Check_Click(object sender, RoutedEventArgs e) => await Execute(PaymentAction.Check);

    private async Task Execute(PaymentAction action)
    {
        if (working || selected is not { } row || snapshot is not { Contract: { } contract, Evidence: { } evidence })
            return;
        var button = action switch { PaymentAction.Manual => ManualButton, PaymentAction.Email => EmailButton, _ => CheckButton };
        if (!button.IsEnabled) return;

        working = true;
        UpdateActions();
        try
        {
            if (action != PaymentAction.Check && !Confirm(action, row, contract, evidence, snapshot.Remaining)) return;
            var prior = unconfirmedManual;
            var matchesPrior = prior is not null
                && prior.ContractId == contract.Id
                && prior.FrameworkAgreementId == contract.FrameworkAgreementId
                && prior.RootRowVersion == evidence.RootRowVersion
                && prior.Basis == evidence.Basis
                && prior.OutsidePaymentAttemptId == snapshot.OutsidePaymentAttemptId;
            var command = matchesPrior
                ? prior!
                : new ManualCommand(
                    Guid.NewGuid(),
                    contract.IsFramework ? null : contract.Id,
                    evidence.RootRowVersion,
                    evidence.Basis,
                    contract.IsFramework ? contract.FrameworkAgreementId : null,
                    snapshot.OutsidePaymentAttemptId);
            var (operation, progress) = action switch
            {
                PaymentAction.Manual => ("manual", "Đang ghi nhận thanh toán…"),
                PaymentAction.Email => ("email", "Đang gửi email thanh toán…"),
                _ => ("reconcile", "Đang kiểm tra kết quả VNPay…")
            };
            object input = action switch
            {
                PaymentAction.Manual => command,
                PaymentAction.Email => new
                {
                    commandId = Guid.NewGuid(),
                    contractId = contract.IsFramework ? (long?)null : contract.Id,
                    frameworkAgreementId = contract.IsFramework ? contract.FrameworkAgreementId : null,
                    evidence.RootRowVersion,
                    evidence.Basis,
                    recipient = contract.Email
                },
                _ => new { }
            };

            ShowActionMessage(progress);
            Exception? failure = null;
            try { using var response = await Send(HttpMethod.Post, $"/{row.RequestId}/{operation}", CancellationToken.None, input); }
            catch (Exception error) when (IsLoadFailure(error)) { failure = error; }

            if (action == PaymentAction.Manual)
                unconfirmedManual = failure is HttpRequestException or OperationCanceledException or IOException ||
                    failure is PaymentApiException apiError && (int)apiError.Status >= 500 ? command : null;
            var refreshed = await Reload(row);
            if (loaded) ShowActionMessage(ActionResult(action, failure, refreshed));
        }
        finally
        {
            working = false;
            UpdateActions();
        }
    }

    private bool Confirm(PaymentAction action, Row row, Contract contract, RequestFulfillment evidence, decimal? amount)
    {
        var subject = action == PaymentAction.Manual ? "Ghi nhận thanh toán" : "Gửi email thanh toán";
        var docLabel = contract.IsFramework ? "Hợp đồng nguyên tắc" : "Hợp đồng";
        var prompt = $"{subject}?\n\nYêu cầu: {Text(evidence.RootRequestCode ?? row.RequestCode)}\n" +
            $"{docLabel}: {Text(contract.ContractNumber)}\nKhách hàng: {Text(contract.CustomerName)}\nSố tiền: {Money(amount)}";
        if (action == PaymentAction.Email) prompt += $"\nNgười nhận: {Text(contract.Email)}";
        if (action == PaymentAction.Manual && snapshot?.OutsidePaymentAttemptId != null)
            prompt += "\n\nLink VNPay đã hết hạn nhưng chưa rõ kết quả. Bạn xác nhận đã thực nhận đủ số tiền trên ngoài kênh VNPay? Nếu VNPay báo thu tiền muộn, cần kiểm tra khoản thu trùng.";
        if (confirmation is not null) return confirmation(prompt);
        var owner = Window.GetWindow(this);
        return (owner is null ? MessageBox.Show(prompt, subject, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            : MessageBox.Show(owner, prompt, subject, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)) == MessageBoxResult.Yes;
    }

    private void OpenRequest_Click(object sender, RoutedEventArgs e)
    {
        if (!working && snapshot?.Evidence?.RootRequestId is long id)
            new Requests.TransportRequestDetailWindow(id) { Owner = Window.GetWindow(this) }.Show();
    }

    private async void OpenContract_Click(object sender, RoutedEventArgs e)
    {
        if (working || snapshot?.Contract is not { Id: long contractId }) return;
        var opened = false;
        try
        {
            working = true;
            UpdateActions();
            var vm = new ViewModels.ContractEditorViewModel(App.Services.GetRequiredService<IContractApiClient>(), session: session);
            await vm.LoadAsync(contractId);
            if (loaded && vm.Detail is not null)
            {
                new ContractEditorWindow(vm) { Owner = Window.GetWindow(this) }.ShowDialog();
                opened = true;
            }
            else if (loaded) ShowActionMessage("Không tải được hợp đồng. Hãy tải lại.");
        }
        catch (Exception error) when (IsLoadFailure(error)) { ShowActionMessage("Không tải được hợp đồng. Hãy tải lại."); }
        finally
        {
            working = false;
            UpdateActions();
        }
        if (loaded && opened) await Reload();
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, CancellationToken token, object? input = null)
    {
        using var request = new HttpRequestMessage(method, "api/admin/final-payments" + path);
        if (!string.IsNullOrWhiteSpace(session.AccessToken)) request.Headers.Authorization = new("Bearer", session.AccessToken);
        if (input is not null)
        {
            request.Content = JsonContent.Create(input);
            request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        }
        var response = await http.SendAsync(request, token);
        if (response.IsSuccessStatusCode) return response;
        using (response) throw new PaymentApiException(response.StatusCode);
    }

    private static bool IsLoadFailure(Exception error) => error is PaymentApiException or HttpRequestException
        or OperationCanceledException or JsonException or IOException or NotSupportedException;

    private void ShowActionMessage(string? message)
    {
        ActionMessage.Text = message ?? "";
        ActionMessage.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string ActionResult(PaymentAction action, Exception? failure, bool refreshed)
    {
        var reload = refreshed ? " Đã tải lại trạng thái máy chủ." : " Chưa tải được trạng thái mới. Hãy tải lại.";
        if (failure is null)
            return action switch
            {
                PaymentAction.Manual => "Đã ghi nhận thanh toán." + reload,
                PaymentAction.Email => "Máy chủ email đã chấp nhận thư." + reload,
                _ => "Đã kiểm tra kết quả VNPay." + reload
            };
        if (failure is PaymentApiException { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
            return "Phiên đăng nhập hoặc quyền thao tác không hợp lệ." + reload;
        if (action == PaymentAction.Check)
            return "Chưa xác minh được kết quả VNPay." + reload;
        if (action == PaymentAction.Email && failure is PaymentApiException
                { Status: HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout })
            return "Chưa xác định được kết quả gửi email. Xem lịch sử gửi trước khi thực hiện lại." + reload;
        if (failure is PaymentApiException { Status: HttpStatusCode.Conflict })
            return "Hồ sơ đã thay đổi hoặc thao tác hiện chưa khả dụng." + reload;
        if (failure is PaymentApiException { Status: HttpStatusCode.ServiceUnavailable } && action == PaymentAction.Email)
            return "Email thanh toán hiện chưa khả dụng." + reload;
        return "Không nhận được kết quả chắc chắn cho thao tác." + reload;
    }

    private static string Eligibility(RequestFulfillment evidence, Detail detail, bool paid)
    {
        if (paid) return "Hồ sơ đã quyết toán.";
        if (detail.CanRecordManual) return "Hồ sơ đủ điều kiện ghi nhận khoản cuối.";
        if (detail.Remaining is <= 0) return "Không còn số tiền phải thu.";
        if (detail.CanCheckVnPay && evidence.CanAssessFinalCollection)
            return "Đang có giao dịch VNPay chờ xác nhận. Hãy kiểm tra kết quả VNPay hoặc chờ liên kết hết hạn trước khi ghi nhận thủ công.";
        if (evidence.Issues is { Count: > 0 }) return "Cần kiểm tra lại tiến độ và dữ liệu hồ sơ.";
        if (evidence.RootStatus != "COMPLETED") return "Yêu cầu gốc chưa hoàn tất.";
        return "Chưa đủ điều kiện thu. Kiểm tra nghĩa vụ hàng hóa, vận hành chuyến và hợp đồng.";
    }

    private static string EmailReason(string? reason) => reason switch
    {
        "Email thanh toán chưa khả dụng." or "Email khách hàng chưa được xác minh." or
        "Chưa có PDF chính thức của hợp đồng đã ký." or "Email thanh toán đang được gửi." or
        "VNPay Sandbox hỗ trợ khoản thu từ 5.000 đến 1.000.000.000 VND nguyên." => reason,
        null or "" => "",
        _ => "Chưa thể gửi email thanh toán."
    };

    private static bool IsCode(JsonElement value, string name, int code) => value.ValueKind == JsonValueKind.Number
        ? value.TryGetInt32(out var number) && number == code
        : value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), name, StringComparison.OrdinalIgnoreCase);

    private static string PaymentState(JsonElement status)
    {
        if (IsCode(status, "Success", 3)) return "Đã ghi nhận";
        if (IsCode(status, "Pending", 1)) return "Đang chờ";
        if (IsCode(status, "Failed", 4)) return "Thất bại";
        if (IsCode(status, "Expired", 6)) return "Hết hạn";
        return "Chưa rõ kết quả";
    }

    private static string MailState(string? state) => state switch
    {
        "SENT" => "Máy chủ email đã chấp nhận", "SENDING" => "Đang gửi", "FAILED" => "Gửi chưa thành công",
        "UNKNOWN" => "Chưa rõ kết quả gửi", _ => "Chưa xác định"
    };

    private static string Source(Entry entry) => entry.Provider switch { "MANUAL" => "Thủ công", "VNPAY_SANDBOX" => "VNPay", _ => "Chưa rõ nguồn" };
    private static string Money(decimal? value, bool includeCurrency = true) => value is decimal amount
        ? amount.ToString(amount == decimal.Truncate(amount) ? "N0" : "N2", Vietnamese) + (includeCurrency ? " VND" : "") : "—";
    private static string LocalTime(DateTimeOffset? value) => value?.ToLocalTime().ToString("dd/MM/yyyy HH:mm", Vietnamese) ?? "—";
    private static string Text(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
}
