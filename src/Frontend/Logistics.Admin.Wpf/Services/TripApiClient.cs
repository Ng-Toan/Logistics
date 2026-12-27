using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Logistics.Contracts.Trips;

namespace Logistics.Admin.Wpf.Services;

internal sealed class TripApiClient(HttpClient http, IAuthenticationSession session) : ITripApiClient, IDirectAssignmentApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public Task<IReadOnlyList<RedeliveryRecord>> RedeliveryRecordsAsync(CancellationToken token=default)=>SendAsync<IReadOnlyList<RedeliveryRecord>>(HttpMethod.Get,"api/trip-operations/redeliveries",null,token);
    public Task<TripCompletionCheck> CompletionAsync(long id,CancellationToken token=default)=>SendAsync<TripCompletionCheck>(HttpMethod.Get,$"api/trip-operations/{id}/check",null,token);
    public Task<TripCompletionCheck> CompleteAsync(long id,ExecutionCommand input,CancellationToken token=default)=>SendAsync<TripCompletionCheck>(HttpMethod.Post,$"api/trip-operations/{id}/complete",input,token,true);
    public Task<IReadOnlyList<WarehouseSource>> WarehouseSourcesAsync(CancellationToken token=default)=>SendAsync<IReadOnlyList<WarehouseSource>>(HttpMethod.Get,"api/trip-operations/warehouse-sources",null,token);
    public Task<RedeliverySaved> GetRequestForRedeliveryAsync(long id,CancellationToken token=default)=>SendAsync<RedeliverySaved>(HttpMethod.Get,$"api/trip-operations/redeliveries/{id}",null,token);
    public Task<RedeliverySaved> CreateRedeliveryAsync(CreateRedelivery input,CancellationToken token=default)=>SendAsync<RedeliverySaved>(HttpMethod.Post,"api/trip-operations/redeliveries",input,token,true);
    public Task<RedeliverySaved> ReadyRedeliveryAsync(long id,RedeliveryAction input,CancellationToken token=default)=>SendAsync<RedeliverySaved>(HttpMethod.Post,$"api/trip-operations/redeliveries/{id}/ready",input,token,true);
    public Task<RedeliverySaved> CancelRedeliveryAsync(long id,RedeliveryAction input,CancellationToken token=default)=>SendAsync<RedeliverySaved>(HttpMethod.Post,$"api/trip-operations/redeliveries/{id}/cancel",input,token,true);
    public Task<RedeliverySaved> ResizeRedeliveryAsync(long id,ResizeRedelivery input,CancellationToken token=default)=>SendAsync<RedeliverySaved>(HttpMethod.Put,$"api/trip-operations/redeliveries/{id}",input,token,true);
    public async Task MeasureSourceAsync(long id,WarehouseWeightMeasurement input,CancellationToken token=default)=>_ = await SendAsync<JsonElement>(HttpMethod.Post,$"api/trip-operations/warehouse-sources/{id}/measure",input,token,true);

    public Task<TripFailureCheck> FailureCheckAsync(long id,CancellationToken token=default)
        =>SendAsync<TripFailureCheck>(HttpMethod.Get,$"api/trip-operations/{id}/failure-check",null,token);
    public Task<TripFailureCheck> FailAsync(long id,FailTripCommand input,CancellationToken token=default)
        =>SendAsync<TripFailureCheck>(HttpMethod.Post,$"api/trip-operations/{id}/fail",input,token,true);
    public Task<IReadOnlyList<EligibleTripRequestResponse>> EligibleRequestsAsync(CancellationToken token = default)
        => SendAsync<IReadOnlyList<EligibleTripRequestResponse>>(HttpMethod.Get, "api/trips/eligible-requests", null, token);
    public Task<TripCreatePreviewResponse> PreviewAsync(long requestId, CancellationToken token = default)
        => SendAsync<TripCreatePreviewResponse>(HttpMethod.Get, $"api/trips/eligible-requests/{requestId}", null, token);
    public Task<IReadOnlyList<TripSummaryResponse>> ListAsync(CancellationToken token = default)
        => SendAsync<IReadOnlyList<TripSummaryResponse>>(HttpMethod.Get, "api/trips", null, token);
    public Task<TripDetailResponse> GetAsync(long id, CancellationToken token = default)
        => SendAsync<TripDetailResponse>(HttpMethod.Get, $"api/trips/{id}", null, token);
    public Task<ExecutionProgress> ExecutionAsync(long id, CancellationToken token = default)
        => SendAsync<ExecutionProgress>(HttpMethod.Get, $"api/trip-execution/{id}", null, token);
    public Task<ExecutionProgress> AdminHandoverAsync(long id,bool prepare,AdminHandoverInput input,CancellationToken token=default)
        =>SendAsync<ExecutionProgress>(HttpMethod.Post,$"api/trip-execution/{id}/{(prepare?"admin-company-arrive":"admin-handover")}",input,token,true);
    public async Task<ExecutionFile> AdminHandoverEvidenceAsync(long id,string name,string mime,byte[] bytes,CancellationToken token=default)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,$"api/trip-execution/{id}/admin-evidence");
        request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",session.AccessToken);
        using var form=new MultipartFormDataContent();var data=new ByteArrayContent(bytes);data.Headers.ContentType=new MediaTypeHeaderValue(mime);
        form.Add(data,"file",name);request.Content=form;
        using var response=await http.SendAsync(request,token);
        if(!response.IsSuccessStatusCode)throw new AuthenticationApiException("Không tải được ảnh bàn giao. Tải lại để đối chiếu trạng thái trước khi gửi lại.",response.StatusCode) { OutcomeUnknown = (int)response.StatusCode >= 500 };
        return (await response.Content.ReadFromJsonAsync<ExecutionFile>(JsonOptions,token))!;
    }
    public Task<Logistics.Contracts.Realtime.TripRealtimeSnapshot> ExecutionGpsAsync(long id, CancellationToken token = default)
        => SendAsync<Logistics.Contracts.Realtime.TripRealtimeSnapshot>(HttpMethod.Get, $"api/realtime/trips/{id}/snapshot", null, token);
    public Task<ExecutionProgress> ConfirmHandoverAsync(long id, HandoverInput input, CancellationToken token = default)
        => SendAsync<ExecutionProgress>(HttpMethod.Post, $"api/trip-execution/{id}/confirm-handover", input, token, true);
    public async Task<byte[]> ExecutionEvidenceAsync(long id, long file, CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/trip-execution/{id}/evidence/{file}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        using var response = await http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) throw new AuthenticationApiException("Không tải được bằng chứng tác nghiệp.", response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(token);
    }
    public Task<TripDetailResponse> CreateAsync(CreateTripRequest input, CancellationToken token = default)
        => SendAsync<TripDetailResponse>(HttpMethod.Post, "api/trips", input, token, true);
    public Task<TripDetailResponse> CancelFrameworkAsync(long id, CancelFrameworkTripRequest input, CancellationToken token = default)
        => SendAsync<TripDetailResponse>(HttpMethod.Post, $"api/trips/{id}/cancel-framework", input, token, true);
    public Task<TripDetailResponse> UpdateTimeAsync(long id, UpdateTripTimeRequest input, CancellationToken token = default)
        => SendAsync<TripDetailResponse>(HttpMethod.Put, $"api/trips/{id}/planned-time", input, token, true);

    public Task<PlanningResult> PlanningPreviewAsync(long id, CancellationToken token = default)
        => SendAsync<PlanningResult>(HttpMethod.Post, $"api/trips/{id}/planning-preview", null, token);
    public Task<TripPlanningReadResponse> PlanningAsync(long id, CancellationToken token = default)
        => SendAsync<TripPlanningReadResponse>(HttpMethod.Get, $"api/trips/{id}/planning", null, token);
    public Task<PlanningResult> ApplyPlanningAsync(long id, ApplyTripPlanInput input, CancellationToken token = default)
        => SendAsync<PlanningResult>(HttpMethod.Put, $"api/trips/{id}/planning", input, token, true);
    public Task<AssignedReplanPreview> PreviewAssignedPlanAsync(long id, PlanningInput input, CancellationToken token = default)
        => SendAsync<AssignedReplanPreview>(HttpMethod.Post, $"api/trips/{id}/assigned-plan-preview", input, token);
    public Task<PlanningResult> ReplanAssignedAsync(long id, AssignedReplanInput input, CancellationToken token = default)
        => SendAsync<PlanningResult>(HttpMethod.Put, $"api/trips/{id}/assigned-plan", input, token, true);
    public Task<IReadOnlyList<DriverPlanningResult>> CandidatesAsync(long id, CancellationToken token = default)
        => SendAsync<IReadOnlyList<DriverPlanningResult>>(HttpMethod.Get, $"api/trips/{id}/assignment-candidates", null, token);
    public Task<IReadOnlyList<TripAssignmentHistory>> AssignmentHistoryAsync(long id, CancellationToken token = default)
        => SendAsync<IReadOnlyList<TripAssignmentHistory>>(HttpMethod.Get, $"api/trips/{id}/assignments", null, token);

    public async Task AssignAsync(long tripId, long driverId, long rowVersion, string basis, CancellationToken token = default)
        => await AssignCoreAsync(tripId,driverId,rowVersion,basis,null,token);
    public async Task AssignAsync(long tripId,long driverId,long rowVersion,string basis,string chainBasis,CancellationToken token=default)
        => await AssignCoreAsync(tripId,driverId,rowVersion,basis,chainBasis,token);
    private async Task AssignCoreAsync(long tripId,long driverId,long rowVersion,string basis,string? chainBasis,CancellationToken token)
    {
        var result = await SendAsync<JsonElement>(HttpMethod.Post, $"api/trips/{tripId}/assignments",
            new { DriverId = driverId, RowVersion = rowVersion, PlanningBasis = basis, ChainBasis=chainBasis }, token, true);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("assignmentId", out var assignment)
            || assignment.ValueKind != JsonValueKind.Number || !assignment.TryGetInt64(out var assignmentId) || assignmentId <= 0
            || !result.TryGetProperty("tripId", out var trip) || trip.ValueKind != JsonValueKind.Number || !trip.TryGetInt64(out var assignedTrip) || assignedTrip != tripId
            || !result.TryGetProperty("driverId", out var driver) || driver.ValueKind != JsonValueKind.Number || !driver.TryGetInt64(out var assignedDriver) || assignedDriver != driverId
            || !result.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String || status.GetString() != "ASSIGNED")
            throw new AuthenticationApiException("Chưa đọc được xác nhận phân công hợp lệ. Hãy tải lại trạng thái và lịch sử.") { OutcomeUnknown = true };
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken token, bool writing = false)
    {
        var accessToken = session.AccessToken
            ?? throw new AuthenticationApiException("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
        using var request = new HttpRequestMessage(method, path);
        if (writing)
        {
            request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null) request.Content = JsonContent.Create(body, options: JsonOptions);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                var message = $"Thao tác chuyến thất bại (HTTP {(int)response.StatusCode}).";
                IReadOnlyDictionary<string,string[]>? errors=null;
                if ((int)response.StatusCode < 500) try
                {
                    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                    if (json.RootElement.TryGetProperty("detail", out var detail)
                        && detail.ValueKind == JsonValueKind.String)
                        message = TripErrorMessage.Safe(detail.GetString(), message);
                    if(json.RootElement.TryGetProperty("errors",out var fields)&&fields.ValueKind==JsonValueKind.Object)
                        errors=fields.Deserialize<Dictionary<string,string[]>>(JsonOptions);
                }
                catch (JsonException) { }
                if ((int)response.StatusCode >= 500) message = "Máy chủ chưa hoàn tất phản hồi. Vui lòng tải lại để kiểm tra kết quả.";
                throw new AuthenticationApiException(message, response.StatusCode) { ValidationErrors=errors, OutcomeUnknown = writing && (int)response.StatusCode >= 500 };
            }
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, token)
                ?? throw new AuthenticationApiException("API trả về dữ liệu chuyến không hợp lệ.") { OutcomeUnknown = writing };
        }
        catch (OperationCanceledException) when (writing || !token.IsCancellationRequested)
        { throw new AuthenticationApiException(writing ? "Chưa xác định kết quả thao tác. Hãy tải lại chuyến và phân công trước khi thử tiếp." : "Máy chủ phản hồi quá lâu. Vui lòng tải lại.", isTimeout: true) { OutcomeUnknown = writing }; }
        catch (HttpRequestException)
        { throw new AuthenticationApiException(writing ? "Mất kết nối khi ghi. Chưa xác định kết quả; hãy tải lại để kiểm tra." : "Không thể kết nối tới API Logistics.") { OutcomeUnknown = writing }; }
        catch (JsonException)
        { throw new AuthenticationApiException("Không đọc được phản hồi chuyến. Hãy tải lại để xác minh kết quả.") { OutcomeUnknown = writing }; }
        catch (System.IO.IOException)
        { throw new AuthenticationApiException("Kết nối bị gián đoạn khi đọc phản hồi. Hãy tải lại để kiểm tra kết quả.") { OutcomeUnknown = writing }; }
    }
}

internal static class TripErrorMessage
{
    internal static string Safe(string? text, string fallback = "Không hoàn tất thao tác. Vui lòng tải lại hoặc đăng nhập lại.")
        => string.IsNullOrWhiteSpace(text) || new[] { "Exception", "SQLSTATE", "stack trace", "SELECT ", "INSERT ", "Npgsql" }
            .Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase)) ? fallback : text;
    internal static string From(Exception error) => error is AuthenticationApiException ? Safe(error.Message)
        : "Không hoàn tất thao tác. Vui lòng tải lại để kiểm tra kết quả.";
}
