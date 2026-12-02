const test=require('node:test'),assert=require('node:assert/strict');
const {Motion}=require('../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-gps-simulation.js');
const {LatestSender,near}=require('../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-execution-gps.js');
const segment={durationSeconds:1800,distanceMeters:2000,geometry:[{latitude:10,longitude:106},{latitude:10,longitude:106.01},{latitude:10.01,longitude:106.01}]};
for(const speed of [1,5,10])test(`30 minute leg at x${speed} uses travel duration and current timestamps`,()=>{
    let now=0;const m=new Motion(segment,{now:()=>now,speed});m.start();now=1800*1000/speed/2;let p=m.sample();assert.equal(m.fraction,.5);assert.equal(p.timestamp,now);
    now*=2;p=m.sample();assert.equal(m.fraction,1);assert.deepEqual(p.coords,{...segment.geometry.at(-1),accuracy:10});
    now+=30000;const stationary=m.sample();assert.equal(m.fraction,1);assert.equal(stationary.timestamp,now);assert.notEqual(stationary.timestamp,p.timestamp);
});
test('Pause holds movement but emits fresh samples, resume and speed change do not jump',()=>{
    let now=0;const m=new Motion(segment,{now:()=>now});m.start();now=10000;m.pause();const f=m.fraction;now+=30000;assert.ok(m.sample());assert.equal(m.fraction,f);
    m.setSpeed(10);assert.equal(m.fraction,f);m.pause();now+=10000;m.sample();assert.ok(m.fraction>f);m.stop();now+=10000;assert.equal(m.sample(),null);
});
test('Lost GPS never renews old sample; poor accuracy suppresses near hint',()=>{
    let now=1000;const m=new Motion({...segment,atDestination:true},{now:()=>now});m.start();assert.ok(near(m.sample(),segment.geometry.at(-1),now));
    m.scenario='PoorAccuracy';now+=1000;assert.equal(near(m.sample(),segment.geometry.at(-1),now),false);
    m.scenario='LostGps';now+=30000;assert.equal(m.sample(),null);m.scenario='Normal';now+=1;assert.equal(m.sample().timestamp,now);
});
test('Route vertices are followed by distance, not a straight line between endpoints',()=>{
    let now=0;const m=new Motion(segment,{now:()=>now,speed:1});m.start();now=450000;const p=m.sample();assert.equal(p.coords.latitude,10);assert.ok(p.coords.longitude>106);
});
test('Missing geometry/duration is rejected; saved position belongs to a validated segment',()=>{
    for(const invalid of [{...segment,durationSeconds:0},{...segment,durationSeconds:NaN},{...segment,geometry:[]},{...segment,geometry:[{latitude:91,longitude:0},{latitude:1,longitude:1}]}])assert.throws(()=>new Motion(invalid));
    const m=new Motion(segment,{fraction:.4});assert.equal(m.fraction,.4);assert.throws(()=>m.setSpeed(100));
});
test('Latest sender retains only newest position after a network error and throttles retry',async()=>{
    let now=0,count=0,seen=[];const sender=new LatestSender(async p=>{seen.push(p.timestamp);if(++count===1)throw new Error('network');return {recordedAt:p.timestamp};},()=>now);
    const sample=()=>({timestamp:now,coords:{latitude:10,longitude:106,accuracy:10}});
    sender.offer(sample());await assert.rejects(sender.tick());now=1000;sender.offer(sample());now=2000;sender.offer(sample());assert.equal(await sender.tick(),null);
    now=30000;sender.offer(sample());await sender.tick();assert.deepEqual(seen,[0,30000]);
});
test('Old response after source teardown cannot update a new session',async()=>{
    let complete;const sender=new LatestSender(()=>new Promise(resolve=>complete=resolve),()=>1000);
    sender.offer({timestamp:1000,coords:{latitude:10,longitude:106,accuracy:10}});const pending=sender.tick();sender.clear();complete({recordedAt:1000});assert.equal(await pending,null);
});
