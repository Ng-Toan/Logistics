const test=require('node:test'),assert=require('node:assert/strict'),fs=require('node:fs'),vm=require('node:vm'),path=require('node:path');
class Element {
    constructor(tag){this.tag=tag;this.children=[];this.textContent='';this._value='';this.disabled=false;this.dataset={};}
    get value(){return this._value;}set value(v){this._value=String(v);}
    append(...n){this.children.push(...n);}replaceChildren(...n){this.children=[...n];}
    querySelectorAll(selector){const types=selector.split(',');return this.children.flatMap(n=>[...(types.includes(n.tag)?[n]:[]),...n.querySelectorAll(selector)]);}
}
async function setup() {
    const ids=Object.fromEntries(['executionTrip','executionDetail','executionMessage','executionGps','executionRefresh'].map(id=>[id,new Element('div')]));
    const cargo={id:1,name:'Rice',code:'C1',unit:'bag',expectedQuantity:100,expectedWeightKg:100,collectedQuantity:100,collectedWeightKg:100,deliveredQuantity:50,deliveredWeightKg:50,actualQuantity:50,actualWeightKg:50};
    const p={tripId:31,tripCode:'TRIP-000031',customer:'Fixture',status:'InProgress',rowVersion:1,canStart:false,canWrite:true,
        stops:[{id:1,kind:'Pickup',status:'Completed',address:'Source',cargo:[cargo],evidence:[]},{id:2,kind:'Delivery',status:'Partial',address:'Recipient',cargo:[cargo],evidence:[]}],
        handover:{id:1,status:'Pending',arrivedAt:'2026-11-25T00:00:00Z',items:[],evidence:[]},companyAddress:'Company'};
    const all=[p,structuredClone({...p,tripId:32,tripCode:'TRIP-000032'})]; let writes=0, loseResponse=false;
    const context={document:{hidden:false,getElementById:id=>ids[id],querySelector:s=>s==='[data-execution]'?{}:{value:'synthetic-csrf'},createElement:tag=>new Element(tag),addEventListener(){}},navigator:{},window:{addEventListener(){}},
        crypto:{randomUUID:()=> '00000000-0000-4000-8000-000000000001'},AbortController,AbortSignal,setTimeout,clearTimeout,setInterval:(fn,ms)=>{const timer=setInterval(fn,ms);timer.unref();return timer;},clearInterval,
        fetch:async(url,options={})=>{
            if(options.method==='POST'){writes++;if(loseResponse){loseResponse=false;throw new TypeError('network timeout');}return {status:503,ok:false,json:async()=>({message:'uncertain save'})};}
            return {status:200,ok:true,json:async()=>url.endsWith('/limits')?{maxFiles:10,maxFileBytes:5000000,maxTotalBytes:10000000}:url.endsWith('/execution')?all:all.find(p=>url.endsWith('/'+p.tripId))};
        }};
    vm.runInNewContext(fs.readFileSync(path.resolve(__dirname,'../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-ui-shared.js'),'utf8'),context);
    vm.runInNewContext(fs.readFileSync(path.resolve(__dirname,'../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-execution.js'),'utf8'),context);
    await new Promise(setImmediate); ids.executionTrip.value='31'; await ids.executionTrip.onchange();
    const fields=()=>ids.executionDetail.querySelectorAll('input,textarea,select');
    const quantity=()=>fields().find(x=>x.tag==='input'&&x.type==='number');
    const reason=()=>fields().find(x=>x.tag==='textarea'),condition=()=>fields().find(x=>x.tag==='select');
    const fill=()=>{quantity().value='50';quantity().oninput();reason().value='Counted at company';reason().oninput();};
    const submit=()=>ids.executionDetail.querySelectorAll('button').find(x=>x.textContent==='Xác nhận bàn giao và kết thúc công việc')?.onclick();
    return {ids,p,all,cargo,fill,submit,quantity,reason,condition,refresh:()=>ids.executionRefresh.onclick(),writes:()=>writes,timeout:()=>{loseResponse=true;}};
}
test('historical one-sided remainder shows reconciliation instead of finish or handover',async()=>{
    const s=await setup();
    s.cargo.deliveredQuantity=s.cargo.collectedQuantity;
    await s.refresh();
    const detail=s.ids.executionDetail;
    assert.match(detail.querySelectorAll('p').map(p=>p.textContent).join(' '),/Lô C1: số lượng và kg còn giữ không nhất quán/);
    assert.equal(detail.querySelectorAll('button').some(b=>/không còn hàng|Xác nhận bàn giao/.test(b.textContent)),false);
});
for(const timeout of [false,true])test(`Pending draft survives ${timeout?'timeout':'503'} and backend reload`,async()=>{
    const s=await setup();s.fill();if(timeout)s.timeout();await s.submit();await s.submit();assert.equal(s.writes(),1);
    await s.refresh();assert.equal(s.quantity().value,'50');assert.equal(s.reason().value,'Counted at company');assert.equal(s.condition(),undefined);assert.equal(s.writes(),1);
});
test('Lost response after backend commit displays saved values without editable replay',async()=>{
    const s=await setup();s.fill();await s.submit();s.p.handover.status='HandedOver';s.p.handover.items=[{cargoLotId:1,quantity:50,condition:'Intact',reason:'backend saved'}];s.p.status='AwaitingReconciliation';s.p.canWrite=false;s.p.workCompletedAt='2026-11-25T01:00:00Z';
    await s.refresh();assert.equal(s.quantity(),undefined);assert.match(s.ids.executionDetail.querySelectorAll('p').map(x=>x.textContent).join(' '),/backend saved/);assert.equal(s.writes(),1);
});
test('Trip drafts stay separate and remain in page when switching back',async()=>{
    const s=await setup();s.fill();s.ids.executionTrip.value='32';await s.ids.executionTrip.onchange();assert.equal(s.quantity().value,'');s.ids.executionTrip.value='31';await s.ids.executionTrip.onchange();assert.equal(s.quantity().value,'50');
});
test('Changed remaining quantity requires a new count, and lost rights remove the form',async()=>{
    const s=await setup();s.fill();await s.submit();s.cargo.deliveredQuantity=60;await s.refresh();assert.equal(s.quantity().value,'');await s.submit();assert.equal(s.writes(),1);
    assert.match(s.ids.executionDetail.querySelectorAll('p').map(x=>x.textContent).join(' '),/đã thay đổi/);s.p.canWrite=false;await s.refresh();assert.equal(s.quantity(),undefined);
});
test('Stop result draft is preserved independently of handover draft',async()=>{
    const s=await setup();s.p.handover=null;s.p.stops[1].status='InService';s.p.stops[1].arrivedAt='2026-11-25T00:00:00Z';s.p.stops[1].serviceStartedAt='2026-11-25T00:00:00Z';await s.refresh();
    s.quantity().value='40';s.quantity().oninput();s.reason().value='partial';s.reason().oninput();await s.refresh();assert.equal(s.quantity().value,'40');assert.equal(s.reason().value,'partial');
});
test('Changed handover location evidence does not silently restore the old draft',async()=>{
    const s=await setup();s.fill();s.p.handover.address='Changed backend evidence';await s.refresh();
    assert.equal(s.quantity().value,'');assert.equal(s.condition(),undefined);
    assert.match(s.ids.executionDetail.querySelectorAll('p').map(x=>x.textContent).join(' '),/đã thay đổi/);
    await s.submit();assert.equal(s.writes(),0);
});
test('Return buttons use backend flags after ended assignment and lock after uncertain response',async()=>{
    const s=await setup();s.p.canWrite=false;s.p.status='AwaitingReconciliation';s.p.workCompletedAt='2026-11-27T01:00:00Z';
    s.p.handover=null;s.p.depotReturn={address:'Synthetic depot',canStart:true,canConfirm:false};await s.refresh();
    const buttons=()=>s.ids.executionDetail.querySelectorAll('button');
    assert.equal(s.quantity(),undefined);assert.equal(buttons().filter(b=>b.textContent==='Bắt đầu về Kho').length,1);
    await buttons().find(b=>b.textContent==='Bắt đầu về Kho').onclick();
    await buttons().find(b=>b.textContent==='Bắt đầu về Kho').onclick();assert.equal(s.writes(),1);
    s.p.depotReturn={address:'Synthetic depot',startedAt:'2026-11-27T01:00:00Z',estimatedAt:'2026-11-27T01:40:00Z',returnedAt:null,canStart:false,canConfirm:true};
    await s.refresh();assert.equal(buttons().find(b=>b.textContent==='Bắt đầu về Kho'),undefined);
    assert.equal(buttons().filter(b=>b.textContent==='Đã về Kho').length,1);
    assert.match(s.ids.executionDetail.querySelectorAll('p').map(p=>p.textContent).join(' '),/vẫn là dự kiến/);
    s.p.depotReturn.returnedAt='2026-11-27T01:45:00Z';s.p.depotReturn.canConfirm=false;await s.refresh();
    assert.equal(buttons().find(b=>b.textContent==='Đã về Kho'),undefined);assert.equal(s.writes(),1);
});

test('Historical return source shows backend refusal and exposes no return action',async()=>{
    const s=await setup();s.p.canWrite=false;s.p.status='AwaitingReconciliation';s.p.workCompletedAt='2026-11-27T01:00:00Z';s.p.handover=null;
    const reason='Chuyến cũ này không còn là nguồn bắt đầu về Kho. Hãy tải lại công việc hiện hành.';
    s.p.depotReturn={address:'Synthetic depot',canStart:false,canConfirm:false,unavailableReason:reason};await s.refresh();
    const buttons=s.ids.executionDetail.querySelectorAll('button');
    assert.equal(buttons.find(b=>b.textContent==='Bắt đầu về Kho'),undefined);
    assert.equal(buttons.find(b=>b.textContent==='Đã về Kho'),undefined);
    assert.ok(s.ids.executionDetail.querySelectorAll('p').some(p=>p.textContent===reason));assert.equal(s.writes(),0);
});

test('Handover command submits valid RFC-4122 UUID via shared helper when randomUUID is missing', async () => {
    const ids=Object.fromEntries(['executionTrip','executionDetail','executionMessage','executionGps','executionRefresh'].map(id=>[id,new Element('div')]));
    const p={tripId:31,tripCode:'TRIP-000031',customer:'Fixture',status:'InProgress',rowVersion:1,canStart:false,canWrite:true,stops:[],companyAddress:'Company'};
    let submittedCommandId='';
    const context={document:{hidden:false,getElementById:id=>ids[id],querySelector:s=>s==='[data-execution]'?{}:{value:'synthetic-csrf'},createElement:tag=>new Element(tag),addEventListener(){}},navigator:{},window:{addEventListener(){}},
        crypto:{getRandomValues(arr){for(let i=0;i<arr.length;i++)arr[i]=(i*31+9)&255;return arr;}},AbortController,AbortSignal,setTimeout,clearTimeout,setInterval:(fn,ms)=>{const timer=setInterval(fn,ms);timer.unref();return timer;},clearInterval,
        fetch:async(url,options={})=>{
            if(options.method==='POST'){submittedCommandId=JSON.parse(options.body).commandId;return {status:200,ok:true,json:async()=>({...p,workCompletedAt:'2026-11-25T01:00:00Z',canWrite:false,status:'AwaitingReconciliation'})};}
            return {status:200,ok:true,json:async()=>url.endsWith('/limits')?{maxFiles:10,maxFileBytes:5000000,maxTotalBytes:10000000}:url.endsWith('/execution')?[p]:p};
        }};
    vm.runInNewContext(fs.readFileSync(path.resolve(__dirname,'../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-ui-shared.js'),'utf8'),context);
    vm.runInNewContext(fs.readFileSync(path.resolve(__dirname,'../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-execution.js'),'utf8'),context);
    await new Promise(setImmediate); ids.executionTrip.value='31'; await ids.executionTrip.onchange();
    await ids.executionDetail.querySelectorAll('button').find(b=>b.textContent==='Kết thúc công việc — không còn hàng').onclick();
    assert.match(submittedCommandId,/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
});
