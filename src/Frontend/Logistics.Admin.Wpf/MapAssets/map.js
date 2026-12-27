(() => {
  'use strict';
  let map, tiles, marker, loaded = 0, failed = false;
  let routeLine, routeOutline, pickEnabled = false, ignoreClickUntil = 0, pin, hint;
  let previewId = null, routeRevision = -1, focusRevision = -1, popupRevision = -1, draftController;
  const points = new Map(), controllers = new Map();
  let requestMode = false;
  let depotLayer, depotPopup, depotCentered = false;
  let simulationMode = false, simulationFit = -1, simulationSelected = null, simulationFollow = false;
  const simulationLayers = new Map();
  const renderSimulation = state => {
    simulationMode = true;
    simulationFollow = state.Follow === true;
    pickEnabled = false;
    pin.hidden = true;
    hint.hidden = true;
    const items = (state.Points || []).filter(valid), ids = new Set(items.map(p => p.Id));
    for (const [id, layer] of simulationLayers) if (!ids.has(id)) { map.removeLayer(layer); simulationLayers.delete(id); }
    for (const p of items) {
      let layer = simulationLayers.get(p.Id);
      const tooltipText = p.Label + ' · ' + (p.Address || '') + ' · ' + (p.Area || '');
      if (!layer) {
        layer = L.circleMarker([p.Latitude, p.Longitude], { radius: 9, weight: 3 }).addTo(map);
        layer.on('click', () => send({ type: 'point-selected', id: p.Id }));
        const tooltipNode = document.createElement('span');
        tooltipNode.textContent = tooltipText;
        layer.bindTooltip(tooltipNode);
        layer._tooltipNode = tooltipNode;
        layer._tooltipText = tooltipText;
        simulationLayers.set(p.Id, layer);
      } else if (layer._tooltipText !== tooltipText) {
        layer._tooltipText = tooltipText;
        layer._tooltipNode.textContent = tooltipText;
        if (typeof layer.setTooltipContent === 'function') {
          layer.setTooltipContent(layer._tooltipNode);
        }
      }
      layer.setLatLng([p.Latitude, p.Longitude]);
      layer.setStyle({
        color: p.Selected ? '#5b21b6' : p.Kind === 'Driver' ? '#7c3aed' : p.Kind === 'Pickup' ? '#047857' : '#b45309',
        fillColor: p.Area === 'Vị trí cũ' ? '#fde68a' : p.Selected ? '#c4b5fd' : '#fff',
        fillOpacity: 1,
        radius: p.Selected ? 12 : 9
      });
    }
    if(state.RouteRevision!==routeRevision){
      if(routeLine)map.removeLayer(routeLine);if(routeOutline)map.removeLayer(routeOutline);routeLine=routeOutline=null;
      const coordinates=state.Geometry?.Coordinates;
      if(Array.isArray(coordinates)&&coordinates.length>=2&&coordinates.every(c=>Array.isArray(c)&&c.length===2&&Number.isFinite(c[0])&&Number.isFinite(c[1])&&Math.abs(c[0])<=180&&Math.abs(c[1])<=90))
        routeLine=L.polyline(coordinates.map(c=>[c[1],c[0]]),{color:'#7c3aed',weight:5,interactive:false}).addTo(map);
      routeRevision=state.RouteRevision;
    }
    if(state.FitRevision!==simulationFit){const drivers=items.filter(p=>p.Kind==='Driver');if(drivers.length)map.fitBounds(L.latLngBounds(drivers.map(p=>[p.Latitude,p.Longitude])),{padding:[35,35],maxZoom:15,animate:false});simulationFit=state.FitRevision;}
    const selected=simulationLayers.get(state.FocusId);
    simulationSelected=selected?selected.getLatLng():null;
    if(selected&&(state.Follow||focusRevision!==state.FocusRevision)){map.panTo(selected.getLatLng(),{animate:false});focusRevision=state.FocusRevision;}
  };
  let visuals, routeCoordinates = [];
  const send = message => window.chrome.webview.postMessage(message);
  const action = (verb, fields = {}) => {
    const actionId = crypto.randomUUID();
    send({type:'action', action:verb, actionId, ...fields});
    return actionId;
  };
  const valid = p => p && Number.isFinite(p.Latitude) && Number.isFinite(p.Longitude) && Math.abs(p.Latitude) <= 90 && Math.abs(p.Longitude) <= 180;
  const el = (tag, className, text) => {
    const n = document.createElement(tag); if (className) n.className = className;
    if (text !== undefined) n.textContent = text; return n;
  };
  const button = (text, handler, primary = false) => {
    const b = el('button', primary ? 'primary' : 'secondary', text);
    b.type = 'button'; b.addEventListener('click', e => { e.preventDefault(); e.stopPropagation(); handler(); }); return b;
  };
  const badge = (node, p) => {
    node.textContent = p.Area || 'Chưa xác minh';
    node.className = 'area ' + (p.AreaCode || 'Unverified').toLowerCase();
  };
  // Each marker owns one DOM tree. Snapshot updates touch text nodes, never the active form.
  const createPopup = (layer, draft) => {
    if (requestMode) {
      const root = el('section', 'map-popup'), title = el('h3'), address = el('p'), area = el('span', 'area');
      root.append(title, address, area);
      L.DomEvent.disableClickPropagation(root); L.DomEvent.disableScrollPropagation(root);
      layer.bindPopup(root, {maxWidth:240, minWidth:180});
      return {root, update(p) { title.textContent = p.Label; address.textContent = p.Address || ''; badge(area,p); }};
    }
    const root = el('section', 'map-popup'), title = el('h3'), address = el('p', 'address'), area = el('span', 'area');
    const note = el('p', 'note'), error = el('p', 'error'), form = el('form'), input = el('input'), controls = el('div', 'actions');
    input.type = 'text'; input.maxLength = 1000; input.placeholder = 'Tên địa điểm'; input.setAttribute('aria-label', 'Tên địa điểm');
    error.setAttribute('role', 'alert'); root.append(title, address, area, note, form, error, controls);
    L.DomEvent.disableClickPropagation(root); L.DomEvent.disableScrollPropagation(root);
    layer.bindPopup(root, {maxWidth:240, minWidth:180, autoPan:true, keepInView:false});
    let p, revision = 0, sequence = 0, mode = 'view', pending = null, submittedName = '', requestedMode;
    let kind, save, cancel, menu, details, rename, remove, confirm;
    const fields = () => ({id:p.Id, revision, name:input.value, kind:kind ? kind.value || null : undefined});
    const setMode = value => {
      mode = value; error.textContent = '';
      if (!draft) {
        form.hidden = mode !== 'rename'; confirm.hidden = mode !== 'delete'; details.hidden = mode !== 'details';
        rename.hidden = remove.hidden = mode !== 'view';
        if (mode === 'rename') { input.value = p.Name; input.focus(); }
      }
    };
    const submit = () => {
      if (pending) return;
      if (!input.value.trim() || (draft && !kind.value)) { error.textContent = 'Nhập tên địa điểm và chọn loại điểm.'; input.focus(); return; }
      submittedName = input.value.trim();
      pending = action(draft ? 'draft-add' : 'rename', fields()); save.disabled = true;
    };
    save = button(draft ? 'Thêm điểm' : 'Lưu', submit, true);
    cancel = button('Hủy', () => draft ? action('draft-cancel', {id:p.Id, revision}) : setMode('view'));
    if (draft) {
      kind = el('select'); kind.setAttribute('aria-label','Loại điểm');
      for (const [value,text] of [['','Chọn loại điểm…'],['Pickup','Điểm lấy'],['Delivery','Điểm giao']]) { const o = el('option', '', text); o.value = value; kind.append(o); }
      const edit = () => { error.textContent = ''; action('draft-update', {...fields(), sequence:++sequence}); };
      input.addEventListener('input', edit); kind.addEventListener('change', edit);
      form.append(input, kind, save, cancel); controls.hidden = true;
    } else {
      form.hidden = true; form.append(input, save, cancel);
      rename = button('Đổi tên', () => setMode('rename'));
      remove = button('Xóa điểm', () => setMode('delete'));
      confirm = el('div', 'confirm'); confirm.hidden = true;
      confirm.append(el('p','','Xóa điểm này?'), button('Xóa', () => { if (!pending) pending = action('delete',{id:p.Id}); }, true), button('Hủy', () => setMode('view')));
      details = el('p','details'); details.hidden = true;
      menu = el('details', 'point-menu'); const summary = el('summary','','⋯'); summary.title = 'Thao tác địa điểm'; summary.setAttribute('aria-label','Thao tác địa điểm'); menu.append(summary);
      for (const [text,verb] of [['Kiểm tra vùng lại','retry-area']])
        menu.append(button(text, () => action(verb, {id:p.Id})));
      menu.append(button('Chi tiết', () => setMode('details')));
      controls.append(rename, remove, confirm, details, menu);
    }
    form.addEventListener('submit', e => { e.preventDefault(); submit(); });
    input.addEventListener('keydown', e => {
      if (e.key === 'Enter') { e.preventDefault(); e.stopPropagation(); submit(); }
      if (e.key === 'Escape' && !draft) { e.preventDefault(); e.stopPropagation(); setMode('view'); }
    });
    layer.on('popupopen', () => { if (draft || mode === 'rename') input.focus(); });
    layer.on('popupclose', () => {
      if (draft) action('draft-cancel',{id:p.Id, revision});
      else { pending = null; save.disabled = false; setMode('view'); }
    });
    return {root, input, kind, update(point,state) {
      p = point; title.textContent = draft ? 'Thêm địa điểm' : p.Label + ' · ' + p.Name;
      address.textContent = p.DisplayAddress || ''; address.hidden = !address.textContent;
      badge(area,p);
      note.textContent = p.AreaCode === 'Unverified' ? p.AreaMessage || '' : p.AreaCode === 'Outside' ? 'Ngoài vùng phục vụ; vẫn được thêm điểm.' : '';
      if (draft) {
        revision = state.DraftRevision;
        if ((state.DraftEditSequence || 0) >= sequence) {
          sequence = state.DraftEditSequence || 0;
          if (input.value !== p.Name) input.value = p.Name || '';
          if (kind.value !== (state.DraftKind || '')) kind.value = state.DraftKind || '';
        }
        error.textContent = state.DraftError || '';
      } else {
        details.textContent = [p.Address || 'Chưa có địa chỉ chi tiết', 'Vĩ độ: ' + p.Latitude, 'Kinh độ: ' + p.Longitude].join('\n');
        if (state.ErrorPointId === p.Id) error.textContent = state.PointError || '';
        if (state.PopupPointId === p.Id && requestedMode !== state.PopupRevision) { requestedMode = state.PopupRevision; setMode(state.PopupMode || 'view'); }
      }
      if (pending && state.CompletedActionId === pending) {
        pending = null; save.disabled = false;
        if (!draft && !state.PointError && p.Name === submittedName) setMode('view');
      }
    }};
  };
  const icon = p => {
    const node = el('div','warehouse '+(p.Kind === 'Depot' ? 'depot' : p.Kind === 'Pickup' ? 'pickup' : 'delivery')+(p.Selected ? ' selected' : ''));
    const svg = document.createElementNS('http://www.w3.org/2000/svg','svg');
    svg.setAttribute('viewBox','0 0 64 32'); svg.setAttribute('aria-hidden','true');
    const path = document.createElementNS('http://www.w3.org/2000/svg','path');
    path.setAttribute('d','M6 12 32 2 58 12V29H6ZM23 29V15H41V29M23 19H41M23 23H41');
    svg.append(path); node.append(svg,el('span','warehouse-label',p.Label));
    return L.divIcon({html:node, className:'logistics-warehouse', iconSize:[64,32], iconAnchor:p.Kind === 'Depot' ? [32,16] : p.Kind === 'Pickup' ? [64,16] : [0,16]});
  };
  const render = state => {
    if(state.SimulationMode){if(map)renderSimulation(state);return;}
    if (!map) return;
    requestMode = state.RequestMode === true;
    pickEnabled = state.PickEnabled === true;
    map.getContainer().style.cursor = pickEnabled ? 'crosshair' : '';
    pin.setAttribute('aria-pressed', String(pickEnabled)); pin.classList.toggle('active',pickEnabled);
    hint.hidden = !pickEnabled;
    hint.textContent = requestMode ? 'Nhấn bản đồ để đặt lại ghim cho điểm đang chọn' : 'Nhấn bản đồ để thêm điểm';
    // Depot belongs to configuration, never to editable service visits or their popups.
    const depot = state.Depot;
    if (valid(depot)) {
      if (!depotLayer) {
        depotLayer = L.marker([depot.Latitude,depot.Longitude], {icon:icon({...depot,Kind:'Depot',Label:'Kho'}),bubblingMouseEvents:false}).addTo(map);
        depotPopup = el('section','map-popup');
        L.DomEvent.disableClickPropagation(depotPopup); L.DomEvent.disableScrollPropagation(depotPopup);
        depotLayer.bindPopup(depotPopup,{maxWidth:240,minWidth:180});
      }
      depotLayer.setLatLng([depot.Latitude,depot.Longitude]);
      depotLayer.setZIndexOffset(1500);
      depotPopup.textContent = 'Kho · ' + depot.Name + '\nĐiểm xuất phát cố định từ cấu hình công ty.';
      if (!depotCentered) {
        if (!(state.Points || []).length && !state.Preview && !state.Geometry)
          map.setView([depot.Latitude,depot.Longitude],Math.min(15,tiles.options.maxZoom),{animate:false});
        depotCentered = true;
      }
    } else if (depotLayer) { map.removeLayer(depotLayer); depotLayer = depotPopup = null; }
    const current = new Set();
    for (const p of state.Points || []) {
      if (!valid(p) || typeof p.Id !== 'string') continue;
      current.add(p.Id);
      let layer = points.get(p.Id);
      if (!layer) {
        layer = L.marker([p.Latitude,p.Longitude], {icon:icon(p),bubblingMouseEvents:false}).addTo(map);
        const controller = createPopup(layer,false); controllers.set(p.Id,controller);
        layer.on('click', () => requestMode ? send({type:'point-selected',id:p.Id}) : action('point-open',{id:p.Id}));
        points.set(p.Id, layer);
      }
      // Request mode can relocate a visit while keeping its identity and popup.
      const position = p.Latitude + '|' + p.Longitude;
      if (layer.position !== undefined && layer.position !== position) layer.setLatLng([p.Latitude,p.Longitude]);
      layer.position = position;
      const signature = [p.Label,p.Kind,p.Selected].join('|');
      if (layer.presentation !== signature) { layer.setIcon(icon(p)); layer.presentation = signature; }
      controllers.get(p.Id).update(p,state); layer.setZIndexOffset(p.Selected ? 2000 : 1000);
    }
    for (const [id, layer] of points) if (!current.has(id)) { map.removeLayer(layer); points.delete(id); controllers.delete(id); }
    if (marker && (!state.Preview || state.Preview.Id !== previewId)) { map.removeLayer(marker); marker = null; draftController = null; }
    const p = state.Preview;
    if (valid(p)) {
      const fresh = !marker;
      if (fresh) {
        marker = L.circleMarker([p.Latitude,p.Longitude], {radius:7,color:'#172033',weight:3,fillColor:'#667085',fillOpacity:1,pane:'previewPane',bubblingMouseEvents:false}).addTo(map);
        draftController = createPopup(marker,true);
      }
      draftController.update(p,state);
      if (fresh) {
        if (p.Source === 'Tìm địa chỉ') map.setView([p.Latitude,p.Longitude], Math.min(16,tiles.options.maxZoom),{animate:false});
        marker.openPopup();
      }
    }
    previewId = p ? p.Id : null;
    if (!state.Geometry || state.RouteRevision !== routeRevision) {
      if (routeLine) map.removeLayer(routeLine);
      if (routeOutline) map.removeLayer(routeOutline);
      routeLine = routeOutline = null;
      routeCoordinates = [];
      const g = state.Geometry;
      if (g && g.Type === 'LineString' && Array.isArray(g.Coordinates) && g.Coordinates.length >= 2 &&
          g.Coordinates.every(c => Array.isArray(c) && c.length === 2 && Number.isFinite(c[0]) && Number.isFinite(c[1]) && Math.abs(c[0]) <= 180 && Math.abs(c[1]) <= 90)) {
        const coordinates = g.Coordinates.map(c => [c[1],c[0]]);
        routeCoordinates = coordinates;
        routeOutline = L.polyline(coordinates,{color:'#fff',weight:9,interactive:false}).addTo(map);
        routeLine = L.polyline(coordinates,{color:'#2563EB',weight:5,bubblingMouseEvents:false}).addTo(map);
        const weight = active => { routeLine.setStyle({weight:active?7:5}); routeOutline.setStyle({weight:active?11:9}); };
        routeLine.on('mouseover',()=>weight(true)); routeLine.on('mouseout',()=>weight(false)); routeLine.on('click',()=>weight(true));
        const bounds = routeLine.getBounds(); for (const point of state.Points || []) if (valid(point)) bounds.extend([point.Latitude,point.Longitude]); map.fitBounds(bounds,{padding:[36,36],maxZoom:16,animate:false});
      }
      routeRevision = state.RouteRevision;
    }
    if (state.FocusRevision !== focusRevision) {
      const layer = points.get(state.FocusId);
      if (layer) { map.setView(layer.getLatLng(),Math.min(16,tiles.options.maxZoom),{animate:false}); layer.openPopup(); }
      focusRevision = state.FocusRevision;
    }
    if (state.PopupRevision !== popupRevision) {
      const layer = points.get(state.PopupPointId);
      if (layer) layer.openPopup();
      popupRevision = state.PopupRevision;
    }
    visuals.update(routeCoordinates,[...(state.Points || []),...(valid(depot) ? [depot] : [])].filter(valid));
  };
  const fail = text => {
    document.getElementById('error').textContent = text;
    document.getElementById('error').style.display = 'block';
    if (failed) return;
    failed = true;
    if (tiles && map) map.removeLayer(tiles);
    send({type: 'tile-error'});
  };
  window.chrome.webview.addEventListener('message', event => {
    const message = event.data;
    if (message.type === 'snapshot') { render(message.state); return; }
    if (message.type === 'tile-http-error') {
      fail('Không tải được nền bản đồ từ máy chủ. Kiểm tra cấu hình bản đồ rồi mở lại.');
      return;
    }
    if (message.type === 'tile-network-error') {
      fail('Không kết nối được máy chủ bản đồ. Kiểm tra mạng hoặc cấu hình bản đồ rồi mở lại.');
      return;
    }
    if (message.type !== 'configure' || map) return;
    const config = message.options;
    map = L.map('map').setView([10.7725301, 106.6980365], 12);
    // WebView2 and WPF layout may resize the container after Leaflet's window event.
    // Observe the actual map box; preserve center/zoom and avoid animated panning.
    if (typeof window.ResizeObserver === 'function') {
      let resizeFrame = 0;
      const observer = new window.ResizeObserver(() => {
        if (resizeFrame) return;
        resizeFrame = window.requestAnimationFrame(() => {
          resizeFrame = 0;
          map.invalidateSize({pan:false, animate:false, debounceMoveend:true});
          if (simulationMode && simulationSelected && simulationFollow) {
            map.panTo(simulationSelected, { animate: false });
          }
        });
      });
      observer.observe(map.getContainer());
      window.addEventListener('pagehide', () => {
        observer.disconnect();
        if (resizeFrame) window.cancelAnimationFrame(resizeFrame);
      }, {once:true});
    }
    map.on('dragstart', () => { ignoreClickUntil = Infinity;if(simulationMode)send({type:'simulation-pan'}); });
    map.on('dragend zoomend', () => { ignoreClickUntil = Date.now() + 250; });
    map.on('click', e => {
      if (!pickEnabled || Date.now() < ignoreClickUntil) return;
      const target = e.originalEvent && e.originalEvent.target;
      if (target && target.closest && target.closest('.leaflet-control,.leaflet-popup,.leaflet-interactive,.leaflet-marker-icon')) return;
      send({type:'map-click',latitude:e.latlng.lat,longitude:e.latlng.lng});
    });
    pin = el('button','map-pin'); pin.type = 'button'; pin.title = 'Chọn điểm trên bản đồ';
    const pinSvg = document.createElementNS('http://www.w3.org/2000/svg','svg');
    pinSvg.setAttribute('viewBox','0 0 24 24'); pinSvg.setAttribute('aria-hidden','true');
    const pinPath = document.createElementNS('http://www.w3.org/2000/svg','path');
    pinPath.setAttribute('d','M12 22s8-8.3 8-14a8 8 0 0 0-16 0c0 5.7 8 14 8 14Z M12 5a3 3 0 1 0 0 6 3 3 0 0 0 0-6');
    pinPath.setAttribute('fill','none'); pinPath.setAttribute('stroke','currentColor'); pinPath.setAttribute('stroke-width','1.8');
    pinSvg.append(pinPath); pin.append(pinSvg);
    pin.setAttribute('aria-label','Chọn điểm trên bản đồ'); pin.setAttribute('aria-pressed','false');
    pin.addEventListener('click', e => { e.preventDefault(); e.stopPropagation(); action('toggle-pick'); });
    L.DomEvent.disableClickPropagation(pin); L.DomEvent.disableScrollPropagation(pin);
    map.zoomControl.getContainer().append(pin);
    hint = el('div','pick-hint','Nhấn bản đồ để thêm điểm'); hint.hidden = true;
    const hintControl = L.control({position:'topleft'}); hintControl.onAdd = () => hint; hintControl.addTo(map);
    const isEditableTarget = target => {
      if (!target) return false;
      const tag = typeof target.tagName === 'string' ? target.tagName.toUpperCase() : '';
      if (tag === 'INPUT' || tag === 'SELECT' || tag === 'TEXTAREA') return true;
      if (target.isContentEditable === true) return true;
      if (typeof target.closest === 'function' && target.closest('input,select,textarea,[contenteditable]')) {
        return true;
      }
      return false;
    };
    const onKeyDown = e => {
      if (e.key !== 'Escape' || isEditableTarget(e.target)) return;
      e.preventDefault();
      action('escape');
    };
    let keydownAttached = false;
    const attachKeyDown = () => {
      if (keydownAttached) return;
      document.addEventListener('keydown', onKeyDown);
      keydownAttached = true;
    };
    const detachKeyDown = () => {
      if (!keydownAttached) return;
      if (typeof document.removeEventListener === 'function') {
        document.removeEventListener('keydown', onKeyDown);
      }
      keydownAttached = false;
    };
    attachKeyDown();
    if (typeof window.addEventListener === 'function') {
      window.addEventListener('pagehide', detachKeyDown);
      window.addEventListener('pageshow', attachKeyDown);
    }
    map.createPane('previewPane'); map.getPane('previewPane').style.zIndex = 590;
    visuals = window.LogisticsMapVisuals.attach(map,document,L);
    for (const attribution of config.Attributions) {
      const link = document.createElement('a');
      link.href = attribution.Url;
      link.textContent = attribution.Text;
      link.target = '_blank';
      link.rel = 'noopener';
      map.attributionControl.addAttribution(link.outerHTML);
    }
    tiles = L.tileLayer(config.UrlTemplate, {
      maxZoom: config.MaxZoom, keepBuffer: 0, updateWhenIdle: true,
      updateWhenZooming: false, noWrap: true, detectRetina: false
    });
    tiles.on('tileload', () => { if (!failed) send({type: 'tile-loaded', count: ++loaded}); });
    tiles.on('tileerror', () => fail('Không tải được nền bản đồ. Dịch vụ bản đồ có thể tạm gián đoạn hoặc mạng đang lỗi.'));
    tiles.addTo(map);
    send({type: 'map-ready'});
  });
  send({type: 'ready'});
})();
