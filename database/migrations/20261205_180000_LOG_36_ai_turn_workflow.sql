ALTER TABLE public.ai_conversations ADD COLUMN workflow jsonb NOT NULL DEFAULT '{}';
UPDATE public.ai_conversations c SET workflow = '{"goal":"Draft","changeCustomer":false}'::jsonb
WHERE EXISTS (SELECT 1 FROM public.ai_proposals p WHERE p.conversation_id = c.id);
ALTER TABLE public.ai_turns DROP CONSTRAINT ai_turns_status_check;
ALTER TABLE public.ai_turns ADD CONSTRAINT ai_turns_status_check
CHECK (status IN ('Processing','Completed','Failed','Interrupted','Waiting'));
