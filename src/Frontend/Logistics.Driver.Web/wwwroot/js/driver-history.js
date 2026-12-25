/* Driver trip history browser: read-only, no-store, generation-guarded, modal detail using pure renderTripReadOnly. */
(function (root) {
    "use strict";

    const TRIP_STATUS_LABELS = {
        Assigned: "Chờ khởi hành",
        InProgress: "Đang thực hiện",
        Paused: "Tạm dừng",
        AwaitingReconciliation: "Chờ đối soát",
        Completed: "Đã hoàn thành",
        Failed: "Giao thất bại"
    };

    const OUTCOME_LABELS = {
        Full: "Giao đủ",
        Partial: "Giao một phần",
        None: "Không giao được",
        Unknown: "Chưa xác định"
    };

    function formatVietnamDateTime(iso) {
        if (!iso) {
            return "—";
        }
        try {
            return new Date(iso).toLocaleString("vi-VN", { timeZone: "Asia/Ho_Chi_Minh" });
        } catch {
            return String(iso);
        }
    }

    function createHistoryController({ fetchHistory, onStateChange }) {
        let requestSeq = 0;
        let state = {
            loading: false,
            error: null,
            fromDate: "",
            toDate: "",
            status: "ALL",
            page: 1,
            pageSize: 20,
            total: 0,
            effectiveFromDate: "",
            effectiveToDate: "",
            effectiveStatus: "ALL",
            items: []
        };

        function notify() {
            if (typeof onStateChange === "function") {
                onStateChange({ ...state });
            }
        }

        async function load(overrides = {}) {
            const seq = ++requestSeq;
            const nextQuery = {
                fromDate: overrides.fromDate !== undefined ? overrides.fromDate : state.fromDate,
                toDate: overrides.toDate !== undefined ? overrides.toDate : state.toDate,
                status: overrides.status !== undefined ? overrides.status : state.status,
                page: overrides.page !== undefined ? overrides.page : state.page,
                pageSize: state.pageSize
            };
            state = {
                ...state,
                ...nextQuery,
                loading: true,
                error: null
            };
            notify();

            try {
                const data = await fetchHistory(nextQuery);
                if (seq !== requestSeq) {
                    return false;
                }
                state = {
                    ...state,
                    loading: false,
                    error: null,
                    items: Array.isArray(data?.items) ? data.items : [],
                    total: Number(data?.total) || 0,
                    page: Number(data?.page) || nextQuery.page,
                    pageSize: Number(data?.pageSize) || nextQuery.pageSize,
                    effectiveFromDate: data?.effectiveFromDate || "",
                    effectiveToDate: data?.effectiveToDate || "",
                    effectiveStatus: data?.effectiveStatus || nextQuery.status
                };
                notify();
                return true;
            } catch (err) {
                if (seq !== requestSeq) {
                    return false;
                }
                state = {
                    ...state,
                    loading: false,
                    error: err?.message || "Không tải được lịch sử chuyến. Vui lòng thử lại."
                };
                notify();
                return false;
            }
        }

        return {
            load,
            getState: () => ({ ...state })
        };
    }

    function makeEl(doc, tag, text, className) {
        const el = doc.createElement(tag);
        if (text !== undefined && text !== null) {
            el.textContent = String(text);
        }
        if (className) {
            el.className = className;
        }
        return el;
    }

    function renderHistoryList(container, items, doc, onSelectTrip) {
        if (!container) {
            return;
        }
        container.replaceChildren();
        for (const item of items || []) {
            const card = makeEl(doc, "button", undefined, "driver-history-card");
            card.type = "button";

            const top = makeEl(doc, "div", undefined, "d-flex flex-wrap align-items-center justify-content-between gap-2 mb-1");
            const left = makeEl(doc, "div", undefined, "d-flex flex-wrap align-items-center gap-2");
            left.appendChild(makeEl(doc, "strong", item.tripCode));
            const statusCls = item.status === "Completed"
                ? "badge bg-success"
                : item.status === "Failed"
                    ? "badge bg-danger"
                    : "badge driver-badge-purple";
            left.appendChild(makeEl(doc, "span", TRIP_STATUS_LABELS[item.status] || item.status, statusCls));
            top.appendChild(left);
            top.appendChild(makeEl(doc, "span", OUTCOME_LABELS[item.deliveryOutcome] || "Chưa xác định", "small fw-semibold text-muted"));
            card.appendChild(top);

            if (item.customer) {
                card.appendChild(makeEl(doc, "p", `Khách hàng: ${item.customer}`, "mb-1 small"));
            }

            const routeText = [item.firstPickupAddress, item.lastDeliveryAddress].filter(Boolean).join(" → ");
            if (routeText) {
                card.appendChild(makeEl(doc, "p", routeText, "mb-1 small text-muted"));
            }

            const meta = makeEl(doc, "div", undefined, "d-flex flex-wrap gap-3 small text-muted");
            meta.appendChild(makeEl(doc, "span", `Kế hoạch: ${formatVietnamDateTime(item.plannedStartAt)}`));
            meta.appendChild(makeEl(doc, "span", `Điểm hoàn tất: ${item.completedStopCount ?? 0}/${item.totalStopCount ?? 0}`));
            meta.appendChild(makeEl(doc, "span", `Ảnh bằng chứng: ${item.evidenceCount ?? 0}`));
            card.appendChild(meta);

            card.addEventListener("click", () => onSelectTrip?.(item, card));
            container.appendChild(card);
        }
    }

    const api = {
        formatVietnamDateTime,
        createHistoryController,
        renderHistoryList
    };

    if (typeof module !== "undefined" && module.exports) {
        module.exports = api;
        return;
    }

    if (typeof document === "undefined" || !document.querySelector('[data-driver-page="history"]')) {
        return;
    }

    const ui = window.LogisticsDriverUi || null;
    const form = document.getElementById("historyFilterForm");
    const fromInput = document.getElementById("historyFromDate");
    const toInput = document.getElementById("historyToDate");
    const statusSelect = document.getElementById("historyStatus");
    const reloadBtn = document.getElementById("historyReloadBtn");
    const effectiveHint = document.getElementById("historyEffectiveHint");
    const statusMsg = document.getElementById("historyStatusMsg");
    const errorEl = document.getElementById("historyError");
    const emptyEl = document.getElementById("historyEmpty");
    const listEl = document.getElementById("historyList");
    const pageInfoEl = document.getElementById("historyPageInfo");
    const prevBtn = document.getElementById("historyPrevBtn");
    const nextBtn = document.getElementById("historyNextBtn");
    const dialog = document.getElementById("historyDetailDialog");
    const dialogTitle = document.getElementById("historyDetailTitle");
    const dialogBody = document.getElementById("historyDetailBody");
    const dialogCloseBtn = document.getElementById("historyDetailCloseBtn");

    let lastTrigger = null;
    let detailSeq = 0;

    if (dialogCloseBtn && dialog) {
        dialogCloseBtn.addEventListener("click", () => dialog.close?.());
    }
    if (dialog) {
        dialog.addEventListener("click", event => {
            if (event.target === dialog) {
                dialog.close?.();
            }
        });
        dialog.addEventListener("close", () => {
            detailSeq++;
            if (lastTrigger && typeof lastTrigger.focus === "function") {
                try {
                    lastTrigger.focus();
                } catch {
                    // Ignore focus restore failure if list re-rendered.
                }
            }
            lastTrigger = null;
        });
    }

    async function fetchHistory(query) {
        const params = new URLSearchParams();
        params.set("page", String(query.page || 1));
        params.set("pageSize", String(query.pageSize || 20));
        if (query.fromDate) {
            params.set("fromDate", query.fromDate);
        }
        if (query.toDate) {
            params.set("toDate", query.toDate);
        }
        if (query.status) {
            params.set("status", query.status);
        }
        const response = await fetch(`/driver-data/execution/history?${params.toString()}`, { cache: "no-store" });
        if (response.redirected || response.status === 401) {
            throw new Error("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
        }
        const body = await response.json().catch(() => ({}));
        if (!response.ok) {
            throw new Error(body.message || "Không tải được lịch sử chuyến.");
        }
        return body;
    }

    async function openTripDetail(item, triggerEl) {
        if (!dialog || !dialogBody) {
            return;
        }
        const seq = ++detailSeq;
        lastTrigger = triggerEl || null;
        if (dialogTitle) {
            dialogTitle.textContent = `Chi tiết ${item.tripCode}`;
        }
        dialogBody.replaceChildren(makeEl(document, "p", "Đang tải chi tiết chuyến...", "driver-feedback"));
        if (!dialog.open && typeof dialog.showModal === "function") {
            dialog.showModal();
        }
        try {
            const response = await fetch(`/driver-data/execution/${encodeURIComponent(String(item.tripId))}`, { cache: "no-store" });
            if (seq !== detailSeq) {
                return;
            }
            if (response.redirected || response.status === 401) {
                throw new Error("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
            }
            const progress = await response.json().catch(() => ({}));
            if (!response.ok) {
                throw new Error(progress.message || "Không thể tải chi tiết chuyến.");
            }
            dialogBody.replaceChildren();
            if (ui?.renderTripReadOnly) {
                dialogBody.appendChild(ui.renderTripReadOnly(progress));
            } else {
                dialogBody.appendChild(makeEl(document, "p", `${progress.tripCode} · ${TRIP_STATUS_LABELS[progress.status] || progress.status}`));
            }
        } catch (err) {
            if (seq !== detailSeq) {
                return;
            }
            dialogBody.replaceChildren(makeEl(document, "div", err?.message || "Không tải được chi tiết chuyến.", "alert alert-danger mb-0"));
        }
    }

    const controller = createHistoryController({
        fetchHistory,
        onStateChange(st) {
            if (st.loading) {
                if (statusMsg) {
                    statusMsg.textContent = "Đang tải lịch sử chuyến...";
                }
                if (errorEl) {
                    errorEl.hidden = true;
                }
                if (prevBtn) {
                    prevBtn.disabled = true;
                }
                if (nextBtn) {
                    nextBtn.disabled = true;
                }
                return;
            }
            if (st.error) {
                if (statusMsg) {
                    statusMsg.textContent = "";
                }
                if (errorEl) {
                    errorEl.textContent = st.error;
                    errorEl.hidden = false;
                }
                return;
            }
            if (errorEl) {
                errorEl.hidden = true;
            }
            if (effectiveHint && st.effectiveFromDate && st.effectiveToDate) {
                effectiveHint.textContent = `Khoảng áp dụng: ${st.effectiveFromDate} đến ${st.effectiveToDate} (lọc theo ngày bắt đầu kế hoạch, múi giờ Việt Nam).`;
                if (fromInput && !fromInput.value) {
                    fromInput.value = st.effectiveFromDate;
                }
                if (toInput && !toInput.value) {
                    toInput.value = st.effectiveToDate;
                }
            }
            const totalPages = Math.max(1, Math.ceil(st.total / Math.max(1, st.pageSize)));
            if (statusMsg) {
                statusMsg.textContent = `Tìm thấy ${st.total} chuyến.`;
            }
            if (emptyEl) {
                emptyEl.hidden = st.items.length > 0;
            }
            renderHistoryList(listEl, st.items, document, (item, card) => void openTripDetail(item, card));
            if (pageInfoEl) {
                pageInfoEl.textContent = `Trang ${st.page}/${totalPages} (${st.total} chuyến)`;
            }
            if (prevBtn) {
                prevBtn.disabled = st.page <= 1;
            }
            if (nextBtn) {
                nextBtn.disabled = st.page >= totalPages;
            }
        }
    });

    if (form) {
        form.addEventListener("submit", event => {
            event.preventDefault();
            void controller.load({
                fromDate: fromInput?.value || "",
                toDate: toInput?.value || "",
                status: statusSelect?.value || "ALL",
                page: 1
            });
        });
    }
    if (reloadBtn) {
        reloadBtn.addEventListener("click", () => void controller.load());
    }
    if (prevBtn) {
        prevBtn.addEventListener("click", () => {
            const st = controller.getState();
            if (st.page > 1) {
                void controller.load({ page: st.page - 1 });
            }
        });
    }
    if (nextBtn) {
        nextBtn.addEventListener("click", () => {
            const st = controller.getState();
            void controller.load({ page: st.page + 1 });
        });
    }

    void controller.load({ page: 1 });
})(typeof window !== "undefined" ? window : globalThis);
