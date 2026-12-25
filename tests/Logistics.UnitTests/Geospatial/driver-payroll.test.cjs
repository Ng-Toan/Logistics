const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

const {
    createPayrollController,
    renderPayroll
} = require("../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-payroll.js");

class MockElement {
    constructor(tag) {
        this.tagName = String(tag).toUpperCase();
        this.children = [];
        this.className = "";
        this.textContent = "";
        this.type = "";
        this.events = {};
    }
    appendChild(child) { this.children.push(child); return child; }
    replaceChildren(...nodes) { this.children = [...nodes]; }
    addEventListener(name, fn) { (this.events[name] ||= []).push(fn); }
    click() { for (const fn of this.events.click || []) fn(); }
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

test("payroll controller discards out-of-order month responses", async () => {
    const queue = [];
    const states = [];
    const controller = createPayrollController({
        fetchPayroll(month) {
            const d = makeDeferred();
            queue.push({ month, d });
            return d.promise;
        },
        onStateChange(st) {
            if (!st.loading && st.data) states.push(st.data.month);
        }
    });

    const p1 = controller.loadMonth("2026-10");
    const p2 = controller.loadMonth("2026-11");
    assert.equal(queue.length, 2);

    // Newer November response resolves first.
    queue[1].d.resolve({ month: "2026-11-01", isFinalized: true, status: "PAID", amounts: null, supplements: [], availableMonths: [] });
    assert.equal(await p2, true);

    // Late October response MUST be discarded.
    queue[0].d.resolve({ month: "2026-10-01", isFinalized: true, status: "APPROVED", amounts: null, supplements: [], availableMonths: [] });
    assert.equal(await p1, false);

    assert.deepEqual(states, ["2026-11-01"]);
    assert.equal(controller.getState().data.month, "2026-11-01");
});

test("renderPayroll distinguishes NOT_FINALIZED, frozen GrossVnd, separate supplements, and month chips", () => {
    const doc = { createElement: tag => new MockElement(tag) };
    const container = new MockElement("div");
    const chips = new MockElement("div");
    const picked = [];

    renderPayroll(container, chips, {
        month: "2026-12-01",
        isFinalized: false,
        status: "NOT_FINALIZED",
        availableMonths: ["2026-11-01", "2026-10-01"]
    }, doc, m => picked.push(m));

    assert.match(container.allText(), /chưa có bảng lương đã chốt/i);
    const chipButtons = chips.children.filter(c => c.tagName === "BUTTON");
    assert.equal(chipButtons.length, 2);
    chipButtons[0].click();
    assert.deepEqual(picked, ["2026-11"]);

    renderPayroll(container, chips, {
        month: "2026-11-01",
        isFinalized: true,
        status: "PAID",
        standardHours: 176,
        confirmedCount: 10,
        attendanceCount: 10,
        amounts: {
            monthlyVnd: 8800000,
            standardHours: 176,
            workedHours: 80,
            paidLeaveHours: 0,
            nightHours: 8,
            hourlyVnd: 50000,
            nightPremiumRate: 0.3,
            baseVnd: 4000000,
            nightVnd: 120000,
            grossVnd: 4120000
        },
        supplements: [{ id: 1, amountVnd: 250000, reason: "Thưởng ca <script>x</script>", recordedAt: "2026-12-05T02:00:00Z" }],
        supplementTotalVnd: 250000,
        combinedTotalVnd: 4370000,
        availableMonths: ["2026-11-01"]
    }, doc, m => picked.push(m));

    const text = container.allText();
    assert.match(text, /Đã chi trả/);
    assert.match(text, /Tổng lương gốc đã chốt/);
    assert.match(text, /4\.120\.000 ₫/);
    assert.match(text, /Tổng trả bổ sung riêng/);
    assert.match(text, /250\.000 ₫/);
    assert.match(text, /Tổng lương gốc \+ trả bổ sung/);
    assert.match(text, /4\.370\.000 ₫/);
    assert.match(text, /Thưởng ca <script>x<\/script>/);
});

test("driver-payroll.js contains zero unsafe HTML injection APIs", () => {
    const src = fs.readFileSync(
        path.resolve(__dirname, "../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-payroll.js"),
        "utf8");
    assert.equal(/innerHTML|outerHTML|insertAdjacentHTML|document\.write/.test(src), false);
});
