using Npgsql;
namespace Logistics.IntegrationTests.Trips;
// Reuses the existing synthetic financial fixture. No operational database or external provider.
internal static class TripExecutionSeed
{
    internal static async Task<(string Code,long Admin,long DriverAccount,long Request)> CreateAsync(NpgsqlConnection connection,bool officialPdf=false,decimal contractTotal=100m)
    {
        NpgsqlTransaction? setupTransaction=null;
        async Task<(string Code,long Admin,long DriverAccount,long Request)> SeedRequest()
        {
        var code = "L30" + Guid.NewGuid().ToString("N")[..12];
        async Task<long> Insert(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            if (setupTransaction is not null) command.Transaction = setupTransaction;
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }
        var adminId = await Insert("""
            INSERT INTO accounts(username,password_hash,role,status,must_change_password)
            SELECT @name,repeat('x',60),'ADMIN','ACTIVE',false WHERE NOT EXISTS(SELECT 1 FROM accounts WHERE role='ADMIN'); SELECT account_id FROM accounts WHERE role='ADMIN'
            """, ("name", code + "-admin"));
        var driverAccountId = await Insert("""
            INSERT INTO accounts(username,password_hash,role,status,must_change_password)
            VALUES (@name,repeat('x',60),'DRIVER','ACTIVE',false) RETURNING account_id
            """, ("name", code + "-driver"));
        var customerId = await Insert("""
            INSERT INTO customers(customer_code,customer_name,customer_type,phone,email,email_verified_at)
            VALUES (@code,'LOG30 Test','INDIVIDUAL','0901234567',@email,CURRENT_TIMESTAMP)
            RETURNING customer_id
            """, ("code", code + "-customer"), ("email", code + "@example.invalid"));
        var requestId = await Insert("""
            INSERT INTO transport_requests(request_code,customer_id,source_type,status,approved_at,total_weight_kg,
                requested_pickup_at,requested_delivery_at)
            VALUES (@code,@customer,'MANUAL','READY_FOR_DISPATCH',CURRENT_TIMESTAMP,10,
                CURRENT_TIMESTAMP - INTERVAL '1 day', CURRENT_TIMESTAMP + INTERVAL '2 days')
            RETURNING request_id
            """, ("code", code + "-request"), ("customer", customerId));
        async Task<long> Stop(string kind, int sequence) => await Insert("""
            INSERT INTO request_stops(request_id,stop_type,sequence_number,contact_name,contact_phone,address,latitude,longitude,location_confirmed_at)
            VALUES (@request,@kind,@sequence,'LOG30 Contact','0901234567','Test address',10,106,CURRENT_TIMESTAMP)
            RETURNING request_stop_id
            """, ("request", requestId), ("kind", kind), ("sequence", sequence));
        var pickup = await Stop("PICKUP", 1);
        var delivery = await Stop("DELIVERY", 2);
        await Insert("""
            INSERT INTO cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg,volume_m3)
            VALUES (@request,@pickup,@delivery,@code,'Test cargo',100,'BOX',100,1)
            RETURNING cargo_lot_id
            """, ("request", requestId), ("pickup", pickup), ("delivery", delivery), ("code", code + "-cargo"));

        var pricing = await Insert("""
            INSERT INTO pricing_rules(rule_code,price_per_kg,effective_from)
            VALUES (@code,100,CURRENT_TIMESTAMP) RETURNING pricing_rule_id
            """, ("code", code + "-pricing"));
        var quotation = await Insert("""
            INSERT INTO quotations(quotation_number,request_id,pricing_rule_id,version_number,status,subtotal_amount,total_amount,valid_until)
            VALUES (@code,@request,@pricing,1,'ACCEPTED',@total,@total,CURRENT_TIMESTAMP + INTERVAL '2 days')
            RETURNING quotation_id
            """, ("code", code + "-quotation"), ("request", requestId), ("pricing", pricing), ("total",contractTotal));
        var contract = await Insert("""
            INSERT INTO contracts(contract_number,request_id,quotation_id,version_number,status,customer_snapshot,
                total_amount,deposit_percentage,deposit_amount,remaining_amount)
            VALUES (@code,@request,@quotation,1,'PENDING_CONFIRMATION','{}',@total,50,@half,@half)
            RETURNING contract_id
            """, ("code", code + "-contract"), ("request", requestId), ("quotation", quotation), ("total",contractTotal), ("half",contractTotal/2));
        await Insert("""
            INSERT INTO current_contracts(request_id,contract_id)
            VALUES (@request,@contract) RETURNING contract_id
            """, ("request", requestId), ("contract", contract));
        if(officialPdf)
        {
            var set=await Insert("INSERT INTO contract_document_sets(contract_id,purpose,created_at,created_by) VALUES (@id,'EXPORTED_FOR_SIGNATURE',now(),@actor) RETURNING id",("id",contract),("actor",adminId));
            var file=await Insert("INSERT INTO contract_document_files(position,set_id,contract_id,storage_key,original_name,content_type,byte_length,sha256,uploaded_at,uploaded_by) VALUES (1,@set,@id,'LOG34-fixture','official.pdf','application/pdf',5,repeat('a',64),now(),@actor) RETURNING id",("set",set),("id",contract),("actor",adminId));
            await Insert("UPDATE contract_document_sets SET frozen_at=now(),frozen_by=@actor WHERE id=@set RETURNING id",("actor",adminId),("set",set));
            await Insert("INSERT INTO contract_pdf_exports(contract_id,document_file_id,exported_by,exported_at) VALUES (@id,@file,@actor,now()) RETURNING id",("id",contract),("file",file),("actor",adminId));
        }
        var evidenceSet = await Insert("""
            INSERT INTO contract_document_sets(contract_id,purpose,created_at,created_by)
            VALUES (@contract,'SIGNED_EVIDENCE',CURRENT_TIMESTAMP,@admin) RETURNING id
            """, ("contract", contract), ("admin", adminId));
        await Insert("""
            INSERT INTO contract_document_files(position,set_id,contract_id,storage_key,original_name,
                content_type,byte_length,sha256,uploaded_at,uploaded_by)
            VALUES (1,@set,@contract,@key,'synthetic.pdf','application/pdf',1,@hash,CURRENT_TIMESTAMP,@admin)
            RETURNING id
            """, ("set", evidenceSet), ("contract", contract), ("key", code + "-evidence"),
                ("hash", new string('a', 64)), ("admin", adminId));
        await Insert("""
            UPDATE contract_document_sets SET frozen_at=CURRENT_TIMESTAMP,frozen_by=@admin
            WHERE id=@set RETURNING id
            """, ("set", evidenceSet), ("admin", adminId));
        var acceptedAt = DateTimeOffset.UtcNow;
        await Insert("""
            UPDATE contracts SET accepted_at=@accepted WHERE contract_id=@contract RETURNING contract_id
            """, ("accepted", acceptedAt), ("contract", contract));
        await Insert("""
            INSERT INTO contract_signing_records(contract_id,evidence_set_id,recorded_by,recorded_at,
                completed_signing_at,pages_and_signatures_confirmed)
            VALUES (@contract,@set,@admin,@accepted,@accepted,true) RETURNING id
            """, ("contract", contract), ("set", evidenceSet), ("admin", adminId),
                ("accepted", acceptedAt));
        await using (var activation = await connection.BeginTransactionAsync())
        {
            setupTransaction = activation;
            await Insert("""
                UPDATE contracts SET status='ACTIVE' WHERE contract_id=@contract RETURNING contract_id
                """, ("contract", contract));
            await Insert("""
                INSERT INTO contract_email_jobs(contract_id,protected_payload,available_at,created_at)
                VALUES (@contract,'SYNTHETIC-NOT-AN-EMAIL',CURRENT_TIMESTAMP,CURRENT_TIMESTAMP) RETURNING id
                """, ("contract", contract));
            await activation.CommitAsync();
            setupTransaction = null;
        }

        await Insert("""
            INSERT INTO payment_transactions(contract_id,purpose,status,amount_comparison_status,
                expected_amount,paid_amount,paid_at,provider_reference)
            VALUES (@contract,'DEPOSIT','SUCCESS','EXACT',@half,@half,CURRENT_TIMESTAMP,@reference)
            RETURNING payment_transaction_id
            """, ("contract", contract), ("reference", code), ("half",contractTotal/2));



            return (code,adminId,driverAccountId,requestId);
        }
        return await SeedRequest();
    }
}