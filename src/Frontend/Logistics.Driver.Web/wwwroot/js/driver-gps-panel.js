/* LOG-32: one source and one latest-sample sender; business commands stay in execution.js. */
(() => {
    'use strict';
    class DriverGpsPanel {
        constructor(root,{request,csrf,notice}) {
            this.root=root;this.request=request;this.csrf=csrf;this.notice=notice;this.generation=0;this.binding=0;
            this.source='Real';this.speed=5;this.scenario='Normal';this.lastAttempt=-Infinity;this.inFlight=false;
            this.node=(tag,text)=>{const n=document.createElement(tag);if(text!==undefined)n.textContent=text;return n;};
            const n=this.node;
            this.heading=n('h2','Mô phỏng GPS');this.badge=n('span','Dữ liệu mô phỏng');this.badge.className='simulation-badge';
            this.tools=n('div');this.tools.hidden=true;this.reason=n('p');this.state=n('p','Chưa chạy');this.segmentText=n('p');this.metrics=n('p');this.stamp=n('p');
            this.sourceSelect=this.select('Nguồn vị trí',[['Real','GPS thiết bị'],['Simulated','Mô phỏng']],v=>{this.stop();this.source=v;this.render();});
            this.speedSelect=this.select('Tốc độ',[['1','×1'],['5','×5'],['10','×10']],v=>{this.speed=Number(v);this.motion?.setSpeed(this.speed);});this.speedSelect.value='5';
            this.scenarioSelect=this.select('Kịch bản',[['Normal','Bình thường'],['PoorAccuracy','Độ chính xác kém'],['LostGps','Mất GPS'],['NetworkError','Lỗi mạng']],v=>{this.scenario=v;if(this.motion)this.motion.scenario=v;this.sender?.clear();this.latest=null;this.render();});
            this.confirm=n('input');this.confirm.type='checkbox';const confirmation=n('label','Tôi xác nhận điểm xuất phát dự kiến của đoạn này.');confirmation.prepend(this.confirm);
            this.play=this.button('Chạy đoạn hiện tại',()=>void this.start());
            this.pause=this.button('Tạm dừng',()=>{this.motion?.pause();this.pause.textContent=this.motion?.paused?'Tiếp tục':'Tạm dừng';this.render();});
            this.stopButton=this.button('Dừng',()=>this.stop());
            this.tools.append(this.heading,this.badge,this.sourceSelect.parentElement,this.speedSelect.parentElement,this.scenarioSelect.parentElement,
                this.segmentText,confirmation,this.play,this.pause,this.stopButton,n('p','Mô phỏng không tự xác nhận đã đến hoặc hoàn tất.'));
            this.device=n('div');this.device.append(n('h2','Vị trí GPS'),this.button('Bật GPS thiết bị',()=>{this.source='Real';this.sourceSelect.value='Real';void this.start();}),this.button('Dừng GPS',()=>this.stop()));
            root.append(this.tools,this.device,this.reason,this.state,this.metrics,this.stamp);
            this.visibility=()=>{if(document.hidden)this.dispose();};document.addEventListener('visibilitychange',this.visibility);
            window.addEventListener('pagehide',()=>this.dispose());
            document.addEventListener('submit',e=>{if(e.target?.action&&new URL(e.target.action,location.href).pathname.toLowerCase().includes('/account/logout')){
                this.dispose();try{for(let i=sessionStorage.length-1;i>=0;i--){const key=sessionStorage.key(i);if(key?.startsWith('log32-position:'))sessionStorage.removeItem(key);}}catch{}
            }},true);
        }
        select(label,options,change){const l=this.node('label',label),s=this.node('select');for(const [v,t]of options){const o=this.node('option',t);o.value=v;s.append(o);}s.onchange=()=>change(s.value);l.append(s);return s;}
        button(text,click){const b=this.node('button',text);b.type='button';b.className='btn btn-outline-secondary';b.onclick=click;return b;}
        routeFingerprint(j){return j?.segment?(j.segment.routeFingerprint??JSON.stringify([j.segment.geometry,j.segment.durationSeconds])):null;}
        key(){return `log32-position:${this.progress?.tripId}:${this.journey?.basis}:${this.journey?.segment?.key}:${this.routeFingerprint(this.journey)}`;}
        saved(){try{const v=JSON.parse(sessionStorage.getItem(this.key()));return v&&Number.isFinite(v.fraction)&&v.fraction>=0&&v.fraction<=1?v:null;}catch{return null;}}
        save(){if(!this.motion||!this.journey?.basis)return;try{sessionStorage.setItem(this.key(),JSON.stringify({fraction:this.motion.fraction}));}catch{}}
        stop(){
            this.save();++this.generation;this.motion?.stop();this.motion=null;this.sender?.clear();this.sender=null;this.latest=null;
            if(this.watch!=null)navigator.geolocation?.clearWatch(this.watch);this.watch=null;
            clearInterval(this.timer);clearInterval(this.fixTimer);this.timer=null;this.fixTimer=null;this.requestFix=null;
            this.releaseLock?.();this.releaseLock=null;this.pause.textContent='Tạm dừng';this.state.textContent='Chưa chạy / đã dừng';this.render();
        }
        dispose(){this.stop();clearInterval(this.pollTimer);this.pollTimer=null;++this.binding;}
        async setProgress(p){
            this.dispose();this.progress=p;this.journey=null;this.needsReload=false;this.confirm.checked=false;this.lastSample=null;this.lastAcknowledged=null;
            const binding=this.binding;
            if(!p){this.render();return;}
            await this.refresh(binding);
            if(binding===this.binding&&!document.hidden)this.pollTimer=setInterval(()=>void this.refresh(binding),30000);
        }
        async refresh(binding){
            try{
                const j=await this.request(`execution/${this.progress.tripId}/gps-journey`);
                if(binding!==this.binding||document.hidden)return false;
                if(this.journey&&j.basis!==this.journey.basis){this.confirm.checked=false;this.stop();this.needsReload=true;this.reason.textContent='Căn cứ đoạn đã thay đổi. Bấm Tải lại tiến trình trước khi chạy tiếp.';}
                if(this.journey?.segment&&j.segment&&this.routeFingerprint(j)!==this.routeFingerprint(this.journey)){
                    this.stop();this.confirm.checked=false;this.needsReload=true;this.reason.textContent='Tuyến di chuyển đã thay đổi. Bấm Tải lại tiến trình để kiểm tra lại điểm xuất phát.';
                }
                if(!j.canSend||(this.source==='Simulated'&&(!j.enabled||!j.segment)))this.stop();
                this.journey=j;
                const oldInterval=this.intervalMs;
                this.intervalMs=Number.isInteger(j.updateIntervalSeconds)&&j.updateIntervalSeconds>=10&&j.updateIntervalSeconds<=60?j.updateIntervalSeconds*1000:30000;
                this.proximityMeters=Number.isInteger(j.proximityMeters)&&j.proximityMeters>=50&&j.proximityMeters<=500?j.proximityMeters:100;
                if(this.sender)this.sender.intervalMs=this.intervalMs;
                if(this.requestFix&&oldInterval!==this.intervalMs){clearInterval(this.fixTimer);this.fixTimer=setInterval(this.requestFix,this.intervalMs);}
                if(!j.enabled&&this.source==='Simulated'){this.source='Real';this.sourceSelect.value='Real';}
                this.render();return true;
            }catch(e){if(binding===this.binding){const key=this.key();this.stop();if([401,403].includes(e.status))try{sessionStorage.removeItem(key);}catch{}this.reason.textContent=e.message;}return false;}
        }
        async acquire(gen){
            if(!navigator.locks){this.reason.textContent='Trình duyệt chưa hỗ trợ khóa nguồn GPS giữa các tab. Hãy dùng trình duyệt hiện đại trên localhost/HTTPS.';return false;}
            return await new Promise(resolve=>{
                navigator.locks.request('logistics-driver-gps-source',{mode:'exclusive',ifAvailable:true},lock=>{
                    if(!lock||gen!==this.generation){resolve(false);return;}
                    const held=new Promise(release=>{this.releaseLock=release;});resolve(true);return held;
                }).catch(()=>resolve(false));
            });
        }
        async start(){
            this.stop();const gen=this.generation,binding=this.binding;
            this.sendError=null;
            if(this.needsReload){this.reason.textContent='Bấm Tải lại tiến trình để đối chiếu căn cứ đã thay đổi.';return;}
            if(!this.progress||document.hidden||!await this.refresh(binding)||gen!==this.generation)return;
            // refresh can stop the old generation when permissions disappear.
            const j=this.journey;if(!j?.canSend)return;
            if(this.source==='Simulated'&&(!j.enabled||!j.segment)){this.reason.textContent=j.blockedReason||'Chưa có đoạn được phép chạy.';return;}
            const saved=this.saved();
            if(this.source==='Simulated'&&!saved&&!this.confirm.checked){this.reason.textContent='Xác nhận điểm xuất phát dự kiến trước khi chạy.';return;}
            if(!await this.acquire(gen)){if(gen===this.generation)this.reason.textContent='GPS đang hoạt động ở tab khác hoặc phiên đã thay đổi. Dừng tab đó rồi bấm Chạy lại.';return;}
            if(gen!==this.generation||document.hidden){this.releaseLock?.();this.releaseLock=null;return;}
            const trip=this.progress.tripId,isSimulated=this.source==='Simulated',basis=j.basis;
            this.sender=new LogisticsExecutionGps.LatestSender(async(sample,signal)=>{
                if(this.scenario==='NetworkError'&&isSimulated)throw new Error('Kịch bản lỗi mạng: mẫu chưa được gửi hoặc xác nhận.');
                return await this.request('gps/location',{method:'POST',signal,headers:{'Content-Type':'application/json',RequestVerificationToken:this.csrf},
                    body:JSON.stringify({tripId:trip,latitude:sample.coords.latitude,longitude:sample.coords.longitude,accuracyMeters:sample.coords.accuracy,
                        capturedAt:new Date(sample.timestamp).toISOString(),sampleId:crypto.randomUUID(),isSimulated,journeyBasis:isSimulated?basis:null})});
            },()=>Date.now(),this.intervalMs??30000);
            const accept=sample=>{
                if(gen!==this.generation||document.hidden||!LogisticsExecutionGps.fresh(sample,Date.now()))return;
                this.latest=sample;this.lastSample=sample;this.sender?.offer(sample);this.near(sample);this.render();
            };
            if(isSimulated){
                try{this.motion=new LogisticsGpsSimulation.Motion(j.segment,{speed:this.speed,fraction:saved?.fraction??0});this.motion.scenario=this.scenario;this.motion.start();}
                catch(e){this.stop();this.reason.textContent=e.message;return;}
            }else{
                if(!navigator.geolocation){this.stop();this.reason.textContent='Thiết bị không hỗ trợ GPS.';return;}
                const fail=()=>{if(gen!==this.generation)return;this.latest=null;this.sender?.clear();this.state.textContent='Mất GPS hoặc quyền vị trí bị từ chối.';};
                const options={enableHighAccuracy:true,maximumAge:0,timeout:15000};
                try{this.watch=navigator.geolocation.watchPosition(accept,fail,options);
                    this.requestFix=()=>{if(gen===this.generation)navigator.geolocation.getCurrentPosition(accept,fail,options);};
                    this.fixTimer=setInterval(this.requestFix,this.intervalMs??30000);
                }catch(e){this.stop();this.reason.textContent=e.message;return;}
            }
            this.timer=setInterval(async()=>{
                if(gen!==this.generation||document.hidden)return;
                if(this.motion){const sample=this.motion.sample();if(sample)accept(sample);else{this.latest=null;this.sender?.clear();}this.save();this.render();}
                if(this.inFlight||Date.now()-this.lastAttempt<(this.intervalMs??30000)||!LogisticsExecutionGps.fresh(this.latest,Date.now()))return;
                this.inFlight=true;this.lastAttempt=Date.now();
                try{const result=await this.sender?.tick();if(result&&gen===this.generation){this.lastAcknowledged=Date.now();this.sendError=null;this.render();}}
                catch(e){if(gen===this.generation){this.sendError=e.message;if([401,403,409].includes(e.status)){this.stop();void this.refresh(binding);}this.state.textContent='Lỗi gửi: '+e.message;}}
                finally{this.inFlight=false;}
            },1000);
            this.reason.textContent='';this.render();
        }
        near(sample){
            const p=this.progress,s=p?.stops.find(s=>!['Completed','Partial','Failed'].includes(s.status));
            const held=p?.stops.some(stop=>stop.cargo.some(c=>c.collectedQuantity>c.deliveredQuantity));
            const noCargo=s?.kind==='Delivery'&&s.cargo.every(c=>c.collectedQuantity===0);
            if(s?.arrivedAt||noCargo||(!s&&p?.handover?.arrivedAt))return;
            const target=this.journey?.segment?.geometry.at(-1)??(s?s:
                p?.depotReturn?.canConfirm&&p.depotReturn.latitude!=null&&p.depotReturn.longitude!=null
                    ?{id:'depot',latitude:p.depotReturn.latitude,longitude:p.depotReturn.longitude}:
                held&&!p?.workCompletedAt&&p?.companyLatitude!=null&&p?.companyLongitude!=null
                    ?{id:'company',latitude:p.companyLatitude,longitude:p.companyLongitude}:null);
            if(!target||!LogisticsExecutionGps.near(sample,target,Date.now(),this.proximityMeters??100))return;
            const key=`log32-near:${p.tripId}:${this.journey?.segment?.key??target.id}`;
            try{if(sessionStorage.getItem(key))return;sessionStorage.setItem(key,'1');}catch{if(this.nearKey===key)return;}
            this.nearKey=key;this.notice('Bạn đang gần đến điểm tiếp theo. Hãy tự xác nhận Đã đến khi tới nơi.');
        }
        render(){
            const j=this.journey,s=j?.segment,m=this.motion;this.tools.hidden=!j?.enabled;this.device.hidden=!!j?.enabled;
            this.segmentText.textContent=s?`${s.from} → ${s.to} · ${(s.durationSeconds/60).toFixed(1)} phút di chuyển (${s.routeBasis.startsWith('SavedPlanning')?'theo chặng kế hoạch':'tuyến bổ sung đã xác nhận'})`:'Chưa có tuyến/vị trí được backend xác nhận.';
            this.reason.textContent=j?.blockedReason??this.reason.textContent;
            if(this.timer&&!m)this.state.textContent='Đang chia sẻ GPS thiết bị';
            this.play.disabled=this.needsReload||!j?.canSend||(this.source==='Simulated'&&!s)||!!this.timer;
            this.pause.disabled=!m;this.stopButton.disabled=!this.timer;
            this.speedSelect.disabled=this.scenarioSelect.disabled=this.source!=='Simulated';
            if(m)this.state.textContent=this.scenario==='LostGps'?'Mất GPS — không phát mẫu mới':m.paused?'Đang đứng yên / tạm dừng':m.fraction>=1?'Đã tới đích — đứng yên, chờ thao tác nghiệp vụ':'Đang chạy';
            if(this.sendError)this.state.textContent='Lỗi gửi: '+this.sendError;
            this.metrics.textContent=m?`Tiến độ ${(m.fraction*100).toFixed(1)}% · Còn ${Math.round(m.remainingMetres)} m · Độ chính xác ${this.lastSample?.coords.accuracy??'—'} m`:'';
            this.stamp.textContent=`Mẫu mới nhất: ${this.lastSample?new Date(this.lastSample.timestamp).toLocaleTimeString('vi-VN'):'—'} · Backend xác nhận gần nhất: ${this.lastAcknowledged?new Date(this.lastAcknowledged).toLocaleTimeString('vi-VN'):'—'}`;
        }
    }
    window.LogisticsGpsPanel=DriverGpsPanel;
})();
