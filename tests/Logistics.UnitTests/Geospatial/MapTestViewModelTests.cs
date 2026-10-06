using System.Net;
using System.Text.Json;
using Logistics.Admin.Wpf.Services.Maps;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Contracts.Geospatial;

namespace Logistics.UnitTests.Geospatial;

public class MapTestViewModelTests
{
    internal static GeocodingCandidateDto BenThanh => new("Chợ Bến Thành, Hồ Chí Minh", new() { Latitude = 10.7725301, Longitude = 106.6980365 }, "Hồ Chí Minh", "Việt Nam");
    internal static GeocodingCandidateDto DiAn => new("Chợ Dĩ An, Bình Dương", new() { Latitude = 10.9071092, Longitude = 106.7700918 }, "Dĩ An", "Việt Nam");
    private static ServiceAreaResponse Area(GeocodingCandidateDto point, bool? inside) => new(point.Coordinate, inside, null, "hcm-pre-merger-ocha2020-v1");

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EmptyInputNeverCallsApi(string input)
    {
        var api = new FakeGeoClient();
        using var model = new MapTestViewModel(api) { Address = input };
        await model.SearchAsync();
        Assert.Equal(0, api.SearchCalls);
        Assert.False(model.SearchCommand.CanExecute(null));
    }

    [Fact]
    public async Task EmptyResultsAndMultipleResultsDoNotSelectFirstPoint()
    {
        var api = new FakeGeoClient();
        using var model = new MapTestViewModel(api) { Address = " Chợ Bến Thành " };
        await model.SearchAsync();
        Assert.Contains("Không tìm thấy", model.SearchMessage);
        api.Search = (_, _) => Task.FromResult(new GeocodeResponse([BenThanh, DiAn]));
        await model.SearchAsync();
        Assert.Equal("Chợ Bến Thành", api.LastAddress);
        Assert.Equal(2, model.Candidates.Count);
        Assert.Null(model.SelectedResult);
        Assert.Equal(0, api.AreaCalls);
    }

    [Theory]
    [InlineData(true, ServiceAreaState.Inside)]
    [InlineData(false, ServiceAreaState.Outside)]
    [InlineData(null, ServiceAreaState.Unverified)]
    public async Task SelectionRetainedForEveryAreaState(bool? inside, ServiceAreaState expected)
    {
        var api = new FakeGeoClient { Validate = (point, _) => Task.FromResult(new ServiceAreaResponse(point, inside, null, "test-version")) };
        using var model = new MapTestViewModel(api);
        model.SelectedResult = BenThanh;
        await model.PendingAreaValidation;
        Assert.Equal(expected, model.AreaState);
        Assert.Equal(BenThanh.DisplayName, model.SelectedAddress);
        Assert.Contains("Latitude: 10.7725301", model.SelectedCoordinateText);
        Assert.Contains("Longitude: 106.6980365", model.SelectedCoordinateText);
        Assert.True(model.RetryAreaCommand.CanExecute(null));
    }

    [Fact]
    public async Task FailedAreaValidationKeepsSelectionAndCanRetryWithoutGeocoding()
    {
        var api = new FakeGeoClient { Validate = (_, _) => throw new GeoApiException(GeoApiFailure.ServiceAreaUnavailable, HttpStatusCode.ServiceUnavailable) };
        using var model = new MapTestViewModel(api);
        model.SelectedResult = BenThanh;
        await model.PendingAreaValidation;
        Assert.Equal(ServiceAreaState.Unverified, model.AreaState);
        Assert.NotNull(model.SelectedResult);
        Assert.Contains("ranh giới", model.AreaMessage);
        api.Validate = (_, _) => Task.FromResult(Area(BenThanh, true));
        await model.RetryAreaAsync();
        Assert.Equal(ServiceAreaState.Inside, model.AreaState);
        Assert.Equal(0, api.SearchCalls);
        Assert.Equal(2, api.AreaCalls);
    }

    [Fact]
    public async Task LateOldResponseCannotOverwriteNewSelection()
    {
        var old = new TaskCompletionSource<ServiceAreaResponse>();
        var current = new TaskCompletionSource<ServiceAreaResponse>();
        var api = new FakeGeoClient { Validate = (point, _) => point.Latitude == BenThanh.Coordinate.Latitude ? old.Task : current.Task };
        using var model = new MapTestViewModel(api);
        model.SelectedResult = BenThanh;
        var oldTask = model.PendingAreaValidation;
        var oldToken = api.LastAreaToken;
        model.SelectedResult = DiAn;
        Assert.True(oldToken.IsCancellationRequested);
        current.SetResult(Area(DiAn, false));
        await model.PendingAreaValidation;
        old.SetResult(Area(BenThanh, true)); // Fake deliberately ignores cancellation.
        await oldTask;
        Assert.Equal(DiAn.DisplayName, model.SelectedAddress);
        Assert.Equal(ServiceAreaState.Outside, model.AreaState);
        Assert.False(model.IsValidating);
    }

    [Fact]
    public async Task NewSearchClearsOldMarkerAreaAndBlocksDuplicateSearch()
    {
        var search = new TaskCompletionSource<GeocodeResponse>();
        var api = new FakeGeoClient { Search = (_, _) => search.Task };
        using var model = new MapTestViewModel(api) { Address = "địa chỉ mới" };
        var bridge = new MapMarkerBridge();
        var messages = new List<string>();
        bridge.SetReady(messages.Add);
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.MapSnapshot)) bridge.SetSnapshot(model.MapSnapshot); };
        model.SelectedResult = BenThanh;
        await model.PendingAreaValidation;
        var running = model.SearchAsync();
        await model.SearchAsync();
        Assert.Equal(1, api.SearchCalls);
        Assert.True(model.IsSearching);
        Assert.Null(model.SelectedResult);
        Assert.Equal(ServiceAreaState.None, model.AreaState);
        using (var message = JsonDocument.Parse(messages[^1])) Assert.Equal(JsonValueKind.Null, message.RootElement.GetProperty("state").GetProperty("Preview").ValueKind);
        search.SetResult(new([DiAn]));
        await running;
        Assert.Null(model.SelectedResult);
        Assert.False(model.IsSearching);
    }

    [Fact]
    public async Task ClosingCancelsSearchAndAreaAndIgnoresLateResponses()
    {
        var search = new TaskCompletionSource<GeocodeResponse>();
        var area = new TaskCompletionSource<ServiceAreaResponse>();
        var api = new FakeGeoClient { Search = (_, _) => search.Task, Validate = (_, _) => area.Task };
        var model = new MapTestViewModel(api) { Address = "Bến Thành" };
        model.SelectedResult = BenThanh;
        var areaTask = model.PendingAreaValidation;
        var areaToken = api.LastAreaToken;
        var searchTask = model.SearchAsync();
        model.Dispose();
        Assert.True(api.LastSearchToken.IsCancellationRequested);
        Assert.True(areaToken.IsCancellationRequested);
        search.SetResult(new([BenThanh]));
        area.SetResult(Area(BenThanh, true));
        await Task.WhenAll(searchTask, areaTask);
        Assert.Empty(model.Candidates);
        Assert.Null(model.SelectedResult);
        Assert.Equal(ServiceAreaState.None, model.AreaState);
    }

    [Theory]
    [InlineData(GeoApiFailure.SessionExpired)]
    [InlineData(GeoApiFailure.Forbidden)]
    [InlineData(GeoApiFailure.Connection)]
    [InlineData(GeoApiFailure.Timeout)]
    [InlineData(GeoApiFailure.Provider)]
    public async Task SearchErrorsAreVisibleAndSearchBecomesAvailableAgain(GeoApiFailure failure)
    {
        var api = new FakeGeoClient { Search = (_, _) => throw new GeoApiException(failure) };
        using var model = new MapTestViewModel(api) { Address = "Bến Thành" };
        await model.SearchAsync();
        Assert.Equal(new GeoApiException(failure).Message, model.SearchMessage);
        Assert.Empty(model.Candidates);
        Assert.False(model.IsSearching);
        Assert.True(model.SearchCommand.CanExecute(null));
    }

    [Fact]
    public void BridgeKeepsLatestPendingSelectionAndUsesJsonWithoutAuthenticationData()
    {
        var bridge = new MapMarkerBridge();
        var messages = new List<string>();
        using var model = new MapTestViewModel(new FakeGeoClient()); model.SelectedResult = BenThanh; bridge.SetSnapshot(model.MapSnapshot);
        var malicious = DiAn with { DisplayName = "</script><img src=x onerror=alert(1)> Tiếng Việt" };
        model.SelectedResult = malicious; bridge.SetSnapshot(model.MapSnapshot);
        Assert.Empty(messages);
        bridge.SetReady(messages.Add);
        Assert.Single(messages);
        Assert.DoesNotContain("</script>", messages[0]);
        Assert.DoesNotContain("token", messages[0], StringComparison.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(messages[0]);
        var point = document.RootElement.GetProperty("state").GetProperty("Preview");
        Assert.Equal(malicious.DisplayName, point.GetProperty("Address").GetString());
        Assert.Equal(10.9071092, point.GetProperty("Latitude").GetDouble());
        Assert.Equal(106.7700918, point.GetProperty("Longitude").GetDouble());
        bridge.SetNotReady();
        model.CancelPreview(); bridge.SetSnapshot(model.MapSnapshot);
        bridge.SetReady(messages.Add);
        using var clear = JsonDocument.Parse(messages[^1]);
        Assert.Equal(JsonValueKind.Null, clear.RootElement.GetProperty("state").GetProperty("Preview").ValueKind);
    }

    [Fact]
    public async Task FailedSearchDiagnosticsDistinguishApiErrorResponseFromClientTimeoutWithoutQuery()
    {
        var api = new FakeGeoClient { Search = (_, _) => throw new GeoApiException(GeoApiFailure.Timeout, HttpStatusCode.GatewayTimeout) { ElapsedMilliseconds = 15010 } };
        using var model = new MapTestViewModel(api) { Address = "Truy vấn không được đưa vào diagnostics" };
        await model.SearchAsync();
        Assert.Contains("HTTP 504", model.SearchTimingText); Assert.Contains("15010", model.SearchTimingText);
        Assert.Contains("API đã trả phản hồi lỗi", model.SearchTimingText); Assert.DoesNotContain(model.Address, model.SearchTimingText);
        Assert.Contains("dùng ghim", model.SearchMessage); Assert.False(model.IsSearching);
        api.Search = (_, _) => throw new GeoApiException(GeoApiFailure.Timeout) { ElapsedMilliseconds = 20000 };
        await model.SearchAsync();
        Assert.DoesNotContain("HTTP 504", model.SearchTimingText); Assert.Contains("không nhận được HTTP", model.SearchTimingText);
        api.Search = (_, _) => Task.FromResult(new GeocodeResponse([])); await model.SearchAsync();
        Assert.DoesNotContain("thất bại", model.SearchTimingText);
    }
    private sealed class FakeGeoClient : IGeoApiClient
    {
        public Task<RouteResponse> CalculateRouteAsync(RouteRequest request, CancellationToken token) => throw new NotSupportedException();
        public int SearchCalls, AreaCalls;
        public string? LastAddress;
        public CancellationToken LastSearchToken, LastAreaToken;
        public Func<GeocodeRequest, CancellationToken, Task<GeocodeResponse>> Search = (_, _) => Task.FromResult(new GeocodeResponse([]));
        public Func<CoordinateDto, CancellationToken, Task<ServiceAreaResponse>> Validate = (point, _) => Task.FromResult(new ServiceAreaResponse(point, true, null, "test-version"));
        public Task<GeocodeResponse> GeocodeAsync(GeocodeRequest request, CancellationToken token)
        { SearchCalls++; LastAddress = request.Address; LastSearchToken = token; return Search(request, token); }
        public Task<ServiceAreaResponse> ValidateServiceAreaAsync(CoordinateDto point, CancellationToken token)
        { AreaCalls++; LastAreaToken = token; return Validate(point, token); }
    }
}
