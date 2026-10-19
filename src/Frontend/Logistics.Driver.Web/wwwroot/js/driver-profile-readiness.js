(() => {
    "use strict";
    const root = document.querySelector("[data-driver-page]");
    if (!root) return;
    const overview = root.dataset.driverPage === "overview";
    const prefix = overview ? "readiness" : "profile";
    const byId = id => document.getElementById(id);
    const loading = byId(`${prefix}Loading`);
    const error = byId(`${prefix}Error`);
    const retry = byId(`${prefix}Retry`);
    const content = byId(`${prefix}Content`);
    let currentStatus = null;

    async function readError(response) {
        try {
            const body = await response.json();
            return body.message || "Không thể xử lý yêu cầu. Hãy thử lại.";
        } catch { return "Không thể xử lý yêu cầu. Hãy thử lại."; }
    }

    function showError(message) {
        loading.hidden = true;
        error.textContent = message;
        error.hidden = false;
        retry.hidden = false;
    }

    function showReadiness(value) {
        currentStatus = value;
        byId("readinessValue").textContent = value === "READY" ? "Sẵn sàng" : "Chưa sẵn sàng";
        root.querySelectorAll("[data-readiness]").forEach(button => {
            button.setAttribute("aria-pressed", String(button.dataset.readiness === value));
        });
    }

    async function load() {
        loading.hidden = false;
        error.hidden = true;
        retry.hidden = true;
        content.hidden = true;
        try {
            const response = await fetch("/driver-data/profile", { credentials: "same-origin", cache: "no-store" });
            if (response.redirected && response.url.includes("/account/login")) {
                window.location.assign(response.url);
                return;
            }
            if (!response.ok) throw new Error(await readError(response));
            const profile = await response.json();
            if (overview) {
                if (!["READY", "NOT_READY"].includes(profile.readiness))
                    throw new Error("Không thể xác nhận trạng thái sẵn sàng. Hãy thử tải lại.");
                showReadiness(profile.readiness);
            } else {
                root.querySelectorAll("[data-profile]").forEach(node => {
                    const key = node.dataset.profile;
                    node.textContent = profile[key] ?? "Chưa có thông tin";
                });
            }
            loading.hidden = true;
            content.hidden = false;
        } catch (cause) { showError(cause.message || "Không thể tải dữ liệu. Hãy thử lại."); }
    }

    retry.addEventListener("click", load);
    if (overview) {
        const buttons = [...root.querySelectorAll("[data-readiness]")];
        const message = byId("readinessMessage");
        buttons.forEach(button => button.addEventListener("click", async () => {
            if (button.dataset.readiness === currentStatus) {
                if (!button.matches(":focus-visible")) button.blur();
                return;
            }
            buttons.forEach(item => item.disabled = true);
            message.textContent = "";
            try {
                const token = root.querySelector("[name='__RequestVerificationToken']").value;
                const response = await fetch("/driver-data/readiness", {
                    method: "POST", credentials: "same-origin",
                    headers: { "Content-Type": "application/json", "RequestVerificationToken": token },
                    body: JSON.stringify({ status: button.dataset.readiness })
                });
                if (response.redirected && response.url.includes("/account/login")) {
                    window.location.assign(response.url);
                    return;
                }
                if (!response.ok) throw new Error(await readError(response));
                const result = await response.json();
                if (!["READY", "NOT_READY"].includes(result.readiness))
                    throw new Error("Không thể xác nhận trạng thái mới. Hãy tải lại.");
                showReadiness(result.readiness);
                message.textContent = "";
            } catch (cause) {
                message.textContent = cause.message || "Cập nhật thất bại. Trạng thái chưa được xác nhận.";
            } finally {
                buttons.forEach(item => item.disabled = false);
                if (!button.matches(":focus-visible")) button.blur();
            }
        }));
    }
    load();
})();
