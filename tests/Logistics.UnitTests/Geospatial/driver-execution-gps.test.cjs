const test=require('node:test'),assert=require('node:assert/strict');
const {near,LatestSender}=require('../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-execution-gps.js');
const fix=(time,lat=10,accuracy=10)=>({timestamp:time,coords:{latitude:lat,longitude:106,accuracy}});
test('near arrival is advisory and rejects old or inaccurate fixes',()=>{
    const target={latitude:10,longitude:106},now=100000;
    assert.equal(near(fix(now,10,50),target,now),true);
    assert.equal(near(fix(now,10,50.1),target,now),false);
    assert.equal(near(fix(now-30001),target,now),false);
    assert.equal(near(fix(now,10.002),target,now),false);
    const latitudeOffset=meters=>meters/6371000*180/Math.PI;
    assert.equal(near(fix(now,10+latitudeOffset(99.99),50),target,now),true);
    assert.equal(near(fix(now,10+latitudeOffset(100.01),50),target,now),false);
});
test('single in-flight send retains latest only and limits attempts to 30 seconds',async()=>{
    let now=100000,release,calls=[];
    const sender=new LatestSender(sample=>{calls.push(sample);return new Promise(r=>release=r)},()=>now);
    sender.offer(fix(now));const pending=sender.tick();sender.offer(fix(++now,10.001));sender.offer(fix(++now,10.002));
    await sender.tick();assert.equal(calls.length,1);release('first');await pending;
    await sender.tick();assert.equal(calls.length,1);now+=30000;sender.offer(fix(now,10.003));const second=sender.tick();
    assert.equal(calls.length,2);assert.equal(calls[1].coords.latitude,10.003);release('second');await second;
});
test('stop aborts work and discards a late response, never replays a queue',async()=>{
    let resolve;const sender=new LatestSender(()=>new Promise(r=>resolve=r),()=>100000);sender.offer(fix(100000));
    const pending=sender.tick();sender.clear();resolve('stale');assert.equal(await pending,null);assert.equal(sender.latest,null);
});
test('older fixes cannot replace a newer fix',()=>{
    const sender=new LatestSender(()=>{},()=>100000);sender.offer(fix(99999,10.001));sender.offer(fix(99998,10.002));assert.equal(sender.latest.coords.latitude,10.001);
});
