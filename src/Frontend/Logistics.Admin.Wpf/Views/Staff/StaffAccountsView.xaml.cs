using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Drivers;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.Views.Staff;

public partial class StaffAccountsView : UserControl
{
    internal const string ResetUncertainMessage =
        "Chưa xác định được kết quả cấp lại mật khẩu tạm (mật khẩu tạm nếu đã tạo sẽ không thể xem lại). Hãy bấm Làm mới để kiểm tra trạng thái; nếu nhân viên chưa nhận được mật khẩu, hãy thực hiện Cấp lại mật khẩu mới sau khi tải lại.";

    internal const string ResetAlreadyProcessedMessage =
        "Lệnh cấp lại mật khẩu trước đã được máy chủ xử lý nhưng mật khẩu tạm không thể cấp lại từ lệnh cũ. Hãy bấm Làm mới để cập nhật phiên bản tài khoản rồi bấm Cấp lại mật khẩu mới nếu nhân viên chưa nhận được.";

    private readonly StaffAccountsApiClient _api;
    private readonly Dictionary<long, PendingStaffUncertainty> _pendingByAccount = [];
    private PendingStaffUncertainty? _pendingCreate;
    private long _readGeneration;
    private bool _busy;
    private StaffAccountResponse[] _accounts = [];

    public StaffAccountsView(StaffAccountsApiClient api)
    {
        InitializeComponent();
        _api = api;
        UpdateAvailableActions();
        Loaded += async (_, _) => await RunAsync();
    }

    internal bool HasPendingWrite(long accountId) => _pendingByAccount.ContainsKey(accountId);
    internal bool HasPendingCreate => _pendingCreate is not null;

    internal void RegisterPendingWrite(PendingStaffUncertainty pending)
    {
        if (pending.AccountId is { } accountId)
        {
            _pendingByAccount[accountId] = pending;
        }
        else
        {
            _pendingCreate = pending;
        }

        UpdateAvailableActions();
    }

    internal string? EvaluatePendingWrites(StaffAccountResponse[] accounts)
    {
        List<string> notes = [];

        if (_pendingCreate is { } create)
        {
            if (accounts.Any(a => string.Equals(a.Username, create.ExpectedUsername, StringComparison.OrdinalIgnoreCase)))
            {
                _pendingCreate = null;
                notes.Add($"Đã thấy tài khoản {create.ExpectedUsername} sau khi tải lại (mật khẩu tạm cũ không thể xem lại; cấp lại nếu cần).");
            }
            else
            {
                notes.Add($"Chưa xác định được kết quả tạo tài khoản {create.ExpectedUsername}. Vẫn giữ khóa tạo mới để tránh trùng lặp.");
            }
        }

        foreach (var (accountId, pending) in _pendingByAccount.ToArray())
        {
            var current = accounts.FirstOrDefault(a => a.AccountId == accountId);
            if (current is null)
            {
                notes.Add($"Chưa tìm thấy tài khoản #{accountId} để đối chiếu thao tác trước.");
                continue;
            }

            if (pending.Operation == "reset-password")
            {
                if (current.RowVersion > pending.PriorRowVersion || current.Status != "ACTIVE")
                {
                    _pendingByAccount.Remove(accountId);
                    notes.Add($"Tài khoản {current.Username} đã được cập nhật sau lệnh cấp lại mật khẩu (mật khẩu tạm cũ không thể xem lại; hãy cấp lại nếu nhân viên chưa nhận được).");
                }
                else
                {
                    notes.Add($"Tài khoản {current.Username} chưa đổi phiên bản sau lệnh cấp lại mật khẩu. Vẫn giữ khóa cho đến khi đối chiếu xong.");
                }
                continue;
            }

            var matched = pending.Operation switch
            {
                "lock" => current.Status == "LOCKED",
                "unlock" => current.Status == "ACTIVE" && current.RowVersion > pending.PriorRowVersion,
                "update" => pending.SubmittedProfile is { } p
                    && current.ProfileRowVersion > pending.PriorProfileRowVersion
                    && string.Equals(current.FullName ?? "", p.FullName ?? "", StringComparison.Ordinal)
                    && string.Equals(current.Phone ?? "", p.Phone ?? "", StringComparison.Ordinal)
                    && string.Equals(current.Email ?? "", p.Email ?? "", StringComparison.Ordinal)
                    && string.Equals(current.Department ?? "", p.Department ?? "", StringComparison.Ordinal)
                    && string.Equals(current.JobTitle ?? "", p.JobTitle ?? "", StringComparison.Ordinal),
                _ => false
            };

            if (matched)
            {
                _pendingByAccount.Remove(accountId);
                if (pending.Operation == "unlock")
                {
                    notes.Add($"Tài khoản {current.Username} đã mở khóa (mật khẩu tạm cũ không thể xem lại; hãy cấp lại nếu nhân viên chưa nhận được).");
                }
                continue;
            }

            var versionChanged = pending.Operation == "update"
                ? current.ProfileRowVersion > pending.PriorProfileRowVersion
                : current.RowVersion > pending.PriorRowVersion;
            notes.Add(versionChanged
                ? $"Tài khoản {current.Username} đã có thay đổi khác nhưng chưa khớp thao tác trước. Vẫn giữ khóa để đối soát."
                : $"Tài khoản {current.Username} chưa có thay đổi xác nhận thao tác trước. Vẫn giữ khóa để đối soát.");
        }

        return notes.Count == 0 ? null : string.Join(" ", notes);
    }

    internal async Task ReloadListAsync() => await RunAsync();

    internal async Task ExecuteResetPasswordAsync(StaffAccountResponse row, Guid commandId)
    {
        if (_busy || row.Status != "ACTIVE" || _pendingByAccount.ContainsKey(row.AccountId))
        {
            return;
        }

        _busy = true;
        UpdateAvailableActions();
        Feedback.Text = "Đang cấp lại mật khẩu tạm…";
        try
        {
            var result = await _api.ResetAsync(row.AccountId, new(row.RowVersion, commandId));
            new StaffCredentialsWindow(row.Username, result.TemporaryPassword) { Owner = Window.GetWindow(this) }.ShowDialog();
            await ReloadCoreAsync();
        }
        catch (AuthenticationApiException error) when (error.OutcomeUnknown)
        {
            _pendingByAccount[row.AccountId] = new PendingStaffUncertainty(
                row.AccountId, "reset-password", row.Username, row.RowVersion, row.ProfileRowVersion, null);
            Feedback.Text = ResetUncertainMessage;
        }
        catch (AuthenticationApiException error) when (error.StatusCode == HttpStatusCode.Conflict
            && error.Message.Contains("đã được xử lý", StringComparison.OrdinalIgnoreCase))
        {
            _pendingByAccount[row.AccountId] = new PendingStaffUncertainty(
                row.AccountId, "reset-password", row.Username, row.RowVersion, row.ProfileRowVersion, null);
            Feedback.Text = ResetAlreadyProcessedMessage;
        }
        catch (AuthenticationApiException error)
        {
            Feedback.Text = UserFacingError.Format(error, "Không cấp lại được mật khẩu tạm.");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            _pendingByAccount[row.AccountId] = new PendingStaffUncertainty(
                row.AccountId, "reset-password", row.Username, row.RowVersion, row.ProfileRowVersion, null);
            Feedback.Text = ResetUncertainMessage;
        }
        catch (Exception)
        {
            _pendingByAccount[row.AccountId] = new PendingStaffUncertainty(
                row.AccountId, "reset-password", row.Username, row.RowVersion, row.ProfileRowVersion, null);
            Feedback.Text = ResetUncertainMessage;
        }
        finally
        {
            _busy = false;
            UpdateAvailableActions();
        }
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await RunAsync();

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _pendingCreate is not null) return;
        var dialog = new StaffEditorWindow(_api) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await RunAsync();
        }
        else if (dialog.UncertainWrite is { } pending)
        {
            RegisterPendingWrite(pending);
            Feedback.Text = "Chưa xác định được kết quả tạo tài khoản. Hãy bấm Làm mới để đối chiếu.";
        }
    }

    private void Rows_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAvailableActions();

    private void UpdateAvailableActions()
    {
        var row = Rows.SelectedItem as StaffAccountResponse;
        var rowLocked = row is not null && _pendingByAccount.ContainsKey(row.AccountId);
        var locked = row?.Status == "LOCKED";
        AccountAction.Content = locked ? "Mở khóa" : "Khóa";
        AccountAction.Tag = locked ? "LockOpen24" : "LockClosed24";
        AccountAction.IsEnabled = !_busy && !rowLocked && row?.Status is "ACTIVE" or "LOCKED";
        CreateButton.IsEnabled = !_busy && _pendingCreate is null;
        ReloadButton.IsEnabled = !_busy;
        EditButton.IsEnabled = !_busy && !rowLocked && row is not null;
        ResetButton.IsEnabled = !_busy && !rowLocked && row?.Status == "ACTIVE";
    }

    private async void AccountAction_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Rows.SelectedItem is not StaffAccountResponse row
            || row.Status is not ("ACTIVE" or "LOCKED")
            || _pendingByAccount.ContainsKey(row.AccountId))
        {
            return;
        }

        var unlock = row.Status == "LOCKED";
        var title = unlock ? "Mở khóa nhân viên" : "Khóa nhân viên";
        StaffAccountUnlockResponse? unlockResult = null;

        var dialog = new DriverActionReasonDialog(
            $"{title} — {row.Username}",
            maxLength: 4000,
            onSubmit: async reason =>
            {
                try
                {
                    if (unlock)
                    {
                        unlockResult = await _api.UnlockAsync(row.AccountId, reason);
                    }
                    else
                    {
                        await _api.LockAsync(row.AccountId, reason);
                    }

                    return ModalSubmitResult.Success();
                }
                catch (AuthenticationApiException error) when (error.OutcomeUnknown)
                {
                    return ModalSubmitResult.UncertainResult(
                        UserFacingError.Format(error, "Chưa xác định được kết quả thao tác tài khoản. Hãy bấm Làm mới để đối chiếu."));
                }
                catch (AuthenticationApiException error)
                {
                    return ModalSubmitResult.Rejected(
                        UserFacingError.Format(error, "Không thể cập nhật trạng thái tài khoản."));
                }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or JsonException)
                {
                    return ModalSubmitResult.UncertainResult(
                        UserFacingError.Format(error, "Chưa xác định được kết quả thao tác tài khoản. Hãy bấm Làm mới để đối chiếu."));
                }
            })
        {
            Owner = Window.GetWindow(this)
        };

        if (dialog.ShowDialog() == true)
        {
            if (unlock && unlockResult is not null)
            {
                new StaffCredentialsWindow(row.Username, unlockResult.TemporaryPassword) { Owner = Window.GetWindow(this) }.ShowDialog();
            }

            await RunAsync();
        }
        else if (dialog.OutcomeUnknown)
        {
            _pendingByAccount[row.AccountId] = new PendingStaffUncertainty(
                row.AccountId,
                unlock ? "unlock" : "lock",
                row.Username,
                row.RowVersion,
                row.ProfileRowVersion,
                null);
            UpdateAvailableActions();
            Feedback.Text = unlock
                ? "Chưa xác định được kết quả mở khóa tài khoản (mật khẩu tạm nếu đã tạo sẽ không thể xem lại). Hãy bấm Làm mới để đối chiếu."
                : "Chưa xác định được kết quả khóa tài khoản. Hãy bấm Làm mới để đối chiếu.";
        }
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => ApplyFilter();
    private void Status_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (Rows is null || Search is null || StatusFilter is null) return;
        var selected = (Rows.SelectedItem as StaffAccountResponse)?.AccountId;
        var search = Search.Text.Trim();
        var status = (StatusFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        var filtered = _accounts.Where(a => (string.IsNullOrEmpty(status) || a.Status == status)
            && $"{a.StaffCode} {a.FullName} {a.Username} {a.Phone} {a.Email}".Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        Rows.ItemsSource = filtered;
        Rows.SelectedItem = filtered.FirstOrDefault(a => a.AccountId == selected);
        if (ResultCount is { Visibility: Visibility.Visible })
            ResultCount.Text = $"{filtered.Length} / {_accounts.Length} tài khoản nhân viên";
        if (EmptyState is not null)
        {
            EmptyState.Text = _accounts.Length == 0 ? "Chưa có tài khoản nhân viên" : "Không tìm thấy nhân viên phù hợp";
            EmptyState.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Rows.SelectedItem is not StaffAccountResponse row || _pendingByAccount.ContainsKey(row.AccountId)) return;
        var dialog = new StaffEditorWindow(_api, row) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await RunAsync();
        }
        else if (dialog.UncertainWrite is { } pending)
        {
            RegisterPendingWrite(pending);
            Feedback.Text = "Chưa xác định được kết quả cập nhật hồ sơ. Hãy bấm Làm mới để đối chiếu.";
        }
    }

    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Rows.SelectedItem is not StaffAccountResponse { Status: "ACTIVE" } row || _pendingByAccount.ContainsKey(row.AccountId)) return;
        if (MessageBox.Show(Window.GetWindow(this), $"Cấp lại mật khẩu tạm cho {row.Username}?", "Cấp lại mật khẩu", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await ExecuteResetPasswordAsync(row, Guid.NewGuid());
    }

    private async Task ReloadCoreAsync()
    {
        var generation = ++_readGeneration;
        var accounts = await _api.ListAsync();
        if (generation != _readGeneration)
        {
            return;
        }

        _accounts = accounts;
        ResultCount.Visibility = Visibility.Visible;
        ApplyFilter();
        var note = EvaluatePendingWrites(accounts);
        Feedback.Text = note ?? string.Empty;
    }

    private async Task RunAsync()
    {
        if (_busy) return;
        _busy = true;
        UpdateAvailableActions();
        Feedback.Text = "Đang tải danh sách nhân viên…";
        EmptyState.Visibility = Visibility.Collapsed;
        try
        {
            await ReloadCoreAsync();
        }
        catch (AuthenticationApiException error)
        {
            Feedback.Text = UserFacingError.Format(error, "Không tải được danh sách. Dữ liệu trước đó được giữ lại; bấm Làm mới để thử lại.");
        }
        catch (Exception)
        {
            Feedback.Text = "Không tải được danh sách. Dữ liệu trước đó được giữ lại; bấm Làm mới để thử lại.";
        }
        finally
        {
            _busy = false;
            UpdateAvailableActions();
        }
    }
}
