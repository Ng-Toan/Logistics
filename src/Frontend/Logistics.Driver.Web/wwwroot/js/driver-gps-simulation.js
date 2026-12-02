(function(root,factory){const api=factory();if(typeof module==='object'&&module.exports)module.exports=api;else root.LogisticsGpsSimulation=api;})(typeof globalThis!=='undefined'?globalThis:this,function(){
    'use strict';
    function metres(a,b){const r=Math.PI/180,x=Math.sin((b.latitude-a.latitude)*r/2)**2+Math.cos(a.latitude*r)*Math.cos(b.latitude*r)*Math.sin((b.longitude-a.longitude)*r/2)**2;return 12742000*Math.atan2(Math.sqrt(x),Math.sqrt(1-x));}
    class Motion {
        constructor(segment,{now=()=>Date.now(),speed=5,fraction=0}={}){
            if(![1,5,10].includes(speed)||!segment||!Number.isFinite(segment.durationSeconds)||segment.durationSeconds<=0||!Array.isArray(segment.geometry)||segment.geometry.length<2
                ||segment.geometry.some(p=>!Number.isFinite(p.latitude)||Math.abs(p.latitude)>90||!Number.isFinite(p.longitude)||Math.abs(p.longitude)>180))throw new Error('Thiếu tuyến đường hoặc thời lượng hợp lệ.');
            this.segment=segment;this.now=now;this.speed=speed;this.scenario='Normal';this.paused=false;this.running=false;
            this.fraction=segment.atDestination?1:Math.max(0,Math.min(1,fraction));this.lengths=[0];
            for(let i=1;i<segment.geometry.length;i++)this.lengths.push(this.lengths[i-1]+metres(segment.geometry[i-1],segment.geometry[i]));
            this.length=this.lengths.at(-1);this.last=now();
        }
        start(){this.running=true;this.last=this.now();}
        advance(){const n=this.now(),elapsed=Math.max(0,n-this.last);this.last=n;if(this.running&&!this.paused)this.fraction=Math.min(1,this.fraction+elapsed*this.speed/(this.segment.durationSeconds*1000));}
        pause(){this.advance();this.paused=!this.paused;}
        setSpeed(speed){if(![1,5,10].includes(speed))throw new Error('Tốc độ không hợp lệ.');this.advance();this.speed=speed;}
        stop(){this.advance();this.running=false;}
        sample(){
            this.advance();if(!this.running||this.scenario==='LostGps')return null;
            const points=this.segment.geometry,d=this.fraction*this.length;let i=1;while(i<this.lengths.length-1&&this.lengths[i]<d)i++;
            const span=this.lengths[i]-this.lengths[i-1],k=span>0?(d-this.lengths[i-1])/span:this.fraction;
            const a=points[i-1],b=points[i];
            return {timestamp:this.now(),coords:{latitude:a.latitude+(b.latitude-a.latitude)*k,longitude:a.longitude+(b.longitude-a.longitude)*k,accuracy:this.scenario==='PoorAccuracy'?150:10}};
        }
        get remainingMetres(){return Math.max(0,this.segment.distanceMeters*(1-this.fraction));}
    }
    return {Motion};
});
