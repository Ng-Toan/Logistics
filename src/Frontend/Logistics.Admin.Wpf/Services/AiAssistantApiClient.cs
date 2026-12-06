using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Logistics.Contracts.AiAssistant;

namespace Logistics.Admin.Wpf.Services;

public interface IAiAssistantApiClient
{
    Task<AiCapability> CapabilityAsync(CancellationToken ct);
    Task<AiConversationHistoryPage> HistoryAsync(int offset, CancellationToken ct);
    Task<AiConversationResponse> StartAsync(StartAiConversation input, CancellationToken ct);
    Task<AiConversationResponse> GetAsync(Guid id, CancellationToken ct);
    Task<AiConversationResponse> ChatAsync(Guid id, AiChatInput input, CancellationToken ct);
    Task<AiConversationResponse> EditAsync(Guid id, AiEditProposal input, CancellationToken ct);
    Task<AiDraftResult> ConfirmAsync(Guid id, AiConfirmDraft input, CancellationToken ct);
    Task<AiConversationResponse> ActOnCardAsync(Guid id, Guid cardId, AiCardAction input, CancellationToken ct);
}
public sealed class AiAssistantApiClient(HttpClient http, IAuthenticationSession session) : IAiAssistantApiClient
{
    private async Task<T> Send<T>(HttpMethod method, string path, object? input, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, "api/ai-assistant/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        if (input is not null) request.Content = JsonContent.Create(input);
        if (method != HttpMethod.Get) request.Options.Set(AuthenticatedHttpHandler.NoReplay, true);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new AuthenticationApiException(AiErrorPresentation.ForStatus(response.StatusCode).Message, response.StatusCode)
            { Code = AiErrorPresentation.ForStatus(response.StatusCode).Code, OutcomeUnknown = method != HttpMethod.Get && (int)response.StatusCode >= 500 };
        return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new HttpRequestException("Phản hồi trợ lý thiếu dữ liệu.");
    }
    public Task<AiCapability> CapabilityAsync(CancellationToken ct) => Send<AiCapability>(HttpMethod.Get, "capability", null, ct);
    public Task<AiConversationHistoryPage> HistoryAsync(int offset, CancellationToken ct) =>
        Send<AiConversationHistoryPage>(HttpMethod.Get, $"history?offset={offset}", null, ct);
    public Task<AiConversationResponse> StartAsync(StartAiConversation input, CancellationToken ct) => Send<AiConversationResponse>(HttpMethod.Post, "conversations", input, ct);
    public Task<AiConversationResponse> GetAsync(Guid id, CancellationToken ct) => Send<AiConversationResponse>(HttpMethod.Get, $"conversations/{id}", null, ct);
    public Task<AiConversationResponse> ChatAsync(Guid id, AiChatInput input, CancellationToken ct) => Send<AiConversationResponse>(HttpMethod.Post, $"conversations/{id}/messages", input, ct);
    public Task<AiConversationResponse> EditAsync(Guid id, AiEditProposal input, CancellationToken ct) => Send<AiConversationResponse>(HttpMethod.Put, $"conversations/{id}/proposal", input, ct);
    public Task<AiDraftResult> ConfirmAsync(Guid id, AiConfirmDraft input, CancellationToken ct) => Send<AiDraftResult>(HttpMethod.Post, $"conversations/{id}/confirm", input, ct);
    public Task<AiConversationResponse> ActOnCardAsync(Guid id, Guid cardId, AiCardAction input, CancellationToken ct) => Send<AiConversationResponse>(HttpMethod.Post, $"conversations/{id}/cards/{cardId}/actions", input, ct);
}
