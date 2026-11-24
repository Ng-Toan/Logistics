(() => {
    "use strict";
    const root = document.querySelector("[data-driver-assignments]");
    if (!root) return;
    const list = root.querySelector("[data-assignment-list]");
    const feedback = root.querySelector("[data-assignment-feedback]");
    const refresh = root.querySelector("[data-assignment-refresh]");
    const labels = { Assigned: "Đã phân công", InProgress: "Đang thực hiện", Paused: "Tạm dừng", AwaitingReconciliation: "Chờ đối soát", Completed: "Đã hoàn thành" };
    async function load() {
        if (refresh.disabled) return;
        refresh.disabled = true;
        feedback.textContent = "Đang tải công việc được phân công...";
        try {
            const response = await fetch("/driver-data/gps/trips", { credentials: "same-origin", cache: "no-store" });
            if (response.redirected) { window.location.assign(response.url); return; }
            if (!response.ok) throw new Error("Không tải được công việc. Hãy thử làm mới.");
            const items = await response.json();
            if (!Array.isArray(items)) throw new Error("Dữ liệu công việc chưa hợp lệ.");
            list.replaceChildren();
            for (const item of items) {
                const row = document.createElement("li");
                row.className = "list-group-item";
                row.textContent = `${item.tripCode} · ${labels[item.status] || item.status}`;
                list.append(row);
            }
            feedback.textContent = items.length ? `${items.length} công việc được phân công.` : "Chưa có công việc được phân công.";
        } catch (error) { feedback.textContent = error.message; }
        finally { refresh.disabled = false; }
    }
    refresh.addEventListener("click", load);
    load();
})();
