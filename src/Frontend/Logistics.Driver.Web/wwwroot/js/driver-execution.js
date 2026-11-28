/* LOG-31: the browser sends milestones to Driver Web; backend tokens stay on the server. */
(() => {
    'use strict';
    if (!document.querySelector('[data-execution]')) return;
    const select = document.getElementById('executionTrip'), detail = document.getElementById('executionDetail');
    const message = document.getElementById('executionMessage'), gpsLabel = document.getElementById('executionGps');
    const csrf = document.querySelector('input[name="__RequestVerificationToken"]').value;
    let progress = null, activeProgress = null, busy = false, uncertain = false, revision = 0, limits = null;
    let watch = null, gpsTimer = null, latest = null, lastSent = null, sender = null, gpsGeneration = 0;
    const near = new Set(), drafts = new Map(), handoverDrafts = new Map();
    const terminal = s => ['Completed','Partial','Failed'].includes(s.status);
    const time = v => v ? new Date(v).toLocaleString('vi-VN',{timeZone:'Asia/Ho_Chi_Minh'}) : '—';
    const statuses = {Assigned:'Chờ khởi hành',InProgress:'Đang thực hiện',AwaitingReconciliation:'Chờ đối soát',Completed:'Đã đối soát',Paused:'Tạm dừng'};
    const stopStatuses={Completed:'Đã xử lý đủ',Partial:'Xử lý một phần',Failed:'Không lấy/giao được'};
    const handoverStatuses={Pending:'Đã đến nơi bàn giao',HandedOver:'Tài xế đã bàn giao',Confirmed:'Kho đã xác nhận'};
    const node = (tag, text, cls) => { const n=document.createElement(tag); if(text!==undefined)n.textContent=text; if(cls)n.className=cls; return n; };
    async function request(path, options={}) {
        const controller = new AbortController(), timeout = setTimeout(()=>controller.abort(),30000);
        try {
            const signal=options.signal?AbortSignal.any([controller.signal,options.signal]):controller.signal;
            const response = await fetch('/driver-data/'+path,{cache:'no-store',...options,signal});
            if (response.redirected || [401,403].includes(response.status)) { stopGps(); throw Object.assign(new Error('Phiên/quyền đã thay đổi. Đăng nhập hoặc tải lại để kiểm tra.'),{status:response.status}); }
            const body = await response.json();
            if (!response.ok) throw Object.assign(new Error(body.message || 'Thao tác chưa được xác nhận.'),{status:response.status});
            return body;
        } finally { clearTimeout(timeout); }
    }
    function actionsDisabled(value) { detail.querySelectorAll('button,input,textarea,select').forEach(n=>n.disabled=value);select.disabled=value||busy;document.getElementById('executionRefresh').disabled=busy; }
    async function mutate(path, data={}) {
        if(busy || uncertain)return;
        busy=true;actionsDisabled(true);
        try {
            progress=await request(`execution/${progress.tripId}/${path}`,{method:'POST',headers:{'Content-Type':'application/json','RequestVerificationToken':csrf},
                body:JSON.stringify({rowVersion:progress.rowVersion,commandId:crypto.randomUUID(),...data})});
            if(progress.status==='InProgress'&&progress.canWrite)activeProgress=progress;
            else if(activeProgress?.tripId===progress.tripId)activeProgress=null;
            message.textContent='Đã lưu trên backend.';render();syncGps();
        } catch(e) {
            uncertain=!e.status || e.status===409 || e.status>=500;
            message.textContent=e.message+(uncertain?' Tải lại tiến trình để đối chiếu trước khi gửi tiếp.':'');
        } finally {busy=false;actionsDisabled(uncertain);}
    }
    function button(parent,label,fn) {const b=node('button',label,'btn btn-driver-primary');b.type='button';b.onclick=fn;parent.append(b);return b;}
    function field(parent,label,key,value,type='text') {
        const l=node('label',label), input=node(type==='textarea'?'textarea':'input'); if(type!=='textarea')input.type=type;
        input.value=value??'';input.dataset.key=key;l.append(input);parent.append(l);return input;
    }
    function files(parent,items) {for(const f of items){const a=node('a',f.name,'execution-file');a.href=`/driver-data/execution/${progress.tripId}/evidence/${f.id}`;a.target='_blank';a.rel='noopener';parent.append(a);}}
    function upload(parent, stop, evidence) {
        const input=field(parent,'Ảnh bằng chứng (JPG/PNG)', '', '', 'file'); input.accept='image/jpeg,image/png';input.multiple=true;
        const feedback=node('p');parent.append(feedback);
        button(parent,'Tải ảnh lên',async()=>{
            if(busy || uncertain)return;
            const selected=[...input.files];
            if(!selected.length)return;
            if(evidence.length+selected.length>limits.maxFiles || selected.some(f=>f.size<=0 || f.size>limits.maxFileBytes)
                || evidence.reduce((n,f)=>n+f.size,0)+selected.reduce((n,f)=>n+f.size,0)>limits.maxTotalBytes){feedback.textContent='Vượt giới hạn ảnh của bộ kết quả.';return;}
            busy=true;actionsDisabled(true);
            try {for(const f of selected){const form=new FormData();form.append('file',f);const data=await request(`execution/${progress.tripId}/evidence${stop?`?stopId=${stop}`:''}`,{method:'POST',headers:{RequestVerificationToken:csrf},body:form});if(!evidence.some(x=>x.id===data.id)){evidence.push(data);files(parent,[data]);}}feedback.textContent='Đã tải ảnh, chưa hoàn tất kết quả.';input.value='';}
            catch(e){uncertain=!e.status || e.status>=500;message.textContent=e.message+' Tải lại để kiểm tra ảnh đã lưu.';}
            finally{busy=false;actionsDisabled(uncertain);}
        });
    }
    function render() {
        const p=progress; detail.replaceChildren();if(!p)return;
        detail.append(node('h2',`${p.tripCode} · ${statuses[p.status]||p.status}`),node('p',`Khách thuê: ${p.customer}`),
            node('p',`Kế hoạch bốc: ${time(p.plannedStartAt)} · Hoàn tất giao: ${time(p.plannedCompletionAt)}`),
            node('p',`Khởi hành: ${time(p.departedAt)} · Xong điểm khách: ${time(p.customerCompletedAt)} · Kết thúc công việc: ${time(p.workCompletedAt)}`));
        const next=p.stops.find(s=>!terminal(s));
        const timeline=node('ol',undefined,'execution-timeline');
        for(const s of p.stops)timeline.append(node('li',`${s.kind==='Pickup'?'Lấy':'Giao'}: ${s.address} · ${terminal(s)?(s.skippedNoCargo?'Không có hàng để giao':stopStatuses[s.status]):s.serviceStartedAt?'Đang bốc/dỡ':s.arrivedAt?'Đã đến':s.id===next?.id&&p.status==='InProgress'?'Đang tới điểm':'Chưa tới lượt'} · ${time(s.completedAt||s.serviceStartedAt||s.arrivedAt)}`,terminal(s)?'done':''));
        detail.append(timeline);
        if(p.canStart)button(detail,'Khởi hành',()=>mutate('start'));
        for(const s of p.stops){
            const card=node('section',undefined,'execution-card');card.append(node('h3',`${s.kind==='Pickup'?'Điểm lấy':'Điểm giao'} · ${s.address}`),node('p',`${s.contactName} · ${s.contactPhone}`));
            const can=p.canWrite && p.status==='InProgress' && next?.id===s.id;
            const empty=s.kind==='Delivery' && s.cargo.every(c=>c.collectedQuantity===0);
            const rows=[];
            for(const c of s.cargo){
                card.append(node('p',`${c.name} (${c.code}) · Kế hoạch ${c.expectedQuantity} ${c.unit} / ${c.expectedWeightKg} kg · Đã lấy ${c.collectedQuantity}, đã giao ${c.deliveredQuantity}, chưa lấy ${c.expectedQuantity-c.collectedQuantity}, còn giữ ${c.collectedQuantity-c.deliveredQuantity}`));
                if(can){const key=`${p.tripId}:${s.id}:${c.id}`, saved=drafts.get(key)||{};
                    const q=field(card,'Số lượng thực tế',key,saved.quantity??'', 'number'),w=field(card,'Khối lượng thực tế (kg)',key,saved.weightKg??'','number'),r=field(card,'Lý do thiếu/thất bại / ghi chú',key,saved.reason??'','textarea');
                    q.min=w.min='0';q.step=w.step='0.001';
                    const save=()=>drafts.set(key,{quantity:q.value,weightKg:w.value,reason:r.value});q.oninput=w.oninput=r.oninput=save;rows.push({c,q,w,r});
                }else card.append(node('p',`Thực tế: ${c.actualQuantity??'—'} ${c.unit} / ${c.actualWeightKg??'—'} kg · ${c.reason||''}`));
            }
            files(card,s.evidence);
            if(can){
                if(!s.arrivedAt && !empty)button(card,'Đã đến',()=>mutate(`stops/${s.id}/arrive`));
                if(s.arrivedAt && !s.serviceStartedAt)button(card,'Bắt đầu bốc/dỡ',()=>mutate(`stops/${s.id}/service`));
                if(s.serviceStartedAt || empty){
                    if(empty)card.append(node('p','Không có hàng để giao do không lấy được hàng. Ghi 0, không cần đến điểm hoặc ảnh mới.'));
                    if(empty)for(const row of rows){row.q.value='0';row.w.value='0';}
                    if(!empty)button(card,'Điền số lượng theo kế hoạch',()=>{for(const row of rows){row.q.value=String(row.c.expectedQuantity);row.q.oninput();}message.textContent='Chỉ điền ô nhập; hãy kiểm đếm và sửa đúng thực tế. Khối lượng phải nhập riêng.';});
                    if(!empty)upload(card,s.id,s.evidence);
                    button(card,s.kind==='Pickup'?'Hoàn tất lấy hàng':'Hoàn tất giao hàng',()=>{
                        if(rows.some(r=>r.q.value===''||r.w.value==='')){message.textContent='Cần nhập số lượng và kg, kể cả 0.';return;}
                        mutate(`stops/${s.id}/result`,{noCargo:empty,items:rows.map(r=>({cargoLotId:r.c.id,quantity:Number(r.q.value),weightKg:Number(r.w.value),reason:r.r.value}))});
                    });
                }
            }detail.append(card);
        }
        const lots=new Map();for(const s of p.stops)for(const c of s.cargo)lots.set(c.id,c);
        const remaining=[...lots.values()].filter(c=>c.collectedQuantity>c.deliveredQuantity);
        if(!next && p.canWrite && p.status==='InProgress'){
            const company=node('section',undefined,'execution-card');company.append(node('h3','Kết thúc công việc'),node('p',p.companyAddress));
            if(remaining.length && ((p.handover?p.handover.latitude:p.companyLatitude)==null || (p.handover?p.handover.longitude:p.companyLongitude)==null))
                company.append(node('p','Chưa có tọa độ công ty đã xác minh. Có thể ghi nhận bàn giao, nhưng chưa đủ căn cứ kiểm di chuyển nối tiếp; liên hệ Admin để kiểm tra cấu hình địa điểm.'));
            if(!remaining.length)button(company,'Kết thúc công việc — không còn hàng',()=>mutate('finish'));
            else if(!p.handover)button(company,'Đã đến nơi bàn giao công ty',()=>mutate('company-arrive'));
            else if(p.handover.isLegacy)company.append(node('p','Bàn giao lịch sử thiếu căn cứ địa điểm. Cần đối soát với Admin trước khi tiếp tục.'));
            else if(p.handover.status==='Pending'){
                const rows=[];for(const c of remaining){
                    const key=`${p.tripId}:${p.handover.id}:${c.id}`;
                    const basis=JSON.stringify([c.expectedQuantity,c.collectedQuantity,c.deliveredQuantity,
                        c.expectedWeightKg,c.collectedWeightKg,c.deliveredWeightKg,
                        p.handover.arrivedAt,p.handover.address,p.handover.latitude,p.handover.longitude]);
                    const saved=handoverDrafts.get(key), matches=!saved || saved.basis===basis;
                    if(!matches)company.append(node('p',`Căn cứ ${c.name} đã thay đổi. Kiểm đếm lại trước khi nhập mới. Nháp trước: ${saved.quantity}, ${saved.reason}, ${saved.condition}.`));
                    company.append(node('p',`${c.name}: còn giữ ${c.collectedQuantity-c.deliveredQuantity} ${c.unit}`));
                    const q=field(company,'Lượng bàn giao',key,matches?saved?.quantity:'','number'),r=field(company,'Lý do/ghi chú bàn giao',key,matches?saved?.reason:'','textarea');
                    q.min='0';q.step='0.001';
                    const label=node('label','Tình trạng hàng'),condition=node('select');
                    for(const [value,text]of[['','Chọn tình trạng'],['Intact','Nguyên vẹn'],['Damaged','Hư hỏng'],['MissingParts','Thiếu bộ phận']]){const o=node('option',text);o.value=value;condition.append(o);}
                    condition.value=matches?saved?.condition??'':'';
                    const save=()=>handoverDrafts.set(key,{basis,quantity:q.value,reason:r.value,condition:condition.value});
                    q.oninput=r.oninput=condition.onchange=save;
                    label.append(condition);company.append(label);rows.push({c,q,r,condition,save});
                }
                files(company,p.handover.evidence);upload(company,null,p.handover.evidence);
                button(company,'Xác nhận bàn giao và kết thúc công việc',()=>{
                    rows.forEach(r=>r.save());
                    if(rows.some(r=>r.q.value===''||!r.condition.value)){message.textContent='Cần kiểm đếm, nhập lượng bàn giao và chọn tình trạng hàng.';return;}
                    return mutate('handover',{items:rows.map(r=>({cargoLotId:r.c.id,quantity:Number(r.q.value),weightKg:0,reason:r.r.value,condition:r.condition.value}))});
                });
            }detail.append(company);
        }
        if(p.handover){
            detail.append(node('p',`Bàn giao: ${handoverStatuses[p.handover.status]||p.handover.status} · ${time(p.handover.handedOverAt)} · Kho xác nhận: ${time(p.handover.confirmedAt)}`));
            if(p.handover.status!=='Pending'||!p.canWrite||p.workCompletedAt){
                for(const item of p.handover.items||[])detail.append(node('p',`Lô ${item.cargoLotId}: đã bàn giao ${item.quantity} · ${item.condition||''} · ${item.reason||''}`));
                for(const key of handoverDrafts.keys())if(key.startsWith(`${p.tripId}:`))handoverDrafts.delete(key);
            }
        }
        if(p.depotReturn && p.workCompletedAt){
            const r=p.depotReturn, card=node('section',undefined,'execution-card');
            card.append(node('h3','Về Kho'),node('p',r.address),
                node('p',`Bắt đầu về: ${time(r.startedAt)} · Dự kiến tới: ${time(r.estimatedAt)} · Xác nhận đã về: ${time(r.returnedAt)}`));
            if(r.startedAt && !r.returnedAt)card.append(node('p','Giờ tới Kho vẫn là dự kiến. Chỉ xác nhận Đã về Kho khi thực tế đã tới.'));
            if(r.canStart)button(card,'Bắt đầu về Kho',()=>mutate('depot-return-start'));
            if(r.canConfirm)button(card,'Đã về Kho',()=>mutate('depot-return-confirm'));
            if(r.unavailableReason)card.append(node('p',r.unavailableReason));
            detail.append(card);
        }
        if(p.nextConnection){
            const n=p.nextConnection, card=node('section',undefined,'execution-card');
            card.append(node('h3',`Chuyến tiếp theo · ${n.tripCode}`),
                node('p',`${n.mode==='Direct'?'Nối thẳng tới điểm lấy tiếp theo':n.mode==='ViaDepot'?'Qua Kho rồi tới điểm lấy tiếp theo':'Xuất phát từ Kho'} · Bắt đầu bốc: ${time(n.startAt)}`));
            if(n.issue)card.append(node('p',n.issue));detail.append(card);
        }
        actionsDisabled(uncertain);
    }
    async function reload() {
        if(busy)return; const gen=++revision;stopGps();
        try{limits=await request('execution/limits');const all=await request('execution');if(gen!==revision)return;const id=select.value;select.replaceChildren();for(const p of all){const o=node('option',`${p.tripCode} · ${statuses[p.status]||p.status}`);o.value=p.tripId;select.append(o);}const active=all.filter(p=>p.canWrite&&p.status==='InProgress');activeProgress=active.length===1?active[0]:null;if(all.some(p=>String(p.tripId)===id))select.value=id;else if(activeProgress)select.value=String(activeProgress.tripId);progress=all.find(p=>String(p.tripId)===select.value)||null;uncertain=false;message.textContent=active.length>1?'Có nhiều công việc đang thực hiện; cần đối chiếu phân công trước khi gửi GPS.':all.length?'Tiến trình đã đồng bộ.':'Chưa có công việc được giao.';render();syncGps();}
        catch(e){message.textContent=e.message;}
    }
    function stopGps(){gpsGeneration++;sender?.clear();sender=null;if(watch!==null)navigator.geolocation.clearWatch(watch);watch=null;clearInterval(gpsTimer);gpsTimer=null;latest=null;}
    function syncGps(){
        if(!activeProgress?.canWrite || activeProgress.status!=='InProgress' || activeProgress.workCompletedAt){stopGps();gpsLabel.textContent='Đã dừng GPS / chưa khởi hành.';return;}
        if(document.hidden || watch!==null)return;
        if(!navigator.geolocation){gpsLabel.textContent='Thiết bị không hỗ trợ GPS.';return;}
        const generation=gpsGeneration,trip=activeProgress.tripId;
        sender=new LogisticsExecutionGps.LatestSender((sample,signal)=>request('gps/location',{method:'POST',signal,headers:{'Content-Type':'application/json',RequestVerificationToken:csrf},body:JSON.stringify({tripId:trip,latitude:sample.coords.latitude,longitude:sample.coords.longitude,accuracyMeters:sample.coords.accuracy,capturedAt:new Date(sample.timestamp).toISOString(),sampleId:crypto.randomUUID()})}));
        watch=navigator.geolocation.watchPosition(p=>{
            if(!activeProgress?.canWrite || document.hidden)return;
            latest=p;sender?.offer(p);const s=activeProgress.stops.find(s=>!terminal(s));
            const noCargo=s?.kind==='Delivery'&&s.cargo.every(c=>c.collectedQuantity===0);
            const target=s&&!noCargo?s:!s&&activeProgress.handover?.arrivedAt==null&&activeProgress.companyLatitude!=null?{id:'company',latitude:activeProgress.companyLatitude,longitude:activeProgress.companyLongitude}:null;
            const nearKey=target?`log31-near:${trip}:${target.id}`:'';
            let reminded=near.has(nearKey);try{reminded ||= sessionStorage.getItem(nearKey)==='1';}catch{}
            if(target && LogisticsExecutionGps.near(p,target,Date.now()) && !reminded){
                near.add(nearKey);try{sessionStorage.setItem(nearKey,'1');}catch{}message.textContent='Bạn đang gần đến điểm tiếp theo. Hãy tự xác nhận Đã đến khi tới nơi.';
            }
        },()=>{latest=null;gpsLabel.textContent='Chưa có GPS mới hoặc quyền vị trí bị từ chối. Bạn vẫn có thể ghi mốc nghiệp vụ.';},{enableHighAccuracy:true,maximumAge:0,timeout:15000});
        gpsTimer=setInterval(async()=>{
            if(generation!==gpsGeneration||!sender)return;
            if(!LogisticsExecutionGps.fresh(latest,Date.now())){gpsLabel.textContent=`Chưa có vị trí mới. Lần gửi thành công cuối: ${time(lastSent)}`;return;}
            try {const result=await sender.tick();if(result&&generation===gpsGeneration){lastSent=result.recordedAt;gpsLabel.textContent=`GPS ${activeProgress?.tripCode||''} gửi thành công: ${time(lastSent)}`;}}
            catch(e){if(generation!==gpsGeneration)return;gpsLabel.textContent=e.message;if([401,403].includes(e.status))stopGps();}
        },1000);
        gpsLabel.textContent='Đang chờ vị trí và xác nhận gửi GPS đầu tiên…';
    }
    select.onchange=async()=>{if(busy)return;const gen=++revision;try{const p=await request(`execution/${select.value}`);if(gen!==revision)return;progress=p;if(activeProgress?.tripId===p.tripId)activeProgress=p;uncertain=false;render();syncGps();}catch(e){message.textContent=e.message;}};
    document.getElementById('executionRefresh').onclick=reload;
    document.addEventListener('visibilitychange',()=>{if(document.hidden){stopGps();gpsLabel.textContent='Trang đang ẩn; GPS có thể dừng.';}else reload();});
    window.addEventListener('pagehide',stopGps);
    reload();
})();
