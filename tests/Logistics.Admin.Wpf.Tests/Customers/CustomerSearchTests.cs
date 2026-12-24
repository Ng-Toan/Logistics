using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.Views.Customers;
using Logistics.Contracts.Customers;
using Logistics.Contracts.Staff;

namespace Logistics.Admin.Wpf.Tests;

public sealed class CustomerSearchTests
{
    private sealed class Api : ICustomerApiClient
    {
        public int ListCalls;
        public List<string> Queries { get; } = [];
        public Func<string, CancellationToken, Task<IReadOnlyList<CustomerLookupItem>>> Lookup { get; set; } =
            (_, _) => Task.FromResult<IReadOnlyList<CustomerLookupItem>>([new(1, "KH-1", "Alpha", true, "0901234567", "alpha@example.invalid")]);
        public Task<IReadOnlyList<CustomerLookupItem>> LookupAsync(string? search, CancellationToken token = default)
        {
            Queries.Add(search ?? "");
            return Lookup(search ?? "", token);
        }
        public Task<IReadOnlyList<CustomerResponse>> GetListAsync(CancellationToken cancellationToken = default)
        {
            ListCalls++;
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult<IReadOnlyList<CustomerResponse>>([
                new(1, "KH-1", "Alpha", "INDIVIDUAL", null, "0901234567", "alpha@example.invalid", now, true, 1, now, now, true),
                new(2, "KH-2", "Beta", "INDIVIDUAL", null, "0901234568", "beta@example.invalid", null, true, 1, now, now),
                new(3, "KH-3", "Gamma", "INDIVIDUAL", null, "0901234569", "gamma@example.invalid", now, false, 1, now, now)
            ]);
        }
        public Task<CreateCustomerResponse> CreateAsync(CreateCustomerRequest request, CancellationToken token = default) => throw new NotSupportedException();
        public Task<CustomerResponse> UpdateAsync(long id, UpdateCustomerRequest request, CancellationToken token = default) => throw new NotSupportedException();
        public Task SendVerificationEmailAsync(long id, CancellationToken token = default) => throw new NotSupportedException();
        public Task DeactivateAsync(long id, long version, CancellationToken token = default) => throw new NotSupportedException();
    }

    private static AuthenticationSession Session(string role)
    {
        var session = new AuthenticationSession();
        session.Set(new(1, "customer-search-fixture", role, "fixture-token", DateTimeOffset.UtcNow.AddMinutes(10),
            "fixture-refresh", DateTimeOffset.UtcNow.AddDays(1), false));
        return session;
    }

    private static void Enter(TextBox input, Window window) => input.RaiseEvent(
        new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), Environment.TickCount, Key.Enter)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });

    [Fact]
    public void AdminCombinesSearchAndStatusFiltersAndClearRestoresMatchingRows() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new Api();
        var view = new CustomerView(api, Session("Admin"));
        var window = new Window { Content = view, Width = 1100, Height = 720, ShowInTaskbar = false };
        try
        {
            window.Show();
            await RedeliveryWorkflowTests.Idle();
            var grid = (DataGrid)view.FindName("CustomersGrid");
            var search = (TextBox)view.FindName("LookupSearch");
            Assert.Equal(3, grid.Items.Count);
            Assert.Equal(Visibility.Visible, ((Border)view.FindName("LookupPanel")).Visibility);
            search.Text = " alpha ";
            Enter(search, window);
            await RedeliveryWorkflowTests.Idle();
            Assert.Equal(1L, Assert.IsType<CustomerResponse>(Assert.Single(grid.Items.Cast<object>())).Id);
            var active = (ComboBox)view.FindName("ActiveFilter");
            var verified = (ComboBox)view.FindName("VerifiedFilter");
            var regular = (ComboBox)view.FindName("RegularFilter");
            active.SelectedValue = "true";
            verified.SelectedValue = "true";
            regular.SelectedValue = "true";
            Assert.Single(grid.Items);
            search.Clear();
            await RedeliveryWorkflowTests.Idle();
            Assert.Single(grid.Items);
            regular.SelectedValue = "";
            verified.SelectedValue = "";
            Assert.Equal(2, grid.Items.Count);
            active.SelectedValue = "false";
            Assert.Equal(3L, Assert.IsType<CustomerResponse>(Assert.Single(grid.Items.Cast<object>())).Id);
            Assert.Equal(3, api.ListCalls);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void StaffClearSupersedesPendingSearchAndKeepsRestrictedLookupApi() => TripPlanningWorkflowTests.Sta(async () =>
    {
        var api = new Api();
        var pending = new TaskCompletionSource<IReadOnlyList<CustomerLookupItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pendingToken = default;
        api.Lookup = (text, token) =>
        {
            if (text == "slow")
            {
                pendingToken = token;
                return pending.Task;
            }
            return Task.FromResult<IReadOnlyList<CustomerLookupItem>>([new(1, "KH-1", "Alpha", true)]);
        };
        var view = new CustomerView(api, Session("Staff"));
        var window = new Window { Content = view, Width = 1000, Height = 650, ShowInTaskbar = false };
        try
        {
            window.Show();
            await RedeliveryWorkflowTests.Idle();
            var search = (TextBox)view.FindName("LookupSearch");
            var grid = (DataGrid)view.FindName("CustomersGrid");
            Assert.Equal(Visibility.Collapsed, ((WrapPanel)view.FindName("AdminFilters")).Visibility);
            search.Text = "slow";
            Enter(search, window);
            search.Clear();
            await RedeliveryWorkflowTests.Idle();
            Assert.True(pendingToken.IsCancellationRequested);
            pending.SetResult([new(9, "OLD", "Old result", false)]);
            await RedeliveryWorkflowTests.Idle();
            Assert.Equal(1L, Assert.IsType<CustomerLookupItem>(Assert.Single(grid.Items.Cast<object>())).Id);
            Assert.Equal(new[] { "", "slow", "" }, api.Queries);
            Assert.Equal(0, api.ListCalls);
        }
        finally { window.Close(); }
    });
}
