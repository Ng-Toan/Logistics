(() => {
    "use strict";

    const root = document.querySelector("[data-driver-page]");
    if (!root) {
        return;
    }

    const byId = id => document.getElementById(id);
    const loading = byId("profileLoading");
    const error = byId("profileError");
    const retry = byId("profileRetry");
    const content = byId("profileContent");

    const employmentLabels = {
        ACTIVE: "Đang làm việc",
        ON_LEAVE: "Đang nghỉ phép",
        TERMINATED: "Đã nghỉ việc"
    };

    function formatDate(value) {
        if (typeof value !== "string") {
            return null;
        }

        const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value.trim());
        if (!match) {
            return value;
        }

        return `${match[3]}/${match[2]}/${match[1]}`;
    }

    function formatField(key, value) {
        if (value === null || value === undefined || value === "") {
            return "Chưa có thông tin";
        }

        if (key === "licenseExpiresAt") {
            return formatDate(String(value)) || "Chưa có thông tin";
        }

        if (key === "employmentStatus") {
            const code = String(value).trim().toUpperCase();
            return Object.hasOwn(employmentLabels, code) ? employmentLabels[code] : String(value);
        }

        return String(value);
    }

    async function readError(response) {
        try {
            const body = await response.json();
            return body.message || "Không thể xử lý yêu cầu. Hãy thử lại.";
        } catch {
            return "Không thể xử lý yêu cầu. Hãy thử lại.";
        }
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
            const response = await fetch("/driver-data/profile", {
                credentials: "same-origin",
                cache: "no-store"
            });
            if (response.redirected && response.url.includes("/account/login")) {
                window.location.assign(response.url);
                return;
            }
            if (!response.ok) {
                throw new Error(await readError(response));
            }

            const profile = await response.json();
            root.querySelectorAll("[data-profile]").forEach(node => {
                const key = node.dataset.profile;
                node.textContent = formatField(key, profile[key]);
            });
            loading.hidden = true;
            content.hidden = false;
        } catch (cause) {
            showError(cause.message || "Không thể tải dữ liệu. Hãy thử lại.");
        }
    }

    retry.addEventListener("click", load);
    load();
})();
