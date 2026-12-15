using System.Text.Json;
using Logistics.Application.Common.Exceptions;
using Logistics.Application.Quotations;
using Logistics.Contracts.TransportRequests;
using Logistics.Domain.Entities;
using Logistics.Infrastructure.Quotations;
using Microsoft.EntityFrameworkCore;
namespace Logistics.Infrastructure.AiAssistant;
internal sealed partial class AiAssistantService
{
    private async Task<JsonElement> PreviewHandlingAsync(AiConversation conversation,JsonElement args,CancellationToken ct)
    {
        HandlingPoint[] points;HandlingLot[] lots;Dictionary<long,Guid>? clientKeys=null;
        if(args.GetProperty("source").GetString()=="Request")
        {
            var matches=await RequestSourcesAsync(conversation,RequestCodeArgument(args),ct);
            if(matches.Length!=1)return MissingRequest(matches);
            var detail=await requests.GetByIdAsync(matches[0].Id,ct);
            points=detail.Stops.Select(s=>new HandlingPoint(s.Id,s.SequenceNumber,s.StopType,s.Address,s.HandlingProvider)).ToArray();
            lots=detail.CargoLots.Select(l=>new HandlingLot(l.Id,l.PickupStopId,l.DeliveryStopId,l.WeightKg)).ToArray();
        }
        else
        {
            var proposal=await db.Set<AiProposal>().AsNoTracking().SingleOrDefaultAsync(p=>p.ConversationId==conversation.Id,ct);
            if(proposal is null)return AiJson.Element(new {error="ProposalNotPrepared"});
            var payload=AiJson.Read<CreateTransportRequestDraftRequest>(proposal.Payload);
            var issues=Logistics.Application.TransportRequests.TransportRequestDraftValidator.Validate(payload)
                .Where(e=>new[]{".ClientKey",".StopType",".HandlingProvider",".WeightKg",".PickupStopKey",".DeliveryStopKey"}.Any(field=>e.Key.EndsWith(field,StringComparison.Ordinal))).ToDictionary(e=>e.Key,e=>e.Value);
            if(issues.Count>0)return AiJson.Element(new {error="InsufficientHandlingData",fields=issues,guidance="Hỏi đúng điểm/lô còn thiếu; giữ dữ kiện khác."});
            var keys=payload.Stops.Select((s,i)=>(s.ClientKey,Id:(long)i+1)).ToDictionary(s=>s.ClientKey,s=>s.Id);
            clientKeys=keys.ToDictionary(s=>s.Value,s=>s.Key);
            points=payload.Stops.Select(s=>new HandlingPoint(keys[s.ClientKey],s.SequenceNumber,s.StopType,s.Address,s.HandlingProvider)).ToArray();
            lots=payload.CargoLots.Select((l,i)=>new HandlingLot(i+1,keys.GetValueOrDefault(l.PickupStopKey,-1),keys.GetValueOrDefault(l.DeliveryStopKey,-1),l.WeightKg)).ToArray();
        }
        try
        {
            var basis=await new HandlingPricingService(db,clock,actor).CalculateAsync(points,lots,ct);
            return AiJson.Element(new {basis,clientKeys,isQuotation=false,guidance="Phí dự kiến do backend tính. Lập báo giá cần tính cước tuyến và Admin xác nhận theo quy trình hiện có."});
        }
        catch(ValidationException ex){return AiJson.Element(new {error="InsufficientHandlingData",fields=ex.Errors,guidance="Hỏi gộp đúng các điểm/lô còn thiếu, không đoán bên thực hiện hoặc số tiền."});}
    }
}
