(function (root) {
    "use strict";

    function resolveEntityLink(relatedEntityType, relatedEntityId) {
        if (!relatedEntityType || typeof relatedEntityId !== "number" || !Number.isSafeInteger(relatedEntityId) || relatedEntityId <= 0) {
            return null;
        }

        const normalized = String(relatedEntityType).trim().toUpperCase();
        if (normalized === "TRIP") {
            return { href: `/Home/Overview?tripId=${encodeURIComponent(String(relatedEntityId))}`, label: "Mở chi tiết chuyến" };
        }

        if (normalized === "INCIDENT") {
            return { href: "/Home/Overview#bao-cao-su-co", label: "Xem báo cáo sự cố" };
        }

        if (normalized === "WORK_SCHEDULE") {
            return { href: "/Home/Schedule", label: "Mở lịch làm việc" };
        }

        return null;
    }

    function formatCategory(type) {
        switch (String(type || "")) {
            case "Assignment": return "Phân công";
            case "Schedule": return "Lịch làm việc";
            case "Trip": return "Chuyến xe";
            case "Incident": return "Sự cố";
            case "Payment": return "Thanh toán";
            case "System": return "Hệ thống";
            case "Account": return "Tài khoản";
            default: return "Thông báo";
        }
    }

    function formatVietnamTime(isoText) {
        if (!isoText) {
            return "";
        }

        const date = new Date(isoText);
        if (Number.isNaN(date.getTime())) {
            return "";
        }

        return date.toLocaleString("vi-VN", {
            timeZone: "Asia/Ho_Chi_Minh",
            hour12: false
        });
    }

    function isAmbiguousFailure(status, isNetworkError) {
        return Boolean(isNetworkError)
            || typeof status !== "number"
            || !Number.isFinite(status)
            || status < 400
            || status >= 500;
    }

    function createInboxController(deps) {
        const state = {
            unreadOnly: false,
            page: 1,
            pageSize: 20,
            total: 0,
            unreadCount: 0,
            items: [],
            loading: false,
            mutating: false,
            writeLocked: false,
            outcomeEpoch: 0,
            readGeneration: 0,
            statusMessage: "",
            errorMessage: ""
        };

        function notifyChange() {
            if (deps.onStateChange) {
                deps.onStateChange(Object.assign({}, state, {
                    items: state.items.slice()
                }));
            }
        }

        function cancelInFlightReads() {
            state.readGeneration += 1;
            state.loading = false;
        }

        async function loadPage(pageOverride) {
            if (state.mutating) {
                return false;
            }

            const targetPage = typeof pageOverride === "number" ? pageOverride : state.page;
            const generation = ++state.readGeneration;
            const startOutcomeEpoch = state.outcomeEpoch;

            state.loading = true;
            state.errorMessage = "";
            state.statusMessage = "Đang tải thông báo...";
            notifyChange();

            try {
                const payload = await deps.fetchInbox({
                    unreadOnly: state.unreadOnly,
                    page: targetPage,
                    pageSize: state.pageSize
                });

                if (generation !== state.readGeneration) {
                    return false;
                }

                state.items = Array.isArray(payload.items) ? payload.items : [];
                state.total = typeof payload.total === "number" ? payload.total : state.items.length;
                state.page = typeof payload.page === "number" ? payload.page : targetPage;
                state.unreadCount = typeof payload.unreadCount === "number" ? payload.unreadCount : 0;

                if (deps.badge) {
                    deps.badge.notifyMutationCompleted(state.unreadCount);
                }

                // Only a recovery GET started strictly AFTER entering OutcomeUnknown clears the write lock.
                if (state.writeLocked && startOutcomeEpoch === state.outcomeEpoch) {
                    state.writeLocked = false;
                }

                state.statusMessage = "";
                return true;
            } catch (err) {
                if (generation !== state.readGeneration) {
                    return false;
                }

                state.errorMessage = (err && err.message) || "Không thể tải hộp thư thông báo. Vui lòng thử lại.";
                state.statusMessage = "";
                return false;
            } finally {
                if (generation === state.readGeneration) {
                    state.loading = false;
                    notifyChange();
                }
            }
        }

        async function markRead(notificationId) {
            if (state.mutating || state.writeLocked || !notificationId) {
                return false;
            }

            // Invalidate pre-mutation reads so they cannot clear a later OutcomeUnknown lock.
            cancelInFlightReads();
            const mutationGen = state.readGeneration;
            let succeeded = false;
            let shouldReloadFiltered = false;
            state.mutating = true;
            state.errorMessage = "";
            state.statusMessage = "Đang đánh dấu đã đọc...";
            notifyChange();

            try {
                const result = await deps.postMarkRead(notificationId);
                state.items = state.items.map(function (item) {
                    if (item.id === notificationId) {
                        return Object.assign({}, item, {
                            isRead: true,
                            readAt: result && result.readAt ? result.readAt : item.readAt
                        });
                    }

                    return item;
                });

                if (result && typeof result.unreadCount === "number") {
                    state.unreadCount = result.unreadCount;
                    if (deps.badge) {
                        deps.badge.notifyMutationCompleted(result.unreadCount);
                    }
                }

                state.statusMessage = "Đã đánh dấu đã đọc.";
                succeeded = true;
                shouldReloadFiltered = state.unreadOnly;
            } catch (err) {
                if (isAmbiguousFailure(err ? err.status : 0, err ? err.isNetworkError : true)) {
                    state.outcomeEpoch += 1;
                    state.writeLocked = true;
                    state.statusMessage = "";
                    state.errorMessage = "Chưa xác định được kết quả đánh dấu đã đọc.";
                } else {
                    state.errorMessage = (err && err.message) || "Không thể đánh dấu đã đọc.";
                    state.statusMessage = "";
                }
            } finally {
                state.mutating = false;
                notifyChange();
            }

            if (shouldReloadFiltered && mutationGen === state.readGeneration) {
                await loadPage(state.page);
            }

            return succeeded;
        }

        async function markAllRead() {
            if (state.mutating || state.writeLocked) {
                return false;
            }

            cancelInFlightReads();
            const mutationGen = state.readGeneration;
            let succeeded = false;
            let shouldReloadFiltered = false;
            state.mutating = true;
            state.errorMessage = "";
            state.statusMessage = "Đang đánh dấu đọc tất cả...";
            notifyChange();

            try {
                const result = await deps.postMarkAllRead();
                state.items = state.items.map(function (item) {
                    return Object.assign({}, item, { isRead: true });
                });

                if (result && typeof result.unreadCount === "number") {
                    state.unreadCount = result.unreadCount;
                    if (deps.badge) {
                        deps.badge.notifyMutationCompleted(result.unreadCount);
                    }
                }

                state.statusMessage = result && result.unreadCount > 0
                    ? "Đã đánh dấu đã đọc; vẫn còn " + result.unreadCount + " thông báo mới."
                    : "Đã đánh dấu đọc tất cả thông báo.";
                succeeded = true;
                shouldReloadFiltered = state.unreadOnly;
            } catch (err) {
                if (isAmbiguousFailure(err ? err.status : 0, err ? err.isNetworkError : true)) {
                    state.outcomeEpoch += 1;
                    state.writeLocked = true;
                    state.statusMessage = "";
                    state.errorMessage = "Chưa xác định được kết quả đánh dấu đọc tất cả.";
                } else {
                    state.errorMessage = (err && err.message) || "Không thể đánh dấu đọc tất cả.";
                    state.statusMessage = "";
                }
            } finally {
                state.mutating = false;
                notifyChange();
            }

            if (shouldReloadFiltered && mutationGen === state.readGeneration) {
                await loadPage(state.page);
            }

            return succeeded;
        }

        function setUnreadOnly(unreadOnly) {
            if (state.mutating) {
                return false;
            }

            state.unreadOnly = Boolean(unreadOnly);
            state.page = 1;
            return loadPage(1);
        }

        return {
            getState: function () { return state; },
            loadPage,
            markRead,
            markAllRead,
            setUnreadOnly
        };
    }

    function renderListSafely(container, state, doc, handlers) {
        container.textContent = "";
        for (const item of state.items) {
            const card = doc.createElement("article");
            card.className = item.isRead
                ? "driver-notif-card is-read"
                : "driver-notif-card is-unread";

            const meta = doc.createElement("div");
            meta.className = "d-flex flex-wrap align-items-center gap-2 mb-1 small";

            const category = doc.createElement("span");
            category.className = "driver-schedule-type";
            category.textContent = formatCategory(item.notificationType);
            meta.appendChild(category);

            const readBadge = doc.createElement("span");
            readBadge.className = item.isRead ? "badge bg-light text-secondary border" : "badge driver-badge-purple";
            readBadge.textContent = item.isRead ? "Đã đọc" : "Chưa đọc";
            meta.appendChild(readBadge);

            const created = doc.createElement("span");
            created.className = "text-muted ms-auto";
            created.textContent = formatVietnamTime(item.createdAt);
            meta.appendChild(created);

            const title = doc.createElement("h2");
            title.className = "h6 mb-1";
            title.textContent = String(item.title || "");

            const message = doc.createElement("p");
            message.className = "mb-2 text-secondary small";
            message.textContent = String(item.message || "");

            const actions = doc.createElement("div");
            actions.className = "d-flex flex-wrap gap-2";

            const nav = resolveEntityLink(item.relatedEntityType, item.relatedEntityId);
            if (nav) {
                const link = doc.createElement("a");
                link.href = nav.href;
                link.className = "btn btn-driver-outline driver-touch-btn";
                link.textContent = nav.label;
                actions.appendChild(link);
            }

            if (!item.isRead) {
                const button = doc.createElement("button");
                button.type = "button";
                button.className = "btn btn-outline-secondary driver-touch-btn";
                button.textContent = "Đánh dấu đã đọc";
                button.disabled = Boolean(state.mutating || state.writeLocked);
                button.addEventListener("click", function () {
                    handlers.onMarkRead(item.id);
                });
                actions.appendChild(button);
            }

            card.appendChild(meta);
            card.appendChild(title);
            card.appendChild(message);
            if (actions.childNodes.length > 0) {
                card.appendChild(actions);
            }

            container.appendChild(card);
        }
    }

    const exported = {
        resolveEntityLink,
        formatCategory,
        createInboxController,
        renderListSafely
    };

    if (typeof module !== "undefined" && module.exports) {
        module.exports = exported;
    } else {
        root.LogisticsDriverNotifications = exported;

        if (typeof document !== "undefined") {
            const page = document.querySelector("[data-driver-page='notifications']");
            if (page) {
                const listEl = document.getElementById("notificationsList");
                const statusEl = document.getElementById("notificationsStatus");
                const errorEl = document.getElementById("notificationsError");
                const emptyEl = document.getElementById("notificationsEmpty");
                const outcomeEl = document.getElementById("notificationsOutcomeBanner");
                const pageInfoEl = document.getElementById("notificationsPageInfo");
                const allBtn = document.getElementById("notificationsAllBtn");
                const unreadBtn = document.getElementById("notificationsUnreadBtn");
                const markAllBtn = document.getElementById("notificationsMarkAllBtn");
                const reloadBtn = document.getElementById("notificationsReloadBtn");
                const prevBtn = document.getElementById("notificationsPrevBtn");
                const nextBtn = document.getElementById("notificationsNextBtn");
                const tokenInput = document.querySelector("#notificationsAntiForgeryForm input[name='__RequestVerificationToken']");

                async function parseError(response) {
                    let message = "Không thể xử lý yêu cầu thông báo.";
                    try {
                        const data = await response.json();
                        if (data && data.message) {
                            message = data.message;
                        }
                    } catch (_) {
                    }

                    const error = new Error(message);
                    error.status = response.status;
                    error.isNetworkError = false;
                    return error;
                }

                async function requestJson(url, options) {
                    let response;
                    try {
                        response = await fetch(url, Object.assign({
                            credentials: "same-origin",
                            cache: "no-store"
                        }, options));
                    } catch (_) {
                        const networkError = new Error("Mất kết nối với máy chủ. Vui lòng thử lại.");
                        networkError.status = 0;
                        networkError.isNetworkError = true;
                        throw networkError;
                    }

                    if (!response.ok) {
                        throw await parseError(response);
                    }

                    try {
                        return await response.json();
                    } catch (_) {
                        const parseError = new Error("Không đọc được phản hồi từ máy chủ. Vui lòng tải lại.");
                        parseError.status = response.status;
                        parseError.isNetworkError = true;
                        throw parseError;
                    }
                }

                const antiforgeryHeaders = function () {
                    const headers = {};
                    if (tokenInput && tokenInput.value) {
                        headers.RequestVerificationToken = tokenInput.value;
                    }

                    return headers;
                };

                const controller = createInboxController({
                    badge: root.driverNotificationBadgeCoordinator,
                    fetchInbox: function (query) {
                        const url = "/driver-data/notifications?unreadOnly=" + (query.unreadOnly ? "true" : "false")
                            + "&page=" + encodeURIComponent(String(query.page))
                            + "&pageSize=" + encodeURIComponent(String(query.pageSize));
                        return requestJson(url, { method: "GET" });
                    },
                    postMarkRead: function (id) {
                        return requestJson("/driver-data/notifications/" + encodeURIComponent(String(id)) + "/read", {
                            method: "POST",
                            headers: antiforgeryHeaders()
                        });
                    },
                    postMarkAllRead: function () {
                        return requestJson("/driver-data/notifications/read-all", {
                            method: "POST",
                            headers: antiforgeryHeaders()
                        });
                    },
                    onStateChange: function (s) {
                        const totalPages = Math.max(1, Math.ceil(s.total / s.pageSize));
                        statusEl.textContent = s.statusMessage;
                        statusEl.hidden = !s.statusMessage;
                        errorEl.textContent = s.errorMessage;
                        errorEl.hidden = !s.errorMessage;
                        outcomeEl.hidden = !s.writeLocked;
                        emptyEl.hidden = s.loading || s.items.length > 0 || Boolean(s.errorMessage);
                        pageInfoEl.textContent = "Trang " + s.page + "/" + totalPages + " · " + s.total + " thông báo";

                        allBtn.className = s.unreadOnly ? "btn btn-outline-primary btn-sm" : "btn btn-primary btn-sm";
                        unreadBtn.className = s.unreadOnly ? "btn btn-primary btn-sm" : "btn btn-outline-primary btn-sm";
                        allBtn.disabled = s.loading || s.mutating;
                        unreadBtn.disabled = s.loading || s.mutating;
                        markAllBtn.disabled = s.loading || s.mutating || s.writeLocked || s.unreadCount <= 0;
                        reloadBtn.disabled = s.loading || s.mutating;
                        prevBtn.disabled = s.loading || s.mutating || s.page <= 1;
                        nextBtn.disabled = s.loading || s.mutating || s.page >= totalPages;

                        renderListSafely(listEl, s, document, {
                            onMarkRead: function (id) { controller.markRead(id); }
                        });
                    }
                });

                allBtn.addEventListener("click", function () { controller.setUnreadOnly(false); });
                unreadBtn.addEventListener("click", function () { controller.setUnreadOnly(true); });
                markAllBtn.addEventListener("click", function () { controller.markAllRead(); });
                reloadBtn.addEventListener("click", function () { controller.loadPage(controller.getState().page); });
                prevBtn.addEventListener("click", function () {
                    const current = controller.getState().page;
                    if (current > 1) {
                        controller.loadPage(current - 1);
                    }
                });
                nextBtn.addEventListener("click", function () {
                    controller.loadPage(controller.getState().page + 1);
                });

                controller.loadPage(1);
            }
        }
    }
})(typeof window !== "undefined" ? window : globalThis);
