using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Quotations;

namespace Logistics.Admin.Wpf.Tests;

public sealed partial class QuotationEditorTests
{
    [Theory]
    [InlineData("123",false)][InlineData("  123  ",false)][InlineData("١٢٣",false)][InlineData("---",false)]
    [InlineData("",false)][InlineData(" \t",false)][InlineData("Phí vận chuyển",true)]
    [InlineData("Phí bốc xếp đợt 2",true)][InlineData("3M",true)]
    public async Task DescriptionRequiresLettersBeforeSavingAndPreservesInvalidInput(string description,bool valid)
    {
        var api=new Client();var vm=new QuotationEditorViewModel(api,Detail());var line=vm.Lines[0];
        line.Description=description;await vm.SaveAsync();Assert.Equal(valid?1:0,api.Calls);
        if(!valid)
        {
            Assert.NotEmpty(line.DescriptionError);Assert.Equal(description,line.Description);Assert.False(vm.Saved);
        }
    }
    [Fact]public void DescriptionStartsCleanAndShowsOrClearsErrorsAsTextChanges()
    {
        var line=new QuotationEditorLine();Assert.Empty(line.DescriptionError);
        line.Description="123";Assert.Contains("chữ cái",line.DescriptionError);
        line.Description="Phí đợt 2";Assert.Empty(line.DescriptionError);
        line.Description=new string('Á',250);Assert.Empty(line.DescriptionError);
        line.Description+="Á";Assert.Contains("250",line.DescriptionError);
    }
    [Fact] public async Task Pending_contract_conflict_keeps_revision_fields_and_contract_version_for_review()
    {
        var api=new Client { Write=()=>throw new AuthenticationApiException("Hợp đồng đã thay đổi",System.Net.HttpStatusCode.Conflict) };
        var source=Detail("Accepted");
        var vm=QuotationEditorViewModel.Revision(api,source,new(source.Quotation.Id,4,true,91,6,"Withdraw on save"));
        vm.Lines[0].Description="Giữ nội dung sửa giá";
        await vm.SaveAsync();
        Assert.False(vm.Saved);Assert.False(vm.IsBusy);
        Assert.Equal("Giữ nội dung sửa giá",vm.Lines[0].Description);
        Assert.Equal(91,api.LastRevision!.PendingContractId);Assert.Equal(6,api.LastRevision.ContractRowVersion);
        Assert.Contains("Hợp đồng đã thay đổi",vm.Message);
    }
    [Fact] public async Task Revision_sends_source_and_contract_versions_to_revision_endpoint_only_on_save()
    {
        var api = new Client(); var source = Detail("Accepted");
        var context = new QuotationRevisionContext(source.Quotation.Id, 4, true, 91, 6, "Withdraw pending on save");
        var vm = QuotationEditorViewModel.Revision(api, source, context);
        Assert.Equal(0, api.Calls); Assert.Null(api.LastRevision);
        await vm.SaveAsync();
        Assert.Equal(1, api.Calls); Assert.Null(api.LastCreate);
        Assert.Equal(4, api.LastRevision!.SourceRowVersion); Assert.Equal(91, api.LastRevision.PendingContractId);
        Assert.All(api.LastRevision.Items, i => Assert.Null(i.Id));
    }
    [Fact] public async Task Accepted_revision_without_authoritative_context_cannot_save()
    {
        var api = new Client(); var vm = QuotationEditorViewModel.Revision(api, Detail("Accepted"));
        await vm.SaveAsync(); Assert.Equal(0, api.Calls); Assert.False(vm.Saved);
    }
    [Theory] [InlineData("100.01")] [InlineData("1,25")] [InlineData("999999999999999999999")]
    public async Task Fractional_comma_or_overflow_price_never_calls_api_or_changes_pasted_text(string price)
    {
        var api=new Client();var vm=new QuotationEditorViewModel(api,Detail());
        vm.Lines[0].UnitPrice=price;await vm.SaveAsync();
        Assert.Equal(0,api.Calls);Assert.Equal(price,vm.Lines[0].UnitPrice);Assert.NotEmpty(vm.Lines[0].Error);
    }
    [Fact]
    public async Task Aggregate_overflow_is_rejected_before_api_call_and_lines_are_preserved()
    {
        var api = new Client(); var vm = new QuotationEditorViewModel(api, Detail());
        vm.Lines.Clear();
        vm.Lines.Add(new() { Description = "A", Quantity = "1", UnitPrice = "9999999999999999" });
        vm.Lines.Add(new() { Description = "B", Quantity = "1", UnitPrice = "1" });
        await vm.SaveAsync();
        Assert.Equal(0, api.Calls); Assert.Equal(2, vm.Lines.Count);
        Assert.Contains("Tổng báo giá vượt", vm.Message);
    }
    [Fact]
    public async Task Successful_save_notifies_contact_bindings_from_server_response()
    {
        var detail = Detail();
        var api = new Client { Write = () => Task.FromResult(detail with { CustomerEmail = "updated@example.invalid" }) };
        var vm = new QuotationEditorViewModel(api, detail);
        var changed = new List<string?>(); vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        await vm.SaveAsync();
        Assert.Contains(nameof(vm.CustomerContact), changed); Assert.Contains(nameof(vm.RequestLabel), changed);
        Assert.Contains("updated@example.invalid", vm.CustomerContact);
    }
    private sealed class Clock : TimeProvider
    { public override DateTimeOffset GetUtcNow() => new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero); }
    [Fact]
    public void Revision_copies_content_without_reusing_child_ids_or_inventing_expiry()
    {
        var source = Detail("Sent"); var vm = QuotationEditorViewModel.Revision(new Client(), source);
        Assert.True(vm.IsNew); Assert.Equal(source.Quotation.RequestId, vm.SelectedRequest!.Id);
        var line = Assert.Single(vm.Lines); Assert.Null(line.Id);
        Assert.Equal(source.Items[0].Description, line.Description);
        Assert.Null(vm.ValidDate); Assert.Null(vm.Hour); Assert.Null(vm.Minute);
        Assert.Equal("Sent", source.Quotation.Status);
    }
    [Fact]
    public async Task New_draft_requires_explicit_request_and_expiry_without_fake_defaults()
    {
        var api = new Client(); var vm = new QuotationEditorViewModel(api, new Clock());
        Assert.Null(vm.ValidDate); Assert.Null(vm.Hour); Assert.Null(vm.Minute);
        await vm.SaveAsync(); Assert.Equal(0, api.Calls);
        vm.ValidDate = new DateTime(2030, 1, 10); vm.Hour = "09"; vm.Minute = "13";
        await vm.SaveAsync(); Assert.Equal(0, api.Calls);
        vm.SelectedRequest = new(20, "REQ-test", "Customer", "customer@example.invalid", "0901234567");
        await vm.SaveAsync(); Assert.Equal(1, api.Calls); Assert.True(vm.Saved); Assert.False(vm.IsNew);
    }
    [Fact]
    public async Task Uncertain_create_result_disables_retry_without_losing_input()
    {
        var api = new Client { Write = () => throw new System.Net.Http.HttpRequestException("network") };
        var vm = new QuotationEditorViewModel(api, new Clock())
        { ValidDate = new DateTime(2030, 1, 10), Hour = "09", Minute = "13",
            SelectedRequest = new(20, "REQ-test", "Customer", "customer@example.invalid", "0901234567") };
        vm.Lines.Add(new() { Description = "Giữ dòng", Quantity = "1", UnitPrice = "10" });
        await vm.SaveAsync(); await vm.SaveAsync();
        Assert.Equal(1, api.Calls); Assert.False(vm.CanSave); Assert.False(vm.IsBusy);
        Assert.Equal("Giữ dòng", vm.Lines[0].Description);
    }
    private static QuotationDetailResponse Detail(string status = "Draft") => new(
        new(10, "Q-test", 20, "REQ-test", "Customer", 1, status, 25m, 0, 25m,
            new DateTimeOffset(2030, 1, 10, 9, 13, 17, TimeSpan.FromHours(7)), null, 4),
        null, null, "customer@example.invalid", "0901234567", true, true,
        new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), DateTimeOffset.MinValue,
        [new(30, "Adjustment", "Phí", 2.5m, 10m, 25m, 1)], null);
    private sealed class Client : IQuotationApiClient
    {
        public CreateQuotationRevisionRequest? LastRevision;
        public Task<QuotationDetailResponse> CreateRevisionAsync(long id, CreateQuotationRevisionRequest input, string key)
        { LastRevision = input; Keys.Add(key); Calls++; return Write(); }
        public CreateQuotationDraftRequest? LastCreate;
        public Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input) { Calls++; LastCreate = input; return Write(); }
        public Task<QuotationEligibleRequestPage> GetEligibleRequestsAsync(string? search, int page) => throw new NotSupportedException();
        public int Calls;
        public List<string> Keys = [];
        public Task<QuotationDetailResponse> CreateAsync(CreateQuotationDraftRequest input, string key) { Keys.Add(key); return CreateAsync(input); }
        public Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input, string key) { Keys.Add(key); return UpdateAsync(id, input); }
        public Func<Task<QuotationDetailResponse>> Write = () => Task.FromResult(Detail());
        public Task<QuotationDetailResponse> UpdateAsync(long id, UpdateQuotationDraftRequest input) { Calls++; return Write(); }
        public Task<QuotationDetailResponse> GetByIdAsync(long id) => throw new NotSupportedException();
        public Task<QuotationPageResponse> GetPageAsync(QuotationListQuery query) => throw new NotSupportedException();
    }
    [Fact]
    public async Task Automatic_expiry_is_calculated_by_server_not_client_clock()
    {
        var api = new Client(); var vm = new QuotationEditorViewModel(api, new Clock())
        { SelectedRequest = new(20, "REQ-test", "Customer", "customer@example.invalid", "0901234567") };
        Assert.True(vm.UseDefaultValidity); Assert.False(vm.CanChooseExpiry);
        await vm.SaveAsync();
        Assert.NotNull(api.LastCreate); Assert.Null(api.LastCreate.ValidUntil);
        Assert.False(vm.UseDefaultValidity); Assert.NotNull(vm.ValidDate);
        Assert.Contains("Tổng tiền khách thanh toán (VND)", vm.TotalLabel);
    }
    [Fact]
    public async Task Manual_expiry_requires_explicit_date_and_time()
    {
        var api = new Client(); var vm = new QuotationEditorViewModel(api, new Clock())
        { UseDefaultValidity = false, SelectedRequest = new(20, "REQ-test", "Customer", "customer@example.invalid", "0901234567") };
        await vm.SaveAsync(); Assert.Equal(0, api.Calls);
        vm.ValidDate = new DateTime(2030, 1, 10); vm.Hour = "09"; vm.Minute = "13";
        await vm.SaveAsync(); Assert.Equal(1, api.Calls); Assert.NotNull(api.LastCreate!.ValidUntil);
    }
    [Fact]
    public void Open_and_build_preserve_exact_expiry_values_and_child_id()
    {
        var detail = Detail(); var vm = new QuotationEditorViewModel(new Client(), detail);
        var input = vm.BuildInput(); Assert.NotNull(input);
        Assert.Equal(detail.Quotation.ValidUntil, input.ValidUntil);
        Assert.Equal(30, input.Items[0].Id); Assert.Equal(2.5m, input.Items[0].Quantity);
        Assert.Equal("2.5", vm.Lines[0].Quantity); Assert.Equal("25", vm.Lines[0].Amount);
    }
    [Theory]
    [InlineData("1,25")]
    [InlineData("1,250")]
    [InlineData("1.0001")]
    [InlineData("999999999999999999999999999999999999999999")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData(" ")]
    public async Task Invalid_typed_or_pasted_quantity_never_calls_api_and_keeps_raw_text(string raw)
    {
        var api = new Client(); var vm = new QuotationEditorViewModel(api, Detail());
        vm.Lines[0].Quantity = raw;
        await vm.SaveAsync();
        Assert.Equal(0, api.Calls); Assert.Equal(raw, vm.Lines[0].Quantity);
        Assert.NotEmpty(vm.Lines[0].Error); Assert.False(vm.IsBusy);
    }
    [Fact]
    public async Task Failed_save_keeps_fields_and_maps_row_error()
    {
        var api = new Client { Write = () => throw new AuthenticationApiException("Validation")
            { ValidationErrors = new Dictionary<string, string[]> { ["Items[0].UnitPrice"] = ["Giá sai"] } } };
        var vm = new QuotationEditorViewModel(api, Detail()); vm.Lines[0].Description = "Giữ nội dung";
        await vm.SaveAsync();
        Assert.Equal("Giữ nội dung", vm.Lines[0].Description); Assert.Equal("Giá sai", vm.Lines[0].Error);
        Assert.False(vm.IsBusy); Assert.False(vm.Saved); Assert.True(vm.SaveCommand.CanExecute(null));
    }
    [Fact]
    public async Task Busy_save_is_not_sent_twice()
    {
        var tcs = new TaskCompletionSource<QuotationDetailResponse>();
        var api = new Client { Write = () => tcs.Task };
        var vm = new QuotationEditorViewModel(api, Detail()); var first = vm.SaveAsync();
        await vm.SaveAsync(); Assert.Equal(1, api.Calls); Assert.False(vm.CanEdit);
        tcs.SetResult(Detail()); await first; Assert.True(vm.CanEdit); Assert.True(vm.Saved);
    }
    [Fact]
    public void Preview_uses_whole_vnd_per_line_rounding()
    {
        var vm = new QuotationEditorViewModel(new Client(), Detail());
        vm.Lines[0].Quantity = "0.125"; vm.Lines[0].UnitPrice = "100";
        Assert.NotNull(vm.BuildInput()); Assert.Empty(vm.Lines[0].Error);
        Assert.Equal("13", vm.Lines[0].Amount);
    }
    [Fact]
    public async Task Non_draft_cannot_be_saved_even_by_direct_viewmodel_call()
    {
        var api = new Client(); var vm = new QuotationEditorViewModel(api, Detail("Sent"));
        await vm.SaveAsync(); Assert.Equal(0, api.Calls);
    }
    [Fact]
    public async Task Retry_unchanged_update_reuses_key_and_keeps_user_input_after_network_failure()
    {
        var api = new Client { Write = () => throw new System.Net.Http.HttpRequestException("test network") };
        var vm = new QuotationEditorViewModel(api, Detail()); vm.Lines[0].Description = "user input retained";
        await vm.SaveAsync(); Assert.Equal("user input retained", vm.Lines[0].Description); Assert.False(vm.Saved);
        api.Write = () => Task.FromResult(Detail()); await vm.SaveAsync();
        Assert.Equal(2, api.Keys.Count); Assert.Equal(api.Keys[0], api.Keys[1]);
    }
}

public sealed partial class QuotationEditorTests
{
    [Fact] public void SavedRouteCanSaveUnrelatedFieldsWithoutRepricingAndShowsHistoricalBasis()
    {
        var detail=Detail() with { Route=new(1,9,"Xe mẫu",5,250000,0,30000,[new(1,"Pickup","Điểm lấy"),new(2,"Delivery","Điểm giao")]) };
        var vm=new QuotationEditorViewModel(new Client(),detail){SelectedVehicle=new(9,"Xe mẫu",900)};Assert.True(vm.CanSave);Assert.NotNull(vm.BuildInput());Assert.Contains("Căn cứ giá đã lưu",vm.RouteSummary);
        Assert.Null(vm.BuildInput()!.RoutePricingReceipt);
    }
    [Fact] public void StopChoiceIsUnknownByDefaultAndStaysAttachedToIdentityWhenReordered()
    {
        var a=new TransportRequestStopEditorItem();var b=new TransportRequestStopEditorItem();Assert.Null(a.HandlingProvider);
        a.HandlingProvider="CUSTOMER";b.HandlingProvider="COMPANY";var key=a.ClientKey;a.SequenceNumber=2;b.SequenceNumber=1;
        Assert.Equal(key,a.ClientKey);Assert.Equal("CUSTOMER",a.HandlingProvider);Assert.Equal("COMPANY",b.HandlingProvider);
        Assert.Contains("Khách",a.HandlingLabel);Assert.Contains("công ty",b.HandlingLabel);
    }
}
