using Logistics.Application.AiAssistant;
using Logistics.Contracts.AiAssistant;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Logistics.Api.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[Route("api/ai-assistant")]
[RequestSizeLimit(64000)]
public sealed class AiAssistantController(IAiAssistantService assistant) : ControllerBase
{
    [HttpGet("capability")]
    public Task<AiCapability> Capability(CancellationToken ct) => assistant.CapabilityAsync(ct);
    [HttpGet("conversations")]
    public Task<IReadOnlyList<AiConversationSummary>> List([FromQuery] long? requestId, CancellationToken ct) => assistant.ListAsync(requestId, ct);
    [HttpGet("history")]
    public Task<AiConversationHistoryPage> History([FromQuery] int offset, CancellationToken ct) => assistant.HistoryAsync(offset, ct);
    [HttpPost("conversations")]
    public Task<AiConversationResponse> Start(StartAiConversation input, CancellationToken ct) => assistant.StartAsync(input, ct);
    [HttpGet("conversations/{id:guid}")]
    public Task<AiConversationResponse> Get(Guid id, CancellationToken ct) => assistant.GetAsync(id, ct);
    [HttpPost("conversations/{id:guid}/messages")]
    public Task<AiConversationResponse> Chat(Guid id, AiChatInput input, CancellationToken ct) => assistant.ChatAsync(id, input, ct);
    [HttpPut("conversations/{id:guid}/proposal")]
    public Task<AiConversationResponse> Edit(Guid id, [FromBody] JsonElement input, CancellationToken ct)
    {
        // A technical proposal may be incomplete. MVC must not apply saved-draft annotations here.
        // The service returns shared-validator findings; confirmation still enforces every draft rule.
        AiEditProposal proposal;
        try
        {
            proposal = input.Deserialize<AiEditProposal>(new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 32 }) ?? throw new JsonException();
            if (proposal.Payload is null || proposal.Version < 0) throw new JsonException();
        }
        catch (JsonException) { throw new Logistics.Application.Common.Exceptions.BadRequestException("Nội dung đề xuất không đúng cấu trúc."); }
        return assistant.EditAsync(id, proposal, ct);
    }
    [HttpPost("conversations/{id:guid}/confirm")]
    public Task<AiDraftResult> Confirm(Guid id, AiConfirmDraft input, CancellationToken ct) => assistant.ConfirmAsync(id, input, ct);
    [HttpPost("conversations/{id:guid}/cards/{cardId:guid}/actions")]
    public Task<AiConversationResponse> Act(Guid id, Guid cardId, AiCardAction input, CancellationToken ct) => assistant.ActOnCardAsync(id, cardId, input, ct);
}
