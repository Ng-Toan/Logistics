(() => {
    "use strict";
    const root = document.getElementById("realtimeApp");
    if (!root) return;
    const api = root.dataset.apiBaseUrl;
    const byId = id => document.getElementById(id);
    let accessToken = null;
    let refreshToken = null;
    let expiresAt = null;
    let connection = null;
    let tripId = null;
    let retryTimer = null;
    let sendingLocation = false;
    const latestLocationIds = new Map();

    function rememberLocation(trip, id) {
        if (id <= (latestLocationIds.get(trip) || 0)) return false;
        latestLocationIds.set(trip, id);
        return true;
    }

    function log(message) {
        const item = document.createElement("li");
        item.className = "list-group-item";
        item.textContent = `${new Date().toLocaleTimeString()}  ${message}`;
        byId("eventLog").prepend(item);
        while (byId("eventLog").children.length > 100) byId("eventLog").lastElementChild.remove();
    }
    function connectionStatus(message) { byId("connectionStatus").textContent = message; }
    function selectedTrip() { return Number(byId("tripSelect").value); }

    async function postJson(path, body) {
        const response = await fetch(new URL(path, api), {
            method: "POST", headers: { "Content-Type": "application/json" },
            body: JSON.stringify(body)
        });
        if (!response.ok) throw new Error("Đăng nhập hoặc làm mới phiên thất bại.");
        return response.json();
    }

    async function tokenForHub() {
        if (expiresAt && Date.parse(expiresAt) < Date.now() + 60000 && refreshToken) {
            const session = await postJson("api/auth/refresh", { refreshToken });
            accessToken = session.accessToken;
            refreshToken = session.refreshToken;
            expiresAt = session.accessTokenExpiresAt;
        }
        return accessToken;
    }

    async function listTrips() {
        const response = await fetch(new URL("api/realtime/trips", api), {
            headers: { Authorization: `Bearer ${await tokenForHub()}` }
        });
        if (!response.ok) throw new Error("Không thể tải chuyến được phân công.");
        const items = await response.json();
        byId("tripSelect").replaceChildren();
        for (const trip of items) {
            const option = document.createElement("option");
            option.value = trip.id;
            option.textContent = `${trip.tripCode} (TripId ${trip.id})`;
            byId("tripSelect").append(option);
        }
        byId("joinButton").disabled = items.length === 0;
        if (!items.length) log("Chưa có chuyến được phân công. Cần dữ liệu Driver/Trip thật để thử GPS.");
    }

    async function joinSelected() {
        const nextTrip = selectedTrip();
        if (!nextTrip || !connection || connection.state !== signalR.HubConnectionState.Connected) return;
        if (tripId && tripId !== nextTrip) await connection.invoke("LeaveTrip", tripId);
        const snapshot = await connection.invoke("JoinTrip", nextTrip);
        tripId = nextTrip;
        if (snapshot.lastLocation) rememberLocation(nextTrip, snapshot.lastLocation.locationId);
        byId("tripStatus").textContent = `Trạng thái: ${snapshot.status}`;
        log(`Đồng bộ lại ${snapshot.tripCode}; GPS cuối: ${snapshot.lastLocation ? `${snapshot.lastLocation.latitude}, ${snapshot.lastLocation.longitude}` : "chưa có"}`);
        byId("sendSimulated").disabled = false;
        byId("sendReal").disabled = false;
        byId("sendDemoStatus").disabled = false;
    }

    async function connect() {
        if (!accessToken || !window.signalR) {
            connectionStatus("Thiếu thư viện SignalR hoặc chưa đăng nhập");
            return;
        }
        if (!connection) {
            connection = new signalR.HubConnectionBuilder()
                .withUrl(new URL("hubs/logistics", api).toString(), { accessTokenFactory: tokenForHub })
                .withAutomaticReconnect([0, 2000, 5000, 10000])
                .build();
            connection.on("DriverLocationUpdated", event => {
                if (event.tripId === tripId && rememberLocation(event.tripId, event.locationId))
                    log(`GPS: ${event.latitude}, ${event.longitude}`);
            });
            connection.on("TripStatusUpdated", event => {
                if (event.tripId !== tripId) return;
                byId("tripStatus").textContent = `Trạng thái: ${event.status}${event.isDemo ? " (demo)" : ""}`;
                log(`Trạng thái: ${event.status}${event.isDemo ? " (demo)" : ""}`);
            });
            connection.on("NewAssignmentReceived", event => { log(`Có đề nghị phân công cho chuyến ${event.tripId}`); listTrips().catch(() => {}); });
            connection.on("AssignmentExpired", event => { log(`Đề nghị ${event.offerId} đã hết hạn`); listTrips().catch(() => {}); });
            connection.onreconnecting(() => connectionStatus("Đang kết nối lại..."));
            connection.onreconnected(async () => {
                connectionStatus("Đã kết nối lại");
                if (tripId) {
                    const previous = tripId;
                    tripId = null;
                    byId("tripSelect").value = String(previous);
                    try { await joinSelected(); } catch (error) { log(error.message); }
                }
                await listTrips().catch(() => {});
            });
            connection.onclose(() => {
                connectionStatus("Mất kết nối; đang thử lại...");
                clearTimeout(retryTimer);
                retryTimer = setTimeout(() => connect().catch(() => {}), 5000);
            });
        }
        try {
            if (connection.state === signalR.HubConnectionState.Disconnected) await connection.start();
            connectionStatus("Đã kết nối");
            if (tripId) {
                const previous = tripId;
                tripId = null;
                byId("tripSelect").value = String(previous);
                await joinSelected();
            }
        } catch (error) {
            connectionStatus("Không thể kết nối; sẽ thử lại");
            clearTimeout(retryTimer);
            retryTimer = setTimeout(() => connect().catch(() => {}), 5000);
        }
    }

    byId("loginButton").addEventListener("click", async () => {
        byId("loginButton").disabled = true;
        byId("loginMessage").textContent = "Đang đăng nhập...";
        try {
            const session = await postJson("api/auth/driver/login", {
                username: byId("username").value.trim(), password: byId("password").value,
                deviceName: "Logistics Driver Web"
            });
            byId("password").value = "";
            if (session.mustChangePassword) throw new Error("Tài khoản cần đổi mật khẩu tạm trước khi dùng realtime.");
            clearTimeout(retryTimer);
            if (connection) {
                await connection.stop();
                connection = null;
            }
            clearTimeout(retryTimer);
            tripId = null;
            byId("sendSimulated").disabled = true;
            byId("sendReal").disabled = true;
            byId("sendDemoStatus").disabled = true;
            accessToken = session.accessToken;
            refreshToken = session.refreshToken;
            expiresAt = session.accessTokenExpiresAt;
            byId("loginMessage").textContent = `Đã đăng nhập: ${session.username}`;
            await listTrips();
            await connect();
        } catch (error) { byId("loginMessage").textContent = error.message; }
        finally { byId("loginButton").disabled = false; }
    });
    byId("joinButton").addEventListener("click", () => joinSelected().catch(error => log(error.message)));
    byId("sendSimulated").addEventListener("click", () => sendLocation(Number(byId("latitude").value), Number(byId("longitude").value), null, true));
    byId("sendReal").addEventListener("click", () => {
        if (!navigator.geolocation) { log("Trình duyệt không hỗ trợ GPS."); return; }
        navigator.geolocation.getCurrentPosition(
            position => sendLocation(position.coords.latitude, position.coords.longitude, position.coords.accuracy, false),
            error => log(`Không lấy được GPS: ${error.message}`));
    });
    byId("sendDemoStatus").addEventListener("click", async () => {
        try { await connection.invoke("SendDemoTripStatus", tripId); }
        catch (error) { log(error.message); }
    });

    async function sendLocation(latitude, longitude, accuracyMeters, isSimulated) {
        if (!Number.isFinite(latitude) || !Number.isFinite(longitude)) { log("Tọa độ không hợp lệ."); return; }
        if (sendingLocation) return;
        sendingLocation = true;
        byId("sendSimulated").disabled = true;
        byId("sendReal").disabled = true;
        try {
            await connection.invoke("SendLocation", { tripId, latitude, longitude, accuracyMeters, isSimulated });
            log("Đã lưu GPS; server đang phát realtime.");
        } catch (error) { log(`Không gửi được GPS: ${error.message}`); }
        finally {
            sendingLocation = false;
            byId("sendSimulated").disabled = !tripId;
            byId("sendReal").disabled = !tripId;
        }
    }
})();
