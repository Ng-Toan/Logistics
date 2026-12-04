/* LOG-31: the browser sends milestones to Driver Web; backend tokens stay on the server. */
(() => {
    'use strict';
    if (!document.querySelector('[data-execution]')) return;
    const select = document.getElementById('executionTrip'), detail = document.getElementById('executionDetail');
    const message = document.getElementById('executionMessage'), gpsLabel = document.getElementById('executionGps');
    const csrf = document.querySelector('input[name="__RequestVerificationToken"]').value;
    let progress = null, activeProgress = null, busy = false, uncertain = false, revision = 0, limits = null;
    const drafts = new Map(), handoverDrafts = new Map();
    const terminal = s => ['Completed','Partial','Failed'].includes(s.status);
    const time = v => v ? new Date(v).toLocaleString('vi-VN',{timeZone:'Asia/Ho_Chi_Minh'}) : '—';
    const statuses = {Assigned:'Chờ khởi hành',InProgress:'Đang thực hiện',AwaitingReconciliation:'Chờ đối soát',Completed:'Đã hoàn thành',Paused:'Tạm dừng'};
    const stopStatuses={Completed:'Đã xử lý đủ',Partial:'Xử lý một phần',Failed:'Không lấy/giao được'};
    const handoverStatuses={Pending:'Đã đến nơi bàn giao',HandedOver:'Tài xế đã bàn giao',Confirmed:'Kho đã xác nhận'};
    const node = (tag, text, cls) => { const n=document.createElement(tag); if(text!==undefined)n.textContent=text; if(cls)n.className=cls; return n; };
    async function request(path, options={}) {
        const controller = new AbortController(), timeout = setTimeout(()=>controller.abort(),30000);
        try {
            const signal=options.signal?AbortSignal.any([controller.signal,options.signal]):controller.signal;
            const response = await fetch('/driver-data/'+path,{cache:'no-store',...options,signal});
            if(options.signal?.aborted)throw new DOMException('Phiên nguồn đã dừng.','AbortError');
            if (response.redirected || response.status===401) { throw Object.assign(new Error('Phiên đã thay đổi. Đăng nhập hoặc tải lại để kiểm tra.'),{status:response.status}); }
            const body = await response.json();
            if (!response.ok) throw Object.assign(new Error(body.message || 'Thao tác chưa được xác nhận.'),{status:response.status});
            return body;
        } finally { clearTimeout(timeout); }
    }
    function actionsDisabled(value) { detail.querySelectorAll('button,input,textarea,select').forEach(n=>n.disabled=value);select.disabled=value||busy;document.getElementById('executionRefresh').disabled=busy; }
    async function mutate(path, data={}) {
        if(busy || uncertain)return;
        const alreadyCompleted=!!progress.workCompletedAt;
        stopGps();busy=true;actionsDisabled(true);
        if(path==='handover'||path==='finish'||path.endsWith('/result'))try{sessionStorage.setItem('log32-pending-completion',String(progress.tripId));}catch{}
        try {
            progress=await request(`execution/${progress.tripId}/${path}`,{method:'POST',headers:{'Content-Type':'application/json','RequestVerificationToken':csrf},
                body:JSON.stringify({rowVersion:progress.rowVersion,commandId:crypto.randomUUID(),...data})});
            if(progress.status==='InProgress'&&progress.canWrite)activeProgress=progress;
            else if(activeProgress?.tripId===progress.tripId)activeProgress=null;
            if(!progress.workCompletedAt)try{sessionStorage.removeItem('log32-pending-completion');}catch{}
            message.textContent='Đã lưu trên backend.';render();syncGps();announceNext();
        } catch(e) {
            uncertain=!e.status || e.status===409 || e.status>=500;
            message.textContent=e.message+(uncertain?' Tải lại tiến trình để đối chiếu trước khi gửi tiếp.':'');
            if(uncertain&&!alreadyCompleted)try{
                const read=await request(`execution/${progress.tripId}`);
                if(read.workCompletedAt){progress=read;uncertain=false;render();syncGps();announceNext();}
            }catch{ /* Do not replay an uncertain command or infer a completion. */ }
        } finally {busy=false;actionsDisabled(uncertain);}
    }
    const nextDialog=document.getElementById('nextWorkDialog');
    let nextPrompt=null;
    function transitionKey(p){return `log32-next:${p.tripId}:${p.workCompletedAt}:${p.nextConnection?.assignmentId}`;}
    function announceNext(){
        if(!nextDialog||!progress?.workCompletedAt||!progress.nextConnection)return;
        const key=transitionKey(progress);try{if(localStorage.getItem(key)==='acknowledged')return;}catch{}
        nextPrompt={tripId:progress.tripId,next:progress.nextConnection,key};
        document.getElementById('nextWorkTitle').textContent=`Đã hoàn tất nhiệm vụ chuyến ${progress.tripCode}.`;
        const n=progress.nextConnection;document.getElementById('nextWorkDescription').textContent=`Bạn có chuyến tiếp theo ${n.tripCode}${n.startAt?' — '+time(n.startAt):''}${n.pickupAddress?' · '+n.pickupAddress:''}.`;
        document.getElementById('nextWorkError').textContent='';
        if(!nextDialog.open)nextDialog.showModal();
    }
    if(nextDialog){
        nextDialog.addEventListener('cancel',e=>e.preventDefault());
        nextDialog.addEventListener('keydown',e=>{if(e.key==='Escape'){e.preventDefault();e.stopPropagation();}});
        document.getElementById('nextWorkContinue').onclick=async()=>{
            const prompt=nextPrompt,b=document.getElementById('nextWorkContinue');if(!prompt)return;b.disabled=true;
            try{
                const current=await request(`execution/${prompt.tripId}`),n=current.nextConnection;
                if(!current.workCompletedAt||!n||n.tripId!==prompt.next.tripId||n.assignmentId!==prompt.next.assignmentId){
                    nextDialog.close();nextPrompt=null;await reload();message.textContent='Phân công chuyến tiếp theo đã thay đổi. Đã tải lại công việc hiện hành.';return;
                }
                const target=await request(`execution/${n.tripId}`);
                if(target.workCompletedAt||(!target.canStart&&!target.canWrite)){
                    nextDialog.close();nextPrompt=null;await reload();message.textContent='Chuyến tiếp theo không còn thuộc công việc được phép. Đã tải lại phân công.';return;
                }
                stopGps();try{localStorage.setItem(prompt.key,'acknowledged');sessionStorage.removeItem('log32-pending-completion');}catch{}
                nextDialog.close();nextPrompt=null;
                if(![...select.options].some(o=>o.value===String(target.tripId))){const o=node('option',target.tripCode);o.value=target.tripId;select.append(o);}
                select.value=String(target.tripId);progress=target;uncertain=false;render();syncGps();
                message.textContent='Đã chuyển chuyến. Hãy kiểm tra phương án nối chuyến và tự xác nhận Khởi hành khi đủ điều kiện.';
            }catch(e){
                if([401,403,404].includes(e.status)){nextDialog.close();nextPrompt=null;stopGps();message.textContent=e.message+' Quyền/phân công đã thay đổi; hãy tải lại công việc hoặc đăng nhập lại.';}
                else document.getElementById('nextWorkError').textContent=e.message+' Bấm chuyển lại để kiểm tra phân công.';
            }
            finally{b.disabled=false;}
        };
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
            const empty=s.kind==='Delivery' && s.cargo.every(c=>c.collectedQuantity===0 && c.collectedWeightKg===0);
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
        detail.append(node('p','Kết quả giao hàng: '+({Full:'Giao đủ',Partial:'Giao một phần',None:'Không giao được',Unknown:'Chưa xác định'}[p.deliveryOutcome]||'Chưa xác định')));
        const lots=new Map();for(const s of p.stops)for(const c of s.cargo)lots.set(c.id,c);
        const inconsistent=[...lots.values()].filter(c=>c.deliveredQuantity>c.collectedQuantity || c.deliveredWeightKg>c.collectedWeightKg
            || (c.collectedQuantity===c.deliveredQuantity)!==(c.collectedWeightKg===c.deliveredWeightKg));
        for(const c of inconsistent)detail.append(node('p',`Lô ${c.code}: số lượng và kg còn giữ không nhất quán. Cần đối chiếu với Admin.`));
        const remaining=[...lots.values()].filter(c=>c.collectedQuantity>c.deliveredQuantity && c.collectedWeightKg>c.deliveredWeightKg);
        if(!next && p.canWrite && p.status==='InProgress'){
            const company=node('section',undefined,'execution-card');company.append(node('h3','Kết thúc công việc'),node('p',p.companyAddress));
            if(remaining.length && ((p.handover?p.handover.latitude:p.companyLatitude)==null || (p.handover?p.handover.longitude:p.companyLongitude)==null))
                company.append(node('p','Chưa có tọa độ công ty đã xác minh. Có thể ghi nhận bàn giao, nhưng chưa đủ căn cứ kiểm di chuyển nối tiếp; liên hệ Admin để kiểm tra cấu hình địa điểm.'));
            if(inconsistent.length)company.append(node('p','Chưa thể kết thúc hoặc bàn giao cho đến khi đối chiếu số liệu.'));
            else if(!remaining.length)button(company,'Kết thúc công việc — không còn hàng',()=>mutate('finish'));
            else if(!p.handover)button(company,'Đã đến nơi bàn giao công ty',()=>mutate('company-arrive'));
            else if(p.handover.isLegacy)company.append(node('p','Bàn giao lịch sử thiếu căn cứ địa điểm. Cần đối soát với Admin trước khi tiếp tục.'));
            else if(p.handover.status==='Pending'){
                const rows=[];for(const c of remaining){
                    const key=`${p.tripId}:${p.handover.id}:${c.id}`;
                    const basis=JSON.stringify([c.expectedQuantity,c.collectedQuantity,c.deliveredQuantity,
                        c.expectedWeightKg,c.collectedWeightKg,c.deliveredWeightKg,
                        p.handover.arrivedAt,p.handover.address,p.handover.latitude,p.handover.longitude]);
                    const saved=handoverDrafts.get(key), matches=!saved || saved.basis===basis;
                    if(!matches)company.append(node('p',`Căn cứ ${c.name} đã thay đổi. Kiểm đếm lại trước khi nhập mới. Nháp trước: ${saved.quantity}, ${saved.reason}.`));
                    company.append(node('p',`${c.name}: còn giữ ${c.collectedQuantity-c.deliveredQuantity} ${c.unit}`));
                    const q=field(company,'Lượng bàn giao',key,matches?saved?.quantity:'','number'),r=field(company,'Lý do/ghi chú bàn giao',key,matches?saved?.reason:'','textarea');
                    q.min='0';q.step='0.001';
                    const save=()=>handoverDrafts.set(key,{basis,quantity:q.value,reason:r.value});
                    q.oninput=r.oninput=save;rows.push({c,q,r,save});
                }
                files(company,p.handover.evidence);upload(company,null,p.handover.evidence);
                button(company,'Xác nhận bàn giao và kết thúc công việc',()=>{
                    rows.forEach(r=>r.save());
                    if(rows.some(r=>r.q.value==='')){message.textContent='Cần kiểm đếm và nhập lượng bàn giao.';return;}
                    return mutate('handover',{items:rows.map(r=>({cargoLotId:r.c.id,quantity:Number(r.q.value),weightKg:0,reason:r.r.value}))});
                });
            }detail.append(company);
        }
        if(p.handover){
            detail.append(node('p',`Bàn giao: ${handoverStatuses[p.handover.status]||p.handover.status} · ${time(p.handover.handedOverAt)} · Kho xác nhận: ${time(p.handover.confirmedAt)}`));
            if(p.handover.status!=='Pending'||!p.canWrite||p.workCompletedAt){
                for(const item of p.handover.items||[])detail.append(node('p',`Lô ${item.cargoLotId}: đã bàn giao ${item.quantity} · ${item.reason||''}`));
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
        try{limits=await request('execution/limits');const all=await request('execution');if(gen!==revision)return;let id=select.value;try{id=sessionStorage.getItem('log32-pending-completion')||id;}catch{}select.replaceChildren();for(const p of all){const o=node('option',`${p.tripCode} · ${statuses[p.status]||p.status}`);o.value=p.tripId;select.append(o);}const active=all.filter(p=>p.canWrite&&p.status==='InProgress');activeProgress=active.length===1?active[0]:null;if(all.some(p=>String(p.tripId)===id))select.value=id;else if(activeProgress)select.value=String(activeProgress.tripId);progress=all.find(p=>String(p.tripId)===select.value)||null;uncertain=false;message.textContent=active.length>1?'Có nhiều công việc đang thực hiện; cần đối chiếu phân công trước khi gửi GPS.':all.length?'Tiến trình đã đồng bộ.':'Chưa có công việc được giao.';render();syncGps();announceNext();}
        catch(e){message.textContent=e.message;}
    }
    const gpsRoot=document.getElementById('executionGpsPanel');
    const gpsPanel=gpsRoot&&typeof window.LogisticsGpsPanel==='function'?new window.LogisticsGpsPanel(gpsRoot,{request,csrf,notice:text=>{message.textContent=text;}}):null;
    function stopGps(){gpsPanel?.dispose();}
    function syncGps(){void gpsPanel?.setProgress(progress);gpsLabel.textContent=progress?.workCompletedAt?'Công việc đã kết thúc; chỉ nguồn về Kho hợp lệ mới được tiếp tục.':'Chọn nguồn vị trí và bấm Chạy/Bật GPS. Mỗi lần tải lại cần chủ động chạy lại.';}
    select.onchange=async()=>{if(busy)return;stopGps();const gen=++revision;try{const p=await request(`execution/${select.value}`);if(gen!==revision)return;progress=p;if(activeProgress?.tripId===p.tripId)activeProgress=p;uncertain=false;render();syncGps();announceNext();}catch(e){message.textContent=e.message;}};
    document.getElementById('executionRefresh').onclick=reload;
    document.addEventListener('visibilitychange',()=>{if(document.hidden){stopGps();gpsLabel.textContent='Trang đang ẩn; GPS có thể dừng.';}else reload();});
    window.addEventListener('pagehide',stopGps);
    reload();
})();
