-- One authoritative state decision shared by reads, live sync and upgrade maintenance.
-- Preserve the released evidence calculator and all historical data/guards.
CREATE FUNCTION public.log33_fulfillment_expected_status(p jsonb,p_root boolean) RETURNS text
LANGUAGE plpgsql IMMUTABLE AS $$
DECLARE stored text; started boolean; dispatched boolean; goods boolean; operations boolean;
BEGIN
 IF p->>'rootRequestId' IS NULL OR COALESCE(jsonb_array_length(p->'issues'),1)>0 THEN RETURN NULL; END IF;
 stored:=CASE WHEN p_root THEN p->>'rootStatus' ELSE p->>'requestStatus' END;
 started:=COALESCE((p->>CASE WHEN p_root THEN 'rootStarted' ELSE 'scopeStarted' END)::boolean,false);
 dispatched:=COALESCE((p->>CASE WHEN p_root THEN 'rootDispatched' ELSE 'scopeDispatched' END)::boolean,false);
 goods:=COALESCE((p->>CASE WHEN p_root THEN 'rootObligationsComplete' ELSE 'scopeObligationsComplete' END)::boolean,false);
 operations:=COALESCE((p->>CASE WHEN p_root THEN 'rootTripsCompleted' ELSE 'scopeTripsCompleted' END)::boolean,false);
 IF stored='CLOSED' THEN RETURN stored; END IF; -- Transport maintenance never closes/reopens a request.
 IF stored NOT IN('READY_FOR_DISPATCH','DISPATCHED','IN_PROGRESS','COMPLETED') THEN
  IF started OR dispatched THEN RETURN NULL; END IF;
  RETURN stored;
 END IF;
 IF started THEN RETURN CASE WHEN goods AND operations THEN 'COMPLETED' ELSE 'IN_PROGRESS' END; END IF;
 IF stored IN('IN_PROGRESS','COMPLETED') THEN RETURN NULL; END IF; -- Missing actual-start history is not evidence of no work.
 RETURN CASE WHEN dispatched THEN 'DISPATCHED' ELSE 'READY_FOR_DISPATCH' END;
END $$;

ALTER FUNCTION public.log33_fulfillment(bigint[]) RENAME TO log33_fulfillment_evidence;
CREATE FUNCTION public.log33_fulfillment(p_requests bigint[]) RETURNS TABLE(request_id bigint,payload jsonb)
LANGUAGE sql VOLATILE AS $$
 SELECT e.request_id,e.payload||jsonb_build_object(
  'expectedStatus',public.log33_fulfillment_expected_status(e.payload,false),
  'rootExpectedStatus',public.log33_fulfillment_expected_status(e.payload,true))
 FROM public.log33_fulfillment_evidence(p_requests) e
$$;

CREATE OR REPLACE FUNCTION public.log33_sync_fulfillment(p_request bigint,p_actor bigint,p_reason text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE root bigint; ids bigint[]; row record; wanted text; after_version bigint;
BEGIN
 IF NOT EXISTS(SELECT 1 FROM public.accounts WHERE account_id=p_actor AND role IN('ADMIN','DRIVER') AND status='ACTIVE' AND NOT must_change_password) THEN
  RAISE EXCEPTION USING ERRCODE='P1240',MESSAGE='Không có tài khoản thực hiện đồng bộ hợp lệ.';
 END IF;
 root:=public.log33_lock_fulfillment(p_request);
 WITH RECURSIVE f AS (SELECT root AS id UNION SELECT r.request_id FROM public.transport_requests r JOIN f ON r.parent_request_id=f.id)
 SELECT array_agg(id ORDER BY id) INTO ids FROM f;
 FOR row IN SELECT r.request_id,r.status,r.row_version,p.payload FROM public.log33_fulfillment(ids) p JOIN public.transport_requests r USING(request_id) ORDER BY r.request_id LOOP
  IF row.status NOT IN('READY_FOR_DISPATCH','DISPATCHED','IN_PROGRESS','COMPLETED') THEN CONTINUE; END IF;
  wanted:=row.payload->>'expectedStatus';
  IF wanted IS NULL OR wanted=row.status THEN CONTINUE; END IF;
  UPDATE public.transport_requests SET status=wanted WHERE request_id=row.request_id RETURNING row_version INTO after_version;
  INSERT INTO public.audit_logs(actor_account_id,actor_type,action,entity_type,entity_id,description,reason,metadata,created_at)
   SELECT p_actor,a.role,'REQUEST_FULFILLMENT_STATUS','TRANSPORT_REQUEST',row.request_id,'Đồng bộ trạng thái vận chuyển',p_reason,
    jsonb_build_object('from',row.status,'to',wanted,'rootRequestId',root,'basis',row.payload->>'basis',
     'versionBefore',row.row_version,'versionAfter',after_version),clock_timestamp()
   FROM public.accounts a WHERE a.account_id=p_actor;
 END LOOP;
END $$;
