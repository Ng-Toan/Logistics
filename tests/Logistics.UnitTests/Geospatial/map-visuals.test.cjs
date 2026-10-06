const test=require('node:test'),assert=require('node:assert/strict'),fs=require('node:fs'),path=require('node:path');
const base=path.resolve(__dirname,'../../../src/Frontend/Logistics.Admin.Wpf/MapAssets');
const v=require(path.join(base,'map-visuals.js'));
test('arrows follow geometry heading, screen spacing, viewport and bounded count',()=>{
  const size={x:1000,y:600},straight=[{x:0,y:300},{x:1000,y:300}];
  const a=v.arrows(straight,size);assert.ok(a.length>0);assert.ok(a.every(p=>p.angle===0));
  assert.ok(a.slice(1).every((p,i)=>p.x-a[i].x>=140));
  assert.ok(v.arrows([...straight].reverse(),size).every(p=>Math.abs(p.angle)===180));
  assert.equal(v.arrows([{x:0,y:0},{x:0,y:500}],size)[0].angle,90);
  assert.ok(v.arrows([{x:-1e12,y:300},{x:1e12,y:300}],size).length<=8);
  assert.equal(v.arrows(straight,size,[],140,2).length,2);
  assert.ok(v.arrows(straight,size,[a[0]]).every(p=>Math.hypot(p.x-a[0].x,p.y-a[0].y)>=44));
  assert.deepEqual(v.arrows([],size),[]);assert.deepEqual(v.arrows([{x:-10,y:-10},{x:-20,y:-20}],size),[]);
});
