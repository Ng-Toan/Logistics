ALTER TABLE public.ai_conversations ADD COLUMN selected_customer_id bigint REFERENCES public.customers(customer_id);
CREATE TABLE public.ai_conversation_cards (
 id uuid PRIMARY KEY,
 conversation_id uuid NOT NULL REFERENCES public.ai_conversations(id),
 turn_id uuid REFERENCES public.ai_turns(id), after_turn_sequence integer NOT NULL CHECK(after_turn_sequence>=0),
 position integer NOT NULL CHECK(position>0),
 kind text NOT NULL CHECK(kind IN ('CustomerChoice','LocationConfirmation','DraftConfirmation','TransportPlan')),
 status text NOT NULL CHECK(status IN ('Pending','Deferred','Invalidated','Completed')),
 proposal_id uuid REFERENCES public.ai_proposals(id), proposal_version bigint, fingerprint text,
 payload jsonb NOT NULL, action_key uuid, action_hash text, result jsonb,
 created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL,
 UNIQUE(conversation_id,position)
);

-- Preserve existing messages and proposal snapshots; introduce cards without replaying any command.
INSERT INTO public.ai_conversation_cards(id,conversation_id,after_turn_sequence,position,kind,status,
 proposal_id,proposal_version,fingerprint,payload,result,created_at,updated_at)
SELECT p.id,p.conversation_id,COALESCE((SELECT max(t.sequence) FROM public.ai_turns t WHERE t.conversation_id=p.conversation_id),0),
 1,'DraftConfirmation',CASE WHEN p.status='Created' THEN 'Completed' ELSE 'Pending' END,p.id,p.version,p.fingerprint,
 jsonb_build_object('proposal',jsonb_build_object('id',p.id,'version',p.version,'fingerprint',p.fingerprint,
  'payload',p.payload,'validation',p.validation,'plan',NULL,'status',p.status,'requestId',p.created_request_id,
  'requestCode',p.created_request_code,'confirmedAt',p.confirmed_at)),
 CASE WHEN p.status='Created' THEN jsonb_build_object('requestId',p.created_request_id,'requestCode',p.created_request_code,'status','DRAFT') ELSE NULL END,
 COALESCE(p.confirmed_at,c.updated_at),c.updated_at
FROM public.ai_proposals p JOIN public.ai_conversations c ON c.id=p.conversation_id;

INSERT INTO public.ai_conversation_cards(id,conversation_id,after_turn_sequence,position,kind,status,
 proposal_id,proposal_version,fingerprint,payload,created_at,updated_at)
SELECT gen_random_uuid(),p.conversation_id,COALESCE((SELECT max(t.sequence) FROM public.ai_turns t WHERE t.conversation_id=p.conversation_id),0),
 1+row_number() OVER(PARTITION BY p.conversation_id ORDER BY s.ordinality)::integer,'LocationConfirmation','Pending',p.id,p.version,p.fingerprint,
 jsonb_build_object('stopKey',s.stop->>'clientKey','stop',s.stop),c.updated_at,c.updated_at
FROM public.ai_proposals p JOIN public.ai_conversations c ON c.id=p.conversation_id
CROSS JOIN LATERAL jsonb_array_elements(p.payload->'stops') WITH ORDINALITY s(stop,ordinality)
WHERE p.status='Prepared' AND COALESCE(s.stop->>'locationConfirmationToken','')=''
 AND s.stop->>'clientKey' ~ '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$';

WITH plans AS (
 SELECT c.id AS conversation_id,c.updated_at,sc.value AS plan
 FROM public.ai_conversations c CROSS JOIN LATERAL jsonb_array_elements(COALESCE(c.plan->'scenarios','[]'::jsonb)) sc
 UNION ALL
 SELECT p.conversation_id,c.updated_at,sc.value
 FROM public.ai_proposals p JOIN public.ai_conversations c ON c.id=p.conversation_id
 CROSS JOIN LATERAL jsonb_array_elements(COALESCE(p.plan->'scenarios','[]'::jsonb)) sc
)
INSERT INTO public.ai_conversation_cards(id,conversation_id,after_turn_sequence,position,kind,status,payload,created_at,updated_at)
SELECT (plan->>'id')::uuid,conversation_id,COALESCE((SELECT max(t.sequence) FROM public.ai_turns t WHERE t.conversation_id=plans.conversation_id),0),
 COALESCE((SELECT max(k.position) FROM public.ai_conversation_cards k WHERE k.conversation_id=plans.conversation_id),0)
  +row_number() OVER(PARTITION BY conversation_id ORDER BY plan->>'calculatedAt',plan->>'id')::integer,
 'TransportPlan','Completed',jsonb_build_object('plan',plan),updated_at,updated_at FROM plans;
