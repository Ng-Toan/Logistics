"""Run migration-only SQL checks in newly created test_log21_review_* databases.

Python standard library + existing docker/psql only. Never starts API or workers.
Creates and drops only the two exact random database names it owns in this run.
The operational database is inspected through caller-provided READ ONLY catalog SQL.
"""
import argparse, datetime, difflib, hashlib, json, pathlib, re, subprocess, sys, uuid

sys.stdout.reconfigure(encoding='utf-8')
ROOT = pathlib.Path(__file__).resolve().parents[4]
MIGRATION = ROOT / 'database/migrations/20261018_request_review_soft_delete.sql'
HERE = pathlib.Path(__file__).resolve().parent
NAMES = {'validate_supplement_cargo_allocation', 'validate_trip_dispatch_gate',
         'protect_allocated_pickup_result', 'protect_trip_cargo_manifest',
         'validate_original_financial_request'}

CATALOG = r"""
BEGIN READ ONLY;
SET LOCAL statement_timeout='25s'; SET LOCAL lock_timeout='2s';
SET LOCAL search_path=public,pg_catalog;
SELECT json_build_object(
 'database',current_database(), 'readonly',current_setting('transaction_read_only'),
 'columns',(SELECT json_agg(row_to_json(x) ORDER BY x.table_name,x.ordinal_position) FROM
   (SELECT table_name,column_name,data_type,is_nullable,column_default,ordinal_position
      FROM information_schema.columns WHERE table_schema='public') x),
 'functions',(SELECT json_agg(row_to_json(x) ORDER BY x.name) FROM
   (SELECT p.proname name, p.oid,pg_get_functiondef(p.oid) definition,p.proowner,p.proacl,
       p.proconfig,p.provolatile,p.proparallel,p.prosecdef,p.proisstrict,p.proleakproof,p.procost,l.lanname
    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace JOIN pg_language l ON l.oid=p.prolang
    WHERE n.nspname='public') x),
 'triggers',(SELECT json_agg(row_to_json(x) ORDER BY x.table_name,x.name) FROM
   (SELECT c.relname table_name,t.tgname name,t.tgisinternal internal,t.tgenabled enabled,
       t.tgtype,t.tgfoid,pg_get_triggerdef(t.oid,true) definition
    FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid JOIN pg_namespace n ON n.oid=c.relnamespace
    WHERE n.nspname='public') x),
 'indexes',(SELECT json_agg(row_to_json(x) ORDER BY x.name) FROM
   (SELECT c.relname name,pg_get_indexdef(c.oid) definition,i.indisvalid,i.indisready
    FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public') x),
 'constraints',(SELECT json_agg(row_to_json(x) ORDER BY x.table_name,x.name) FROM
   (SELECT c.relname table_name,co.conname name,co.contype,co.convalidated,pg_get_constraintdef(co.oid,true) definition
    FROM pg_constraint co JOIN pg_class c ON c.oid=co.conrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public') x)
);
ROLLBACK;
"""

LEGACY = r"""
SET search_path=public,pg_catalog;
INSERT INTO public.customers(customer_code,customer_name,customer_type,phone,email,email_verified_at)
VALUES('LEGACY-TEST','Synthetic legacy','INDIVIDUAL','0900000000','legacy@example.invalid',now());
INSERT INTO public.transport_requests(request_code,customer_id,source_type,status,approved_at)
SELECT 'LEGACY-'||v.state,customer_id,'MANUAL',v.state,
    CASE WHEN v.state='READY_FOR_DISPATCH' THEN timestamptz '2020-01-01 UTC' END
FROM public.customers CROSS JOIN (VALUES('DRAFT'),('APPROVED'),('REJECTED'),('READY_FOR_DISPATCH')) v(state);
INSERT INTO public.request_stops(request_id,stop_type,sequence_number,contact_name,contact_phone,address,latitude,longitude)
SELECT request_id,v.kind,v.seq,'Synthetic legacy','0900000000','Synthetic legacy address',10.77,106.69
FROM public.transport_requests CROSS JOIN (VALUES('PICKUP',1),('DELIVERY',2)) v(kind,seq);
INSERT INTO public.cargo_lots(request_id,pickup_stop_id,delivery_stop_id,cargo_code,cargo_name,quantity,unit,weight_kg)
SELECT r.request_id,p.request_stop_id,d.request_stop_id,'LEGACY-LOT','Synthetic legacy lot',10,'bag',100
FROM public.transport_requests r JOIN public.request_stops p ON p.request_id=r.request_id AND p.stop_type='PICKUP'
JOIN public.request_stops d ON d.request_id=r.request_id AND d.stop_type='DELIVERY' WHERE r.status='DRAFT';
"""

LEGACY_HASH = """
BEGIN READ ONLY; SET LOCAL search_path=public,pg_catalog;
SELECT md5(string_agg(v::text,'' ORDER BY v::text)) FROM (
 SELECT to_jsonb(r)-ARRAY['approved_by_account_id','rejected_at','rejected_by_account_id','rejection_reason','deleted_at','deleted_by_account_id'] v FROM public.transport_requests r
 UNION ALL SELECT to_jsonb(s) FROM public.request_stops s UNION ALL SELECT to_jsonb(c) FROM public.cargo_lots c) x;
ROLLBACK;
"""


class Runner:
    def __init__(self, args):
        self.args=args; self.owned=set(); self.results=[]
        self.out=pathlib.Path(args.output).resolve(); self.out.mkdir(parents=True,exist_ok=False)
    def raw(self, db, sql, label, expect_failure=False):
        cmd=[self.args.docker,'exec','-i',self.args.container,'sh','-c',
             'exec psql -X -q -t -A -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "$1"', 'sh',db]
        r=subprocess.run(cmd,input=sql,encoding='utf-8',capture_output=True,timeout=180)
        (self.out/(label+'.log')).write_text(r.stdout+r.stderr,encoding='utf-8')
        if (r.returncode!=0)!=expect_failure:
            raise RuntimeError(label+': unexpected exit; inspect sanitized fixture/catalog log')
        return r.stdout.strip(),r.stderr
    def test_sql(self,db,sql,label,expect_failure=False):
        if db not in self.owned or not re.fullmatch(r'test_log21_review_[a-z0-9_]+',db):
            raise RuntimeError('Refusing write outside the exact test databases created by this process')
        identity,_=self.raw(db,'BEGIN READ ONLY; SELECT current_database(); ROLLBACK;',label+'-identity')
        if identity!=db: raise RuntimeError('Actual test database identity mismatch')
        return self.raw(db,sql,label,expect_failure)
    def create(self,db):
        if not re.fullmatch(r'test_log21_review_[a-z0-9_]+',db): raise RuntimeError('Unsafe test database name')
        # createdb is deliberately not --if-not-exists: do not take ownership of a pre-existing database.
        self.raw('postgres','CREATE DATABASE "'+db+'" TEMPLATE template0;',db+'-create')
        self.owned.add(db)
    def check(self,label,condition):
        self.results.append({'name':label,'passed':bool(condition)})
        if not condition: raise RuntimeError('FAIL: '+label)
    def snapshot(self,db,label):
        text,_=self.raw(db,CATALOG,label)
        data=json.loads(text); (self.out/(label+'.json')).write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding='utf-8')
        return data
    def bootstrap(self,db):
        for path in [ROOT/'database/reference/logistics_schema_reference.sql',
                     ROOT/'database/migrations/20261006_log17_gps_realtime_outbox.sql',
                     ROOT/'database/migrations/20261006_log17_offer_realtime_outbox.sql',
                     ROOT/'database/migrations/LOG-20_customer_code_sequence.sql',
                     ROOT/'database/migrations/LOG-21_request_stop_location_confirmation.sql']:
            self.test_sql(db,path.read_text(encoding='utf-8-sig'),'bootstrap-'+db+'-'+path.stem)
    def run(self):
        stamp=datetime.datetime.now(datetime.timezone.utc).strftime('%Y%m%d_%H%M%S')+'_'+uuid.uuid4().hex[:6]
        main='test_log21_review_main_'+stamp; bad='test_log21_review_bad_'+stamp
        migration=MIGRATION.read_text(encoding='utf-8-sig')
        production_before=self.snapshot(self.args.operational_db,'operational-before')
        source=(ROOT/'database/reference/logistics_schema_reference.sql').read_text(encoding='utf-8-sig')
        baseline_functions={m[1]:m[0] for m in re.finditer(r'CREATE FUNCTION public\.(\w+)\(.*?\$\$;',source,re.S)}
        def body(text):
            return re.sub(r'\s+',' ',re.search(r'AS (\$[^$]*\$)(.*?)\1',text,re.S)[2].strip())
        self.check('operational five-function baseline matches source, read only',all(body(f['definition'])==body(baseline_functions[f['name']]) for f in production_before['functions'] if f['name'] in NAMES))
        try:
            for db in [main,bad]: self.create(db); self.bootstrap(db)
            self.test_sql(main,LEGACY,'legacy-setup')
            before=self.snapshot(main,'test-before'); legacy_before,_=self.test_sql(main,LEGACY_HASH,'legacy-hash-before')
            self.check('baseline counts: 133 indexes, 66 app triggers',len(before['indexes'])==133 and sum(not t['internal'] for t in before['triggers'])==66)
            # Missing prerequisite must fail before any upgrade.
            self.test_sql(bad,'ALTER TABLE public.request_stops DROP COLUMN location_confirmed_at;','bad-remove-prerequisite')
            _,err=self.test_sql(bad,migration,'bad-missing-column',True)
            self.check('missing baseline rejected clearly','incompatible column baseline' in err)
            self.test_sql(bad,(ROOT/'database/migrations/LOG-21_request_stop_location_confirmation.sql').read_text(encoding='utf-8'),'bad-restore-prerequisite')
            self.test_sql(bad,'ALTER TABLE public.cargo_lots ALTER COLUMN volume_m3 TYPE numeric(18,3);','bad-change-type')
            _,err=self.test_sql(bad,migration,'bad-column-type',True)
            self.check('wrong numeric precision baseline rejected clearly','incompatible column baseline (type/nullability)' in err)
            self.test_sql(bad,'ALTER TABLE public.cargo_lots ALTER COLUMN volume_m3 TYPE numeric(14,3);','bad-restore-type')
            self.test_sql(bad,'ALTER FUNCTION public.validate_original_financial_request() RENAME TO schema_test_missing;','bad-rename-function')
            _,err=self.test_sql(bad,migration,'bad-missing-function',True)
            self.check('missing function rejected clearly','incompatible function validate_original_financial_request' in err)
            self.test_sql(bad,'ALTER FUNCTION public.schema_test_missing() RENAME TO validate_original_financial_request;','bad-restore-function')
            self.test_sql(bad,'ALTER TABLE public.transport_requests ADD COLUMN deleted_at timestamptz;','bad-partial-column')
            _,err=self.test_sql(bad,migration,'bad-partial-schema',True)
            self.check('partial schema fails deliberately','partially incompatible review columns' in err)
            self.test_sql(bad,'ALTER TABLE public.transport_requests DROP COLUMN deleted_at;','bad-restore-partial')
            atomic_before=self.snapshot(bad,'atomic-before')
            # Force failure after every real migration statement; connection close rolls back BEGIN.
            injected=migration.rsplit('COMMIT;',1)[0]+"DO $$ BEGIN RAISE EXCEPTION 'SYNTHETIC_POST_DDL_FAILURE'; END $$;\nCOMMIT;"
            _,err=self.test_sql(bad,injected,'atomic-injected-failure',True)
            self.check('injected post-DDL failure reached','SYNTHETIC_POST_DDL_FAILURE' in err)
            atomic_after=self.snapshot(bad,'atomic-after')
            self.check('failed migration rolls back all columns/functions/constraints',atomic_before==atomic_after)
            self.test_sql(main,migration,'migration-success')
            after=self.snapshot(main,'test-after'); legacy_after,_=self.test_sql(main,LEGACY_HASH,'legacy-hash-after')
            self.check('legacy roots and children byte representations unchanged',legacy_before==legacy_after)
            fields={x['column_name']:x for x in after['columns'] if x['table_name']=='transport_requests'}
            added={'approved_by_account_id','rejected_at','rejected_by_account_id','rejection_reason','deleted_at','deleted_by_account_id'}
            old_fields={x['column_name'] for x in before['columns'] if x['table_name']=='transport_requests'}
            self.check('exactly six nullable fields without defaults',set(fields)-old_fields==added and all(fields[n]['is_nullable']=='YES' and fields[n]['column_default'] is None for n in added))
            self.check('all 133 index definitions unchanged',before['indexes']==after['indexes'])
            app=lambda s:[t for t in s['triggers'] if not t['internal']]
            self.check('all 66 app trigger attachments unchanged',app(before)==app(after))
            self.check('exactly 12 extra internal FK triggers',sum(t['internal'] for t in after['triggers'])-sum(t['internal'] for t in before['triggers'])==12)
            bf={f['name']:f for f in before['functions']}; af={f['name']:f for f in after['functions']}
            changed={n for n in bf if bf[n]['definition']!=af[n]['definition']}
            self.check('only the five intended function bodies changed',set(bf)==set(af) and changed==NAMES)
            self.check('function identity/owner/ACL/language/security/search_path attributes preserved',all({k:v for k,v in bf[n].items() if k!='definition'}=={k:v for k,v in af[n].items() if k!='definition'} for n in bf))
            diff='\n'.join(''.join(difflib.unified_diff(bf[n]['definition'].splitlines(True),af[n]['definition'].splitlines(True),fromfile=n+' before',tofile=n+' after')) for n in sorted(NAMES))
            (self.out/'live-five-functions.diff').write_text(diff,encoding='utf-8')
            metadata,_=self.test_sql(main,"BEGIN READ ONLY; SELECT count(*) FROM public.transport_requests WHERE approved_by_account_id IS NOT NULL OR rejected_at IS NOT NULL OR rejected_by_account_id IS NOT NULL OR rejection_reason IS NOT NULL OR deleted_at IS NOT NULL OR deleted_by_account_id IS NOT NULL; ROLLBACK;",'legacy-no-fabricated-metadata')
            self.check('legacy metadata stays NULL',metadata=='0')
            _,err=self.test_sql(main,migration,'migration-repeat-rejected',True)
            self.check('one-shot repeat fails clearly','already applied' in err)
            self.check('repeat failure preserves upgraded metadata',self.snapshot(main,'test-after-repeat')==after)
            text,_=self.test_sql(main,(HERE/'request_review_schema_fixture.sql').read_text(encoding='utf-8'),'sql-fixture')
            fixture=json.loads(text); self.check('SQL fixture checks executed',fixture['passed']>=40)
            self.results.extend({'name':name,'passed':True} for name in fixture['checks'])
            self.check('fixture rollback preserves legacy roots/children',self.test_sql(main,LEGACY_HASH,'legacy-hash-after-fixture')[0]==legacy_before)
            production_after=self.snapshot(self.args.operational_db,'operational-after')
            self.check('operational catalog unchanged, both sessions READ ONLY',production_before==production_after and production_before['readonly']=='on')
            (self.out/'results.json').write_text(json.dumps({'main_db':main,'bad_db':bad,'checks':self.results,'migration_sha256':hashlib.sha256(MIGRATION.read_bytes()).hexdigest(),'scope':'SQL migration/functions only; no API/UI/backend action tests'},ensure_ascii=False,indent=2),encoding='utf-8')
            print(json.dumps({'passed':len(self.results),'failed':0,'test_databases':[main,bad],'output':str(self.out)},ensure_ascii=False))
        finally:
            # No FORCE, connection termination, global permissions or shared-resource cleanup.
            cleanup=[]
            for db in sorted(self.owned):
                try:
                    self.raw('postgres','DROP DATABASE "'+db+'";',db+'-drop')
                    cleanup.append({'database':db,'dropped':True})
                except Exception:
                    cleanup.append({'database':db,'dropped':False})
            (self.out/'cleanup.json').write_text(json.dumps(cleanup,indent=2),encoding='utf-8')
            if not (self.out/'results.json').exists():
                (self.out/'partial-results.json').write_text(json.dumps(self.results,ensure_ascii=False,indent=2),encoding='utf-8')


if __name__=='__main__':
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--docker',required=True); p.add_argument('--container',default='logistics-postgres')
    p.add_argument('--operational-db',default='LogisticsDB'); p.add_argument('--output',required=True)
    args=p.parse_args()
    if not re.fullmatch(r'[A-Za-z0-9_-]+',args.container): p.error('Invalid container name')
    Runner(args).run()
