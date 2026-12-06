using Logistics.Contracts.AiAssistant;
using Logistics.Contracts.TransportRequests;
using Logistics.Application.Trips;
using Logistics.Contracts.Trips;
using Logistics.Infrastructure.AiAssistant;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Logistics.IntegrationTests.AiAssistant;

public sealed class AiCardMigrationTests
{
    [Log36PostgreSqlFact]
    public async Task UpgradeKeepsLegacyConversationProposalAndCreatedReceiptWithoutReplayingWrites()
    {
        var database = await AiTestDatabase.CreateFreshAsync("cardsupgrade");
        var catalog = new MigrationCatalog();
        var before = new MigrationCatalog(catalog.Scripts.Where(s => !s.Name.Contains("ai_conversation_cards") && !s.Name.Contains("ai_turn_workflow")), catalog.ExpectedLegacySchemaHash);
        var configuration = AiTestDatabase.ConfigurationFor(database);
        new DatabaseMigrationRunner(before).Run(configuration, MigrationOperation.Bootstrap);
        await using var connection = new NpgsqlConnection(AiTestDatabase.ConnectionFor(database)); await connection.OpenAsync();
        var admin = Convert.ToInt64(await new NpgsqlCommand("""
            INSERT INTO accounts(username,password_hash,role,status,must_change_password)
            VALUES('log36-admin',repeat('x',60),'ADMIN','ACTIVE',false) RETURNING account_id
            """, connection).ExecuteScalarAsync());
        var customer = Convert.ToInt64(await new NpgsqlCommand("""
            INSERT INTO customers(customer_code,customer_name,customer_type,phone,email,email_verified_at)
            VALUES('AI-LEGACY-CARD','Khách mẫu giữ lịch sử','INDIVIDUAL','0901234567','legacy-card@example.invalid',now()) RETURNING customer_id
            """, connection).ExecuteScalarAsync());
        var conversation = Guid.NewGuid(); var message = Guid.NewGuid(); var proposal = Guid.NewGuid();
        var payload = AiPostgreSqlFixture.Payload(customer, confirmed: false); var json = AiJson.Write(payload); var hash = AiJson.Hash(json);
        var validation = AiJson.Write(new AiProposalValidation(true, false, [], ["Cần xác nhận vị trí trên bản đồ."], new(customer,"AI-LEGACY-CARD","Khách mẫu giữ lịch sử","Individual",true)));
        await using (var command = new NpgsqlCommand("""
            INSERT INTO ai_conversations(id,admin_id,title,version,created_at,updated_at) VALUES(@c,@admin,'Hội thoại cũ',3,now(),now());
            INSERT INTO ai_turns(id,conversation_id,client_message_id,sequence,user_text,answer,status,invocations,created_at)
            VALUES(@m,@c,@client,1,'Giữ nguyên nội dung Admin cũ','Nội dung AI cũ được bảo toàn','Completed','[]',now());
            INSERT INTO ai_proposals(id,conversation_id,version,payload,fingerprint,validation,status)
            VALUES(@p,@c,2,CAST(@payload AS jsonb),@hash,CAST(@validation AS jsonb),'Prepared');
            """, connection))
        {
            command.Parameters.AddWithValue("c",conversation);command.Parameters.AddWithValue("m",message);command.Parameters.AddWithValue("client",Guid.NewGuid());
            command.Parameters.AddWithValue("admin",admin);command.Parameters.AddWithValue("p",proposal);command.Parameters.AddWithValue("payload",json);
            command.Parameters.AddWithValue("hash",hash);command.Parameters.AddWithValue("validation",validation);
            await command.ExecuteNonQueryAsync();
        }
        var beforeCount = await new NpgsqlCommand("SELECT count(*) FROM transport_requests", connection).ExecuteScalarAsync();
        var oldTime = DateTimeOffset.UtcNow.AddDays(20);
        var oldPlan = TripTimeCalculator.Calculate("legacy-plan", [(1L,"Pickup",(decimal?)500),(2L,"Delivery",(decimal?)500)],
            [new PlannedLeg(1,2,1000,60)],oldTime,null,"Fixture");
        var oldScenario = new AiTimePlan(Guid.NewGuid(),"Trial","Proposal",1,new string('B',64),null,null,new(oldTime),
            oldPlan,oldPlan,null,null,DateTimeOffset.UtcNow,["Snapshot cũ, cần đối chiếu dữ liệu hiện hành."]);
        await using (var old = new NpgsqlCommand("UPDATE ai_proposals SET plan=CAST(@plan AS jsonb) WHERE id=@id",connection))
        { old.Parameters.AddWithValue("plan",AiJson.Write(new AiPlanHistory(2,[oldScenario]))); old.Parameters.AddWithValue("id",proposal); await old.ExecuteNonQueryAsync(); }
        var createdConversation = Guid.NewGuid(); var createdProposal = Guid.NewGuid();
        var emptyPayload = AiJson.Write(new CreateTransportRequestDraftRequest { CustomerId = customer });
        var createdHash = AiJson.Hash(emptyPayload);
        await using (var command = new NpgsqlCommand("""
            INSERT INTO transport_requests(request_code,customer_id,source_type,status,total_weight_kg,total_volume_m3,created_by_account_id)
            VALUES('REQ999999',@customer,'MANUAL','DRAFT',0,0,@admin);
            INSERT INTO ai_conversations(id,admin_id,title,version,created_at,updated_at) VALUES(@c,@admin,'Nháp đã tạo trước nâng cấp',1,now(),now());
            INSERT INTO ai_proposals(id,conversation_id,version,payload,fingerprint,validation,status,confirmed_by,confirmed_at,created_request_id,created_request_code)
            SELECT @p,@c,1,CAST(@payload AS jsonb),@hash,CAST(@validation AS jsonb),'Created',@admin,now(),request_id,request_code FROM transport_requests WHERE request_code='REQ999999';
            INSERT INTO ai_draft_commands(id,admin_id,proposal_id,proposal_version,fingerprint,request_id,request_code,created_at)
            SELECT @p,@admin,@p,1,@hash,request_id,request_code,now() FROM transport_requests WHERE request_code='REQ999999';
            """, connection))
        {
            command.Parameters.AddWithValue("c",createdConversation); command.Parameters.AddWithValue("p",createdProposal); command.Parameters.AddWithValue("admin",admin);
            command.Parameters.AddWithValue("customer",customer); command.Parameters.AddWithValue("payload",emptyPayload); command.Parameters.AddWithValue("hash",createdHash); command.Parameters.AddWithValue("validation",validation);
            await command.ExecuteNonQueryAsync();
        }
        beforeCount = await new NpgsqlCommand("SELECT count(*) FROM transport_requests", connection).ExecuteScalarAsync();
        new DatabaseMigrationRunner(catalog).Run(configuration, MigrationOperation.Migrate);
        Assert.Equal(beforeCount, await new NpgsqlCommand("SELECT count(*) FROM transport_requests", connection).ExecuteScalarAsync());
        Assert.Equal("Nội dung AI cũ được bảo toàn", await new NpgsqlCommand("SELECT answer FROM ai_turns",connection).ExecuteScalarAsync());
        Assert.Equal(hash, await new NpgsqlCommand("SELECT fingerprint FROM ai_proposals WHERE status='Prepared'",connection).ExecuteScalarAsync());
        await using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(AiTestDatabase.ConnectionFor(database)).Options);
        var cards = await db.Set<Logistics.Domain.Entities.AiConversationCard>().AsNoTracking().Where(k=>k.ConversationId==conversation).OrderBy(k=>k.Position).ToArrayAsync();
        Assert.Null(AiWorkflow.Read((await db.Set<Logistics.Domain.Entities.AiConversation>().AsNoTracking().SingleAsync(c=>c.Id==conversation)).Workflow).ViewedCustomerId);
        Assert.Equal(4,cards.Length); Assert.Equal(new[]{"DraftConfirmation","LocationConfirmation","LocationConfirmation","TransportPlan"},cards.Select(k=>k.Kind));
        Assert.All(cards,k=>Assert.Equal(1,k.AfterTurnSequence));
        Assert.All(cards.Take(3),k=>Assert.Equal("Pending",k.Status));
        var data = AiJson.Read<AiCardPayload>(cards[0].Payload);
        Assert.Equal(json,AiJson.Write(data.Proposal!.Payload)); Assert.Equal(proposal,data.Proposal.Id); Assert.Equal(2,data.Proposal.Version);
        Assert.Null(cards[0].Result); Assert.Equal(2, data.Proposal.Payload.Stops.Count);
        Assert.Equal(5L,await new NpgsqlCommand("SELECT count(*) FROM ai_conversation_cards",connection).ExecuteScalarAsync());
        var noModel = new McpProtocolTests.ScriptModel((_,_)=>throw new InvalidOperationException("No model during receipt replay"));
        var service = new AiPostgreSqlFixture().Service(db,noModel,new AiPostgreSqlFixture.Actor(admin));
        var pendingHistory = await service.GetAsync(conversation,CancellationToken.None);
        Assert.Equal("Invalidated",pendingHistory.Cards!.Single(k=>k.Kind=="TransportPlan").Status);
        var restored = await service.GetAsync(createdConversation,CancellationToken.None);
        var done = Assert.Single(restored.Cards!); Assert.Equal("Completed",done.Status); Assert.Equal("REQ999999",done.Result!.RequestCode);
        var replay = await service.ConfirmAsync(createdConversation,new(createdProposal,createdProposal,1,createdHash,done.Id),CancellationToken.None);
        Assert.Equal(done.Result,replay); Assert.Equal(0,noModel.Calls);
        new DatabaseMigrationRunner(catalog).Run(configuration,MigrationOperation.Migrate);
        Assert.Equal(5L,await new NpgsqlCommand("SELECT count(*) FROM ai_conversation_cards",connection).ExecuteScalarAsync());
    }
}
