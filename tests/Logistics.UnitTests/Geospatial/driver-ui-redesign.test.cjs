const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');

class MockClassList {
    constructor(el) { this.el = el; }
    _set() { return new Set(String(this.el.className || '').split(/\s+/).filter(Boolean)); }
    add(c) { const s = this._set(); s.add(c); this.el.className = [...s].join(' '); }
    remove(c) { const s = this._set(); s.delete(c); this.el.className = [...s].join(' '); }
    toggle(c, force) { const s = this._set(); const on = force !== undefined ? !!force : !s.has(c); if (on) s.add(c); else s.delete(c); this.el.className = [...s].join(' '); return on; }
    contains(c) { return this._set().has(c); }
}

class MockElement {
    constructor(tag) {
        this.tag = String(tag).toLowerCase();
        this.tagName = this.tag.toUpperCase();
        this.children = [];
        this.events = {};
        this.attributes = {};
        this.dataset = {};
        this.className = '';
        this.classList = new MockClassList(this);
        this._value = '';
        this.textContent = '';
        this.open = false;
        this.hidden = false;
        this.checked = false;
        this.disabled = false;
        this.readOnly = false;
        this.files = [];
        this.id = '';
        this.href = '';
        this.title = '';
        this.type = '';
        this.parentElement = null;
    }
    get value() { return this._value; }
    set value(v) { this._value = String(v ?? ''); }
    get firstChild() { return this.children[0] || null; }
    get options() { return this.children.filter(c => c.tag === 'option'); }
    setAttribute(k, v) { this.attributes[k] = String(v); if (k === 'id') this.id = String(v); }
    getAttribute(k) { return this.attributes[k] ?? null; }
    removeAttribute(k) { delete this.attributes[k]; }
    append(...nodes) {
        for (const n of nodes) {
            if (!n) continue;
            n.parentElement = this;
            this.children.push(n);
            if (this.tag === 'select' && !this.value && n.tag === 'option') this.value = n.value;
        }
    }
    prepend(n) { if (!n) return; n.parentElement = this; this.children.unshift(n); }
    replaceChildren(...nodes) { this.children = []; this.append(...nodes); }
    remove() {
        if (!this.parentElement) return;
        const idx = this.parentElement.children.indexOf(this);
        if (idx >= 0) this.parentElement.children.splice(idx, 1);
        this.parentElement = null;
    }
    addEventListener(name, fn) { (this.events[name] ||= []).push(fn); }
    dispatchEvent(evt) { for (const fn of this.events[evt.type] || []) fn(evt); }
    click() { this.onclick?.({ preventDefault() {} }); for (const fn of this.events.click || []) fn({ preventDefault() {} }); }
    focus() { this.focused = true; }
    scrollIntoView() { this.scrolled = true; }
    showModal() { this.open = true; this.showCount = (this.showCount || 0) + 1; }
    close() { this.open = false; }
    _matches(sel) {
        sel = sel.trim();
        if (!sel) return false;
        if (sel.startsWith('#')) return this.id === sel.slice(1);
        if (sel.startsWith('.')) return this.classList.contains(sel.slice(1));
        const attrMatch = sel.match(/^\[([^=\]]+)(?:="([^"]*)")?\]$/);
        if (attrMatch) {
            const [, attr, val] = attrMatch;
            if (attr.startsWith('data-')) {
                const camel = attr.slice(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase());
                return val === undefined ? this.dataset[camel] !== undefined : this.dataset[camel] === val;
            }
            return val === undefined ? this.attributes[attr] !== undefined : this.attributes[attr] === val;
        }
        return this.tag === sel.toLowerCase();
    }
    querySelectorAll(selector) {
        const parts = selector.split(',').map(s => s.trim());
        const out = [];
        const walk = node => {
            for (const c of node.children) {
                if (parts.some(p => c._matches(p))) out.push(c);
                walk(c);
            }
        };
        walk(this);
        return out;
    }
    querySelector(selector) { return this.querySelectorAll(selector)[0] || null; }
    allText() {
        const chunks = [];
        const walk = n => {
            if (n.textContent) chunks.push(n.textContent);
            for (const c of n.children) walk(c);
        };
        walk(this);
        return chunks.join(' ');
    }
}

class MockFormData {
    constructor() { this.entries = []; }
    append(k, v) { this.entries.push([k, v]); }
    get(k) { return this.entries.find(e => e[0] === k)?.[1]; }
}

const jsRoot = path.resolve(__dirname, '../../../src/Frontend/Logistics.Driver.Web/wwwroot/js');
const loadScript = name => fs.readFileSync(path.join(jsRoot, name), 'utf8');
const flush = () => new Promise(r => setTimeout(r, 0));

function makeStorage() {
    const m = new Map();
    return {
        get length() { return m.size; },
        key: i => [...m.keys()][i] ?? null,
        getItem: k => m.get(k) ?? null,
        setItem: (k, v) => m.set(k, String(v)),
        removeItem: k => m.delete(k)
    };
}

function makeLot(id, code, name, unit, q, kg, extra = {}) {
    return {
        id, code, name, unit,
        expectedQuantity: q, expectedWeightKg: kg,
        collectedQuantity: 0, collectedWeightKg: 0,
        deliveredQuantity: 0, deliveredWeightKg: 0,
        actualQuantity: null, actualWeightKg: null, reason: null,
        ...extra
    };
}

function makeStop(id, kind, address, extra = {}) {
    return {
        id, kind, status: 'Pending', address,
        contactName: 'Người nhận A', contactPhone: '0909 123 456',
        latitude: 10.8, longitude: 106.7,
        arrivedAt: null, serviceStartedAt: null, completedAt: null,
        skippedNoCargo: false, cargo: [], evidence: [],
        ...extra
    };
}

function makeTrip(id, code, extra = {}) {
    return {
        tripId: id, tripCode: code, customer: 'Khách hàng mẫu',
        status: 'InProgress', rowVersion: 1,
        plannedStartAt: '2026-12-13T01:00:00Z',
        plannedCompletionAt: '2026-12-13T07:00:00Z',
        departedAt: '2026-12-13T01:05:00Z',
        customerCompletedAt: null, workCompletedAt: null,
        handover: null, companyAddress: 'Kho Công Ty',
        companyLatitude: 10.85, companyLongitude: 106.76,
        canStart: false, canWrite: true, canHandover: false,
        depotReturn: null, nextConnection: null, deliveryOutcome: 'Unknown',
        stops: [
            makeStop(101, 'Pickup', 'Điểm lấy 1', { cargo: [makeLot(1, 'L1', 'Gạo ST25', 'bao', 10, 200), makeLot(2, 'L2', 'Gạo lứt', 'thùng', 5, 50)] }),
            makeStop(102, 'Delivery', 'Điểm giao 1', { cargo: [makeLot(1, 'L1', 'Gạo ST25', 'bao', 10, 200)] })
        ],
        ...extra
    };
}

async function createAppHarness({ trips, incidents = [], profile = { fullName: 'Trần Văn Lái', username: 'driver.lai' }, accountId = '31', username = 'driver.lai', hash = '', fetchHook } = {}) {
    const root = new MockElement('body');
    const overviewNav = new MockElement('a'); overviewNav.dataset.driverNav = 'overview'; overviewNav.className = 'driver-nav-link is-active';
    const incidentNav = new MockElement('a'); incidentNav.dataset.driverNav = 'incidents'; incidentNav.className = 'driver-nav-link';
    const topTitle = new MockElement('span'); topTitle.className = 'driver-topbar-title'; topTitle.textContent = 'Tổng quan';
    const page = new MockElement('section'); page.dataset.driverPage = 'overview'; page.dataset.currentAccountId = accountId; page.dataset.currentUsername = username;
    const execMarker = new MockElement('div'); execMarker.dataset.execution = '';
    const overviewWorkspace = new MockElement('div'); overviewWorkspace.id = 'overviewWorkspace';
    const overviewTitle = new MockElement('h1'); overviewTitle.id = 'overviewTitle';
    const executionTrip = new MockElement('select'); executionTrip.id = 'executionTrip';
    const executionDetail = new MockElement('div'); executionDetail.id = 'executionDetail';
    const executionMessage = new MockElement('span'); executionMessage.id = 'executionMessage';
    const executionGps = new MockElement('p'); executionGps.id = 'executionGps';
    const executionGpsPanel = new MockElement('div'); executionGpsPanel.id = 'executionGpsPanel';
    const executionRefresh = new MockElement('button'); executionRefresh.id = 'executionRefresh';
    const executionIncidentShortcut = new MockElement('button'); executionIncidentShortcut.id = 'executionIncidentShortcut';
    const executionIncidentHint = new MockElement('span'); executionIncidentHint.id = 'executionIncidentHint'; executionIncidentHint.hidden = true;
    const incidentSection = new MockElement('section'); incidentSection.id = 'incidentSection'; incidentSection.hidden = true;
    const incidentTitle = new MockElement('h2'); incidentTitle.id = 'incidentTitle';
    const incidentBackToTrip = new MockElement('button'); incidentBackToTrip.id = 'incidentBackToTrip';
    const incidentRefresh = new MockElement('button'); incidentRefresh.id = 'incidentRefresh';
    const incidentForm = new MockElement('div'); incidentForm.id = 'incidentForm';
    const incidentList = new MockElement('div'); incidentList.id = 'incidentList';
    const nextWorkDialog = new MockElement('dialog'); nextWorkDialog.id = 'nextWorkDialog';
    const nextWorkTitle = new MockElement('h2'); nextWorkTitle.id = 'nextWorkTitle';
    const nextWorkDescription = new MockElement('p'); nextWorkDescription.id = 'nextWorkDescription';
    const nextWorkError = new MockElement('p'); nextWorkError.id = 'nextWorkError';
    const nextWorkContinue = new MockElement('button'); nextWorkContinue.id = 'nextWorkContinue';
    const csrfInput = new MockElement('input'); csrfInput.attributes.name = '__RequestVerificationToken'; csrfInput.value = 'synthetic-csrf';

    overviewWorkspace.append(overviewTitle, executionRefresh, executionMessage, executionTrip, executionIncidentShortcut, executionIncidentHint, executionDetail, executionGps, executionGpsPanel);
    incidentSection.append(incidentBackToTrip, incidentTitle, incidentRefresh, incidentForm, incidentList);
    nextWorkDialog.append(nextWorkTitle, nextWorkDescription, nextWorkError, nextWorkContinue);
    execMarker.append(overviewWorkspace, incidentSection, nextWorkDialog);
    page.append(execMarker, csrfInput);
    root.append(overviewNav, incidentNav, topTitle, page);

    const byId = {
        overviewWorkspace, overviewTitle, executionTrip, executionDetail, executionMessage,
        executionGps, executionGpsPanel, executionRefresh, executionIncidentShortcut, executionIncidentHint,
        incidentSection, incidentTitle, incidentBackToTrip, incidentRefresh, incidentForm, incidentList,
        nextWorkDialog, nextWorkTitle, nextWorkDescription, nextWorkError, nextWorkContinue
    };

    const windowEvents = {};
    const docEvents = {};
    const timers = new Map();
    let now = 1000000;
    let idSeq = 0;
    let fileIdSeq = 500;
    let incidentIdSeq = 900;
    const requests = [];
    const locationObj = { hash, href: 'https://localhost/Home/Overview' + hash };
    const historyStack = [hash];

    class Clock extends Date { static now() { return now; } }

    const doc = {
        hidden: false,
        title: 'Tổng quan - Logistics Driver',
        createElement: tag => new MockElement(tag),
        getElementById: id => byId[id] || root.querySelector('#' + id),
        querySelector: sel => {
            if (sel === '[data-execution]') return execMarker;
            if (sel.includes('__RequestVerificationToken')) return csrfInput;
            if (sel === '[data-driver-page="overview"]') return page;
            return root.querySelector(sel);
        },
        querySelectorAll: sel => root.querySelectorAll(sel),
        addEventListener: (name, fn) => { (docEvents[name] ||= []).push(fn); }
    };

    const win = {
        addEventListener: (name, fn) => { (windowEvents[name] ||= []).push(fn); },
        dispatchEvent: evt => { for (const fn of windowEvents[evt.type] || []) fn(evt); },
        scrollTo: () => {}
    };

    const state = {
        trips: trips || [makeTrip(31, 'TRIP-000031')],
        incidents: incidents,
        limits: { maxFiles: 3, maxFileBytes: 1000, maxTotalBytes: 2500 },
        journey: { enabled: true, canSend: true, blockedReason: null, basis: 'plan-1', segment: { key: 'stop:101', from: 'Kho', to: 'Điểm lấy 1', durationSeconds: 600, distanceMeters: 3000, routeBasis: 'SavedPlanningLeg', geometry: [{ latitude: 10.8, longitude: 106.7 }, { latitude: 10.81, longitude: 106.71 }] } }
    };

    const context = {
        document: doc,
        window: win,
        location: locationObj,
        history: {
            pushState(_s, _t, url) { locationObj.hash = url; historyStack.push(url); },
            back() { historyStack.pop(); locationObj.hash = historyStack.at(-1) || ''; win.dispatchEvent({ type: 'popstate' }); }
        },
        navigator: {
            locks: { request: async (_n, _o, fn) => await fn({}) },
            geolocation: {
                getCurrentPosition: cb => cb({ timestamp: now, coords: { latitude: 10.8, longitude: 106.7, accuracy: 10 } }),
                watchPosition: () => 1,
                clearWatch: () => {}
            }
        },
        FormData: MockFormData,
        Date: Clock,
        URL,
        AbortController,
        AbortSignal,
        DOMException,
        CustomEvent: class CustomEvent { constructor(type, init = {}) { this.type = type; this.detail = init.detail; } },
        sessionStorage: makeStorage(),
        localStorage: makeStorage(),
        crypto: { randomUUID: () => `00000000-0000-4000-8000-${String(++idSeq).padStart(12, '0')}` },
        setTimeout,
        clearTimeout,
        setInterval: (cb, ms) => { const key = ++idSeq; timers.set(key, { cb, ms, next: now + ms }); return key; },
        clearInterval: key => timers.delete(key),
        fetch: async (url, options = {}) => {
            const pathStr = String(url);
            const method = options.method || 'GET';
            requests.push({ url: pathStr, method, body: options.body });
            if (fetchHook) {
                const hooked = await fetchHook(pathStr, options, state);
                if (hooked !== undefined) return hooked;
            }
            const okJson = data => ({ ok: true, status: 200, redirected: false, json: async () => structuredClone(data) });
            if (pathStr.endsWith('/driver-data/profile')) return profile ? okJson(profile) : { ok: false, status: 404, json: async () => ({}) };
            if (pathStr.endsWith('/execution/limits')) return okJson(state.limits);
            if (pathStr.endsWith('/driver-data/execution')) return okJson(state.trips);
            if (pathStr.includes('/gps-journey')) return okJson(state.journey);
            if (pathStr.endsWith('/driver-data/incidents') && method === 'GET') return okJson(state.incidents);
            if (pathStr.endsWith('/driver-data/incidents') && method === 'POST') {
                const payload = JSON.parse(options.body);
                const trip = state.trips.find(t => t.tripId === payload.tripId);
                const created = {
                    id: ++incidentIdSeq, tripId: payload.tripId, tripCode: trip?.tripCode || 'TRIP',
                    driverId: 5, driverName: 'Trần Văn Lái', tripStopId: payload.tripStopId,
                    stopAddress: trip?.stops.find(s => s.id === payload.tripStopId)?.address || null,
                    createdByAccountId: Number(accountId) || null, createdByRole: 'Driver',
                    type: payload.type, status: 'Open', description: payload.description,
                    continuation: payload.continuation, injuries: payload.injuries,
                    latitude: payload.latitude ?? null, longitude: payload.longitude ?? null,
                    locationRecordedAt: payload.locationRecordedAt ?? null, resolution: null,
                    reportedAt: new Date(now).toISOString(), resolvedAt: null, rowVersion: 1,
                    updates: [], attachments: []
                };
                state.incidents.unshift(created);
                return okJson(created);
            }
            const attMatch = pathStr.match(/\/driver-data\/incidents\/(\d+)\/attachments$/);
            if (attMatch && method === 'POST') {
                const inc = state.incidents.find(i => i.id === Number(attMatch[1]));
                const file = options.body.get('file');
                const saved = { id: ++fileIdSeq, fileName: file.name, contentType: file.type || 'image/jpeg', sizeBytes: file.size };
                if (inc) inc.attachments.push(saved);
                return okJson(saved);
            }
            const evMatch = pathStr.match(/\/driver-data\/execution\/(\d+)\/evidence(?:\?stopId=(\d+))?$/);
            if (evMatch && method === 'POST') {
                const trip = state.trips.find(t => t.tripId === Number(evMatch[1]));
                const stopId = evMatch[2] ? Number(evMatch[2]) : null;
                const file = options.body.get('file');
                const saved = { id: ++fileIdSeq, name: file.name, contentType: file.type || 'image/jpeg', size: file.size, hash: 'h-' + file.name };
                if (stopId) trip?.stops.find(s => s.id === stopId)?.evidence.push(saved);
                else trip?.handover?.evidence.push(saved);
                return okJson(saved);
            }
            const cmdMatch = pathStr.match(/\/driver-data\/execution\/(\d+)\/(.+)$/);
            if (cmdMatch && method === 'POST') {
                const trip = state.trips.find(t => t.tripId === Number(cmdMatch[1]));
                const op = cmdMatch[2];
                trip.rowVersion++;
                if (op === 'start') { trip.status = 'InProgress'; trip.canStart = false; trip.departedAt = new Date(now).toISOString(); }
                const stopOp = op.match(/^stops\/(\d+)\/(arrive|service|result)$/);
                if (stopOp) {
                    const s = trip.stops.find(x => x.id === Number(stopOp[1]));
                    if (stopOp[2] === 'arrive') { s.status = 'Arrived'; s.arrivedAt = new Date(now).toISOString(); }
                    if (stopOp[2] === 'service') { s.status = 'InService'; s.serviceStartedAt = new Date(now).toISOString(); }
                    if (stopOp[2] === 'result') {
                        const body = JSON.parse(options.body);
                        s.status = body.noCargo ? 'Failed' : 'Completed';
                        s.skippedNoCargo = !!body.noCargo;
                        s.completedAt = new Date(now).toISOString();
                        for (const item of body.items) {
                            const c = s.cargo.find(x => x.id === item.cargoLotId);
                            if (c) { c.actualQuantity = item.quantity; c.actualWeightKg = item.weightKg; c.reason = item.reason; }
                        }
                    }
                }
                return okJson(trip);
            }
            const getTrip = pathStr.match(/\/driver-data\/execution\/(\d+)$/);
            if (getTrip && method === 'GET') {
                const found = state.trips.find(t => t.tripId === Number(getTrip[1]));
                return okJson(found);
            }
            return { ok: false, status: 404, json: async () => ({ message: 'Not found: ' + pathStr }) };
        }
    };
    context.globalThis = context;
    vm.createContext(context);

    for (const file of ['driver-ui-shared.js', 'driver-execution-gps.js', 'driver-gps-simulation.js', 'driver-gps-panel.js', 'driver-execution.js', 'driver-incidents.js']) {
        vm.runInContext(loadScript(file), context);
    }
    await flush();
    await flush();

    return {
        context, root, byId, state, requests, overviewNav, incidentNav, topTitle, locationObj,
        async tick(ms) {
            now += ms;
            for (const [k, t] of [...timers]) {
                if (timers.has(k) && now >= t.next) {
                    t.next = now + t.ms;
                    await t.cb();
                }
            }
            await flush();
        },
        cleanup() {
            for (const fn of windowEvents.pagehide || []) fn();
        }
    };
}

// =========================================================================
// 1. Step-gated form visibility & noCargo exception
// =========================================================================
test('Form appears ONLY after backend confirms serviceStartedAt; earlier stages show only the step action', async () => {
    const trip = makeTrip(31, 'TRIP-000031', { status: 'Assigned', canStart: true, departedAt: null });
    const app = await createAppHarness({ trips: [trip] });
    try {
        // Stage 0: Assigned -> Khởi hành only, zero actuals inputs
        assert.equal(app.byId.executionDetail.querySelectorAll('input').length, 0);
        assert.equal(app.byId.executionDetail.querySelectorAll('textarea').length, 0);
        const startBtn = app.byId.executionDetail.querySelectorAll('button').find(b => b.textContent === 'Khởi hành');
        assert.ok(startBtn);

        // Stage 1: En route (departed, not arrived) -> Đã đến only, zero actuals inputs
        await startBtn.click();
        await flush();
        assert.equal(app.byId.executionDetail.querySelectorAll('input').length, 0);
        assert.equal(app.byId.executionDetail.querySelectorAll('textarea').length, 0);
        const arriveBtn = app.byId.executionDetail.querySelectorAll('button').find(b => b.textContent === 'Đã đến');
        assert.ok(arriveBtn);

        // Stage 2: Arrived, NOT yet serviceStartedAt -> Bắt đầu bốc/dỡ only, zero actuals inputs & no photo uploader!
        await arriveBtn.click();
        await flush();
        assert.equal(app.byId.executionDetail.querySelectorAll('input').length, 0);
        assert.equal(app.byId.executionDetail.querySelectorAll('textarea').length, 0);
        const serviceBtn = app.byId.executionDetail.querySelectorAll('button').find(b => b.textContent === 'Bắt đầu bốc/dỡ');
        assert.ok(serviceBtn);

        // Stage 3: Backend confirms serviceStartedAt -> actuals inputs, photo uploader, and helper now appear!
        await serviceBtn.click();
        await flush();
        const numInputs = app.byId.executionDetail.querySelectorAll('input').filter(i => i.type === 'number');
        const fileInputs = app.byId.executionDetail.querySelectorAll('input').filter(i => i.type === 'file');
        assert.equal(numInputs.length, 4); // 2 lots x (quantity + weight)
        assert.equal(fileInputs.length, 1);

        // Helper button fills quantity ONLY, leaves kg blank and sends NO POST
        const postBefore = app.requests.filter(r => r.method === 'POST').length;
        const fillBtn = app.byId.executionDetail.querySelectorAll('button').find(b => b.textContent === 'Điền số lượng theo kế hoạch');
        assert.ok(fillBtn);
        fillBtn.click();
        assert.equal(numInputs[0].value, '10'); // lot 1 qty
        assert.equal(numInputs[1].value, '');   // lot 1 kg MUST remain empty
        assert.equal(numInputs[2].value, '5');  // lot 2 qty
        assert.equal(numInputs[3].value, '');   // lot 2 kg MUST remain empty
        assert.equal(app.requests.filter(r => r.method === 'POST').length, postBefore);
    } finally {
        app.cleanup();
    }
});

test('Delivery stop with 0 collected cargo preserves noCargo 0-result shortcut without fake arrive/service', async () => {
    const trip = makeTrip(31, 'TRIP-000031', {
        stops: [
            makeStop(101, 'Pickup', 'Điểm lấy', { status: 'Failed', arrivedAt: '2026-12-13T01:20:00Z', serviceStartedAt: '2026-12-13T01:25:00Z', completedAt: '2026-12-13T01:30:00Z', cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 10, 200, { collectedQuantity: 0, collectedWeightKg: 0, actualQuantity: 0, actualWeightKg: 0 })] }),
            makeStop(102, 'Delivery', 'Điểm giao', { cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 10, 200, { collectedQuantity: 0, collectedWeightKg: 0 })] })
        ]
    });
    const app = await createAppHarness({ trips: [trip] });
    try {
        const text = app.byId.executionDetail.allText();
        assert.match(text, /Không có hàng để giao/);
        const btns = app.byId.executionDetail.querySelectorAll('button').map(b => b.textContent);
        assert.ok(!btns.includes('Đã đến'));
        assert.ok(!btns.includes('Bắt đầu bốc/dỡ'));
        const finishDel = app.byId.executionDetail.querySelectorAll('button').find(b => b.textContent === 'Hoàn tất giao hàng');
        assert.ok(finishDel);
        await finishDel.click();
        await flush();
        const post = app.requests.find(r => r.method === 'POST' && r.url.endsWith('/stops/102/result'));
        assert.ok(post);
        const body = JSON.parse(post.body);
        assert.equal(body.noCargo, true);
        assert.equal(body.items[0].quantity, 0);
        assert.equal(body.items[0].weightKg, 0);
    } finally {
        app.cleanup();
    }
});

test('Call button renders tel: link only for valid phone numbers', async () => {
    const validTrip = makeTrip(31, 'TRIP-000031', {
        stops: [makeStop(101, 'Pickup', 'Kho A', { contactPhone: '+84 909-123-456', cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 5, 50)] })]
    });
    const badTrip = makeTrip(32, 'TRIP-000032', {
        stops: [makeStop(201, 'Pickup', 'Kho B', { contactPhone: 'javascript:alert(1)', cargo: [makeLot(2, 'L2', 'Gạo', 'bao', 5, 50)] })]
    });
    const app = await createAppHarness({ trips: [validTrip, badTrip] });
    try {
        const callA = app.byId.executionDetail.querySelectorAll('a').find(a => a.href.startsWith('tel:'));
        assert.ok(callA);
        assert.equal(callA.href, 'tel:+84909123456');

        app.byId.executionTrip.value = '32';
        await app.byId.executionTrip.onchange();
        await flush();
        const badCall = app.byId.executionDetail.querySelectorAll('a').find(a => a.href.startsWith('tel:') || a.href.startsWith('javascript:'));
        assert.equal(badCall, undefined);
    } finally {
        app.cleanup();
    }
});

// =========================================================================
// 2. Journey Progress Bar & GPS non-interference
// =========================================================================
test('Journey bar reflects backend states, never shows Failed as success, and milestone clicks send 0 POSTs', async () => {
    const failedTrip = makeTrip(31, 'TRIP-000031', {
        status: 'Failed', canWrite: false, canHandover: true,
        stops: [
            makeStop(101, 'Pickup', 'Kho A', { status: 'Completed', completedAt: '2026-12-13T02:00:00Z', cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 10, 200, { collectedQuantity: 10, collectedWeightKg: 200 })] }),
            makeStop(102, 'Delivery', 'Điểm B', { status: 'Pending', cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 10, 200, { collectedQuantity: 10, collectedWeightKg: 200 })] })
        ]
    });
    const app = await createAppHarness({ trips: [failedTrip] });
    try {
        const steps = app.context.window.LogisticsDriverUi.buildJourneySteps(failedTrip);
        assert.equal(steps.find(s => s.id === 'start').state, 'done');
        assert.equal(steps.find(s => s.id === 'stop:101').state, 'done');
        assert.equal(steps.find(s => s.id === 'stop:102').state, 'stopped');
        assert.equal(steps.find(s => s.id === 'handover').state, 'active');
        const endStep = steps.find(s => s.id === 'end');
        assert.equal(endStep.state, 'failed');
        assert.equal(endStep.label, 'Giao thất bại');

        // Normal mid-trip InProgress (pickup done, delivery pending) does NOT prematurely show Bàn giao Kho
        const midTrip = makeTrip(33, 'TRIP-000033', {
            stops: [
                makeStop(301, 'Pickup', 'Kho A', { status: 'Completed', completedAt: '2026-12-13T02:00:00Z', cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 10, 200, { collectedQuantity: 10, collectedWeightKg: 200 })] }),
                makeStop(302, 'Delivery', 'Điểm B', { status: 'Pending', cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 10, 200, { collectedQuantity: 10, collectedWeightKg: 200 })] })
            ]
        });
        const midSteps = app.context.window.LogisticsDriverUi.buildJourneySteps(midTrip);
        assert.equal(midSteps.find(s => s.id === 'handover'), undefined);
        assert.equal(midSteps.find(s => s.id === 'end').state, 'pending');

        // Clicking every step button in DOM sends zero POST requests
        const stepBtns = app.byId.executionDetail.querySelectorAll('button').filter(b => b.dataset.journeyStep === '1');
        assert.ok(stepBtns.length >= 4);
        for (const btn of stepBtns) btn.click();
        assert.equal(app.requests.filter(r => r.method === 'POST').length, 0);
    } finally {
        app.cleanup();
    }
});

test('GPS near-arrival notice NEVER advances progress bar milestone to Đã đến', async () => {
    const trip = makeTrip(31, 'TRIP-000031'); // stop 101 not arrived yet
    const app = await createAppHarness({ trips: [trip] });
    try {
        const stepsBefore = app.context.window.LogisticsDriverUi.buildJourneySteps(trip);
        assert.equal(stepsBefore.find(s => s.id === 'stop:101').sublabel, 'Đang tới');
        assert.ok(app.byId.executionGpsPanel.children.length > 0);
        assert.equal(app.requests.filter(r => r.method === 'POST').length, 0);
        const stepsAfter = app.context.window.LogisticsDriverUi.buildJourneySteps(trip);
        assert.equal(stepsAfter.find(s => s.id === 'stop:101').sublabel, 'Đang tới');
    } finally {
        app.cleanup();
    }
});

// =========================================================================
// 3. One-step photo upload: auto-upload, cancel, limits, partial failure,
//    timeout reconciliation, retry, trip switch / Failed mid-upload
// =========================================================================
test('1-step photo upload: cancel sends 0 requests; limit precheck blocks oversize; auto-upload locks completion and never auto-completes', async () => {
    const trip = makeTrip(31, 'TRIP-000031', {
        stops: [makeStop(101, 'Pickup', 'Kho A', { status: 'InService', arrivedAt: '2026-12-13T01:20:00Z', serviceStartedAt: '2026-12-13T01:25:00Z', cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 10, 200)] })]
    });
    let releaseUpload;
    const app = await createAppHarness({
        trips: [trip],
        fetchHook: (url, opts) => {
            if (opts.method === 'POST' && url.includes('/evidence')) {
                return new Promise(resolve => {
                    releaseUpload = () => resolve({
                        ok: true, status: 200, redirected: false,
                        json: async () => ({ id: 701, name: 'photo1.jpg', contentType: 'image/jpeg', size: 400, hash: 'abc' })
                    });
                });
            }
            return undefined;
        }
    });
    try {
        const fileInput = app.byId.executionDetail.querySelectorAll('input').find(i => i.type === 'file');
        const submitBtn = app.byId.executionDetail.querySelectorAll('button').find(b => b.textContent === 'Hoàn tất lấy hàng');
        assert.ok(fileInput);
        assert.ok(submitBtn);

        // Cancel picker -> 0 requests
        fileInput.files = [];
        fileInput.onchange();
        await flush();
        assert.equal(app.requests.filter(r => r.url.includes('/evidence')).length, 0);

        // Exceeds maxFileBytes (1000 in test limits) -> precheck rejects without POST
        fileInput.files = [{ name: 'huge.jpg', size: 5000, type: 'image/jpeg' }];
        fileInput.onchange();
        await flush();
        assert.equal(app.requests.filter(r => r.url.includes('/evidence')).length, 0);
        assert.match(app.byId.executionDetail.allText(), /vượt quá/i);

        // Invalid MIME -> precheck rejects without POST
        fileInput.files = [{ name: 'doc.pdf', size: 300, type: 'application/pdf' }];
        fileInput.onchange();
        await flush();
        assert.equal(app.requests.filter(r => r.url.includes('/evidence')).length, 0);

        // Valid photo -> auto-uploads immediately & locks submit button while in-flight
        fileInput.files = [{ name: 'photo1.jpg', size: 400, type: 'image/jpeg' }];
        fileInput.onchange();
        await flush();
        assert.equal(app.requests.filter(r => r.url.includes('/evidence')).length, 1);
        assert.equal(submitBtn.disabled, true);

        // Finish upload -> saved card shown, submit unlocked, ZERO result POST sent, NO delete button for saved photo
        releaseUpload();
        await flush();
        await flush();
        assert.equal(submitBtn.disabled, false);
        assert.equal(app.requests.filter(r => r.url.endsWith('/result')).length, 0);
        const savedCards = app.byId.executionDetail.querySelectorAll('.photo-card-saved');
        assert.equal(savedCards.length, 1);
        assert.match(savedCards[0].allText(), /photo1\.jpg/);
        assert.equal(savedCards[0].querySelectorAll('button').length, 0);
    } finally {
        app.cleanup();
    }
});

test('Partial upload failure keeps saved photos and retries ONLY the failed photo', async () => {
    const trip = makeTrip(31, 'TRIP-000031', {
        stops: [makeStop(101, 'Pickup', 'Kho A', { status: 'InService', arrivedAt: '2026-12-13T01:20:00Z', serviceStartedAt: '2026-12-13T01:25:00Z', cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 10, 200)] })]
    });
    let secondAttempts = 0;
    const uploadedNames = [];
    const app = await createAppHarness({
        trips: [trip],
        fetchHook: (url, opts, state) => {
            if (opts.method === 'POST' && url.includes('/evidence')) {
                const file = opts.body.get('file');
                uploadedNames.push(file.name);
                if (file.name === 'b.jpg' && ++secondAttempts === 1) {
                    return Promise.resolve({ ok: false, status: 400, redirected: false, json: async () => ({ message: 'Ảnh hỏng định dạng.' }) });
                }
                const saved = { id: 800 + uploadedNames.length, name: file.name, contentType: 'image/jpeg', size: file.size, hash: 'h-' + file.name };
                state.trips[0].stops[0].evidence.push(saved);
                return Promise.resolve({ ok: true, status: 200, redirected: false, json: async () => saved });
            }
            return undefined;
        }
    });
    try {
        const fileInput = app.byId.executionDetail.querySelectorAll('input').find(i => i.type === 'file');
        fileInput.files = [
            { name: 'a.jpg', size: 300, type: 'image/jpeg' },
            { name: 'b.jpg', size: 350, type: 'image/jpeg' }
        ];
        fileInput.onchange();
        await flush();
        await flush();

        // a.jpg stayed saved; b.jpg shows error & Retry button
        assert.equal(trip.stops[0].evidence.length, 1);
        assert.equal(trip.stops[0].evidence[0].name, 'a.jpg');
        const retryBtn = app.byId.executionDetail.querySelectorAll('button').find(b => b.textContent === 'Thử lại');
        assert.ok(retryBtn);

        // Retry uploads ONLY b.jpg (NOT a.jpg again!)
        await retryBtn.click();
        await flush();
        await flush();
        assert.deepEqual(uploadedNames, ['a.jpg', 'b.jpg', 'b.jpg']);
        assert.equal(trip.stops[0].evidence.length, 2);
    } finally {
        app.cleanup();
    }
});

test('Upload timeout after backend commit reconciles backend evidence and avoids duplicate upload', async () => {
    const trip = makeTrip(31, 'TRIP-000031', {
        stops: [makeStop(101, 'Pickup', 'Kho A', { status: 'InService', arrivedAt: '2026-12-13T01:20:00Z', serviceStartedAt: '2026-12-13T01:25:00Z', cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 10, 200)] })]
    });
    const app = await createAppHarness({
        trips: [trip],
        fetchHook: (url, opts, state) => {
            if (opts.method === 'POST' && url.includes('/evidence')) {
                const file = opts.body.get('file');
                // Backend actually commits, then network response drops!
                state.trips[0].stops[0].evidence.push({ id: 901, name: file.name, contentType: 'image/jpeg', size: file.size, hash: 'h-commit' });
                return Promise.reject(new TypeError('network timeout after commit'));
            }
            return undefined;
        }
    });
    try {
        const fileInput = app.byId.executionDetail.querySelectorAll('input').find(i => i.type === 'file');
        fileInput.files = [{ name: 'committed.jpg', size: 420, type: 'image/jpeg' }];
        fileInput.onchange();
        await flush();
        await flush();
        await flush();

        // Reconcile read GET /execution/31 and recognized committed.jpg as saved -> NO Retry button, only 1 POST!
        assert.equal(app.requests.filter(r => r.method === 'POST' && r.url.includes('/evidence')).length, 1);
        assert.equal(app.byId.executionDetail.querySelectorAll('button').find(b => b.textContent === 'Thử lại'), undefined);
        assert.match(app.byId.executionDetail.allText(), /đã được lưu trên máy chủ/i);
    } finally {
        app.cleanup();
    }
});

test('Switching trip or receiving Failed mid-upload drops late upload response cleanly', async () => {
    const tripA = makeTrip(31, 'TRIP-000031', {
        stops: [makeStop(101, 'Pickup', 'Kho A', { status: 'InService', arrivedAt: '2026-12-13T01:20:00Z', serviceStartedAt: '2026-12-13T01:25:00Z', cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 10, 200)] })]
    });
    const tripB = makeTrip(32, 'TRIP-000032', {
        stops: [makeStop(201, 'Pickup', 'Kho B', { status: 'InService', arrivedAt: '2026-12-13T01:20:00Z', serviceStartedAt: '2026-12-13T01:25:00Z', cargo: [makeLot(2, 'L2', 'Nếp', 'bao', 8, 160)] })]
    });
    let resolveLateUpload;
    const app = await createAppHarness({
        trips: [tripA, tripB],
        fetchHook: (url, opts) => {
            if (opts.method === 'POST' && url.includes('/evidence')) {
                return new Promise(resolve => {
                    resolveLateUpload = () => resolve({
                        ok: true, status: 200, redirected: false,
                        json: async () => ({ id: 999, name: 'late-from-A.jpg', contentType: 'image/jpeg', size: 300, hash: 'h' })
                    });
                });
            }
            return undefined;
        }
    });
    try {
        const fileInput = app.byId.executionDetail.querySelectorAll('input').find(i => i.type === 'file');
        fileInput.files = [{ name: 'late-from-A.jpg', size: 300, type: 'image/jpeg' }];
        fileInput.onchange();
        await flush();

        // Switch to Trip B before upload resolves
        app.byId.executionTrip.value = '32';
        await app.byId.executionTrip.onchange();
        await flush();

        // Resolve late upload from Trip A
        resolveLateUpload();
        await flush();
        await flush();

        // Trip B MUST NOT receive Trip A's photo!
        assert.equal(tripB.stops[0].evidence.length, 0);
        assert.ok(!app.byId.executionDetail.allText().includes('late-from-A.jpg'));
    } finally {
        app.cleanup();
    }
});

// =========================================================================
// 4. Incident context sync via progress bus, draft isolation, status notices,
//    creator identity, history search/filter, and client hash navigation
// =========================================================================
test('Incident form syncs automatically via progress bus after start, switch, and Failed poll; isolates drafts', async () => {
    const tripA = makeTrip(31, 'TRIP-000031', { status: 'Assigned', canStart: true, departedAt: null });
    const tripB = makeTrip(32, 'TRIP-000032', {
        status: 'InProgress', canWrite: true,
        stops: [makeStop(201, 'Pickup', 'Điểm riêng của chuyến B', { cargo: [makeLot(2, 'L2', 'Nếp', 'bao', 5, 100)] })]
    });
    const app = await createAppHarness({ trips: [tripA, tripB] });
    try {
        // Select Assigned tripA explicitly (reload prefers InProgress tripB by default)
        app.byId.executionTrip.value = '31';
        await app.byId.executionTrip.onchange();
        await flush();

        // tripA is Assigned -> status-specific notice (NOT generic)
        assert.match(app.byId.incidentForm.allText(), /chờ khởi hành.*chưa đủ điều kiện/i);
        assert.equal(app.byId.incidentForm.querySelector('form'), null);

        // Start tripA -> progress bus updates incident form immediately without select change!
        const startBtn = app.byId.executionDetail.querySelectorAll('button').find(b => b.textContent === 'Khởi hành');
        await startBtn.click();
        await flush();
        assert.ok(app.byId.incidentForm.querySelector('form'));
        assert.match(app.byId.incidentForm.allText(), /TRIP-000031/);

        // Type dirty draft for tripA
        const descA = app.byId.incidentForm.querySelector('textarea');
        descA.value = 'Bản nháp riêng cho chuyến 31';
        descA.oninput();

        // Switch to tripB -> draft does NOT leak into tripB, explicit notice shown, stops belong ONLY to tripB
        app.byId.executionTrip.value = '32';
        await app.byId.executionTrip.onchange();
        await flush();
        const descB = app.byId.incidentForm.querySelector('textarea');
        assert.equal(descB.value, '');
        assert.match(app.byId.incidentForm.allText(), /TRIP-000031.*lưu tách riêng/);
        const stopOpts = app.byId.incidentForm.querySelectorAll('select')[1].options.map(o => o.textContent);
        assert.ok(stopOpts.some(t => t.includes('Điểm riêng của chuyến B')));
        assert.ok(!stopOpts.some(t => t.includes('Điểm lấy 1')));

        // Switch back to tripA -> tripA draft is preserved intact
        app.byId.executionTrip.value = '31';
        await app.byId.executionTrip.onchange();
        await flush();
        assert.equal(app.byId.incidentForm.querySelector('textarea').value, 'Bản nháp riêng cho chuyến 31');

        // Admin terminates tripA to Failed -> poll fires -> incident form immediately switches to ended notice
        tripA.status = 'Failed';
        tripA.canWrite = false;
        await app.tick(5000);
        await flush();
        assert.equal(app.byId.incidentForm.querySelector('form'), null);
        assert.match(app.byId.incidentForm.allText(), /đã kết thúc.*Giao thất bại/i);
    } finally {
        app.cleanup();
    }
});

test('Incident creator formatting distinguishes self, Admin, other Driver, missing info, and never uses driverName for Admin', async () => {
    const reports = [
        { id: 1, tripId: 31, tripCode: 'TRIP-000031', driverName: 'Trần Văn Lái', createdByAccountId: 31, createdByRole: 'Driver', type: 'TRAFFIC', status: 'Open', description: 'Kẹt xe <img src=x onerror=alert(1)>', reportedAt: '2026-12-13T02:00:00Z', rowVersion: 1, updates: [], attachments: [] },
        { id: 2, tripId: 31, tripCode: 'TRIP-000031', driverName: 'Trần Văn Lái', createdByAccountId: 2, createdByRole: 'Admin', type: 'VEHICLE_BREAKDOWN', status: 'Resolved', description: 'Admin tạo hộ', resolution: 'Đã đổi xe', reportedAt: '2026-12-13T01:00:00Z', rowVersion: 2, updates: [], attachments: [] },
        { id: 3, tripId: 32, tripCode: 'TRIP-000032', driverName: 'Trần Văn Lái', createdByAccountId: 99, createdByRole: 'Driver', type: 'OTHER', status: 'InProgress', description: 'Tài xế khác', reportedAt: '2026-12-13T00:30:00Z', rowVersion: 1, updates: [], attachments: [] },
        { id: 4, tripId: 32, tripCode: 'TRIP-000032', driverName: 'Trần Văn Lái', createdByAccountId: null, createdByRole: null, type: 'OTHER', status: 'Open', description: 'Thiếu dữ liệu người tạo', reportedAt: '2026-12-13T00:00:00Z', rowVersion: 1, updates: [], attachments: [] }
    ];
    const app = await createAppHarness({ trips: [makeTrip(31, 'TRIP-000031')], incidents: reports });
    try {
        const ui = app.context.window.LogisticsDriverUi;
        const idSelf = { accountId: '31', username: 'driver.lai', fullName: 'Trần Văn Lái' };
        assert.equal(ui.formatIncidentCreator(reports[0], idSelf), 'Bạn (Trần Văn Lái)');
        assert.equal(ui.formatIncidentCreator(reports[1], idSelf), 'Admin · tài khoản #2');
        assert.ok(!ui.formatIncidentCreator(reports[1], idSelf).includes('Trần Văn Lái'));
        assert.equal(ui.formatIncidentCreator(reports[2], idSelf), 'Tài xế · tài khoản #99');
        assert.equal(ui.formatIncidentCreator(reports[3], idSelf), 'Chưa rõ người tạo');

        // Default cards are collapsed (<details open === false>)
        const toggles = app.byId.incidentList.querySelectorAll('details');
        assert.equal(toggles.length, 4);
        assert.ok(toggles.every(d => d.open === false));

        // Search & status filter work cleanly over existing data without new API calls
        const getCountBefore = app.requests.filter(r => r.url.includes('/incidents')).length;
        const statusSel = app.byId.incidentList.querySelectorAll('select')[0];
        statusSel.value = 'Resolved';
        statusSel.onchange();
        assert.equal(app.byId.incidentList.querySelectorAll('article').length, 1);
        assert.equal(app.requests.filter(r => r.url.includes('/incidents')).length, getCountBefore);

        // Overview shows open incident hint for active trip (report #1 is Open on trip 31)
        assert.equal(app.byId.executionIncidentHint.hidden, false);
        assert.match(app.byId.executionIncidentHint.textContent, /1 sự cố đang mở/);
    } finally {
        app.cleanup();
    }
});

test('Client-side navigation switches Overview <-> Incidents with hash/back/shortcut and _Layout links from Profile/Schedule work without server routes', async () => {
    const app = await createAppHarness({ trips: [makeTrip(31, 'TRIP-000031')] });
    try {
        // Default: Overview visible, Incidents hidden
        assert.equal(app.byId.overviewWorkspace.hidden, false);
        assert.equal(app.byId.incidentSection.hidden, true);
        assert.equal(app.overviewNav.classList.contains('is-active'), true);
        assert.equal(app.incidentNav.classList.contains('is-active'), false);

        // Click shortcut button "Báo cáo sự cố cho TRIP-000031"
        assert.match(app.byId.executionIncidentShortcut.textContent, /TRIP-000031/);
        app.byId.executionIncidentShortcut.click();
        assert.equal(app.byId.overviewWorkspace.hidden, true);
        assert.equal(app.byId.incidentSection.hidden, false);
        assert.equal(app.locationObj.hash, '#bao-cao-su-co');
        assert.equal(app.incidentNav.classList.contains('is-active'), true);
        assert.equal(app.topTitle.textContent, 'Báo cáo sự cố');

        // Browser Back returns cleanly to Overview
        app.context.history.back();
        assert.equal(app.byId.overviewWorkspace.hidden, false);
        assert.equal(app.byId.incidentSection.hidden, true);
        assert.equal(app.overviewNav.classList.contains('is-active'), true);

        // Verify _Layout.cshtml menu link uses asp-controller="Home" asp-action="Overview" asp-fragment="bao-cao-su-co"
        const layout = fs.readFileSync(path.resolve(__dirname, '../../../src/Frontend/Logistics.Driver.Web/Views/Shared/_Layout.cshtml'), 'utf8');
        assert.match(layout, /asp-controller="Home"\s+asp-action="Overview"\s+asp-fragment="bao-cao-su-co"/);
        // Verify HomeController was NOT modified to add new incident routes
        const homeCtrl = fs.readFileSync(path.resolve(__dirname, '../../../src/Frontend/Logistics.Driver.Web/Controllers/HomeController.cs'), 'utf8');
        assert.ok(!/Incident/i.test(homeCtrl));
    } finally {
        app.cleanup();
    }
});

test('Incident API 409/403 status rejection reloads progress and never auto-switches trip to resubmit', async () => {
    const tripA = makeTrip(31, 'TRIP-000031');
    const tripB = makeTrip(32, 'TRIP-000032');
    let postCount = 0;
    const app = await createAppHarness({
        trips: [tripA, tripB],
        fetchHook: (url, opts) => {
            if (opts.method === 'POST' && url.endsWith('/driver-data/incidents')) {
                postCount++;
                tripA.status = 'Failed';
                tripA.canWrite = false;
                return Promise.resolve({
                    ok: false, status: 409, redirected: false,
                    json: async () => ({ message: 'Chỉ báo sự cố cho chuyến đang thực hiện và có tài xế hiện tại.' })
                });
            }
            return undefined;
        }
    });
    try {
        const form = app.byId.incidentForm.querySelector('form');
        const desc = form.querySelector('textarea');
        desc.value = 'Sự cố thử nghiệm';
        desc.oninput();
        await form.onsubmit({ preventDefault() {} });
        await flush();
        await flush();

        // Only 1 POST sent, never auto-resubmitted to tripB, progress reloaded to Failed
        assert.equal(postCount, 1);
        assert.equal(app.byId.incidentForm.querySelector('form'), null);
        assert.match(app.byId.incidentForm.allText(), /Giao thất bại/);
    } finally {
        app.cleanup();
    }
});

test('Receiving Failed mid-upload drops late stop photo response and removes upload form', async () => {
    const trip = makeTrip(31, 'TRIP-000031', {
        stops: [makeStop(101, 'Pickup', 'Kho A', { status: 'InService', arrivedAt: '2026-12-13T01:20:00Z', serviceStartedAt: '2026-12-13T01:25:00Z', cargo: [makeLot(1, 'L1', 'Gạo', 'bao', 10, 200)] })]
    });
    let resolveLateUpload;
    const app = await createAppHarness({
        trips: [trip],
        fetchHook: (url, opts) => {
            if (opts.method === 'POST' && url.includes('/evidence')) {
                return new Promise(resolve => {
                    resolveLateUpload = () => resolve({
                        ok: true, status: 200, redirected: false,
                        json: async () => ({ id: 998, name: 'late-before-failed.jpg', contentType: 'image/jpeg', size: 300, hash: 'h' })
                    });
                });
            }
            return undefined;
        }
    });
    try {
        const fileInput = app.byId.executionDetail.querySelectorAll('input').find(i => i.type === 'file');
        fileInput.files = [{ name: 'late-before-failed.jpg', size: 300, type: 'image/jpeg' }];
        fileInput.onchange();
        await flush();

        // Admin terminates trip to Failed while upload is in-flight
        trip.status = 'Failed';
        trip.canWrite = false;
        await app.tick(5000);
        await flush();

        // Resolve late upload -> must be ignored and NOT attached
        resolveLateUpload();
        await flush();
        await flush();
        assert.ok(!app.byId.executionDetail.allText().includes('late-before-failed.jpg'));
        assert.equal(app.byId.executionDetail.querySelectorAll('input').filter(i => i.type === 'file').length, 0);
    } finally {
        app.cleanup();
    }
});

test('Existing incident 1-step photo upload auto-uploads without separate upload button and preserves update draft', async () => {
    const existing = [
        { id: 71, tripId: 31, tripCode: 'TRIP-000031', driverName: 'Trần Văn Lái', createdByAccountId: 31, createdByRole: 'Driver', type: 'TRAFFIC', status: 'Open', description: 'Kẹt xe', reportedAt: '2026-12-13T02:00:00Z', rowVersion: 1, updates: [], attachments: [] }
    ];
    const app = await createAppHarness({ trips: [makeTrip(31, 'TRIP-000031')], incidents: existing });
    try {
        const card = app.byId.incidentList.querySelector('article');
        const noteInput = card.querySelector('textarea');
        noteInput.value = 'Ghi chú bổ sung đang nhập';
        noteInput.oninput();

        const fileInput = card.querySelectorAll('input').find(i => i.type === 'file');
        assert.ok(fileInput);
        // No legacy separate "Tải ảnh lên" button!
        assert.equal(card.querySelectorAll('button').find(b => b.textContent === 'Tải ảnh lên'), undefined);

        fileInput.files = [{ name: 'incident-photo.jpg', size: 400, type: 'image/jpeg' }];
        fileInput.onchange();
        await flush();
        await flush();

        assert.equal(app.requests.filter(r => r.method === 'POST' && r.url.endsWith('/incidents/71/attachments')).length, 1);
        assert.equal(card.querySelectorAll('.photo-card-saved').length, 1);
        assert.equal(card.querySelector('textarea').value, 'Ghi chú bổ sung đang nhập');
    } finally {
        app.cleanup();
    }
});

test('Driver UI scripts never use innerHTML or insertAdjacentHTML for untrusted rendering', () => {
    for (const file of ['driver-ui-shared.js', 'driver-execution.js', 'driver-gps-panel.js', 'driver-incidents.js']) {
        const src = loadScript(file);
        assert.equal(/innerHTML|outerHTML|insertAdjacentHTML|document\.write/.test(src), false, `${file} must not use unsafe HTML injection`);
    }
});

test('Original GPS panel stays intact: switches to Simulated and respects backend segment availability', async () => {
    const trip = makeTrip(31, 'TRIP-000031');
    const app = await createAppHarness({ trips: [trip] });
    try {
        const panelRoot = app.byId.executionGpsPanel;
        const sourceSelect = panelRoot.querySelectorAll('select')[0];
        const playBtn = panelRoot.querySelectorAll('button').find(b => b.textContent === 'Chạy đoạn hiện tại');
        assert.ok(sourceSelect);
        assert.ok(playBtn);

        sourceSelect.value = 'Simulated';
        sourceSelect.onchange();
        const confirmBox = panelRoot.querySelectorAll('input').find(i => i.type === 'checkbox');
        confirmBox.checked = true;
        await playBtn.click();
        await flush();
        assert.equal(sourceSelect.value, 'Simulated');
        assert.match(panelRoot.allText(), /Đang chạy/);

        app.state.journey = { enabled: true, canSend: true, blockedReason: 'Cần xác nhận đã về Kho trước khi chạy đoạn từ Kho.', basis: 'plan-2', segment: null };
        await app.byId.executionRefresh.click();
        await flush();
        assert.equal(playBtn.disabled, true);
        assert.match(panelRoot.allText(), /Cần xác nhận đã về Kho trước khi chạy đoạn từ Kho/);
    } finally {
        app.cleanup();
    }
});

test('GPS proximity popup appears <=100m, glows arrival button, calls native hook, transitions at <=25m, and clears outside/stop', async () => {
    const { createBridge } = require('../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-bridge.js');
    const trip = makeTrip(31, 'TRIP-000031');
    const app = await createAppHarness({
        trips: [trip],
        fetchHook: (url, opts) => {
            if (opts.method === 'POST' && url.endsWith('/driver-data/gps/location')) {
                return {
                    ok: true,
                    status: 200,
                    redirected: false,
                    json: async () => ({ recordedAt: new Date(1000000).toISOString(), isSimulated: false })
                };
            }
            return undefined;
        }
    });
    try {
        // Mimic real browser NodeList (iterable + forEach + length, no Array methods like .find/.filter/.map).
        const rawQsa = app.byId.executionDetail.querySelectorAll.bind(app.byId.executionDetail);
        app.byId.executionDetail.querySelectorAll = sel => {
            const items = rawQsa(sel);
            const nodeList = {
                length: items.length,
                forEach: (cb, thisArg) => items.forEach(cb, thisArg),
                [Symbol.iterator]: () => items[Symbol.iterator]()
            };
            items.forEach((item, idx) => { nodeList[idx] = item; });
            return nodeList;
        };

        const nativeAlerts = [];
        const bridge = createBridge({
            window: app.context.window,
            document: app.context.document,
            navigator: app.context.navigator,
            storage: makeStorage(),
            nativeBridge: {
                notifications: {
                    showProximityAlert(payload) {
                        nativeAlerts.push(payload);
                    }
                }
            }
        });
        app.context.window.LogisticsDriverBridge = bridge;
        app.context.LogisticsDriverBridge = bridge;

        let watchCb = null;
        app.context.navigator.geolocation = {
            watchPosition: cb => { watchCb = cb; return 11; },
            getCurrentPosition: () => {},
            clearWatch: () => {}
        };

        const panelRoot = app.byId.executionGpsPanel;
        const playBtn = panelRoot.querySelectorAll('button').find(b => b.textContent === 'Chạy đoạn hiện tại');
        const stopBtn = panelRoot.querySelectorAll('button').find(b => b.textContent === 'Dừng');
        await playBtn.click();
        await flush();
        assert.ok(typeof watchCb === 'function');

        const arriveBtn = Array.from(app.byId.executionDetail.querySelectorAll('button')).find(b => b.textContent === 'Đã đến');
        assert.ok(arriveBtn);

        // ~55m from (10.81, 106.71) -> near zone popup + glow + 1 native alert + GPS upload still succeeds, ZERO stop POSTs
        watchCb({ timestamp: app.context.Date.now(), coords: { latitude: 10.8095, longitude: 106.71, accuracy: 10 } });
        await app.tick(1000);
        await flush();
        const popup = app.byId.overviewWorkspace.querySelector('.exec-proximity-popup');
        assert.ok(popup);
        assert.equal(popup.hidden, false);
        assert.match(popup.allText(), /Còn khoảng \d+ m nữa tới nơi/);
        assert.equal(arriveBtn.classList.contains('exec-arrival-glow'), true);
        assert.equal(arriveBtn.classList.contains('exec-arrival-ready'), false);
        assert.equal(nativeAlerts.length, 1);
        assert.equal(nativeAlerts[0].arrivedZone, false);
        assert.equal(app.requests.filter(r => r.method === 'POST' && r.url.endsWith('/driver-data/gps/location')).length, 1);
        assert.equal(app.requests.filter(r => r.method === 'POST' && r.url.includes('/stops/')).length, 0);

        // ~11m from (10.81, 106.71) -> arrived zone popup + ready glow + 2nd native alert
        watchCb({ timestamp: app.context.Date.now(), coords: { latitude: 10.8099, longitude: 106.71, accuracy: 8 } });
        await flush();
        assert.equal(popup.hidden, false);
        assert.match(popup.allText(), /Bạn đã tới nơi/);
        assert.equal(arriveBtn.classList.contains('exec-arrival-glow'), true);
        assert.equal(arriveBtn.classList.contains('exec-arrival-ready'), true);
        assert.equal(nativeAlerts.length, 2);
        assert.equal(nativeAlerts[1].arrivedZone, true);
        assert.equal(app.requests.filter(r => r.method === 'POST' && r.url.includes('/stops/')).length, 0);

        // ~222m away -> popup hides and glow clears
        watchCb({ timestamp: app.context.Date.now(), coords: { latitude: 10.808, longitude: 106.71, accuracy: 10 } });
        await flush();
        assert.equal(popup.hidden, true);
        assert.equal(arriveBtn.classList.contains('exec-arrival-glow'), false);
        assert.equal(arriveBtn.classList.contains('exec-arrival-ready'), false);

        // Re-enter ~55m then stop GPS -> popup hides and glow clears
        watchCb({ timestamp: app.context.Date.now(), coords: { latitude: 10.8095, longitude: 106.71, accuracy: 10 } });
        await flush();
        assert.equal(popup.hidden, false);
        stopBtn.click();
        await flush();
        assert.equal(popup.hidden, true);
        assert.equal(arriveBtn.classList.contains('exec-arrival-glow'), false);
        assert.equal(arriveBtn.classList.contains('exec-arrival-ready'), false);
    } finally {
        app.cleanup();
    }
});
