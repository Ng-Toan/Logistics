(() => {
    "use strict";

    const root = document.querySelector("[data-driver-gps]");
    if (!root) return;

    const tripSelect = document.getElementById("gpsTripSelect");
    const tripMessage = document.getElementById("gpsTripMessage");
    const reloadButton = document.getElementById("gpsReloadTrips");
    const startButton = document.getElementById("gpsStart");
    const stopButton = document.getElementById("gpsStop");
    const status = document.getElementById("gpsStatus");
    const lastSent = document.getElementById("gpsLastSent");
    const antiforgery = document.querySelector("#gpsAntiforgery input[name='__RequestVerificationToken']");
    const minimumIntervalMs = 30000;
    const maximumFixAgeMs = 30000;

    let active = false;
    let watchId = null;
    let sendTimer = null;
    let sessionTimer = null;
    let sampleTimer = null;
    let requestController = null;
    let lastAttemptAt = -Infinity;
    let lastFixTimestamp = -Infinity;
    let pendingFix = null;
    let sending = false;
    let generation = 0;
    let selectedTripId = null;

    function setStatus(message, kind = "neutral") {
        status.textContent = message;
        status.dataset.kind = kind;
    }

    function expired(response) {
        return response.status === 401 || response.status === 403 ||
            (response.redirected && new URL(response.url).pathname.toLowerCase().startsWith("/account/"));
    }

    function goToLogin() {
        stop(false);
        setStatus("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.", "error");
        window.location.assign("/account/login");
    }

    async function responseMessage(response, fallback) {
        try {
            const body = await response.json();
            return typeof body.message === "string" && body.message ? body.message : fallback;
        } catch {
            return fallback;
        }
    }

    async function loadTrips() {
        if (active) return;
        tripSelect.disabled = true;
        startButton.disabled = true;
        reloadButton.disabled = true;
        tripMessage.textContent = "Đang tải chuyến…";
        try {
            const response = await fetch("/driver-data/gps/trips", { cache: "no-store" });
            if (expired(response)) { goToLogin(); return; }
            if (!response.ok) throw new Error(await responseMessage(response, "Không tải được chuyến. Hãy thử lại."));
            const trips = await response.json();
            if (!Array.isArray(trips)) throw new Error("Dữ liệu chuyến không hợp lệ.");
            tripSelect.replaceChildren();
            for (const trip of trips) {
                if (!Number.isSafeInteger(trip.id) || trip.id <= 0) continue;
                const option = document.createElement("option");
                option.value = String(trip.id);
                option.textContent = `${trip.tripCode} · ${trip.status}`;
                tripSelect.append(option);
            }
            const hasTrips = tripSelect.options.length > 0;
            tripSelect.disabled = !hasTrips;
            startButton.disabled = !hasTrips;
            tripMessage.textContent = hasTrips
                ? "Vị trí chỉ được gửi cho chuyến bạn chọn và Backend còn xác nhận được phân công."
                : "Bạn chưa có chuyến đang được phân công để chia sẻ vị trí.";
        } catch (error) {
            tripSelect.replaceChildren();
            tripMessage.textContent = error.message || "Không tải được chuyến. Hãy thử lại.";
        } finally {
            if (!active) reloadButton.disabled = false;
        }
    }

    function stop(showMessage = true) {
        generation++;
        active = false;
        if (watchId !== null) navigator.geolocation.clearWatch(watchId);
        watchId = null;
        clearTimeout(sendTimer);
        clearInterval(sessionTimer);
        clearInterval(sampleTimer);
        sendTimer = null;
        sessionTimer = null;
        sampleTimer = null;
        requestController?.abort();
        requestController = null;
        pendingFix = null;
        sending = false;
        selectedTripId = null;
        tripSelect.disabled = tripSelect.options.length === 0;
        reloadButton.disabled = false;
        startButton.disabled = tripSelect.options.length === 0;
        stopButton.disabled = true;
        if (showMessage) setStatus("Đã tắt chia sẻ vị trí.");
    }

    function scheduleSend(currentGeneration) {
        if (!active || currentGeneration !== generation || sending || !pendingFix) return;
        clearTimeout(sendTimer);
        const delay = Math.max(0, minimumIntervalMs - (performance.now() - lastAttemptAt));
        sendTimer = setTimeout(() => {
            sendTimer = null;
            void sendLatest(currentGeneration);
        }, delay);
    }

    async function sendLatest(currentGeneration) {
        if (!active || currentGeneration !== generation || sending || !pendingFix) return;
        const fix = pendingFix;
        pendingFix = null;
        if (Date.now() - fix.timestamp > maximumFixAgeMs) {
            setStatus("Đang chờ vị trí GPS mới…", "pending");
            return;
        }

        sending = true;
        lastAttemptAt = performance.now();
        const controller = new AbortController();
        requestController = controller;
        const timeout = setTimeout(() => controller.abort(), 20000);
        setStatus("Đang gửi vị trí mới…", "pending");
        try {
            const response = await fetch("/driver-data/gps/location", {
                method: "POST",
                headers: { "Content-Type": "application/json", "RequestVerificationToken": antiforgery.value },
                body: JSON.stringify({
                    tripId: selectedTripId,
                    latitude: fix.latitude,
                    longitude: fix.longitude,
                    accuracyMeters: fix.accuracy
                }),
                signal: controller.signal
            });
            if (!active || currentGeneration !== generation) return;
            if (expired(response)) { goToLogin(); return; }
            if (!response.ok) throw new Error(await responseMessage(response, "Backend chưa xác nhận vị trí. Hãy thử lại."));
            const update = await response.json();
            if (!active || currentGeneration !== generation) return;
            const recordedAt = new Date(update.recordedAt);
            lastSent.textContent = Number.isNaN(recordedAt.getTime())
                ? "Vị trí mới đã được Backend xác nhận."
                : `Lần gửi thành công gần nhất: ${recordedAt.toLocaleString("vi-VN", { timeZone: "Asia/Ho_Chi_Minh" })}`;
            setStatus("Đang chia sẻ vị trí.", "sharing");
        } catch (error) {
            if (active && currentGeneration === generation)
                setStatus(error.name === "AbortError"
                    ? "Mất kết nối khi gửi vị trí. Chờ vị trí mới để thử lại."
                    : error.message || "Không gửi được vị trí. Chờ vị trí mới để thử lại.", "error");
        } finally {
            clearTimeout(timeout);
            if (requestController === controller) requestController = null;
            if (active && currentGeneration === generation) {
                sending = false;
                scheduleSend(currentGeneration);
            }
        }
    }

    function onPosition(position, currentGeneration) {
        if (!active || currentGeneration !== generation) return;
        const { latitude, longitude, accuracy } = position.coords;
        const timestamp = position.timestamp;
        if (!Number.isFinite(latitude) || Math.abs(latitude) > 90 ||
            !Number.isFinite(longitude) || Math.abs(longitude) > 180 ||
            !Number.isFinite(timestamp) || timestamp <= lastFixTimestamp ||
            timestamp < Date.now() - maximumFixAgeMs || timestamp > Date.now() + 5000) return;
        lastFixTimestamp = timestamp;
        pendingFix = {
            latitude, longitude, timestamp,
            accuracy: Number.isFinite(accuracy) && accuracy >= 0 ? accuracy : null
        };
        scheduleSend(currentGeneration);
    }

    function onPositionError(error, currentGeneration) {
        if (!active || currentGeneration !== generation) return;
        if (error.code === 1) {
            stop(false);
            setStatus("Quyền truy cập vị trí bị từ chối. Hãy cấp quyền trong trình duyệt rồi bật lại.", "error");
        } else {
            setStatus("Không lấy được vị trí mới. Kiểm tra GPS hoặc kết nối rồi thử lại.", "error");
        }
    }

    async function checkSession(currentGeneration) {
        try {
            const response = await fetch("/driver-data/gps/session", { cache: "no-store" });
            if (!active || currentGeneration !== generation) return;
            if (expired(response)) goToLogin();
        } catch {
            if (active && currentGeneration === generation)
                setStatus("Mất kết nối. Chưa thể xác minh phiên đăng nhập.", "error");
        }
    }

    function start() {
        if (active || !antiforgery || !navigator.geolocation) {
            if (!navigator.geolocation) setStatus("Trình duyệt không hỗ trợ GPS hoặc trang chưa dùng kết nối an toàn.", "error");
            return;
        }
        const tripId = Number(tripSelect.value);
        if (!Number.isSafeInteger(tripId) || tripId <= 0) return;
        active = true;
        const currentGeneration = ++generation;
        selectedTripId = tripId;
        pendingFix = null;
        tripSelect.disabled = true;
        reloadButton.disabled = true;
        startButton.disabled = true;
        stopButton.disabled = false;
        setStatus("Đang xin quyền truy cập vị trí…", "pending");
        try {
            watchId = navigator.geolocation.watchPosition(
                position => onPosition(position, currentGeneration),
                error => onPositionError(error, currentGeneration),
                { enableHighAccuracy: true, maximumAge: 0, timeout: 20000 }
            );
            sessionTimer = setInterval(() => void checkSession(currentGeneration), minimumIntervalMs);
            // A stationary device may not produce watchPosition callbacks. Request a fresh fix each cycle.
            sampleTimer = setInterval(() => {
                if (!active || currentGeneration !== generation) return;
                navigator.geolocation.getCurrentPosition(
                    position => onPosition(position, currentGeneration),
                    error => onPositionError(error, currentGeneration),
                    { enableHighAccuracy: true, maximumAge: 0, timeout: 20000 }
                );
            }, minimumIntervalMs);
        } catch {
            stop(false);
            setStatus("Không thể bật vị trí. Hãy kiểm tra quyền truy cập GPS.", "error");
        }
    }

    reloadButton.addEventListener("click", () => void loadTrips());
    startButton.addEventListener("click", start);
    stopButton.addEventListener("click", () => stop());
    window.addEventListener("pagehide", () => stop(false));
    document.addEventListener("visibilitychange", () => {
        if (document.hidden && active) stop();
    });
    document.addEventListener("submit", event => {
        if (event.target instanceof HTMLFormElement &&
            new URL(event.target.action).pathname.toLowerCase().includes("/account/logout")) stop(false);
    }, true);

    void loadTrips();
})();
