const {test}=require('node:test');
const assert=require('node:assert/strict');
const gps=require('../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-execution-gps.js');
test('configured GPS interval accepts new samples only after the configured period',async()=>{
    let now=100000,count=0;const sender=new gps.LatestSender(async()=>++count,()=>now,10000);
    const sample=()=>({timestamp:now,coords:{latitude:10,longitude:106,accuracy:5}});
    sender.offer(sample());assert.equal(await sender.tick(),1);
    now+=9999;sender.offer(sample());assert.equal(await sender.tick(),null);
    now+=1;sender.offer(sample());assert.equal(await sender.tick(),2);
    sender.intervalMs=60000;now+=30000;sender.offer(sample());assert.equal(await sender.tick(),null);
    now+=30000;sender.offer(sample());assert.equal(await sender.tick(),3);
});
test('configured proximity radius changes hints without acknowledging arrival',()=>{
    const sample={timestamp:1000,coords:{latitude:10,longitude:106,accuracy:5}};
    const target={latitude:10.002,longitude:106};
    assert.equal(gps.near(sample,target,1000,100),false);
    assert.equal(gps.near(sample,target,1000,500),true);
    sample.coords.accuracy=100;assert.equal(gps.near(sample,target,1000,500),false);
});
