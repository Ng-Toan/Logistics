const test=require('node:test'),assert=require('node:assert/strict'),fs=require('node:fs'),vm=require('node:vm'),path=require('node:path');
class Element {
    constructor(tag){this.tag=tag;this.children=[];this.events={};this._value='';this.textContent='';this.dataset={};this.open=false;this.hidden=false;this.checked=false;}
    get value(){return this._value;}set value(v){this._value=String(v);}
    get options(){return this.children.filter(c=>c.tag==='option');}
    append(...nodes){for(const n of nodes){n.parentElement=this;this.children.push(n);if(this.tag==='select'&&!this.value)this.value=n.value;}}
    prepend(n){n.parentElement=this;this.children.unshift(n);}
    replaceChildren(...nodes){this.children=[];this.append(...nodes);}
    querySelectorAll(selector){const tags=selector.split(',');return this.children.flatMap(n=>[...(tags.includes(n.tag)?[n]:[]),...n.querySelectorAll(selector)]);}
    addEventListener(name,fn){this.events[name]=fn;}
    showModal(){this.open=true;this.showCount=(this.showCount||0)+1;}
    close(){this.open=false;}
}
const scripts=name=>fs.readFileSync(path.resolve(__dirname,'../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/'+name),'utf8');
const flush=()=>new Promise(setImmediate);
function storage(){const m=new Map();return {getItem:k=>m.get(k)??null,setItem:(k,v)=>m.set(k,String(v)),removeItem:k=>m.delete(k)};}
function base(){
    const ids={},events={},timers=new Map();let now=100000,id=0,held=false;
    class Clock extends Date{static now(){return now;}}
    const context={document:{hidden:false,getElementById:k=>ids[k],querySelector:s=>s==='[data-execution]'?{}:{value:'csrf-fixture'},createElement:t=>new Element(t),addEventListener:(n,f)=>events[n]=f},
        window:{addEventListener:(n,f)=>events[n]=f},navigator:{locks:{request:async(_n,_opts,fn)=>{if(held)return await fn(null);held=true;try{return await fn({});}finally{held=false;}}}},
        location:{href:'https://localhost/Home/Overview'},Date:Clock,URL,AbortController,AbortSignal,DOMException,sessionStorage:storage(),localStorage:storage(),
        crypto:{randomUUID:()=>`00000000-0000-4000-8000-${String(++id).padStart(12,'0')}`},
        setTimeout,clearTimeout,setInterval:(cb,period)=>{const key=++id;timers.set(key,{cb,period,next:now+period});return key;},clearInterval:key=>timers.delete(key)};
    vm.createContext(context);
    return {context,ids,events,async tick(ms){now+=ms;for(const [key,t]of [...timers])if(timers.has(key)&&now>=t.next){t.next=now+t.period;await t.cb();}await flush();},now:()=>now,advance:ms=>{now+=ms;}};
}
function journey(){return {enabled:true,canSend:true,basis:'driver-assignment-plan-1',segment:{key:'stop:2',from:'Pickup fixture',to:'Delivery fixture',routeBasis:'SavedPlanningLeg/AdditionalRoutingGeometry',durationSeconds:1800,distanceMeters:1000,geometry:[{latitude:10,longitude:106},{latitude:10.01,longitude:106.01}]}};}
async function panelFixture(){
    const b=base(),sent=[],notices=[];let j=journey(),respond=null;
    for(const name of ['driver-ui-shared.js','driver-execution-gps.js','driver-gps-simulation.js','driver-gps-panel.js'])vm.runInContext(scripts(name),b.context);
    const panel=new b.context.window.LogisticsGpsPanel(new Element('aside'),{csrf:'csrf-fixture',notice:m=>notices.push(m),request:async(url,opts)=>{
        if(!opts?.method)return structuredClone(j);sent.push(JSON.parse(opts.body));if(respond)return await respond();return {recordedAt:new Date(b.now()).toISOString(),isSimulated:true};
    }});
    await panel.setProgress({tripId:32,stops:[]});
    const simulate=()=>{panel.sourceSelect.value='Simulated';panel.sourceSelect.onchange();panel.confirm.checked=true;};
    return {...b,panel,sent,notices,simulate,j,setJourney:value=>j=value,setResponse:fn=>respond=fn};
}
test('Panel hidden when flag off; real GPS still starts and sends through shared sender',async()=>{
    const f=await panelFixture();f.j.enabled=false;await f.panel.setProgress({tripId:32,stops:[]});assert.equal(f.panel.tools.hidden,true);
    let accept;f.context.navigator.geolocation={watchPosition:cb=>{accept=cb;return 1;},clearWatch(){},getCurrentPosition:cb=>cb({timestamp:f.now(),coords:{latitude:10,longitude:106,accuracy:10}})};
    await f.panel.start();accept({timestamp:f.now(),coords:{latitude:10,longitude:106,accuracy:10}});await f.tick(1000);
    assert.equal(f.sent.length,1);assert.equal(f.sent[0].isSimulated,false);f.panel.dispose();
});
test('Panel requires origin confirmation; pause emits fresh stationary samples; loss sends no old fixes',async()=>{
    const f=await panelFixture();f.simulate();f.panel.confirm.checked=false;await f.panel.start();assert.equal(f.panel.motion,null);
    f.panel.confirm.checked=true;await f.panel.start();await f.tick(1000);assert.equal(f.sent.length,1);assert.equal(f.sent[0].isSimulated,true);
    assert.equal(f.sent[0].journeyBasis,f.j.basis);assert.equal(f.sent[0].sampleId.length,36);
    f.panel.pause.onclick();const fraction=f.panel.motion.fraction;await f.tick(30000);assert.equal(f.panel.motion.fraction,fraction);assert.equal(f.sent.length,2);assert.notEqual(f.sent[0].capturedAt,f.sent[1].capturedAt);
    f.panel.scenarioSelect.value='LostGps';f.panel.scenarioSelect.onchange();await f.tick(30000);assert.equal(f.sent.length,2);
    f.panel.scenarioSelect.value='PoorAccuracy';f.panel.scenarioSelect.onchange();await f.tick(30000);assert.equal(f.sent.at(-1).accuracyMeters,150);assert.equal(f.notices.length,0);f.panel.dispose();
});
test('Network scenario never acknowledges; recovery sends only fresh sample at 30 second boundary',async()=>{
    const f=await panelFixture();f.simulate();f.panel.scenarioSelect.value='NetworkError';f.panel.scenarioSelect.onchange();await f.panel.start();await f.tick(1000);
    assert.equal(f.sent.length,0);assert.equal(f.panel.lastAcknowledged,null);assert.match(f.panel.state.textContent,/lỗi mạng/);
    f.panel.scenarioSelect.value='Normal';f.panel.scenarioSelect.onchange();await f.tick(1000);assert.equal(f.sent.length,0);
    await f.tick(29000);assert.equal(f.sent.length,1);assert.equal(Date.parse(f.sent[0].capturedAt),f.now());f.panel.dispose();
});
test('Old response/source callback is ignored after switch and cannot overlap new request',async()=>{
    const f=await panelFixture();f.simulate();let finish;f.setResponse(()=>new Promise(resolve=>finish=resolve));await f.panel.start();const pending=f.tick(1000);await flush();
    f.panel.sourceSelect.value='Real';f.panel.sourceSelect.onchange();let callback;
    f.context.navigator.geolocation={watchPosition:cb=>{callback=cb;return 5;},clearWatch(){}};await f.panel.start();
    callback({timestamp:f.now(),coords:{latitude:10,longitude:106,accuracy:10}});assert.equal(f.sent.length,1);
    finish({recordedAt:new Date(f.now()).toISOString()});await pending;assert.equal(f.panel.lastAcknowledged,null);
    f.panel.dispose();callback({timestamp:f.now()+1,coords:{latitude:10,longitude:106,accuracy:10}});assert.equal(f.panel.latest,null);
});
test('Changed plan, disabled flag, hidden page and trip switch stop source without auto restart',async()=>{
    const f=await panelFixture();f.simulate();await f.panel.start();await f.tick(1000);
    f.j.basis='new-plan';await f.panel.refresh(f.panel.binding);assert.equal(f.panel.motion,null);assert.equal(f.panel.confirm.checked,false);
    await f.panel.start();assert.equal(f.panel.motion,null);await f.panel.setProgress({tripId:32,stops:[]});f.simulate();await f.panel.start();assert.ok(f.panel.motion);
    f.j.enabled=false;await f.panel.refresh(f.panel.binding);assert.equal(f.panel.motion,null);assert.equal(f.panel.tools.hidden,true);
    f.j.enabled=true;await f.panel.setProgress({tripId:33,stops:[]});assert.equal(f.panel.motion,null);
    f.simulate();await f.panel.start();f.context.document.hidden=true;f.events.visibilitychange();assert.equal(f.panel.motion,null);
    f.context.document.hidden=false;await f.panel.setProgress({tripId:33,stops:[]});assert.equal(f.panel.motion,null);f.panel.dispose();
});
test('Missing route blocks motion, and a second tab cannot acquire the active GPS lease',async()=>{
    const f=await panelFixture();f.simulate();f.j.segment=null;await f.panel.setProgress({tripId:32,stops:[]});await f.panel.start();assert.equal(f.panel.motion,null);
    f.j.segment=journey().segment;await f.panel.setProgress({tripId:32,stops:[]});f.simulate();await f.panel.start();assert.ok(f.panel.motion);
    const denied=await f.context.navigator.locks.request('logistics-driver-gps-source',{ifAvailable:true},lock=>!lock);assert.equal(denied,true);f.panel.dispose();
});
test('Route loss stops an active source and changed geometry cannot reuse a saved position',async()=>{
    const f=await panelFixture();f.simulate();await f.panel.start();await f.tick(1000);const oldKey=f.panel.key();
    f.j.segment.geometry[0].latitude+=.01;await f.panel.refresh(f.panel.binding);assert.equal(f.panel.motion,null);assert.notEqual(f.panel.key(),oldKey);assert.equal(f.panel.confirm.checked,false);
    await f.panel.setProgress({tripId:32,stops:[]});f.simulate();await f.panel.start();assert.ok(f.panel.motion);
    f.j.segment=null;await f.panel.refresh(f.panel.binding);assert.equal(f.panel.motion,null);f.panel.dispose();
});
test('Real GPS keeps company/depot near hints without simulation and never invents an arrival',async()=>{
    const f=await panelFixture();f.j.enabled=false;f.j.segment=null;
    await f.panel.setProgress({tripId:32,stops:[{status:'Partial',cargo:[{collectedQuantity:10,deliveredQuantity:5}]}],companyLatitude:10,companyLongitude:106});
    const sample={timestamp:f.now(),coords:{latitude:10,longitude:106,accuracy:10}};f.panel.near(sample);f.panel.near(sample);assert.equal(f.notices.length,1);
    await f.panel.setProgress({tripId:33,stops:[],workCompletedAt:'2026-11-28T00:00:00Z',depotReturn:{canConfirm:true,latitude:10,longitude:106}});
    f.panel.near(sample);assert.equal(f.notices.length,2);assert.equal(f.sent.length,0);f.panel.dispose();
});
async function executionFixture({complete=true,lost=false}={}){
    const b=base();for(const name of ['executionTrip','executionDetail','executionMessage','executionGps','executionRefresh','nextWorkDialog','nextWorkTitle','nextWorkDescription','nextWorkError','nextWorkContinue'])b.ids[name]=new Element(name==='executionTrip'?'select':'div');
    const a={tripId:31,tripCode:'TRIP-000031',status:complete?'AwaitingReconciliation':'InProgress',rowVersion:1,customer:'Fixture',canWrite:!complete,workCompletedAt:complete?'2026-11-28T00:00:00Z':null,stops:[],companyAddress:'Synthetic depot',nextConnection:{tripId:32,tripCode:'TRIP-000032',assignmentId:12,mode:'ViaDepot',startAt:'2026-11-28T03:00:00Z',pickupAddress:'Next pickup'}},
        next={tripId:32,tripCode:'TRIP-000032',status:'Assigned',rowVersion:1,customer:'Fixture',canStart:true,canWrite:true,stops:[],companyAddress:'Synthetic depot'};
    let posts=0;const all=[a,next];
    b.context.fetch=async(url,options={})=>{
        if(options.method==='POST'){posts++;a.workCompletedAt='2026-11-28T00:00:00Z';a.canWrite=false;a.status='AwaitingReconciliation';if(lost)throw new TypeError('lost response');}
        const body=url.endsWith('/limits')?{maxFiles:10,maxFileBytes:5000000,maxTotalBytes:10000000}:url.endsWith('/execution')?all:all.find(p=>url.endsWith('/'+p.tripId));
        return {ok:true,status:200,json:async()=>structuredClone(body)};
    };
    vm.runInContext(scripts('driver-ui-shared.js'),b.context);
    vm.runInContext(scripts('driver-execution.js'),b.context);await flush();return {...b,a,next,posts:()=>posts};
}
test('Completion dialog blocks Escape, validates successor, acknowledges once and never starts it',async()=>{
    const f=await executionFixture();const d=f.ids.nextWorkDialog;assert.equal(d.open,true);let prevented=false;d.events.cancel({preventDefault:()=>prevented=true});assert.ok(prevented);
    assert.match(f.ids.nextWorkDescription.textContent,/TRIP-000032/);await f.ids.nextWorkContinue.onclick();assert.equal(d.open,false);assert.equal(f.ids.executionTrip.value,'32');assert.equal(f.posts(),0);
    f.ids.executionTrip.value='31';await f.ids.executionTrip.onchange();assert.equal(d.open,false);assert.equal(d.showCount,1);
});
test('Revoked next assignment closes modal and reloads work instead of trapping Driver',async()=>{
    const f=await executionFixture();f.a.nextConnection=null;await f.ids.nextWorkContinue.onclick();assert.equal(f.ids.nextWorkDialog.open,false);assert.match(f.ids.executionMessage.textContent,/đã thay đổi/);assert.equal(f.posts(),0);
});
test('Lost completion response reads backend before dialog, sends one command and leaves next trip unstarted',async()=>{
    const f=await executionFixture({complete:false,lost:true});assert.equal(f.ids.nextWorkDialog.open,false);
    const finish=f.ids.executionDetail.querySelectorAll('button').find(b=>b.textContent==='Kết thúc công việc — không còn hàng');await finish.onclick();assert.equal(f.posts(),1);assert.equal(f.ids.nextWorkDialog.open,true);
    await f.ids.nextWorkContinue.onclick();assert.equal(f.posts(),1);assert.equal(f.next.status,'Assigned');assert.equal(f.ids.executionTrip.value,'32');
});

test('Admin failure refresh stops stale execution without starting or changing another trip',async()=>{
    const f=await executionFixture({complete:false});
    f.context.sessionStorage.setItem('log32-pending-completion','31');
    f.a.status='Failed';f.a.canWrite=false;f.a.canStart=false;f.a.canHandover=false;
    await f.tick(5000);
    const text=f.ids.executionDetail.querySelectorAll('p').map(e=>e.textContent).join(' ');
    assert.match(text,/Admin đã kết thúc chuyến do sự cố/);
    assert.equal(f.ids.executionDetail.querySelectorAll('button').some(b=>/Khởi hành|Hoàn tất giao|Hoàn tất lấy|Kết thúc công việc/.test(b.textContent)),false);
    assert.equal(f.posts(),0);assert.equal(f.next.status,'Assigned');assert.equal(f.ids.nextWorkDialog.open,false);
    assert.equal(f.context.sessionStorage.getItem('log32-pending-completion'),null);
    f.ids.executionTrip.value='32';await f.ids.executionTrip.onchange();await f.ids.executionRefresh.onclick();
    assert.equal(f.ids.executionTrip.value,'32');assert.equal(f.next.status,'Assigned');
    f.events.pagehide();await f.tick(5000);assert.equal(f.posts(),0);
});

test('Terminal GPS capability stops an active source and clears samples without losing other-trip state',async()=>{
    const f=await panelFixture();f.simulate();await f.panel.start();await f.tick(1000);
    const other=storage();other.setItem('other-trip','preserved');
    f.setJourney({enabled:true,canSend:false,blockedReason:'Chuyến đã kết thúc thất bại.'});
    await f.panel.refresh(f.panel.binding);
    assert.equal(f.panel.timer,null);assert.equal(f.panel.watch,null);assert.equal(f.panel.sender,null);
    const sends=f.sent.length;await f.tick(60000);assert.equal(f.sent.length,sends);
    assert.equal(other.getItem('other-trip'),'preserved');f.panel.dispose();
});

test('Restored Driver page resumes terminal reads without replaying commands',async()=>{
    const f=await executionFixture({complete:false});
    f.events.pagehide();
    f.a.status='Failed';f.a.canWrite=false;
    f.events.pageshow();await f.tick(5000);
    assert.match(f.ids.executionDetail.querySelectorAll('p').map(e=>e.textContent).join(' '),/Admin đã kết thúc chuyến do sự cố/);
    assert.equal(f.posts(),0);assert.equal(f.next.status,'Assigned');f.events.pagehide();
});

test('Failed trip with no cargo exposes explicit real depot arrival without finishing work or auto-confirming',async()=>{
    const f=await executionFixture({complete:false});
    f.a.status='Failed';f.a.canWrite=false;f.a.canHandover=false;
    f.a.depotReturn={address:'Verified depot',canStart:false,canConfirm:true,unavailableReason:'Chỉ xác nhận khi thực tế đã tới Kho'};
    await f.tick(5000);
    const buttons=f.ids.executionDetail.querySelectorAll('button').map(b=>b.textContent);
    assert.ok(buttons.includes('Đã về Kho'));assert.ok(!buttons.includes('Bắt đầu về Kho'));
    assert.ok(!buttons.some(b=>/Kết thúc công việc|Xác nhận bàn giao/.test(b)));
    assert.match(f.ids.executionDetail.querySelectorAll('p').map(p=>p.textContent).join(' '),/thực tế đã tới Kho/);
    assert.equal(f.posts(),0);assert.equal(f.a.workCompletedAt,null);f.events.pagehide();
});

test('Admin cargo receipt is read-only on Driver and never claims arrival or resumes GPS',async()=>{
    const f=await executionFixture({complete:false});f.a.status='Failed';f.a.canWrite=false;f.a.canHandover=false;
    f.a.handover={status:'HandedOver',recordedSource:'ADMIN',recordedByName:'Receipt Admin',recordedReason:'Real receipt',recordedAt:'2026-12-13T01:00:00Z',items:[{cargoLotId:1,quantity:3}],evidence:[]};
    f.a.depotReturn={canStart:false,canConfirm:false,returnedAt:null,unavailableReason:'Chưa có vị trí tài xế'};
    await f.tick(5000);
    const text=f.ids.executionDetail.querySelectorAll('p').map(p=>p.textContent).join(' ');
    assert.match(text,/Admin Receipt Admin ghi nhận thay tài xế/);assert.match(text,/không xác nhận tài xế đã về Kho/);
    assert.ok(!f.ids.executionDetail.querySelectorAll('button').some(b=>/Xác nhận bàn giao|Đã về Kho/.test(b.textContent)));
    assert.equal(f.posts(),0);assert.equal(f.a.depotReturn.returnedAt,null);assert.equal(f.a.workCompletedAt,null);f.events.pagehide();
});

test('Admin Pending requires an explicit Driver arrival before showing self-handover fields',async()=>{
    const f=await executionFixture({complete:false});f.a.status='Failed';f.a.canWrite=false;f.a.canHandover=true;
    f.a.stops=[{id:1,kind:'Pickup',status:'Completed',address:'Pickup',cargo:[{id:1,code:'LOT',name:'Goods',unit:'unit',expectedQuantity:10,expectedWeightKg:10,collectedQuantity:10,collectedWeightKg:10,deliveredQuantity:7,deliveredWeightKg:7}],evidence:[]}];
    f.a.handover={id:9,status:'Pending',recordedSource:'ADMIN',recordedByName:'Receipt Admin',latitude:10.9,longitude:106.7,items:[],evidence:[]};
    await f.tick(5000);const buttons=f.ids.executionDetail.querySelectorAll('button').map(b=>b.textContent);
    assert.ok(buttons.includes('Tôi đã thực tế đến Kho để tự bàn giao'));assert.ok(!buttons.includes('Xác nhận bàn giao hàng còn giữ'));
    assert.equal(f.posts(),0);assert.equal(f.a.workCompletedAt,null);f.events.pagehide();
});

test('Shared newRequestId falls back to getRandomValues and Math.random when crypto.randomUUID is undefined', () => {
    const uuidV4 = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;
    const b1 = base();
    b1.context.crypto = {
        getRandomValues(arr) {
            for (let i = 0; i < arr.length; i++) arr[i] = (i * 17 + 5) & 255;
            return arr;
        }
    };
    vm.runInContext(scripts('driver-ui-shared.js'), b1.context);
    const id1 = b1.context.LogisticsDriverUi.newRequestId();
    assert.match(id1, uuidV4);

    const b2 = base();
    b2.context.crypto = undefined;
    vm.runInContext(scripts('driver-ui-shared.js'), b2.context);
    const id2 = b2.context.LogisticsDriverUi.newRequestId();
    assert.match(id2, uuidV4);
});
