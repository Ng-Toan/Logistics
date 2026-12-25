const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const path = require("node:path");
const crypto = require("node:crypto");

const { createBridge, buildMapUrl } = require("../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-bridge.js");
const ui = require("../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-ui-shared.js");

class MockClassList {
    constructor(el) { this.el = el; }
    _set() { return new Set(String(this.el.className || "").split(/\s+/).filter(Boolean)); }
    add(c) { const s = this._set(); s.add(c); this.el.className = [...s].join(" "); }
    remove(c) { const s = this._set(); s.delete(c); this.el.className = [...s].join(" "); }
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
        this.events = {};
        this.attributes = {};
        this.dataset = {};
        this.className = "";
        this.classList = new MockClassList(this);
        this.textContent = "";
        this.value = "";
        this.open = false;
        this.hidden = false;
        this.disabled = false;
        this.focused = false;
        this.id = "";
        this.src = "";
        this.alt = "";
        this.href = "";
        this.parentElement = null;
    }
    get firstChild() { return this.children[0] || null; }
    setAttribute(k, v) { this.attributes[k] = String(v); if (k === "id") this.id = String(v); }
    getAttribute(k) { return this.attributes[k] ?? null; }
    removeAttribute(k) { delete this.attributes[k]; if (k === "src") this.src = ""; }
    append(...nodes) {
        for (const n of nodes) {
            if (!n) continue;
            n.parentElement = this;
            this.children.push(n);
        }
    }
    replaceChildren(...nodes) { this.children = []; this.append(...nodes); }
    addEventListener(name, fn) { (this.events[name] ||= []).push(fn); }
    dispatchEvent(evt) { for (const fn of this.events[evt.type] || []) fn(evt); }
    click() {
        this.onclick?.({ preventDefault() {} });
        for (const fn of this.events.click || []) fn({ preventDefault() {}, target: this });
    }
    focus() { this.focused = true; }
    showModal() { this.open = true; }
    close() {
        this.open = false;
        this.dispatchEvent({ type: "close" });
    }
    querySelectorAll(sel) {
        const out = [];
        const walk = node => {
            for (const c of node.children) {
                if (sel === "button" && c.tag === "button") out.push(c);
                else if (sel === "input" && c.tag === "input") out.push(c);
                else if (sel === "a" && c.tag === "a") out.push(c);
                else if (sel === "dialog" && c.tag === "dialog") out.push(c);
                else if (sel === "img" && c.tag === "img") out.push(c);
                else if (sel.startsWith(".") && c.classList.contains(sel.slice(1))) out.push(c);
                walk(c);
            }
        };
        walk(this);
        return out;
    }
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

function makeMemoryStorage(throwOnSet = false, throwOnGet = false) {
    const map = new Map();
    return {
        get length() { return map.size; },
        key: i => [...map.keys()][i] ?? null,
        getItem(k) {
            if (throwOnGet) throw new Error("storage blocked");
            return map.has(k) ? map.get(k) : null;
        },
        setItem(k, v) {
            if (throwOnSet) throw new Error("quota exceeded");
            map.set(k, String(v));
        },
        removeItem(k) { map.delete(k); },
        dump: () => new Map(map)
    };
}

function makeWindow() {
    const listeners = {};
    return {
        addEventListener(name, fn) { (listeners[name] ||= []).push(fn); },
        emit(name, evt = {}) { for (const fn of listeners[name] || []) fn(evt); },
        open() { this.lastOpened = [...arguments]; },
        setInterval,
        clearInterval
    };
}

function makeDocument() {
    const body = new MockElement("body");
    return {
        body,
        createElement: tag => new MockElement(tag),
        getElementById: () => null,
        querySelectorAll: () => []
    };
}

const flush = () => new Promise(r => setTimeout(r, 0));

test("buildMapUrl validates finite bounds and rejects (0,0) and non-numbers", () => {
    assert.equal(
        buildMapUrl(10.85, 106.76),
        "https://www.google.com/maps/dir/?api=1&destination=10.85,106.76");
    assert.equal(buildMapUrl(0, 0), null);
    assert.equal(buildMapUrl(90.0001, 106), null);
    assert.equal(buildMapUrl(-90.0001, 106), null);
    assert.equal(buildMapUrl(10, 180.0001), null);
    assert.equal(buildMapUrl(10, -180.0001), null);
    assert.equal(buildMapUrl(Number.NaN, 106), null);
    assert.equal(buildMapUrl(10, Number.POSITIVE_INFINITY), null);
    assert.equal(buildMapUrl("10.85", 106.76), null);
    assert.equal(buildMapUrl(null, 106.76), null);
});

test("storage adapter falls back to memory on quota/error and purges corrupt JSON", () => {
    const quotaStorage = makeMemoryStorage(true, false);
    const bridgeQuota = createBridge({ window: makeWindow(), document: makeDocument(), navigator: {}, storage: quotaStorage });
    assert.equal(bridgeQuota.storage.setJson("driver-draft:v1:1:10:stop:1", { quantity: "5" }), true);
    assert.deepEqual(bridgeQuota.storage.getJson("driver-draft:v1:1:10:stop:1"), { quantity: "5" });

    const normalStorage = makeMemoryStorage();
    normalStorage.setItem("corrupt-key", "{bad-json");
    normalStorage.setItem("driver-draft:v1:1:10:a", "{\"ok\":1}");
    normalStorage.setItem("driver-draft:v1:2:10:b", "{\"ok\":2}");
    normalStorage.setItem("unrelated:keep", "{\"stay\":true}");
    const bridge = createBridge({ window: makeWindow(), document: makeDocument(), navigator: {}, storage: normalStorage });
    assert.equal(bridge.storage.getJson("corrupt-key"), null);
    assert.equal(normalStorage.getItem("corrupt-key"), null);

    bridge.auth.notifyLogout();
    assert.equal(normalStorage.getItem("driver-draft:v1:1:10:a"), null);
    assert.equal(normalStorage.getItem("driver-draft:v1:2:10:b"), null);
    assert.equal(normalStorage.getItem("unrelated:keep"), "{\"stay\":true}");
});

test("network adapter reports online/offline transitions", () => {
    const win = makeWindow();
    const nav = { onLine: true };
    const bridge = createBridge({ window: win, document: makeDocument(), navigator: nav, storage: makeMemoryStorage() });
    const seen = [];
    const unsubscribe = bridge.network.onStatusChange(online => seen.push(online));
    assert.equal(bridge.network.isOnline(), true);
    nav.onLine = false;
    win.emit("offline");
    nav.onLine = true;
    win.emit("online");
    unsubscribe();
    nav.onLine = false;
    win.emit("offline");
    assert.deepEqual(seen, [true, false, true]);
});

test("scoped draft store isolates accounts, enforces 24h expiry, and clears on logout", () => {
    let activeAccount = "101";
    const backing = makeMemoryStorage();
    const bridge = createBridge({ window: makeWindow(), document: makeDocument(), navigator: {}, storage: backing });
    const store = ui.createScopedDraftStore(() => activeAccount, bridge.storage);

    assert.equal(store.set(42, "stop", "7:1", { quantity: "8", weightKg: "160", reason: "ok" }), true);
    assert.equal(store.get(42, "stop", "7:1")?.data.quantity, "8");

    // Different account cannot read account 101's draft.
    activeAccount = "202";
    assert.equal(store.get(42, "stop", "7:1"), null);

    // Expired record is dropped automatically.
    activeAccount = "101";
    const realNow = Date.now;
    try {
        Date.now = () => realNow() + (25 * 60 * 60 * 1000);
        assert.equal(store.get(42, "stop", "7:1"), null);
    } finally {
        Date.now = realNow;
    }

    store.set(42, "handover", "5:1", { basis: "v1", quantity: "3", reason: "thieu" });
    store.clearAll();
    assert.equal(store.get(42, "handover", "5:1"), null);
});

test("media lightbox opens accessible dialog, clears src on close, and restores trigger focus", () => {
    const doc = makeDocument();
    const trigger = new MockElement("div");
    const bridge = createBridge({ window: makeWindow(), document: doc, navigator: {}, storage: makeMemoryStorage() });
    const opened = bridge.media.openViewer("/driver-data/execution/10/evidence/9", "Ảnh biên bản", trigger);
    assert.equal(opened, true);
    const dialog = doc.body.querySelectorAll("dialog")[0];
    assert.ok(dialog);
    assert.equal(dialog.open, true);
    assert.equal(dialog.getAttribute("aria-modal"), "true");
    const img = dialog.querySelectorAll("img")[0];
    assert.equal(img.src, "/driver-data/execution/10/evidence/9");

    const closeBtn = dialog.querySelectorAll("button")[0];
    closeBtn.click();
    assert.equal(dialog.open, false);
    assert.equal(img.src, "");
    assert.equal(trigger.focused, true);
});

test("LocationBridge rejects partial native objects, supports capability handshake, and cancels pending leases safely", async () => {
    const win = makeWindow();
    const navNoBg = {
        locks: {
            async request(_k, _o, fn) {
                return await fn({});
            }
        },
        geolocation: {
            watchPosition() { return 7; },
            clearWatch() {},
            getCurrentPosition() {}
        }
    };
    // Partial native bridge missing capabilities.backgroundTracking === true MUST stay Web fallback.
    const partialBridge = createBridge({
        window: win,
        document: makeDocument(),
        navigator: navNoBg,
        nativeBridge: { location: { version: 1, startTracking() {}, stopTracking() {}, getCurrentPosition() {} } },
        storage: makeMemoryStorage()
    });
    assert.equal(partialBridge.location.isNative, false);
    assert.equal(partialBridge.location.isBackgroundSupported(), false);

    // Pending acquireLease rejected cleanly when isCurrent() turns false before lock resolves.
    let deliverLock;
    const pendingNav = {
        locks: {
            request(_k, _o, fn) {
                return new Promise(resolve => {
                    deliverLock = () => resolve(fn({}));
                });
            }
        }
    };
    const pendingBridge = createBridge({ window: win, document: makeDocument(), navigator: pendingNav, storage: makeMemoryStorage() });
    let stillActive = true;
    const leasePromise = pendingBridge.location.acquireLease("gps", () => stillActive);
    stillActive = false; // Simulate stop() / logout while lock acquisition is pending.
    deliverLock();
    const acquired = await leasePromise;
    assert.equal(acquired, null);
    assert.ok(pendingBridge.location.getLeaseErrorMessage());

    // Valid native capability handshake enables background tracking, idempotent stop, and late-callback guard.
    let emittedSample;
    let emittedError;
    let stopCalls = 0;
    const nativeBridge = createBridge({
        window: win,
        document: makeDocument(),
        navigator: {},
        nativeBridge: {
            location: {
                version: 1,
                capabilities: { backgroundTracking: true },
                startTracking(_ctx, onSample, onError) {
                    emittedSample = onSample;
                    emittedError = onError;
                    return "tok-1";
                },
                stopTracking(token) {
                    assert.equal(token, "tok-1");
                    stopCalls++;
                },
                getCurrentPosition(_opts, onOk) {
                    onOk({ coords: { latitude: 10.8, longitude: 106.7 }, timestamp: Date.now() });
                }
            }
        },
        storage: makeMemoryStorage()
    });
    assert.equal(nativeBridge.location.isNative, true);
    assert.equal(nativeBridge.location.isBackgroundSupported(), true);

    const received = [];
    const errors = [];
    const stop = nativeBridge.location.startTracking({ tripId: 5 }, s => received.push(s), e => errors.push(e));
    emittedSample({ id: 1 });
    stop();
    stop(); // Idempotent second stop must not call native stopTracking twice.
    emittedSample({ id: 2 }); // Late callback after stop MUST be dropped.
    emittedError(new Error("late"));
    assert.equal(stopCalls, 1);
    assert.equal(received.length, 1);
    assert.equal(errors.length, 0);
});

test("photo uploader splits Camera/Gallery on one input, hashes transformed bytes, drops late compression, and revokes URLs", async () => {
    const originalBytes = new Uint8Array([1, 2, 3, 4]);
    const transformedBytes = new Uint8Array([9, 8, 7, 6, 5]);
    const expectedHash = crypto.createHash("sha256").update(transformedBytes).digest("hex");
    const revokedUrls = [];
    let releasePrep;
    let validContext = true;
    let uploadedFile = null;

    const fakeFile = bytes => ({
        name: "photo.jpg",
        type: "image/jpeg",
        size: bytes.byteLength,
        async arrayBuffer() { return bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength); }
    });

    const context = {
        document: makeDocument(),
        URL: {
            createObjectURL: () => "blob:preview-1",
            revokeObjectURL: u => revokedUrls.push(u)
        },
        Blob: Object,
        crypto: crypto.webcrypto,
        LogisticsDriverBridge: {
            media: {
                async preparePhoto(file) {
                    if (file.name === "slow.jpg") {
                        await new Promise(resolve => { releasePrep = resolve; });
                    }
                    if (file.name === "bad.heic") {
                        return { ok: false, error: "Không thể chuyển đổi định dạng ảnh này." };
                    }
                    return {
                        ok: true,
                        transformed: true,
                        file: Object.assign(fakeFile(transformedBytes), { name: "compressed.jpg" })
                    };
                }
            }
        },
        setTimeout,
        clearTimeout
    };
    context.globalThis = context;
    vm.createContext(context);
    const sharedSrc = fs.readFileSync(
        path.resolve(__dirname, "../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-ui-shared.js"),
        "utf8");
    vm.runInContext(sharedSrc, context);

    const mount = new MockElement("div");
    let committedList = [];
    const busyStates = [];
    const uploader = context.LogisticsDriverUi.createPhotoUploader({
        mount,
        mode: "auto",
        multiple: true,
        getSaved: () => committedList,
        getLimits: () => ({ maxFiles: 5, maxFileBytes: 1000, maxTotalBytes: 5000 }),
        getContext: () => ({ key: "exec:1:1", isValid: () => validContext }),
        onBusyChange: b => busyStates.push(b),
        uploadFile: async file => {
            uploadedFile = file;
            // Simulate backend commit followed by dropped network response.
            committedList = [{ id: 88, name: file.name, size: file.size, hash: expectedHash, url: "/ev/88" }];
            throw new TypeError("network dropped after commit");
        },
        reconcile: async () => committedList
    });

    // Camera & Gallery buttons share ONE <input type="file"> and toggle capture/multiple properly.
    assert.equal(mount.querySelectorAll("input").length, 1);
    uploader.cameraBtn.click();
    assert.equal(uploader.input.getAttribute("capture"), "environment");
    assert.equal(uploader.input.multiple, false);
    uploader.galleryBtn.click();
    assert.equal(uploader.input.getAttribute("capture"), null);
    assert.equal(uploader.input.multiple, true);

    // Unsupported conversion reports clear error and sends no upload.
    uploader.handleFiles([{ name: "bad.heic", type: "image/heic", size: 50 }]);
    await flush();
    await flush();
    assert.equal(uploadedFile, null);
    assert.match(uploader.feedback.textContent, /Không thể chuyển đổi/);

    // Transformed file is hashed with TRANSFORMED bytes and reconciled cleanly on dropped response.
    uploader.handleFiles([fakeFile(originalBytes)]);
    await flush();
    await flush();
    await flush();
    assert.equal(uploadedFile.name, "compressed.jpg");
    assert.equal(uploadedFile.size, transformedBytes.byteLength);
    assert.match(uploader.feedback.textContent, /đã được lưu trên máy chủ/i);
    assert.ok(revokedUrls.includes("blob:preview-1"));

    // Late compression result after trip switch / Failed is dropped completely and blocks while preparing.
    uploadedFile = null;
    busyStates.length = 0;
    uploader.handleFiles([{ name: "slow.jpg", type: "image/jpeg", size: 100 }]);
    assert.equal(uploader.hasBlockingState(), true);
    assert.ok(busyStates.includes(true));
    assert.equal(uploader.cameraBtn.disabled, true);
    validContext = false;
    releasePrep();
    await flush();
    await flush();
    assert.equal(uploadedFile, null);
    assert.equal(uploader.hasBlockingState(), false);
});

test("uncertain incident submission locks inputs and submit across finally and reload until readback succeeds", async () => {
    const backing = makeMemoryStorage();
    const activeTrip = {
        tripId: 77,
        tripCode: "TRIP-INC",
        customer: "Khách X",
        status: "InProgress",
        canWrite: true,
        stops: [{ id: 10, kind: "Pickup", address: "Kho 1" }]
    };
    const postedRequests = [];
    let getIncidentsCount = 0;
    let incidentsGetHandler = async () => ({ ok: true, status: 200, redirected: false, json: async () => [] });
    let postHandler = async () => { throw new TypeError("timeout after commit"); };

    function mountIncidentsPage() {
        const section = new MockElement("section"); section.id = "incidentSection";
        const formRoot = new MockElement("div"); formRoot.id = "incidentForm";
        const listRoot = new MockElement("div"); listRoot.id = "incidentList";
        const tripSelect = new MockElement("select"); tripSelect.id = "executionTrip";
        const pageRoot = new MockElement("div"); pageRoot.dataset.currentAccountId = "101"; pageRoot.dataset.currentUsername = "driver1";
        const csrf = new MockElement("input"); csrf.value = "csrf-tok";
        const byId = { incidentSection: section, incidentForm: formRoot, incidentList: listRoot, executionTrip: tripSelect };
        const win = makeWindow();
        const doc = {
            body: new MockElement("body"),
            createElement: tag => new MockElement(tag),
            getElementById: id => byId[id] || null,
            querySelector: sel => sel === '[data-driver-page="overview"]' ? pageRoot : (sel.includes("__RequestVerificationToken") ? csrf : null),
            querySelectorAll: () => []
        };
        const bridge = createBridge({ window: win, document: doc, navigator: {}, storage: backing });
        win.LogisticsDriverBridge = bridge;

        const context = {
            document: doc,
            window: win,
            navigator: {},
            crypto: crypto.webcrypto,
            URL,
            Date,
            FormData: class { append() {} },
            AbortController,
            setTimeout,
            clearTimeout,
            fetch: async (url, options = {}) => {
                const u = String(url);
                if (u === "/driver-data/profile") {
                    return { ok: true, status: 200, redirected: false, json: async () => ({ fullName: "Tài xế 1", username: "driver1" }) };
                }
                if (u === "/driver-data/incidents" && (options.method || "GET") === "GET") {
                    getIncidentsCount++;
                    return await incidentsGetHandler();
                }
                if (u === "/driver-data/incidents" && options.method === "POST") {
                    postedRequests.push(JSON.parse(options.body));
                    return await postHandler();
                }
                return { ok: false, status: 404, redirected: false, json: async () => ({ message: "not found" }) };
            }
        };
        context.globalThis = context;
        context.LogisticsDriverBridge = bridge;
        vm.createContext(context);
        const jsRoot = path.resolve(__dirname, "../../../src/Frontend/Logistics.Driver.Web/wwwroot/js");
        vm.runInContext(fs.readFileSync(path.join(jsRoot, "driver-ui-shared.js"), "utf8"), context);
        win.LogisticsDriverUi = context.LogisticsDriverUi;
        context.LogisticsDriverUi.bus.publishProgress(activeTrip, { allTrips: [activeTrip] });
        vm.runInContext(fs.readFileSync(path.join(jsRoot, "driver-incidents.js"), "utf8"), context);

        const walkAll = (root, pred, out = []) => {
            for (const c of root.children) {
                if (pred(c)) out.push(c);
                walkAll(c, pred, out);
            }
            return out;
        };
        return {
            formRoot,
            getForm: () => walkAll(formRoot, n => n.tag === "form")[0],
            getSelects: () => walkAll(formRoot, n => n.tag === "select"),
            getTextarea: () => walkAll(formRoot, n => n.tag === "textarea")[0],
            getButton: text => walkAll(formRoot, n => n.tag === "button" && n.textContent.includes(text))[0],
            getRecoveryWrap: () => walkAll(formRoot, n => n.classList.contains("incident-uncertain-actions"))[0],
            getFeedback: () => walkAll(formRoot, n => n.dataset?.incidentFeedback === "main")[0]
        };
    }

    const first = mountIncidentsPage();
    await flush();
    await flush();

    const desc1 = first.getTextarea();
    desc1.value = "Kẹt xe cầu Sài Gòn";
    desc1.oninput();
    first.getForm().onsubmit({ preventDefault() {} });
    await flush();
    await flush();

    // After timeout, uncertain state MUST stay locked even after finally runs.
    assert.equal(postedRequests.length, 1);
    const originalRequestId = postedRequests[0].requestId;
    assert.ok(originalRequestId);
    assert.equal(first.getButton("Gửi báo cáo").disabled, true);
    assert.equal(first.getButton("Xác nhận tạo báo cáo khác").disabled, true);
    assert.equal(first.getTextarea().disabled, true);
    assert.equal(first.getButton("Thêm vị trí hiện tại").disabled, true);
    for (const sel of first.getSelects()) assert.equal(sel.disabled, true);
    assert.equal(first.getRecoveryWrap().hidden, false);

    // Attempting to submit while locked MUST NOT fire another POST.
    first.getForm().onsubmit({ preventDefault() {} });
    await flush();
    assert.equal(postedRequests.length, 1);

    // Simulate reload: restored draft with uncertain=true MUST start locked immediately.
    const reloaded = mountIncidentsPage();
    await flush();
    await flush();
    assert.equal(reloaded.getButton("Gửi báo cáo").disabled, true);
    assert.equal(reloaded.getTextarea().disabled, true);
    assert.equal(reloaded.getRecoveryWrap().hidden, false);

    // Failed readback keeps the form locked and sends zero POSTs.
    const getsBeforeFail = getIncidentsCount;
    incidentsGetHandler = async () => ({ ok: false, status: 503, redirected: false, json: async () => ({ message: "Máy chủ tạm bận." }) });
    reloaded.getButton("Kiểm tra lịch sử để đối chiếu").click();
    await flush();
    await flush();
    assert.equal(getIncidentsCount, getsBeforeFail + 1);
    assert.equal(reloaded.getButton("Gửi báo cáo").disabled, true);
    assert.equal(reloaded.getTextarea().disabled, true);
    assert.equal(reloaded.getRecoveryWrap().hidden, false);
    assert.equal(postedRequests.length, 1);

    // Successful readback unlocks form WITHOUT auto-replaying POST, preserving original requestId.
    incidentsGetHandler = async () => ({ ok: true, status: 200, redirected: false, json: async () => [] });
    reloaded.getButton("Kiểm tra lịch sử để đối chiếu").click();
    await flush();
    await flush();
    assert.equal(reloaded.getButton("Gửi báo cáo").disabled, false);
    assert.equal(reloaded.getTextarea().disabled, false);
    assert.equal(reloaded.getRecoveryWrap().hidden, true);
    assert.equal(postedRequests.length, 1);

    // Manual resend after reconciliation reuses the exact same requestId.
    postHandler = async () => ({ ok: true, status: 200, redirected: false, json: async () => ({ id: 501, tripId: 77 }) });
    reloaded.getForm().onsubmit({ preventDefault() {} });
    await flush();
    await flush();
    assert.equal(postedRequests.length, 2);
    assert.equal(postedRequests[1].requestId, originalRequestId);
});
