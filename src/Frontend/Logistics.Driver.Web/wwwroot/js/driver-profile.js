(() => {
    "use strict";
    const root = document.querySelector("[data-driver-page]");
    if (!root) return;
    const prefix = "profile";
    const byId = id => document.getElementById(id);
    const loading = byId(`${prefix}Loading`);
    const error = byId(`${prefix}Error`);
    const retry = byId(`${prefix}Retry`);
    const content = byId(`${prefix}Content`);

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

                root.querySelectorAll("[data-profile]").forEach(node => {
                    const key = node.dataset.profile;
                    node.textContent = profile[key] ?? "Chưa có thông tin";
                });
            loading.hidden = true;
            content.hidden = false;
        } catch (cause) { showError(cause.message || "Không thể tải dữ liệu. Hãy thử lại."); }
    }

    retry.addEventListener("click", load);
    load();
})();
