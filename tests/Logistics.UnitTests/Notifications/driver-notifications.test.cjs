const test = require("node:test");
const assert = require("node:assert/strict");
const {
    createBadgeCoordinator,
    applyBadgeDom
} = require("../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-notifications-badge.js");
const {
    resolveEntityLink,
    createInboxController,
    renderListSafely
} = require("../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-notifications.js");

function createDeferred() {
    let resolve;
    let reject;
    const promise = new Promise((res, rej) => {
        resolve = res;
        reject = rej;
    });
    return { promise, resolve, reject };
}

function createFakeDom() {
    function makeElement(tag) {
        const listeners = new Map();
        const classSet = new Set();
        let innerHtmlAssigned = false;
        let text = "";

        const el = {
            tagName: tag.toUpperCase(),
            className: "",
            type: "",
            href: "",
            disabled: false,
            childNodes: [],
            get textContent() {
                return text;
            },
            set textContent(value) {
                text = String(value ?? "");
                if (text === "") {
                    el.childNodes = [];
                }
            },
            get innerHTML() {
                throw new Error("innerHTML must never be read or assigned");
            },
            set innerHTML(_value) {
                innerHtmlAssigned = true;
                throw new Error("innerHTML must never be assigned");
            },
            get innerHtmlAssigned() {
                return innerHtmlAssigned;
            },
            classList: {
                add(name) { classSet.add(name); },
                remove(name) { classSet.delete(name); },
                contains(name) { return classSet.has(name); }
            },
            appendChild(child) {
                el.childNodes.push(child);
                return child;
            },
            addEventListener(eventName, handler) {
                listeners.set(eventName, handler);
            },
            click() {
                const handler = listeners.get("click");
                if (handler) {
                    handler();
                }
            }
        };

        return el;
    }

    return {
        createElement: makeElement,
        createContainer: () => makeElement("div")
    };
}

function collectByTag(node, tagName, results = []) {
    if (node.tagName === tagName.toUpperCase()) {
        results.push(node);
    }

    for (const child of node.childNodes || []) {
        collectByTag(child, tagName, results);
    }

    return results;
}

test("renderListSafely uses textContent only and restricts navigation links to TRIP and WORK_SCHEDULE", () => {
    const dom = createFakeDom();
    const container = dom.createContainer();
    const markedIds = [];
    const xssTitle = "<img src=x onerror=alert(1)>";
    const xssMessage = "<script>window.pwned = true</script>";

    renderListSafely(container, {
        mutating: false,
        writeLocked: false,
        items: [
            {
                id: 1,
                notificationType: "Assignment",
                title: xssTitle,
                message: xssMessage,
                isRead: false,
                createdAt: "2026-12-24T10:00:00Z",
                relatedEntityType: "TRIP",
                relatedEntityId: 42
            },
            {
                id: 2,
                notificationType: "Schedule",
                title: "Lịch tuần mới",
                message: "Đã công bố",
                isRead: true,
                createdAt: "2026-12-24T10:05:00Z",
                relatedEntityType: "WORK_SCHEDULE",
                relatedEntityId: 7
            },
            {
                id: 3,
                notificationType: "Payment",
                title: "Thanh toán",
                message: "Không có liên kết cho tài xế",
                isRead: false,
                createdAt: "2026-12-24T10:10:00Z",
                relatedEntityType: "CONTRACT",
                relatedEntityId: 99
            },
            {
                id: 4,
                notificationType: "System",
                title: "Yêu cầu",
                message: "Không mở màn quản trị",
                isRead: false,
                createdAt: "2026-12-24T10:15:00Z",
                relatedEntityType: "TRANSPORT_REQUEST",
                relatedEntityId: 55
            }
        ]
    }, dom, {
        onMarkRead(id) { markedIds.push(id); }
    });

    assert.equal(resolveEntityLink("TRIP", 42)?.href, "/Home/Overview?tripId=42");
    assert.equal(resolveEntityLink("INCIDENT", 15)?.href, "/Home/Overview#bao-cao-su-co");
    assert.equal(resolveEntityLink("WORK_SCHEDULE", 7)?.href, "/Home/Schedule");
    assert.equal(resolveEntityLink("CONTRACT", 99), null);
    assert.equal(resolveEntityLink("TRANSPORT_REQUEST", 55), null);
    assert.equal(resolveEntityLink("TRIP", 0), null);
    assert.equal(resolveEntityLink("TRIP", -1), null);
    assert.equal(resolveEntityLink("TRIP", 1.5), null);
    assert.equal(resolveEntityLink("TRIP", Number.NaN), null);
    assert.equal(resolveEntityLink("TRIP", Number.POSITIVE_INFINITY), null);
    assert.equal(resolveEntityLink("TRIP", "42"), null);
    assert.equal(resolveEntityLink("INCIDENT", 0), null);
    assert.equal(resolveEntityLink("INCIDENT", -5), null);
    assert.equal(resolveEntityLink("INCIDENT", "15"), null);

    const titles = collectByTag(container, "h2");
    const bodies = collectByTag(container, "p");
    const links = collectByTag(container, "a");
    const buttons = collectByTag(container, "button");

    assert.equal(titles[0].textContent, xssTitle);
    assert.equal(bodies[0].textContent, xssMessage);
    assert.deepEqual(links.map((a) => a.href), ["/Home/Overview?tripId=42", "/Home/Schedule"]);
    assert.equal(buttons.length, 3);
    buttons[0].click();
    assert.deepEqual(markedIds, [1]);
});

test("badge coordinator discards reversed polls, mutation-spanning polls, and stop/restart stale polls", async () => {
    const queue = [];
    const seenCounts = [];
    const coordinator = createBadgeCoordinator(() => {
        const next = createDeferred();
        queue.push(next);
        return next.promise;
    }, (count) => {
        seenCounts.push(count);
    });

    // Reversed ordering: poll1 resolves after poll2 -> only poll2 wins.
    const poll1 = coordinator.start();
    const poll2 = coordinator.pollOnce();
    assert.equal(queue.length, 2);

    queue[1].resolve({ unreadCount: 5 });
    await poll2;
    assert.deepEqual(seenCounts, [5]);

    queue[0].resolve({ unreadCount: 99 });
    await poll1;
    assert.deepEqual(seenCounts, [5]);
    assert.equal(coordinator.getUnreadCount(), 5);

    // Poll spanning notifyMutationCompleted is discarded.
    const spanningPoll = coordinator.pollOnce();
    coordinator.notifyMutationCompleted(2);
    assert.deepEqual(seenCounts, [5, 2]);
    queue[2].resolve({ unreadCount: 88 });
    await spanningPoll;
    assert.deepEqual(seenCounts, [5, 2]);
    assert.equal(coordinator.getUnreadCount(), 2);

    // Poll started before stop() + start() is invalidated by lifecycleEpoch.
    const beforeStop = coordinator.pollOnce();
    coordinator.stop();
    const afterRestart = coordinator.start();
    assert.equal(queue.length, 5);

    queue[4].resolve({ unreadCount: 1 });
    await afterRestart;
    assert.deepEqual(seenCounts, [5, 2, 1]);

    queue[3].resolve({ unreadCount: 77 });
    await beforeStop;
    assert.deepEqual(seenCounts, [5, 2, 1]);

    const badgeDom = createFakeDom().createElement("span");
    applyBadgeDom(badgeDom, 0);
    assert.equal(badgeDom.textContent, "0");
    assert.equal(badgeDom.classList.contains("d-none"), true);
    applyBadgeDom(badgeDom, 3);
    assert.equal(badgeDom.textContent, "3");
    assert.equal(badgeDom.classList.contains("d-none"), false);
});

test("inbox controller keeps OutcomeUnknown write lock until a recovery GET started strictly after failure succeeds", async () => {
    const getQueue = [];
    const postQueue = [];
    const badgeUpdates = [];

    const controller = createInboxController({
        badge: {
            notifyMutationCompleted(count) {
                badgeUpdates.push(count);
            }
        },
        fetchInbox() {
            const next = createDeferred();
            getQueue.push(next);
            return next.promise;
        },
        postMarkRead() {
            const next = createDeferred();
            postQueue.push(next);
            return next.promise;
        },
        postMarkAllRead() {
            return Promise.reject(new Error("unused"));
        }
    });

    // Start initial GET (before mutation).
    const getBefore = controller.loadPage(1);
    assert.equal(getQueue.length, 1);

    // User triggers markRead while GET(before) is still in flight; mutation times out -> OutcomeUnknown.
    const markPromise = controller.markRead(10);
    assert.equal(postQueue.length, 1);

    const timeoutErr = new Error("timeout");
    timeoutErr.status = 503;
    timeoutErr.isNetworkError = true;
    postQueue[0].reject(timeoutErr);
    assert.equal(await markPromise, false);
    assert.equal(controller.getState().loading, false);
    assert.equal(controller.getState().writeLocked, true);

    // Late resolution of GET(before) must NOT overwrite items, update badge, or clear writeLocked.
    getQueue[0].resolve({
        items: [{ id: 10, title: "Stale item", message: "old", isRead: false, notificationType: "Trip" }],
        total: 1,
        page: 1,
        unreadCount: 9
    });
    assert.equal(await getBefore, false);
    assert.equal(controller.getState().loading, false);
    assert.equal(controller.getState().writeLocked, true);
    assert.equal(controller.getState().items.length, 0);
    assert.deepEqual(badgeUpdates, []);

    // Any new write while locked is refused immediately.
    assert.equal(await controller.markRead(10), false);
    assert.equal(postQueue.length, 1);

    // Fresh recovery GET started strictly AFTER OutcomeUnknown clears writeLocked on success.
    const getAfter = controller.loadPage(1);
    assert.equal(getQueue.length, 2);
    getQueue[1].resolve({
        items: [{ id: 10, title: "Fresh item", message: "new", isRead: true, notificationType: "Trip" }],
        total: 1,
        page: 1,
        unreadCount: 0
    });
    assert.equal(await getAfter, true);
    assert.equal(controller.getState().writeLocked, false);
    assert.equal(controller.getState().items[0].title, "Fresh item");
    assert.deepEqual(badgeUpdates, [0]);
});

test("inbox controller blocks overlapping reads during mutation and reloads unread-only list after success", async () => {
    const fetchCalls = [];
    const postReadGate = createDeferred();
    let responseIndex = 0;
    const responses = [
        {
            items: [{ id: 10, title: "Unread 2", message: "m", isRead: false, notificationType: "Trip" }],
            total: 3,
            page: 2,
            unreadCount: 3
        },
        {
            items: [{ id: 11, title: "Unread remaining", message: "m", isRead: false, notificationType: "Trip" }],
            total: 1,
            page: 1,
            unreadCount: 1
        },
        {
            items: [],
            total: 0,
            page: 1,
            unreadCount: 0
        }
    ];

    const controller = createInboxController({
        fetchInbox(query) {
            fetchCalls.push(query);
            return Promise.resolve(responses[responseIndex++]);
        },
        postMarkRead() {
            return postReadGate.promise;
        },
        postMarkAllRead() {
            return Promise.resolve({ markedCount: 1, unreadCount: 0 });
        }
    });

    await controller.setUnreadOnly(true);
    assert.equal(fetchCalls.length, 1);
    assert.equal(controller.getState().page, 2);
    assert.equal(controller.getState().total, 3);

    // While markRead is pending, loadPage and setUnreadOnly must be blocked with 0 extra fetch calls.
    const markPromise = controller.markRead(10);
    assert.equal(controller.getState().mutating, true);
    assert.equal(await controller.loadPage(1), false);
    assert.equal(await controller.setUnreadOnly(false), false);
    assert.equal(fetchCalls.length, 1);

    // Resolving markRead reloads unread-only inbox and updates items, total, and clamped page.
    postReadGate.resolve({ notificationId: 10, isRead: true, readAt: "2026-12-24T10:05:00Z", unreadCount: 1 });
    assert.equal(await markPromise, true);
    assert.equal(fetchCalls.length, 2);
    assert.equal(fetchCalls[1].unreadOnly, true);
    assert.equal(controller.getState().page, 1);
    assert.equal(controller.getState().total, 1);
    assert.equal(controller.getState().items[0].id, 11);

    // markAllRead reloads unread-only inbox to empty list with total 0.
    assert.equal(await controller.markAllRead(), true);
    assert.equal(fetchCalls.length, 3);
    assert.equal(controller.getState().total, 0);
    assert.equal(controller.getState().unreadCount, 0);
    assert.equal(controller.getState().items.length, 0);
});

test("inbox controller treats unclassified response-body parse errors as OutcomeUnknown while keeping explicit 4xx definitive", async () => {
    let readBehavior = "parseError";
    let allBehavior = "parseError";

    const controller = createInboxController({
        fetchInbox() {
            return Promise.resolve({
                items: [{ id: 10, title: "Item", message: "m", isRead: false, notificationType: "Trip" }],
                total: 1,
                page: 1,
                unreadCount: 1
            });
        },
        postMarkRead() {
            if (readBehavior === "parseError") {
                return Promise.reject(new SyntaxError("Unexpected end of JSON input"));
            }

            const notFound = new Error("Không tìm thấy thông báo.");
            notFound.status = 404;
            notFound.isNetworkError = false;
            return Promise.reject(notFound);
        },
        postMarkAllRead() {
            if (allBehavior === "parseError") {
                return Promise.reject(new SyntaxError("Unexpected end of JSON input"));
            }

            return Promise.resolve({ markedCount: 1, unreadCount: 0 });
        }
    });

    await controller.loadPage(1);

    // 1. Unclassified SyntaxError on markRead locks writes as OutcomeUnknown.
    assert.equal(await controller.markRead(10), false);
    assert.equal(controller.getState().writeLocked, true);

    // 2. Recovery GET unlocks writes.
    assert.equal(await controller.loadPage(1), true);
    assert.equal(controller.getState().writeLocked, false);

    // 3. Unclassified SyntaxError on markAllRead also locks writes as OutcomeUnknown.
    assert.equal(await controller.markAllRead(), false);
    assert.equal(controller.getState().writeLocked, true);

    // 4. Recovery GET unlocks writes again; explicit HTTP 404 remains definitive (unlocked).
    assert.equal(await controller.loadPage(1), true);
    assert.equal(controller.getState().writeLocked, false);
    readBehavior = "notFound";
    assert.equal(await controller.markRead(10), false);
    assert.equal(controller.getState().writeLocked, false);
});
