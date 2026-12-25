(() => {
    "use strict";

    const root = document.querySelector('[data-driver-page="schedule"]');
    if (!root) return;

    const byId = id => document.getElementById(id);
    const weekLabel = byId("scheduleWeekLabel");
    const previous = byId("schedulePrevious");
    const today = byId("scheduleToday");
    const next = byId("scheduleNext");
    const loading = byId("scheduleLoading");
    const error = byId("scheduleError");
    const retry = byId("scheduleRetry");
    const unpublished = byId("scheduleUnpublished");
    const noEntries = byId("scheduleNoEntries");
    const published = byId("schedulePublished");
    const entriesList = byId("scheduleEntries");
    const timeZone = "Asia/Ho_Chi_Minh";
    const dateFormat = new Intl.DateTimeFormat("vi-VN", { timeZone, day: "2-digit", month: "2-digit", year: "numeric" });
    const dateTimeFormat = new Intl.DateTimeFormat("vi-VN", {
        timeZone, weekday: "long", day: "2-digit", month: "2-digit", year: "numeric",
        hour: "2-digit", minute: "2-digit", hourCycle: "h23"
    });
    const entryLabels = { SHIFT: "Ca làm việc", LEAVE: "Nghỉ phép", DAY_OFF: "Ngày nghỉ" };
    const shiftLabels = { MORNING: "Ca sáng", AFTERNOON: "Ca chiều", NIGHT: "Ca đêm" };
    let weekStart = null;
    let requestedDate = null;

    function dateOnly(value) {
        if (!/^\d{4}-\d{2}-\d{2}$/.test(value)) {
            throw new Error("Hệ thống trả về ngày lịch không hợp lệ.");
        }
        const date = new Date(`${value}T00:00:00+07:00`);
        if (Number.isNaN(date.getTime())) {
            throw new Error("Hệ thống trả về ngày lịch không hợp lệ.");
        }
        return date;
    }

    function addDays(value, count) {
        const date = new Date(`${value}T00:00:00Z`);
        if (Number.isNaN(date.getTime())) {
            throw new Error("Không thể xác định tuần lịch.");
        }
        date.setUTCDate(date.getUTCDate() + count);
        return date.toISOString().slice(0, 10);
    }

    function formatMoment(value) {
        const date = new Date(value);
        if (Number.isNaN(date.getTime())) {
            throw new Error("Hệ thống trả về thời gian lịch không hợp lệ.");
        }
        return dateTimeFormat.format(date);
    }

    function appendTime(card, label, value) {
        const row = document.createElement("div");
        row.className = "driver-schedule-time";
        const caption = document.createElement("span");
        caption.textContent = `${label}: `;
        const time = document.createElement("time");
        time.dateTime = value;
        time.textContent = formatMoment(value);
        row.append(caption, time);
        card.append(row);
    }

    function createEntry(entry) {
        if (!entry || !Object.hasOwn(entryLabels, entry.entryType))
            throw new Error("Hệ thống trả về loại mục lịch không hợp lệ.");
        const item = document.createElement("li");
        item.className = "driver-schedule-item";
        const heading = document.createElement("div");
        heading.className = "driver-schedule-item-heading";
        const title = document.createElement("h3");
        title.textContent = entry.entryType === "SHIFT"
            ? (shiftLabels[entry.shiftType] || entryLabels.SHIFT)
            : entryLabels[entry.entryType];
        const type = document.createElement("span");
        type.className = "driver-schedule-type";
        type.textContent = entryLabels[entry.entryType];
        heading.append(title, type);
        item.append(heading);
        appendTime(item, "Bắt đầu", entry.startAt);
        appendTime(item, "Kết thúc", entry.endAt);
        if (entry.note?.trim()) {
            const note = document.createElement("p");
            note.className = "driver-schedule-note";
            note.textContent = entry.note;
            item.append(note);
        }
        return item;
    }

    function setBusy(busy) {
        previous.disabled = busy || !weekStart;
        next.disabled = busy || !weekStart;
        today.disabled = busy;
    }

    async function load(date = null) {
        requestedDate = date;
        setBusy(true);
        loading.hidden = false;
        error.hidden = true;
        retry.hidden = true;
        unpublished.hidden = true;
        noEntries.hidden = true;
        published.hidden = true;
        entriesList.replaceChildren();
        try {
            const query = date ? `?date=${encodeURIComponent(date)}` : "";
            const response = await fetch(`/driver-data/schedule/week${query}`, {
                credentials: "same-origin", cache: "no-store", headers: { Accept: "application/json" }
            });
            if (response.redirected && new URL(response.url).pathname.toLowerCase().startsWith("/account/")) {
                window.location.assign(response.url);
                return;
            }
            if (response.status === 401) {
                window.location.assign("/account/login");
                return;
            }
            if (!response.ok) {
                let message = "Không thể tải lịch làm việc. Hãy thử lại.";
                try { message = (await response.json()).message || message; } catch { /* Keep the safe message. */ }
                throw new Error(message);
            }
            const week = await response.json();
            if (!week || !Array.isArray(week.entries)) throw new Error("Hệ thống trả về lịch không hợp lệ.");
            const start = dateOnly(week.weekStart);
            const end = dateOnly(week.weekEnd);
            const cards = week.entries.map(createEntry);
            weekStart = week.weekStart;
            weekLabel.textContent = `${dateFormat.format(start)} – ${dateFormat.format(end)}`;
            if (week.schedule === null) unpublished.hidden = false;
            else if (week.schedule.status !== "PUBLISHED") throw new Error("Hệ thống trả về trạng thái lịch không hợp lệ.");
            else if (cards.length === 0) noEntries.hidden = false;
            else {
                entriesList.replaceChildren(...cards);
                published.hidden = false;
            }
        } catch (cause) {
            error.textContent = cause.message || "Không thể tải lịch làm việc. Hãy thử lại.";
            error.hidden = false;
            retry.hidden = false;
        } finally {
            loading.hidden = true;
            setBusy(false);
        }
    }

    previous.addEventListener("click", () => load(addDays(weekStart, -7)));
    next.addEventListener("click", () => load(addDays(weekStart, 7)));
    today.addEventListener("click", () => load());
    retry.addEventListener("click", () => load(requestedDate));
    load();
})();
