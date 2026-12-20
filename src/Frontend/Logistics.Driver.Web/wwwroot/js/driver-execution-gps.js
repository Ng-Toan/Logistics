(function(root,factory){const api=factory();if(typeof module==='object'&&module.exports)module.exports=api;else root.LogisticsExecutionGps=api;})(typeof globalThis!=='undefined'?globalThis:this,function(){
    'use strict';
    function distance(a,b){const rad=Math.PI/180,dlat=(b.latitude-a.latitude)*rad,dlon=(b.longitude-a.longitude)*rad;const x=Math.sin(dlat/2)**2+Math.cos(a.latitude*rad)*Math.cos(b.latitude*rad)*Math.sin(dlon/2)**2;return 6371000*2*Math.atan2(Math.sqrt(x),Math.sqrt(1-x));}
    function fresh(sample,now){return sample&&Number.isFinite(sample.timestamp)&&now-sample.timestamp<=30000&&sample.timestamp<=now+10000
        &&Number.isFinite(sample.coords.latitude)&&Math.abs(sample.coords.latitude)<=90&&Number.isFinite(sample.coords.longitude)&&Math.abs(sample.coords.longitude)<=180
        &&Number.isFinite(sample.coords.accuracy)&&sample.coords.accuracy>=0;}
    function near(sample,target,now,radius=100){return fresh(sample,now)&&sample.coords.accuracy<=50&&distance(sample.coords,target)<=radius;}
    class LatestSender{
        constructor(send,now=()=>Date.now(),intervalMs=30000){this.send=send;this.now=now;this.intervalMs=intervalMs;this.latest=null;this.sending=false;this.lastAttempt=-Infinity;this.lastFix=-Infinity;this.generation=0;}
        offer(sample){if(fresh(sample,this.now())&&sample.timestamp>this.lastFix){this.latest=sample;this.lastFix=sample.timestamp;}}
        clear(){this.generation++;this.latest=null;this.controller?.abort();}
        async tick(){
            if(this.sending||!fresh(this.latest,this.now())||this.now()-this.lastAttempt<this.intervalMs)return null;
            this.sending=true;this.lastAttempt=this.now();const sample=this.latest,gen=this.generation;this.latest=null;this.controller=new AbortController();
            try{const result=await this.send(sample,this.controller.signal);return gen===this.generation?result:null;}
            finally{this.sending=false;}
        }
    }
    return {distance,fresh,near,LatestSender};
});
