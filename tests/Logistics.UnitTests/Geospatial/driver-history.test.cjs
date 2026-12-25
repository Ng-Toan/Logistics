const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const path = require("node:path");

const {
    createHistoryController,
    renderHistoryList
} = require("../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-history.js");

class MockClassList {
    constructor(el) { this.el = el; }
    _set() { return new Set(String(this.el.className || "").split(/\s+/).filter(Boolean)); }
    toggle(c, force) {
        const s = this._set();
        const on = force !== undefined ? !!force : !s.has(c);
        if (on) s.add(c); else s.delete(c);
        this.el.className = [...s].join(" ");
        return on;
    }
    contains(c) { return this._set().has(c); }
}

class MockElement {
    constructor(tag) {
        this.tag = String(tag).toLowerCase();
        this.tagName = this.tag.toUpperCase();
        this.children = [];
        this.attributes = {};
        this.dataset = {};
        this.className = "";
        this.classList = new MockClassList(this);
        this.textContent = "";
        this._value = "";
        this.hidden = false;
        this.disabled = false;
        this.id = "";
        this.href = "";
        this.events = {};
        this.parentElement = null;
    }
    get value() { return this._value; }
    set value(v) { this._value = String(v ?? ""); }
    get options() { return this.children.filter(c => c.tag === "option"); }
    setAttribute(k, v) { this.attributes[k] = String(v); if (k === "id") this.id = String(v); }
    removeAttribute(k) { delete this.attributes[k]; }
    append(...nodes) {
        for (const n of nodes) {
            if (!n) continue;
            n.parentElement = this;
            this.children.push(n);
            if (this.tag === "select" && !this.value && n.tag === "option") this.value = n.value;
        }
    }
    appendChild(node) { this.append(node); return node; }
    replaceChildren(...nodes) { this.children = []; this.append(...nodes); }
    addEventListener(name, fn) { (this.events[name] ||= []).push(fn); }
    click() { this.onclick?.({ preventDefault() {} }); for (const fn of this.events.click || []) fn(); }
    querySelectorAll(sel) {
        const out = [];
        const walk = n => {
            for (const c of n.children) {
                if (c.tag === sel) out.push(c);
                walk(c);
            }
        };
        walk(this);
        return out;
    }
    querySelector(sel) { return this.querySelectorAll(sel)[0] || null; }
    allText() {
        const parts = [];
        const walk = n => {
            if (n.textContent) parts.push(n.textContent);
            for (const c of n.children) walk(c);
        };
        walk(this);
        return parts.join(" ");
    }
}

function makeDeferred() {
    let resolve, reject;
    const promise = new Promise((res, rej) => { resolve = res; reject = rej; });
    return { promise, resolve, reject };
}

const jsRoot = path.resolve(__dirname, "../../../src/Frontend/Logistics.Driver.Web/wwwroot/js");
const flush = () => new Promise(r => setTimeout(r, 0));

test("history controller discards out-of-order filter responses", async () => {
    const queue = [];
    const seen = [];
    const controller = createHistoryController({
        fetchHistory(query) {
            const d = makeDeferred();
            queue.push({ query, d });
            return d.promise;
        },
        onStateChange(st) {
            if (!st.loading && st.items.length) seen.push(st.items[0].tripCode);
        }
    });

    const p1 = controller.load({ status: "ALL", page: 1 });
    const p2 = controller.load({ status: "COMPLETED", page: 2 });
    assert.equal(queue.length, 2);

    queue[1].d.resolve({
        items: [{ tripId: 2, tripCode: "TRIP-NEW" }],
        total: 1, page: 2, pageSize: 20,
        effectiveFromDate: "2026-09-28", effectiveToDate: "2026-12-26", effectiveStatus: "COMPLETED"
    });
    assert.equal(await p2, true);

    queue[0].d.resolve({
        items: [{ tripId: 1, tripCode: "TRIP-STALE" }],
        total: 1, page: 1, pageSize: 20,
        effectiveFromDate: "2026-09-28", effectiveToDate: "2026-12-26", effectiveStatus: "ALL"
    });
    assert.equal(await p1, false);

    assert.deepEqual(seen, ["TRIP-NEW"]);
    assert.equal(controller.getState().effectiveStatus, "COMPLETED");
});

test("renderHistoryList renders stops, evidence, outcome, and triggers modal callback", () => {
    const doc = { createElement: tag => new MockElement(tag) };
    const container = new MockElement("div");
    const clicked = [];

    renderHistoryList(container, [
        {
            tripId: 77,
            tripCode: "TRIP-000077",
            customer: "Công ty A",
            status: "Completed",
            deliveryOutcome: "Partial",
            plannedStartAt: "2026-12-20T01:00:00Z",
            completedStopCount: 1,
            totalStopCount: 2,
            firstPickupAddress: "Kho lấy 1",
            lastDeliveryAddress: "Kho giao 2",
            evidenceCount: 3
        }
    ], doc, item => clicked.push(item.tripId));

    const text = container.allText();
    assert.match(text, /TRIP-000077/);
    assert.match(text, /Đã hoàn thành/);
    assert.match(text, /Giao một phần/);
    assert.match(text, /1\/2/);
    assert.match(text, /Ảnh bằng chứng: 3/);
    assert.match(text, /Kho lấy 1 → Kho giao 2/);
    container.children[0].click();
    assert.deepEqual(clicked, [77]);
});

test("renderTripReadOnly is pure: zero mutation buttons, zero GPS calls, zero event-bus emissions", () => {
    const context = {
        document: { createElement: tag => new MockElement(tag), querySelectorAll: () => [] },
        Date,
        URL
    };
    context.globalThis = context;
    vm.createContext(context);
    vm.runInContext(fs.readFileSync(path.join(jsRoot, "driver-ui-shared.js"), "utf8"), context);

    const busEvents = [];
    context.LogisticsDriverUi.bus.subscribeProgress(evt => busEvents.push(evt));

    const view = context.LogisticsDriverUi.renderTripReadOnly({
        tripId: 50,
        tripCode: "TRIP-000050",
        customer: "Khách cũ",
        status: "Completed",
        deliveryOutcome: "Full",
        plannedStartAt: "2026-10-01T01:00:00Z",
        plannedCompletionAt: "2026-10-01T06:00:00Z",
        departedAt: "2026-10-01T01:05:00Z",
        customerCompletedAt: "2026-10-01T05:30:00Z",
        workCompletedAt: "2026-10-01T06:00:00Z",
        stops: [{
            id: 1, kind: "Pickup", status: "Completed", address: "Kho A",
            contactName: "A", contactPhone: "0901234567", latitude: 10.8, longitude: 106.7,
            cargo: [{ id: 10, name: "Hàng 1", code: "C1", unit: "thùng", expectedQuantity: 5, expectedWeightKg: 50, collectedQuantity: 5, deliveredQuantity: 5, actualQuantity: 5, actualWeightKg: 50 }],
            evidence: [{ id: 90, name: "a.jpg", size: 200 }]
        }],
        handover: {
            id: 3, status: "Confirmed", recordedSource: "DRIVER",
            items: [{ cargoLotId: 10, quantity: 1, reason: "thừa" }],
            evidence: []
        },
        depotReturn: { address: "Kho CTY", latitude: 10.85, longitude: 106.76 }
    });

    assert.equal(view.querySelectorAll("button").length, 0);
    assert.equal(busEvents.length, 0);
    assert.match(view.allText(), /Chỉ xem/);
    assert.match(view.allText(), /Hàng 1 \(C1\)/);
    assert.match(view.allText(), /Giao đủ/);
});

test("Overview deep-link fetches historical trip preserving active GPS binding and handles 404 without fallback", async () => {
    async function runDeepLink(tripId, fetchOverride) {
        const execMarker = new MockElement("div"); execMarker.dataset.execution = "";
        const select = new MockElement("select"); select.id = "executionTrip";
        const detail = new MockElement("div"); detail.id = "executionDetail";
        const message = new MockElement("span"); message.id = "executionMessage";
        const gpsLabel = new MockElement("p"); gpsLabel.id = "executionGps";
        const gpsPanelEl = new MockElement("div"); gpsPanelEl.id = "executionGpsPanel";
        const csrf = new MockElement("input"); csrf.attributes.name = "__RequestVerificationToken"; csrf.value = "tok";
        const byId = { executionTrip: select, executionDetail: detail, executionMessage: message, executionGps: gpsLabel, executionGpsPanel: gpsPanelEl };

        const gpsBindings = [];
        const activeTrip = {
            tripId: 31, tripCode: "TRIP-ACTIVE", customer: "A", status: "InProgress",
            rowVersion: 1, canWrite: true, canStart: false, canHandover: false, stops: []
        };
        const historicalTrip = {
            tripId: 99, tripCode: "TRIP-OLD-99", customer: "B", status: "Completed",
            rowVersion: 4, canWrite: false, canStart: false, canHandover: false, deliveryOutcome: "Full", stops: []
        };

        const context = {
            document: {
                hidden: false,
                title: "Tổng quan",
                createElement: tag => new MockElement(tag),
                getElementById: id => byId[id] || null,
                querySelector: sel => sel === "[data-execution]" ? execMarker : (sel.includes("__RequestVerificationToken") ? csrf : null),
                querySelectorAll: () => [],
                addEventListener: () => {}
            },
            window: {
                addEventListener: () => {},
                dispatchEvent: () => {},
                LogisticsGpsPanel: class {
                    setProgress(p) { gpsBindings.push(p?.tripId ?? null); }
                    dispose() { gpsBindings.push("DISPOSE"); }
                }
            },
            location: { href: `https://localhost/Home/Overview?tripId=${tripId}`, search: `?tripId=${tripId}`, hash: "" },
            history: { pushState: () => {} },
            AbortController,
            AbortSignal,
            DOMException,
            URL,
            URLSearchParams,
            Date,
            setTimeout,
            clearTimeout,
            setInterval: () => 1,
            clearInterval: () => {},
            fetch: async url => {
                const u = String(url);
                if (fetchOverride) {
                    const res = fetchOverride(u);
                    if (res) return res;
                }
                const ok = data => ({ ok: true, status: 200, redirected: false, json: async () => structuredClone(data) });
                if (u.endsWith("/execution/limits")) return ok({ maxFiles: 10, maxFileBytes: 5000000, maxTotalBytes: 10000000 });
                if (u.endsWith("/driver-data/execution")) return ok([activeTrip]);
                if (u.endsWith("/driver-data/execution/99")) return ok(historicalTrip);
                return { ok: false, status: 404, redirected: false, json: async () => ({ message: "Không tìm thấy chuyến." }) };
            }
        };
        context.globalThis = context;
        vm.createContext(context);
        vm.runInContext(fs.readFileSync(path.join(jsRoot, "driver-ui-shared.js"), "utf8"), context);
        vm.runInContext(fs.readFileSync(path.join(jsRoot, "driver-execution.js"), "utf8"), context);
        await flush();
        await flush();
        return { detail, message, select, gpsBindings };
    }

    // Historical deep-link renders read-only view and keeps GPS bound ONLY to active trip 31.
    const okRun = await runDeepLink(99);
    assert.match(okRun.detail.allText(), /TRIP-OLD-99/);
    assert.match(okRun.detail.allText(), /chỉ đọc/i);
    assert.deepEqual(okRun.gpsBindings, [31]);

    // Missing/unauthorized tripId shows explicit error instead of silently opening trip 31.
    const errRun = await runDeepLink(404);
    assert.match(errRun.detail.allText(), /Không thể mở chuyến #404/);
    assert.match(errRun.detail.allText(), /Không tìm thấy chuyến/);
    assert.deepEqual(errRun.gpsBindings, [31]);
});

test("Overview deep-link treats recent completed trip in list as read-only and visibilitychange honors native background GPS", async () => {
    const execMarker = new MockElement("div"); execMarker.dataset.execution = "";
    const select = new MockElement("select"); select.id = "executionTrip";
    const detail = new MockElement("div"); detail.id = "executionDetail";
    const message = new MockElement("span"); message.id = "executionMessage";
    const gpsLabel = new MockElement("p"); gpsLabel.id = "executionGps";
    const gpsPanelEl = new MockElement("div"); gpsPanelEl.id = "executionGpsPanel";
    const csrf = new MockElement("input"); csrf.attributes.name = "__RequestVerificationToken"; csrf.value = "tok";
    const byId = { executionTrip: select, executionDetail: detail, executionMessage: message, executionGps: gpsLabel, executionGpsPanel: gpsPanelEl };

    const docListeners = {};
    const gpsEvents = [];
    const activeTrip = {
        tripId: 31, tripCode: "TRIP-ACTIVE", customer: "A", status: "InProgress",
        rowVersion: 1, canWrite: true, canStart: false, canHandover: false, stops: []
    };
    const recentCompleted = {
        tripId: 32, tripCode: "TRIP-DONE-LIST", customer: "C", status: "Completed",
        rowVersion: 2, canWrite: false, canStart: false, canHandover: false, deliveryOutcome: "Full", stops: []
    };

    const context = {
        document: {
            hidden: false,
            title: "Tổng quan",
            createElement: tag => new MockElement(tag),
            getElementById: id => byId[id] || null,
            querySelector: sel => sel === "[data-execution]" ? execMarker : (sel.includes("__RequestVerificationToken") ? csrf : null),
            querySelectorAll: () => [],
            addEventListener: (name, fn) => { (docListeners[name] ||= []).push(fn); }
        },
        window: {
            addEventListener: () => {},
            dispatchEvent: () => {},
            LogisticsDriverBridge: { location: { isBackgroundSupported: () => true } },
            LogisticsGpsPanel: class {
                setProgress(p) { gpsEvents.push(p?.tripId ?? null); }
                dispose() { gpsEvents.push("DISPOSE"); }
            }
        },
        location: { href: "https://localhost/Home/Overview?tripId=32", search: "?tripId=32", hash: "" },
        history: { pushState: () => {} },
        AbortController,
        AbortSignal,
        DOMException,
        URL,
        URLSearchParams,
        Date,
        setTimeout,
        clearTimeout,
        setInterval: () => 1,
        clearInterval: () => {},
        fetch: async url => {
            const u = String(url);
            const ok = data => ({ ok: true, status: 200, redirected: false, json: async () => structuredClone(data) });
            if (u.endsWith("/execution/limits")) return ok({ maxFiles: 10, maxFileBytes: 5000000, maxTotalBytes: 10000000 });
            if (u.endsWith("/driver-data/execution")) return ok([activeTrip, recentCompleted]);
            return { ok: false, status: 404, redirected: false, json: async () => ({ message: "not found" }) };
        }
    };
    context.globalThis = context;
    vm.createContext(context);
    vm.runInContext(fs.readFileSync(path.join(jsRoot, "driver-ui-shared.js"), "utf8"), context);
    vm.runInContext(fs.readFileSync(path.join(jsRoot, "driver-execution.js"), "utf8"), context);
    await flush();
    await flush();

    // Recent completed trip already in `all` MUST render read-only and keep GPS bound to active trip 31.
    assert.match(detail.allText(), /TRIP-DONE-LIST/);
    assert.match(detail.allText(), /chỉ đọc/i);
    assert.deepEqual(gpsEvents, [31]);

    // Going hidden and returning to foreground with native background capability MUST NOT dispose GPS.
    context.document.hidden = true;
    for (const fn of docListeners.visibilitychange || []) fn();
    assert.deepEqual(gpsEvents, [31]);
    context.document.hidden = false;
    for (const fn of docListeners.visibilitychange || []) fn();
    await flush();
    await flush();
    assert.ok(!gpsEvents.includes("DISPOSE"));
});

test("Overview deep-link keeps completed trip actionable when depotReturn canStart or canConfirm is true", async () => {
    const execMarker = new MockElement("div"); execMarker.dataset.execution = "";
    const select = new MockElement("select"); select.id = "executionTrip";
    const detail = new MockElement("div"); detail.id = "executionDetail";
    const message = new MockElement("span"); message.id = "executionMessage";
    const gpsLabel = new MockElement("p"); gpsLabel.id = "executionGps";
    const gpsPanelEl = new MockElement("div"); gpsPanelEl.id = "executionGpsPanel";
    const csrf = new MockElement("input"); csrf.attributes.name = "__RequestVerificationToken"; csrf.value = "tok";
    const byId = { executionTrip: select, executionDetail: detail, executionMessage: message, executionGps: gpsLabel, executionGpsPanel: gpsPanelEl };

    const completedWithReturn = {
        tripId: 40, tripCode: "TRIP-RETURN", customer: "D", status: "Completed",
        rowVersion: 3, canWrite: false, canStart: false, canHandover: false,
        workCompletedAt: "2026-12-25T02:00:00Z", deliveryOutcome: "Full", stops: [],
        depotReturn: { address: "Kho CTY", latitude: 10.85, longitude: 106.76, canStart: true, canConfirm: false }
    };

    const context = {
        document: {
            hidden: false,
            title: "Tổng quan",
            createElement: tag => new MockElement(tag),
            getElementById: id => byId[id] || null,
            querySelector: sel => sel === "[data-execution]" ? execMarker : (sel.includes("__RequestVerificationToken") ? csrf : null),
            querySelectorAll: () => [],
            addEventListener: () => {}
        },
        window: {
            addEventListener: () => {},
            dispatchEvent: () => {},
            LogisticsGpsPanel: class { setProgress() {} dispose() {} }
        },
        location: { href: "https://localhost/Home/Overview?tripId=40", search: "?tripId=40", hash: "" },
        history: { pushState: () => {} },
        AbortController,
        AbortSignal,
        DOMException,
        URL,
        URLSearchParams,
        Date,
        setTimeout,
        clearTimeout,
        setInterval: () => 1,
        clearInterval: () => {},
        fetch: async url => {
            const u = String(url);
            const ok = data => ({ ok: true, status: 200, redirected: false, json: async () => structuredClone(data) });
            if (u.endsWith("/execution/limits")) return ok({ maxFiles: 10, maxFileBytes: 5000000, maxTotalBytes: 10000000 });
            if (u.endsWith("/driver-data/execution")) return ok([completedWithReturn]);
            return { ok: false, status: 404, redirected: false, json: async () => ({ message: "not found" }) };
        }
    };
    context.globalThis = context;
    vm.createContext(context);
    vm.runInContext(fs.readFileSync(path.join(jsRoot, "driver-ui-shared.js"), "utf8"), context);
    vm.runInContext(fs.readFileSync(path.join(jsRoot, "driver-execution.js"), "utf8"), context);
    await flush();
    await flush();

    assert.match(detail.allText(), /Bắt đầu về Kho/);
    assert.ok(!detail.allText().includes("chế độ chỉ đọc"));
});

test("Overview refresh preserves historical deep-linked trip outside list and keeps active GPS bound", async () => {
    const execMarker = new MockElement("div"); execMarker.dataset.execution = "";
    const select = new MockElement("select"); select.id = "executionTrip";
    const detail = new MockElement("div"); detail.id = "executionDetail";
    const message = new MockElement("span"); message.id = "executionMessage";
    const gpsLabel = new MockElement("p"); gpsLabel.id = "executionGps";
    const gpsPanelEl = new MockElement("div"); gpsPanelEl.id = "executionGpsPanel";
    const refreshBtn = new MockElement("button"); refreshBtn.id = "executionRefresh";
    const csrf = new MockElement("input"); csrf.attributes.name = "__RequestVerificationToken"; csrf.value = "tok";
    const byId = {
        executionTrip: select,
        executionDetail: detail,
        executionMessage: message,
        executionGps: gpsLabel,
        executionGpsPanel: gpsPanelEl,
        executionRefresh: refreshBtn
    };

    const gpsEvents = [];
    let historicalFetchCount = 0;
    const activeTrip = {
        tripId: 31, tripCode: "TRIP-ACTIVE", customer: "A", status: "InProgress",
        rowVersion: 1, canWrite: true, canStart: false, canHandover: false, stops: []
    };
    const historicalTrip = {
        tripId: 99, tripCode: "TRIP-OLD-99", customer: "B", status: "Completed",
        rowVersion: 4, canWrite: false, canStart: false, canHandover: false, deliveryOutcome: "Full", stops: []
    };

    const context = {
        document: {
            hidden: false,
            title: "Tổng quan",
            createElement: tag => new MockElement(tag),
            getElementById: id => byId[id] || null,
            querySelector: sel => sel === "[data-execution]" ? execMarker : (sel.includes("__RequestVerificationToken") ? csrf : null),
            querySelectorAll: () => [],
            addEventListener: () => {}
        },
        window: {
            addEventListener: () => {},
            dispatchEvent: () => {},
            LogisticsGpsPanel: class {
                setProgress(p) { gpsEvents.push(p?.tripId ?? null); }
                dispose() { gpsEvents.push("DISPOSE"); }
            }
        },
        location: { href: "https://localhost/Home/Overview?tripId=99", search: "?tripId=99", hash: "" },
        history: { pushState: () => {} },
        AbortController,
        AbortSignal,
        DOMException,
        URL,
        URLSearchParams,
        Date,
        setTimeout,
        clearTimeout,
        setInterval: () => 1,
        clearInterval: () => {},
        fetch: async url => {
            const u = String(url);
            const ok = data => ({ ok: true, status: 200, redirected: false, json: async () => structuredClone(data) });
            if (u.endsWith("/execution/limits")) return ok({ maxFiles: 10, maxFileBytes: 5000000, maxTotalBytes: 10000000 });
            if (u.endsWith("/driver-data/execution")) return ok([activeTrip]);
            if (u.endsWith("/driver-data/execution/99")) {
                historicalFetchCount++;
                return ok(historicalTrip);
            }
            return { ok: false, status: 404, redirected: false, json: async () => ({ message: "not found" }) };
        }
    };
    context.globalThis = context;
    vm.createContext(context);
    vm.runInContext(fs.readFileSync(path.join(jsRoot, "driver-ui-shared.js"), "utf8"), context);
    vm.runInContext(fs.readFileSync(path.join(jsRoot, "driver-execution.js"), "utf8"), context);
    await flush();
    await flush();

    assert.equal(historicalFetchCount, 1);
    assert.match(detail.allText(), /TRIP-OLD-99/);
    assert.match(detail.allText(), /chỉ đọc/i);
    assert.deepEqual(gpsEvents, [31]);

    // Refreshing after deepLinkHandled is already true MUST re-fetch trip 99 and keep GPS bound to 31.
    await refreshBtn.onclick();
    await flush();
    assert.equal(historicalFetchCount, 2);
    assert.match(detail.allText(), /TRIP-OLD-99/);
    assert.match(detail.allText(), /chỉ đọc/i);
    assert.equal(select.value, "99");
    assert.ok(select.options.some(o => o.value === "99" && o.textContent.includes("(lịch sử)")));
    assert.deepEqual(gpsEvents, [31]);
});

test("driver-history.js contains zero unsafe HTML injection APIs", () => {
    const src = fs.readFileSync(path.join(jsRoot, "driver-history.js"), "utf8");
    assert.equal(/innerHTML|outerHTML|insertAdjacentHTML|document\.write/.test(src), false);
});
