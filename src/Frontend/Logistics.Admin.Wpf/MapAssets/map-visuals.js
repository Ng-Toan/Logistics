/* Presentation only: direction arrows on the original Route geometry. */
(function (root) {
  'use strict';
  const near = (a,b,d) => (a.x-b.x)**2 + (a.y-b.y)**2 < d*d;
  // Clip segments before sampling: zoomed-out/offscreen vertices cannot generate unbounded work.
  function clip(a,b,size) {
    let lo=0,hi=1; const dx=b.x-a.x,dy=b.y-a.y;
    for (const [p,q] of [[-dx,a.x],[dx,size.x-a.x],[-dy,a.y],[dy,size.y-a.y]]) {
      if (p === 0) { if (q < 0) return null; }
      else { const t=q/p; if (p < 0) lo=Math.max(lo,t); else hi=Math.min(hi,t); }
      if (lo > hi) return null;
    }
    return [lo,hi];
  }
  function arrows(path,size,excluded=[],spacing=140,cap=60) {
    const result=[]; let distance=0;
    for (let i=1;i<path.length && result.length<cap;i++) {
      const a=path[i-1],b=path[i],dx=b.x-a.x,dy=b.y-a.y,len=Math.hypot(dx,dy);
      if (!len) continue;
      const visible=clip(a,b,size);
      if (visible) {
        const first=Math.ceil((distance+len*visible[0]-spacing/2)/spacing);
        const last=Math.floor((distance+len*visible[1]-spacing/2)/spacing);
        for (let k=first;k<=last && result.length<cap;k++) {
          const t=(k*spacing+spacing/2-distance)/len;
          const point={x:a.x+dx*t,y:a.y+dy*t,angle:Math.atan2(dy,dx)*180/Math.PI};
          if (!excluded.some(p=>near(point,p,44)) && !result.some(p=>near(point,p,spacing*.7))) result.push(point);
        }
      }
      distance+=len;
    }
    return result;
  }
  function attach(map,doc,L) {
    const node=(tag,cls,text)=>{const n=doc.createElement(tag);n.className=cls;if(text!==undefined)n.textContent=text;return n;};
    const svg=(path,cls)=>{
      const s=doc.createElementNS('http://www.w3.org/2000/svg','svg');s.setAttribute('viewBox','0 0 24 24');s.setAttribute('aria-hidden','true');s.setAttribute('class',cls);
      const p=doc.createElementNS('http://www.w3.org/2000/svg','path');p.setAttribute('d',path);s.append(p);return s;
    };
    map.createPane('routeArrowPane');map.getPane('routeArrowPane').style.zIndex=450;map.getPane('routeArrowPane').style.pointerEvents='none';
    const arrowLayer=L.layerGroup().addTo(map);
    let coordinates=[],business=[],signature='';
    const excluded=()=>business.map(p=>map.latLngToContainerPoint([p.Latitude,p.Longitude]));
    const redrawArrows=()=>{
      arrowLayer.clearLayers();
      const pixels=coordinates.map(c=>map.latLngToContainerPoint(c));
      for (const a of arrows(pixels,map.getSize(),excluded())) {
        const n=node('div','route-arrow');n.style.transform='rotate('+a.angle+'deg)';n.append(svg('M5 5 13 12 5 19',''));
        L.marker(map.containerPointToLatLng([a.x,a.y]),{pane:'routeArrowPane',interactive:false,keyboard:false,bubblingMouseEvents:false,
          icon:L.divIcon({html:n,className:'logistics-arrow',iconSize:[20,20],iconAnchor:[10,10]})}).addTo(arrowLayer);
      }
    };
    // Exactly one listener per map instance. No listener is registered in snapshot rendering.
    map.on('zoomend moveend',redrawArrows);
    return {update(route,points){
      const nextSignature=points.map(p=>[p.Id,p.Latitude,p.Longitude].join(':')).join('|');
      const changed=coordinates!==route || signature!==nextSignature;
      coordinates=route;business=points;signature=nextSignature;
      if(changed)redrawArrows();
    }};
  }
  const api={arrows,attach};
  if(typeof module!=='undefined' && module.exports)module.exports=api;
  else root.LogisticsMapVisuals=api;
})(typeof window!=='undefined' ? window : globalThis);
