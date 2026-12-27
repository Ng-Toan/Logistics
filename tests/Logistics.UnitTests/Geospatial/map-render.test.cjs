const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const script = fs.readFileSync(path.resolve(__dirname, '../../../src/Frontend/Logistics.Admin.Wpf/MapAssets/map.js'), 'utf8');
const visuals = fs.readFileSync(path.resolve(__dirname, '../../../src/Frontend/Logistics.Admin.Wpf/MapAssets/map-visuals.js'), 'utf8');

// Renderer contract tests execute the shipped script with a fake Leaflet/DOM.
// They do not fetch tiles or prove rendering in WebView2.
function harness(options = {}) {
  let receive, clock = 1000;
  const messages = [], layers = new Set(), handlers = {};
  const container = {style:{},classList:{toggle(){}}};
  let zoom=12; const panes={}, subscriptions={};
  const stats = {fits:0, views:0, bounds:[], fetches:0, invalidations:[], pans:[]};
  const frames=new Map(), windowEvents={}; let frameId=0, resizeObserver;
  let token = 0; const documentHandlers = {}; const documentSubscriptions = {};
  const element = tag => ({
    tag, style:{}, children:[], handlers:{}, attributes:{}, value:'', hidden:false,
    _text:'', get textContent(){return this._text + this.children.map(c=>c.textContent).join('');},
    set textContent(v){this._text=v; this.children=[];},
    outerHTML:'<a></a>', classList:{toggle(){}},
    append(...nodes){this.children.push(...nodes);}, setAttribute(k,v){this.attributes[k]=v;},
    addEventListener(k,v){this.handlers[k]=v;}, focus(){context.document.activeElement=this;}
  });
  const errorNode = element('div');
  const zoomBar=element('bar');
  const map = {
    invalidateSize(options) { stats.invalidations.push(JSON.parse(JSON.stringify(options))); },
    panTo(coords, options) { stats.pans.push({ coords, options }); },
    setView(_,z) { stats.views++; zoom=z; return this; }, createPane(name){panes[name]=element();}, getPane(name){return panes[name];},
    getZoom:()=>zoom, getSize:()=>({x:800,y:600}),
    latLngToContainerPoint:c=>({x:400+(c[1]-106.69)*20000,y:300-(c[0]-10.77)*20000}),
    containerPointToLatLng:c=>[10.77-(c[1]-300)/20000,106.69+(c[0]-400)/20000],
    zoomControl:{getContainer:()=>zoomBar}, getContainer(){return container;}, attributionControl:{addAttribution(){}},
    on(names, fn) { for (const name of names.split(' ')) { (subscriptions[name] ||= []).push(fn); handlers[name]=e=>subscriptions[name].forEach(f=>f(e)); } return this; },
    removeLayer(layer){layers.delete(layer);}, fitBounds(){stats.fits++;}
  };
  const layer = (kind, coordinates, options) => ({
    kind, coordinates, options, handlers:{},
    bindTooltipCalls: 0, unbindTooltipCalls: 0, setTooltipContentCalls: 0,
    addTo(target){layers.add(this);if(target.members)target.members.add(this);return this;}, on(name,fn){this.handlers[name]=fn;return this;},
    bindTooltip(node){this.bindTooltipCalls++;this.tooltip=node;return this;},
    unbindTooltip(){this.unbindTooltipCalls++;this.tooltip=null;return this;},
    setTooltipContent(node){this.setTooltipContentCalls++;this.tooltip=node;return this;},
    bindPopup(node){this.popup=node;return this;}, openPopup(){this.open=true;return this;},
    setIcon(value){this.options.icon=value;return this;}, setZIndexOffset(value){this.selectedZ=value;},
    setLatLng(value){this.coordinates=value;}, getLatLng(){return this.coordinates;},
    setStyle(){}, getBounds(){return {extend(c){stats.bounds.push(c);return this;}};}
  });
  const emitWindowEvent = name => (windowEvents[name] || []).forEach(fn => fn());
  const addDocumentListener = (k, v) => {
    const list = (documentSubscriptions[k] ||= []);
    if (!list.includes(v)) list.push(v);
    documentHandlers[k] = e => (documentSubscriptions[k] || []).slice().forEach(fn => fn(e));
  };
  const removeDocumentListener = (k, v) => {
    if (!documentSubscriptions[k]) return;
    documentSubscriptions[k] = documentSubscriptions[k].filter(fn => fn !== v);
    documentHandlers[k] = documentSubscriptions[k].length
      ? e => (documentSubscriptions[k] || []).slice().forEach(fn => fn(e))
      : undefined;
  };
  const context = {
    document:{
      createElement:element,
      createElementNS:(_,tag)=>element(tag),
      getElementById:id=>id==='error'?errorNode:element(id),
      addEventListener:addDocumentListener,
      removeEventListener:removeDocumentListener
    },
    crypto:{randomUUID:()=> '00000000-0000-0000-0000-' + String(++token).padStart(12,'0')},
    window:{
      fetch:async()=>{stats.fetches++;throw new Error('Unexpected data fetch');},
      addEventListener:(name,callback)=>{ (windowEvents[name] ||= []).push(callback); },
      chrome:{webview:{postMessage:m=>messages.push(m),addEventListener:(_,fn)=>receive=fn}}
    },
    Date:{now:()=>clock}, console,
    L:{DomEvent:{disableClickPropagation(){},disableScrollPropagation(){}}, control:()=>({addTo(){return this;}}), map:()=>map,
      layerGroup:()=>({members:new Set(),addTo(){return this;},clearLayers(){for(const m of this.members)layers.delete(m);this.members.clear();}}),
      marker:(c,o)=>layer(o.pane==='poiPane'?'poi':o.pane==='routeArrowPane'?'arrow':'marker',c,o), circleMarker:(c,o)=>layer('preview',c,o),
      latLngBounds:coords=>coords,
      divIcon:o=>o, polyline:(c,o)=>layer('route',c,o),tileLayer:(url,o)=>layer('tiles',[],o)}
  };
  if(options.resize) Object.assign(context.window, {
    ResizeObserver: class { constructor(callback){this.callback=callback;resizeObserver=this;} observe(target){this.target=target;} disconnect(){this.disconnected=true;} },
    requestAnimationFrame:callback=>{frames.set(++frameId,callback);return frameId;},
    cancelAnimationFrame:id=>frames.delete(id)
  });
  vm.runInNewContext(visuals,context);vm.runInNewContext(script,context);
  const send = message => receive({data:message});
  send({type:'configure',options:{UrlTemplate:'https://example.invalid/{z}/{x}/{y}.png',Attributions:[],MaxZoom:19}});
  return {resize:()=>resizeObserver.callback(), flushResize:()=>{const callbacks=[...frames.values()];frames.clear();callbacks.forEach(c=>c());}, pagehide:()=>emitWindowEvent('pagehide'), pageshow:()=>emitWindowEvent('pageshow'), observer:()=>resizeObserver, errorNode, frames, send,messages,layers,handlers,stats,container,zoomBar,documentHandlers,documentSubscriptions,subscriptions,panes,document:context.document, tick:()=>clock+=300,
    zoom:z=>{zoom=z;handlers.zoomend();}, flush:()=>new Promise(resolve=>setImmediate(resolve)),
    snapshot:state=>send({type:'snapshot',state:{PickEnabled:false,Points:[],Preview:null,Geometry:null,RouteRevision:0,FocusRevision:0,...state}})};
}
const point = (id='one',kind='Pickup') => ({
  Id:id,Label:kind==='Pickup'?'L1':'G1',Kind:kind,Name:'<img onerror=alert(1)>',Address:null,
  Latitude:10.77,Longitude:106.69,Area:'Chưa xác minh',Selected:false
});
test('configured depot is a separate purple warehouse with a Kho label and a read-only popup across reloads',()=>{
  const h=harness(), depot={...point('depot','Depot'),Label:'Kho',Name:'Chùa Vạn Đức'};
  h.snapshot({Depot:depot});
  const marker=[...h.layers].find(l=>l.kind==='marker');
  assert.equal(marker.options.icon.html.textContent,'Kho');
  assert.match(marker.options.icon.html.className,/warehouse depot/);
  assert.deepEqual(Array.from(marker.options.icon.iconAnchor),[32,16]);
  assert.equal(marker.options.bubblingMouseEvents,false); assert.equal(marker.handlers.click,undefined);
  assert.match(marker.popup.textContent,/Chùa Vạn Đức/);
  assert.equal(find(marker.popup,'form'),undefined);assert.equal(find(marker.popup,'button'),undefined);
  const views=h.stats.views;
  h.snapshot({Depot:depot,Points:[point()]});h.snapshot({Depot:depot,Points:[],Geometry:null});
  assert.ok(h.layers.has(marker));assert.equal([...h.layers].filter(l=>l.kind==='marker').length,1);
  assert.equal(h.stats.views,views);
  const reload=harness();reload.snapshot({Depot:depot});
  assert.equal([...reload.layers].find(l=>l.kind==='marker').options.icon.html.textContent,'Kho');
  h.snapshot({Depot:null});assert.equal([...h.layers].filter(l=>l.kind==='marker').length,0);
  const css=fs.readFileSync(path.resolve(__dirname,'../../../src/Frontend/Logistics.Admin.Wpf/MapAssets/map-ui.css'),'utf8');
  assert.match(css,/\.warehouse\.depot\{color:#7c3aed\}/);
});
test('snapshots update markers by ID, rename, remove and recreate after reload',()=>{
  const h=harness(); h.snapshot({Points:[point(),point('two','Delivery')]});
  const one=[...h.layers].find(l=>l.kind==='marker');
  h.snapshot({Points:[{...point(),Name:'Tên mới',Label:'L2',Selected:true},point('two','Delivery')]});
  assert.equal([...h.layers].filter(l=>l.kind==='marker').length,2);
  assert.ok(h.layers.has(one)); assert.match(one.popup.textContent,/Tên mới/);
  assert.equal(one.selectedZ,2000); assert.equal(one.options.icon.html.textContent,'L2');
  h.snapshot({Points:[point('two','Delivery')]}); assert.ok(!h.layers.has(one));
  const reload=harness(); reload.snapshot({Points:[point('two','Delivery')]});
  assert.equal([...reload.layers].filter(l=>l.kind==='marker').length,1);
});
test('manual previews stay single and do not continuously recenter',()=>{
  const h=harness(), start=h.stats.views;
  h.snapshot({PickEnabled:true,Preview:{...point(),Source:'Chọn trên bản đồ'}});
  h.snapshot({PickEnabled:true,Preview:{...point('next'),Source:'Chọn trên bản đồ'}});
  assert.equal([...h.layers].filter(l=>l.kind==='preview').length,1); assert.equal(h.stats.views,start);
  h.snapshot({Preview:{...point('search'),Source:'Tìm địa chỉ'}});
  h.snapshot({Preview:{...point('search'),Source:'Tìm địa chỉ',Area:'Trong vùng'}});
  assert.equal(h.stats.views,start+1);
  h.snapshot({}); assert.equal([...h.layers].filter(l=>l.kind==='preview').length,0);
});
test('background click is gated, drag/zoom/control/marker/route do not pick',()=>{
  const h=harness(); const e={latlng:{lat:10.77,lng:106.69},originalEvent:{target:{closest:()=>null}}};
  h.handlers.click(e); assert.equal(h.messages.filter(m=>m.type==='map-click').length,0);
  h.snapshot({PickEnabled:true,Points:[point()]}); h.handlers.click(e);
  assert.equal(h.messages.filter(m=>m.type==='map-click').length,1);
  h.handlers.dragstart(); h.handlers.click(e); h.handlers.dragend(); h.handlers.click(e);
  h.tick(); h.handlers.click({...e,originalEvent:{target:{closest:()=>({})}}});
  h.handlers.zoomend(); h.handlers.click(e);
  assert.equal(h.messages.filter(m=>m.type==='map-click').length,1);
  const marker=[...h.layers].find(l=>l.kind==='marker');
  assert.equal(marker.options.bubblingMouseEvents,false); marker.handlers.click();
  assert.equal(h.messages.at(-1).type,'action'); assert.equal(h.messages.at(-1).action,'point-open'); assert.equal(h.messages.at(-1).id,'one');
  h.tick(); h.handlers.click(e); assert.equal(h.messages.at(-1).type,'map-click');
});
test('multi-point route fits every input once and preserves markers on presentation updates',()=>{
  const h=harness();
  const state={Points:[point(),{...point('two'),Label:'L2',Latitude:10.9},point('three','Delivery'),{...point('four','Delivery'),Label:'G2',Longitude:106.8}],Geometry:{Type:'LineString',Coordinates:[[106.69,10.77],[106.7,10.8]]},RouteRevision:1};
  h.snapshot(state); assert.equal([...h.layers].filter(l=>l.kind==='marker').length,4); assert.equal(h.stats.bounds.length,4); assert.deepEqual(JSON.parse(JSON.stringify(h.stats.bounds)),state.Points.map(p=>[p.Latitude,p.Longitude]));
  assert.equal([...h.layers].filter(l=>l.kind==='route').length,2); assert.equal(h.stats.fits,1);
  h.snapshot({...state,Points:state.Points.map(p=>({...p,Name:'Tên mới',Area:'Trong vùng'}))});
  assert.equal(h.stats.fits,1);
  const line=[...h.layers].find(l=>l.kind==='route' && l.options.bubblingMouseEvents===false);
  assert.deepEqual(JSON.parse(JSON.stringify(line.coordinates)),[[10.77,106.69],[10.8,106.7]]);
  h.snapshot({Points:[state.Points[1]],RouteRevision:1});
  assert.equal([...h.layers].filter(l=>l.kind==='route').length,0);
});
test('explicit focus is applied once and names remain DOM text',()=>{
  const h=harness(); h.snapshot({Points:[point()],FocusId:'one',FocusRevision:1});
  const start=h.stats.views, layer=[...h.layers].find(l=>l.kind==='marker');
  assert.ok(layer.open); assert.match(layer.popup.textContent,/<img onerror=alert\(1\)>/);
  assert.equal(layer.popup.innerHTML,undefined);
  h.snapshot({Points:[point()],FocusId:'one',FocusRevision:1}); assert.equal(h.stats.views,start);
});
test('tile error stops layer without changing provider or retry',()=>{
  const h=harness(); assert.equal([...h.layers].filter(l=>l.kind==='tiles').length,1);
  h.send({type:'tile-network-error',error:'net::ERR_CONNECTION_REFUSED'});
  assert.equal([...h.layers].filter(l=>l.kind==='tiles').length,0);
  assert.equal(h.messages.filter(m=>m.type==='tile-error').length,1);
  h.send({type:'tile-http-error',status:403});
  assert.equal(h.messages.filter(m=>m.type==='tile-error').length,1);
});

const find = (node, tag) => node.tag === tag ? node : node.children.map(n=>find(n,tag)).find(Boolean);
const click = node => node.handlers.click({preventDefault(){},stopPropagation(){}});

test('request mode keeps coincident identities, moves the same marker and exposes no mutation forms',()=>{
  const h=harness(); const state={RequestMode:true,Points:[point(),point('two','Delivery')]};
  h.snapshot(state); const markers=[...h.layers].filter(l=>l.kind==='marker');
  assert.equal(markers.length,2); assert.deepEqual(markers[0].coordinates,markers[1].coordinates);
  for(const m of markers){assert.equal(find(m.popup,'form'),undefined);assert.equal(find(m.popup,'button'),undefined);}
  markers[1].handlers.click(); assert.equal(h.messages.at(-1).type,'point-selected');assert.equal(h.messages.at(-1).id,'two');
  h.snapshot({...state,Points:[{...point(),Latitude:11.123456},point('two','Delivery')]});
  assert.ok(h.layers.has(markers[0]));assert.equal(markers[0].coordinates[0],11.123456);
  assert.equal([...h.layers].filter(l=>l.kind==='route').length,0);assert.equal(h.stats.fetches,0);
});
test('POI overlay is removed: no data fetch, pane or icon after snapshots and zoom',()=>{
  const h=harness();
  for(let i=0;i<5;i++){h.snapshot({Points:[point()],PickEnabled:i%2===0});h.zoom(19);h.handlers.moveend();}
  assert.equal(h.stats.fetches,0);assert.equal(h.panes.poiPane,undefined);
  assert.equal([...h.layers].filter(l=>l.kind==='poi').length,0);
  assert.equal([...h.layers].filter(l=>l.kind==='marker').length,1);
});
test('warehouse SVG keeps exact anchors and IDs for coincident pickup/delivery',()=>{
  const h=harness();h.snapshot({Points:[point(),point('two','Delivery')]});
  const markers=[...h.layers].filter(l=>l.kind==='marker');
  assert.deepEqual(JSON.parse(JSON.stringify(markers.map(m=>m.options.icon.iconAnchor))),[[64,16],[0,16]]);
  assert.deepEqual(markers[0].coordinates,markers[1].coordinates);
  for(const m of markers){assert.equal(m.options.icon.iconSize[0],64);assert.equal(m.options.icon.iconSize[1],32);assert.ok(find(m.options.icon.html,'svg'));assert.ok(find(m.options.icon.html,'path'));}
  markers[1].handlers.click();assert.equal(h.messages.at(-1).id,'two');
});
test('arrows zoom/clear/reload/repeated snapshots clean layers without duplicate listeners',()=>{
  const h=harness(),state={Geometry:{Type:'LineString',Coordinates:[[106.675,10.77],[106.705,10.77]]},RouteRevision:1};
  h.snapshot(state);const count=[...h.layers].filter(l=>l.kind==='arrow').length;assert.ok(count>0);
  for(let i=0;i<10;i++){h.snapshot(state);h.handlers.moveend();h.zoom(16);}
  assert.equal([...h.layers].filter(l=>l.kind==='arrow').length,count);assert.equal(h.subscriptions.moveend.length,1);assert.equal(h.subscriptions.zoomend.length,2);
  for(const l of h.layers)if(l.kind==='arrow'){assert.equal(l.options.interactive,false);assert.equal(l.options.keyboard,false);}
  assert.equal(h.stats.fits,1);h.snapshot({RouteRevision:2});assert.equal([...h.layers].filter(l=>l.kind==='arrow').length,0);
  const reload=harness();reload.snapshot(state);assert.equal([...reload.layers].filter(l=>l.kind==='arrow').length,count);
});
test('draft snapshots preserve input, focus, kind, popup tree and send add only once',()=>{
  const h=harness();
  const state={PickEnabled:true,Preview:{...point('draft'),Name:'',Source:'Chọn trên bản đồ'},DraftRevision:3,DraftEditSequence:0,DraftKind:null};
  h.snapshot(state);
  const layer=[...h.layers].find(l=>l.kind==='preview'), root=layer.popup;
  const input=find(root,'input'), select=find(root,'select'), form=find(root,'form');
  assert.ok(layer.open); assert.equal(select.value,'');
  input.value='Tên đang gõ'; input.focus(); input.handlers.input();
  select.value='Delivery'; select.handlers.change();
  h.snapshot({...state,Preview:{...state.Preview,Area:'Trong vùng'},DraftEditSequence:1});
  assert.equal(layer.popup,root); assert.equal(input.value,'Tên đang gõ'); assert.equal(select.value,'Delivery'); assert.equal(h.document.activeElement,input);
  form.handlers.submit({preventDefault(){}});
  form.handlers.submit({preventDefault(){}});
  assert.equal(h.messages.filter(m=>m.action==='draft-add').length,1);
  const add=h.messages.find(m=>m.action==='draft-add');
  assert.equal(add.name,'Tên đang gõ'); assert.equal(add.kind,'Delivery'); assert.equal(add.revision,3);
  layer.handlers.popupclose(); assert.equal(h.messages.at(-1).action,'draft-cancel');
  assert.equal(h.messages.at(-1).id,'draft');
});
test('pin uses snapshot authority and Escape requests cancel without replay on reload',()=>{
  const h=harness(), pin=h.zoomBar.children[0];
  click(pin); assert.equal(h.messages.at(-1).action,'toggle-pick'); assert.notEqual(pin.attributes['aria-pressed'],'true');
  h.snapshot({PickEnabled:true}); assert.equal(pin.attributes['aria-pressed'],'true');
  h.documentHandlers.keydown({key:'Escape',preventDefault(){}});
  assert.equal(h.messages.at(-1).action,'escape');
  const count=h.messages.length; h.snapshot({Points:[point()]}); h.snapshot({Points:[point()]});
  assert.equal(h.messages.length,count);
});
test('rename and inline delete confirmation preserve typed form on area updates',()=>{
  const h=harness(); h.snapshot({Points:[point()],PopupPointId:'one',PopupRevision:1,PopupMode:'rename'});
  const layer=[...h.layers].find(l=>l.kind==='marker'), input=find(layer.popup,'input');
  input.value='Đang sửa';
  h.snapshot({Points:[{...point(),Area:'Ngoài vùng'}],PopupPointId:'one',PopupRevision:1,PopupMode:'rename'});
  assert.equal(input.value,'Đang sửa');
  layer.handlers.popupclose(); assert.equal(find(layer.popup,'form').hidden,true);
  h.snapshot({Points:[point()],PopupPointId:'one',PopupRevision:2,PopupMode:'delete'});
  assert.match(layer.popup.textContent,/Xóa điểm này/);
  assert.equal(h.messages.filter(m=>m.action==='delete').length,0);
  const all=[]; const collect=n=>{if(n.tag==='button')all.push(n);n.children.forEach(collect);}; collect(layer.popup);
  click(all.find(b=>b.textContent==='Xóa'));
  assert.equal(h.messages.at(-1).action,'delete');
});

test('map container resize invalidates once per frame without moving view and detaches on page hide',()=>{
  const h=harness({resize:true});
  assert.equal(h.observer().target,h.container);
  const views=h.stats.views,fits=h.stats.fits;
  h.resize();h.resize();h.resize();assert.equal(h.frames.size,1);assert.equal(h.stats.invalidations.length,0);
  h.flushResize();assert.deepEqual(h.stats.invalidations,[{pan:false,animate:false,debounceMoveend:true}]);
  assert.equal(h.stats.views,views);assert.equal(h.stats.fits,fits);
  h.resize();h.pagehide();assert.ok(h.observer().disconnected);assert.equal(h.frames.size,0);
});

test('simulation marker tooltip binds once and updates via setTooltipContent only when text changes',()=>{
  const h=harness();
  const simPoint=(address,area,lat=10.77)=>({Id:'drv-1',Kind:'Driver',Label:'TX1',Address:address,Area:area,Latitude:lat,Longitude:106.69,Selected:true});
  h.snapshot({SimulationMode:true,FocusId:'drv-1',FocusRevision:1,Follow:false,Points:[simPoint('Đường A','Đang di chuyển')]});
  const layer=[...h.layers].find(l=>l.kind==='preview');
  assert.equal(layer.bindTooltipCalls,1);
  assert.equal(layer.unbindTooltipCalls,0);
  assert.equal(layer.setTooltipContentCalls,0);

  // Same tooltip text on next GPS poll does not rebind or rewrite tooltip.
  h.snapshot({SimulationMode:true,FocusId:'drv-1',FocusRevision:1,Follow:false,Points:[simPoint('Đường A','Đang di chuyển',10.771)]});
  assert.equal(layer.bindTooltipCalls,1);
  assert.equal(layer.unbindTooltipCalls,0);
  assert.equal(layer.setTooltipContentCalls,0);

  // Changed tooltip text updates content in place without unbinding.
  h.snapshot({SimulationMode:true,FocusId:'drv-1',FocusRevision:1,Follow:false,Points:[simPoint('Đường B','Gần đến',10.772)]});
  assert.equal(layer.bindTooltipCalls,1);
  assert.equal(layer.unbindTooltipCalls,0);
  assert.equal(layer.setTooltipContentCalls,1);
  assert.match(layer.tooltip.textContent,/Đường B/);
});

test('ResizeObserver only pans simulation marker when Follow is true',()=>{
  const h=harness({resize:true});
  const simPoint={Id:'drv-1',Kind:'Driver',Label:'TX1',Address:'A',Area:'Đang di chuyển',Latitude:10.77,Longitude:106.69,Selected:true};
  h.snapshot({SimulationMode:true,FocusId:'drv-1',FocusRevision:1,Follow:false,Points:[simPoint]});
  assert.equal(h.stats.pans.length,1);

  h.resize();
  h.flushResize();
  assert.equal(h.stats.pans.length,1);

  h.snapshot({SimulationMode:true,FocusId:'drv-1',FocusRevision:1,Follow:true,Points:[simPoint]});
  const pansBeforeResize=h.stats.pans.length;
  h.resize();
  h.flushResize();
  assert.equal(h.stats.pans.length,pansBeforeResize+1);
});

test('Escape ignores form controls and editable targets',()=>{
  const h=harness();
  const escapeCount=()=>h.messages.filter(m=>m.action==='escape').length;
  const targets=[
    {tagName:'INPUT'},
    {tagName:'SELECT'},
    {tagName:'TEXTAREA'},
    {tagName:'DIV',isContentEditable:true},
    {tagName:'SPAN',closest:selector=>selector.includes('[contenteditable]')?{}:null}
  ];
  for(const target of targets){
    let prevented=false;
    h.documentHandlers.keydown({key:'Escape',target,preventDefault(){prevented=true;}});
    assert.equal(prevented,false);
  }
  assert.equal(escapeCount(),0);

  let prevented=false;
  h.documentHandlers.keydown({key:'Escape',target:{tagName:'DIV'},preventDefault(){prevented=true;}});
  assert.equal(prevented,true);
  assert.equal(escapeCount(),1);
});

test('pagehide detaches keydown listener and pageshow re-attaches it once',()=>{
  const h=harness();
  const escapeCount=()=>h.messages.filter(m=>m.action==='escape').length;

  h.pagehide();
  assert.equal(h.documentHandlers.keydown,undefined);
  assert.equal(escapeCount(),0);

  h.pageshow();
  h.pageshow();
  assert.equal(h.documentSubscriptions.keydown.length,1);
  h.documentHandlers.keydown({key:'Escape',target:{tagName:'BODY'},preventDefault(){}});
  assert.equal(escapeCount(),1);
});

test('tile error messages stay Vietnamese without raw HTTP status or network codes',()=>{
  const networkHarness=harness();
  networkHarness.send({type:'tile-network-error',error:'net::ERR_CONNECTION_REFUSED'});
  assert.doesNotMatch(networkHarness.errorNode.textContent,/ERR_CONNECTION_REFUSED|HTTP/i);
  assert.match(networkHarness.errorNode.textContent,/Không kết nối được máy chủ bản đồ/);

  const httpHarness=harness();
  httpHarness.send({type:'tile-http-error',status:403});
  assert.doesNotMatch(httpHarness.errorNode.textContent,/HTTP|403|provider/i);
  assert.match(httpHarness.errorNode.textContent,/Không tải được nền bản đồ/);
});
