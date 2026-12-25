/* Driver finalized payroll viewer: read-only, no-store, generation-guarded, safe DOM rendering. */
(function (root) {
    "use strict";

    const STATUS_LABELS = {
        APPROVED: "Đã chốt duyệt",
        PAID: "Đã chi trả",
        NOT_FINALIZED: "Chưa chốt lương"
    };

    function formatVnd(amount) {
        if (typeof amount !== "number" || !Number.isFinite(amount)) {
            return "—";
        }
        return `${Math.round(amount).toLocaleString("vi-VN")} ₫`;
    }

    function formatHours(hours) {
        if (typeof hours !== "number" || !Number.isFinite(hours)) {
            return "—";
        }
        return `${hours.toLocaleString("vi-VN", { maximumFractionDigits: 2 })} giờ`;
    }

    function formatMonthLabel(dateIso) {
        if (typeof dateIso !== "string") {
            return "";
        }
        const match = dateIso.match(/^(\d{4})-(\d{2})/);
        if (!match) {
            return dateIso;
        }
        return `Tháng ${match[2]}/${match[1]}`;
    }

    function toMonthValue(dateIso) {
        if (typeof dateIso !== "string") {
            return "";
        }
        const match = dateIso.match(/^(\d{4})-(\d{2})/);
        return match ? `${match[1]}-${match[2]}` : "";
    }

    function createPayrollController({ fetchPayroll, onStateChange }) {
        let requestSeq = 0;
        let state = {
            loading: false,
            error: null,
            selectedMonth: "",
            data: null
        };

        function notify() {
            if (typeof onStateChange === "function") {
                onStateChange({ ...state });
            }
        }

        async function loadMonth(month) {
            const seq = ++requestSeq;
            const cleanMonth = typeof month === "string" ? month.trim() : "";
            state = {
                ...state,
                loading: true,
                error: null,
                selectedMonth: cleanMonth
            };
            notify();

            try {
                const data = await fetchPayroll(cleanMonth || null);
                if (seq !== requestSeq) {
                    return false;
                }
                state = {
                    loading: false,
                    error: null,
                    selectedMonth: toMonthValue(data?.month) || cleanMonth,
                    data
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
                    error: err?.message || "Không tải được bảng lương. Vui lòng thử lại."
                };
                notify();
                return false;
            }
        }

        return {
            loadMonth,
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

    function renderPayroll(container, chipsContainer, data, doc, onPickMonth) {
        if (chipsContainer) {
            chipsContainer.replaceChildren();
            const months = Array.isArray(data?.availableMonths) ? data.availableMonths : [];
            const activeValue = toMonthValue(data?.month);
            if (months.length) {
                const label = makeEl(doc, "span", "Các kỳ đã chốt:", "small text-muted align-self-center me-1");
                chipsContainer.appendChild(label);
                for (const m of months) {
                    const value = toMonthValue(m);
                    const chip = makeEl(
                        doc,
                        "button",
                        formatMonthLabel(m),
                        `driver-month-chip${value === activeValue ? " is-active" : ""}`);
                    chip.type = "button";
                    chip.addEventListener("click", () => onPickMonth?.(value));
                    chipsContainer.appendChild(chip);
                }
            }
        }

        if (!container) {
            return;
        }
        container.replaceChildren();

        if (!data) {
            return;
        }

        if (!data.isFinalized) {
            const empty = makeEl(doc, "div", undefined, "driver-schedule-empty");
            empty.appendChild(makeEl(doc, "h2", `${formatMonthLabel(data.month)} chưa có bảng lương đã chốt`, "h5"));
            empty.appendChild(makeEl(
                doc,
                "p",
                "Bảng lương nháp chỉ hiển thị với bộ phận quản trị. Khi kỳ lương được chốt duyệt hoặc chi trả, số liệu sẽ xuất hiện tại đây.",
                "mb-0"));
            container.appendChild(empty);
            return;
        }

        const headerCard = makeEl(doc, "div", undefined, "d-flex flex-wrap align-items-center justify-content-between gap-2 mb-3");
        headerCard.appendChild(makeEl(doc, "h2", formatMonthLabel(data.month), "h4 mb-0"));
        const badgeCls = data.status === "PAID" ? "badge bg-success" : "badge driver-badge-purple";
        headerCard.appendChild(makeEl(doc, "span", STATUS_LABELS[data.status] || data.status, badgeCls));
        container.appendChild(headerCard);

        const amounts = data.amounts;
        const summary = makeEl(doc, "div", undefined, "driver-summary-grid");

        const baseGrossCard = makeEl(doc, "div", undefined, "driver-summary-card is-highlight");
        baseGrossCard.appendChild(makeEl(doc, "span", "Tổng lương gốc đã chốt"));
        baseGrossCard.appendChild(makeEl(doc, "strong", formatVnd(amounts?.grossVnd)));
        summary.appendChild(baseGrossCard);

        const supplementCard = makeEl(doc, "div", undefined, "driver-summary-card");
        supplementCard.appendChild(makeEl(doc, "span", "Tổng trả bổ sung riêng"));
        supplementCard.appendChild(makeEl(doc, "strong", formatVnd(data.supplementTotalVnd ?? 0)));
        summary.appendChild(supplementCard);

        const combinedCard = makeEl(doc, "div", undefined, "driver-summary-card");
        combinedCard.appendChild(makeEl(doc, "span", "Tổng lương gốc + trả bổ sung"));
        combinedCard.appendChild(makeEl(doc, "strong", formatVnd(data.combinedTotalVnd)));
        summary.appendChild(combinedCard);

        container.appendChild(summary);

        if (amounts) {
            const detailBox = makeEl(doc, "div", undefined, "driver-summary-grid");
            const items = [
                ["Công xác nhận", `${data.confirmedCount ?? 0}/${data.attendanceCount ?? 0} mục`],
                ["Giờ công chuẩn", formatHours(amounts.standardHours)],
                ["Giờ làm việc", formatHours(amounts.workedHours)],
                ["Giờ nghỉ có lương", formatHours(amounts.paidLeaveHours)],
                ["Giờ làm đêm", formatHours(amounts.nightHours)],
                ["Lương cơ bản theo giờ", formatVnd(amounts.baseVnd)],
                ["Phụ cấp ca đêm", formatVnd(amounts.nightVnd)],
                ["Mức lương tháng áp dụng", formatVnd(amounts.monthlyVnd)]
            ];
            for (const [k, v] of items) {
                const c = makeEl(doc, "div", undefined, "driver-summary-card");
                c.appendChild(makeEl(doc, "span", k));
                c.appendChild(makeEl(doc, "strong", v));
                detailBox.appendChild(c);
            }
            container.appendChild(detailBox);
        }

        const supplements = Array.isArray(data.supplements) ? data.supplements : [];
        const supSection = makeEl(doc, "section", undefined, "mt-3");
        supSection.appendChild(makeEl(doc, "h3", "Khoản trả bổ sung (ghi nhận sau khi chi trả)", "h5 mb-2"));
        if (!supplements.length) {
            supSection.appendChild(makeEl(doc, "p", "Không có khoản trả bổ sung trong kỳ này.", "driver-muted mb-0"));
        } else {
            const list = makeEl(doc, "div", undefined, "d-flex flex-column gap-2");
            for (const sup of supplements) {
                const row = makeEl(doc, "article", undefined, "driver-notif-card");
                const top = makeEl(doc, "div", undefined, "d-flex justify-content-between align-items-center gap-2");
                top.appendChild(makeEl(doc, "strong", formatVnd(sup.amountVnd)));
                const dateText = sup.recordedAt
                    ? new Date(sup.recordedAt).toLocaleString("vi-VN", { timeZone: "Asia/Ho_Chi_Minh" })
                    : "—";
                top.appendChild(makeEl(doc, "span", dateText, "small text-muted"));
                row.appendChild(top);
                row.appendChild(makeEl(doc, "p", sup.reason || "", "mb-0 mt-1"));
                list.appendChild(row);
            }
            supSection.appendChild(list);
        }
        supSection.appendChild(makeEl(
            doc,
            "p",
            "Lưu ý: Tổng lương gốc đã chốt luôn giữ nguyên theo ảnh chụp kỳ lương; mọi khoản trả bổ sung được liệt kê tách biệt.",
            "small text-muted mt-2 mb-0"));
        container.appendChild(supSection);
    }

    const api = {
        formatVnd,
        formatMonthLabel,
        toMonthValue,
        createPayrollController,
        renderPayroll
    };

    if (typeof module !== "undefined" && module.exports) {
        module.exports = api;
        return;
    }

    if (typeof document === "undefined" || !document.querySelector('[data-driver-page="payroll"]')) {
        return;
    }

    const monthInput = document.getElementById("payrollMonthInput");
    const reloadBtn = document.getElementById("payrollReloadBtn");
    const chipsContainer = document.getElementById("payrollAvailableMonths");
    const statusEl = document.getElementById("payrollStatus");
    const errorEl = document.getElementById("payrollError");
    const contentEl = document.getElementById("payrollContent");

    async function fetchPayroll(month) {
        const url = month ? `/driver-data/payroll?month=${encodeURIComponent(month)}` : "/driver-data/payroll";
        const response = await fetch(url, { cache: "no-store" });
        if (response.redirected || response.status === 401) {
            throw new Error("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
        }
        const body = await response.json().catch(() => ({}));
        if (!response.ok) {
            throw new Error(body.message || "Không tải được bảng lương.");
        }
        return body;
    }

    const controller = createPayrollController({
        fetchPayroll,
        onStateChange(st) {
            if (monthInput && st.selectedMonth && monthInput.value !== st.selectedMonth) {
                monthInput.value = st.selectedMonth;
            }
            if (st.loading) {
                if (statusEl) {
                    statusEl.textContent = "Đang tải bảng lương...";
                }
                if (errorEl) {
                    errorEl.hidden = true;
                }
                if (reloadBtn) {
                    reloadBtn.disabled = true;
                }
                return;
            }
            if (reloadBtn) {
                reloadBtn.disabled = false;
            }
            if (st.error) {
                if (statusEl) {
                    statusEl.textContent = "";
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
            if (statusEl) {
                statusEl.textContent = st.data?.isFinalized
                    ? `Đang xem ${formatMonthLabel(st.data.month)} · ${STATUS_LABELS[st.data.status] || st.data.status}`
                    : `${formatMonthLabel(st.data?.month || st.selectedMonth)} chưa chốt lương.`;
            }
            renderPayroll(contentEl, chipsContainer, st.data, document, value => {
                if (monthInput) {
                    monthInput.value = value;
                }
                void controller.loadMonth(value);
            });
        }
    });

    if (reloadBtn) {
        reloadBtn.addEventListener("click", () => {
            void controller.loadMonth(monthInput?.value || null);
        });
    }
    if (monthInput) {
        monthInput.addEventListener("change", () => {
            void controller.loadMonth(monthInput.value || null);
        });
    }

    void controller.loadMonth(null);
})(typeof window !== "undefined" ? window : globalThis);
