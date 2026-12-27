/* Driver GPS panel: single source and single latest-sample sender; business commands stay in driver-execution.js. */
(() => {
    "use strict";

    class DriverGpsPanel {
        constructor(root, { request, csrf, notice, onProximityChange } = {}) {
            this.root = root;
            this.request = request;
            this.csrf = csrf;
            this.notice = notice;
            this.onProximityChange = typeof onProximityChange === "function" ? onProximityChange : null;
            this.notifiedProximityPhaseKey = null;
            this.generation = 0;
            this.binding = 0;
            this.source = "Real";
            this.speed = 5;
            this.scenario = "Normal";
            this.lastAttempt = -Infinity;
            this.inFlight = false;

            const n = (tag, text, className) => {
                const el = document.createElement(tag);
                if (text !== undefined) {
                    el.textContent = text;
                }
                if (className) {
                    el.className = className;
                }
                return el;
            };
            this.node = n;

            this.heading = n("h2", "Mô phỏng GPS", "gps-sim-heading");
            this.badge = n("span", "Dữ liệu mô phỏng", "simulation-badge");
            this.statusChip = n("span", "Đã dừng", "gps-status-chip gps-status-stopped");
            this.topHeader = n("div", undefined, "gps-top-header");
            this.topHeader.append(n("h2", "Vị trí GPS", "gps-title"), this.statusChip);

            this.tools = n("div", undefined, "gps-sim-section");
            this.tools.hidden = true;
            this.reason = n("p", "", "gps-warning-text");
            this.reason.hidden = true;
            this.state = n("p", "Chưa chạy", "gps-state-text");
            this.segmentText = n("p", "", "gps-tech-line");
            this.metrics = n("p", "", "gps-tech-line");
            this.stamp = n("p", "", "gps-tech-note");

            this.sourceSelect = this.select(
                "Nguồn vị trí",
                [["Real", "GPS thiết bị"], ["Simulated", "Mô phỏng"]],
                value => {
                    this.stop();
                    this.source = value;
                    this.render();
                });

            this.speedSelect = this.select(
                "Tốc độ",
                [["1", "×1"], ["5", "×5"], ["10", "×10"]],
                value => {
                    this.speed = Number(value);
                    this.motion?.setSpeed(this.speed);
                });
            this.speedSelect.value = "5";

            this.scenarioSelect = this.select(
                "Kịch bản",
                [
                    ["Normal", "Bình thường"],
                    ["PoorAccuracy", "Độ chính xác kém"],
                    ["LostGps", "Mất GPS"],
                    ["NetworkError", "Lỗi mạng"]
                ],
                value => {
                    this.scenario = value;
                    if (this.motion) {
                        this.motion.scenario = value;
                    }
                    this.sender?.clear();
                    this.latest = null;
                    this.clearProximity();
                    this.render();
                });

            this.confirm = n("input");
            this.confirm.type = "checkbox";
            const confirmation = n("label", "Tôi xác nhận điểm xuất phát dự kiến của đoạn này.");
            confirmation.prepend(this.confirm);

            const simActions = n("div", undefined, "gps-sim-actions");
            this.play = this.button("Chạy đoạn hiện tại", () => void this.start(), "btn btn-driver-primary");
            this.pause = this.button("Tạm dừng", () => {
                this.motion?.pause();
                this.pause.textContent = this.motion?.paused ? "Tiếp tục" : "Tạm dừng";
                this.render();
            });
            this.stopButton = this.button("Dừng", () => this.stop());
            simActions.append(this.play, this.pause, this.stopButton);

            this.tools.append(
                this.heading,
                this.badge,
                this.sourceSelect.parentElement,
                this.speedSelect.parentElement,
                this.scenarioSelect.parentElement,
                this.segmentText,
                confirmation,
                simActions,
                n("p", "Mô phỏng không tự xác nhận đã đến hoặc hoàn tất.", "gps-tech-note"));

            this.device = n("div", undefined, "gps-device-section");
            const deviceActions = n("div", undefined, "gps-primary-actions");
            const startRealBtn = this.button(
                "Bật GPS thiết bị",
                () => {
                    this.source = "Real";
                    this.sourceSelect.value = "Real";
                    void this.start();
                },
                "btn btn-driver-primary");
            const stopRealBtn = this.button("Dừng GPS", () => this.stop());
            deviceActions.append(startRealBtn, stopRealBtn);
            this.device.append(deviceActions);

            this.techDetails = n("details", undefined, "gps-tech-details");
            this.techDetails.open = true;
            this.techDetails.append(n("summary", "Thông tin chi tiết GPS", "gps-tech-summary"));
            const techBody = n("div", undefined, "gps-tech-body");
            techBody.append(this.metrics, this.stamp);
            this.techDetails.append(techBody);

            root.append(this.topHeader, this.state, this.reason, this.tools, this.device, this.techDetails);

            this.visibility = () => {
                const bridge = window.LogisticsDriverBridge?.location;
                if (document.hidden && !bridge?.isBackgroundSupported?.()) {
                    this.dispose();
                }
            };
            document.addEventListener("visibilitychange", this.visibility);
            window.addEventListener("pagehide", () => this.dispose());

            document.addEventListener("submit", event => {
                if (event.target?.action
                    && new URL(event.target.action, location.href).pathname.toLowerCase().includes("/account/logout")) {
                    this.dispose();
                    this.clearSavedPositions();
                }
            }, true);

            window.LogisticsDriverBridge?.auth?.onLogout?.(() => {
                this.dispose();
                this.clearSavedPositions();
            });
        }

        clearSavedPositions() {
            try {
                for (let i = sessionStorage.length - 1; i >= 0; i--) {
                    const key = sessionStorage.key(i);
                    if (key?.startsWith("log32-position:")) {
                        sessionStorage.removeItem(key);
                    }
                }
            } catch {
                // Storage may be unavailable.
            }
        }

        select(label, options, onChange) {
            const labelEl = this.node("label", label);
            const selectEl = this.node("select");
            selectEl.className = "form-select";
            for (const [value, text] of options) {
                const opt = this.node("option", text);
                opt.value = value;
                selectEl.append(opt);
            }
            selectEl.onchange = () => onChange(selectEl.value);
            labelEl.append(selectEl);
            return selectEl;
        }

        button(text, onClick, className = "btn btn-outline-secondary") {
            const btn = this.node("button", text, className);
            btn.type = "button";
            btn.onclick = onClick;
            return btn;
        }

        routeFingerprint(journey) {
            return journey?.segment
                ? (journey.segment.routeFingerprint ?? JSON.stringify([journey.segment.geometry, journey.segment.durationSeconds]))
                : null;
        }

        key() {
            return `log32-position:${this.progress?.tripId}:${this.journey?.basis}:${this.journey?.segment?.key}:${this.routeFingerprint(this.journey)}`;
        }

        saved() {
            try {
                const value = JSON.parse(sessionStorage.getItem(this.key()));
                return value && Number.isFinite(value.fraction) && value.fraction >= 0 && value.fraction <= 1
                    ? value
                    : null;
            } catch {
                return null;
            }
        }

        save() {
            if (!this.motion || !this.journey?.basis) {
                return;
            }
            try {
                sessionStorage.setItem(this.key(), JSON.stringify({ fraction: this.motion.fraction }));
            } catch {
                // Storage may be unavailable.
            }
        }

        clearProximity() {
            this.notifiedProximityPhaseKey = null;
            try {
                this.onProximityChange?.(null);
            } catch {
                // Keep GPS telemetry running even if UI callback fails.
            }
        }

        stop() {
            this.save();
            ++this.generation;
            this.motion?.stop();
            this.motion = null;
            this.sender?.clear();
            this.sender = null;
            this.latest = null;
            this.clearProximity();
            if (this.stopNativeWatch) {
                try {
                    this.stopNativeWatch();
                } catch {
                    // Ignore teardown errors.
                }
                this.stopNativeWatch = null;
            }
            if (this.watch != null) {
                navigator.geolocation?.clearWatch(this.watch);
            }
            this.watch = null;
            clearInterval(this.timer);
            clearInterval(this.fixTimer);
            this.timer = null;
            this.fixTimer = null;
            this.requestFix = null;
            if (this.releaseLock) {
                try {
                    this.releaseLock();
                } catch {
                    // Ignore lease release errors.
                }
                this.releaseLock = null;
            }
            this.pause.textContent = "Tạm dừng";
            this.state.textContent = "Chưa chạy / đã dừng";
            this.render();
        }

        dispose() {
            this.stop();
            clearInterval(this.pollTimer);
            this.pollTimer = null;
            ++this.binding;
        }

        async setProgress(progress) {
            this.dispose();
            this.progress = progress;
            this.journey = null;
            this.needsReload = false;
            this.confirm.checked = false;
            this.lastSample = null;
            this.lastAcknowledged = null;
            const binding = this.binding;
            if (!progress) {
                this.render();
                return;
            }
            await this.refresh(binding);
            if (binding === this.binding && !document.hidden) {
                this.pollTimer = setInterval(() => void this.refresh(binding), 30000);
            }
        }

        async refresh(binding) {
            try {
                const j = await this.request(`execution/${this.progress.tripId}/gps-journey`);
                if (binding !== this.binding || document.hidden) {
                    return false;
                }
                if (this.journey && j.basis !== this.journey.basis) {
                    this.confirm.checked = false;
                    this.stop();
                    this.needsReload = true;
                    this.reason.textContent = "Căn cứ đoạn đã thay đổi. Bấm Tải lại tiến trình trước khi chạy tiếp.";
                }
                if (this.journey?.segment && j.segment && this.routeFingerprint(j) !== this.routeFingerprint(this.journey)) {
                    this.stop();
                    this.confirm.checked = false;
                    this.needsReload = true;
                    this.reason.textContent = "Tuyến di chuyển đã thay đổi. Bấm Tải lại tiến trình để kiểm tra lại điểm xuất phát.";
                }
                if (!j.canSend || (this.source === "Simulated" && (!j.enabled || !j.segment))) {
                    this.stop();
                }
                this.journey = j;
                const oldInterval = this.intervalMs;
                this.intervalMs = Number.isInteger(j.updateIntervalSeconds) && j.updateIntervalSeconds >= 10 && j.updateIntervalSeconds <= 60
                    ? j.updateIntervalSeconds * 1000
                    : 30000;
                this.proximityMeters = Number.isInteger(j.proximityMeters) && j.proximityMeters >= 50 && j.proximityMeters <= 500
                    ? j.proximityMeters
                    : 100;
                if (this.sender) {
                    this.sender.intervalMs = this.intervalMs;
                }
                if (this.requestFix && oldInterval !== this.intervalMs) {
                    clearInterval(this.fixTimer);
                    this.fixTimer = setInterval(this.requestFix, this.intervalMs);
                }
                if (!j.enabled && this.source === "Simulated") {
                    this.source = "Real";
                    this.sourceSelect.value = "Real";
                }
                this.render();
                return true;
            } catch (err) {
                if (binding === this.binding) {
                    const key = this.key();
                    this.stop();
                    if ([401, 403].includes(err.status)) {
                        try {
                            sessionStorage.removeItem(key);
                        } catch {
                            // Storage may be unavailable.
                        }
                    }
                    this.reason.textContent = err.message;
                    this.render();
                }
                return false;
            }
        }

        async acquire(gen) {
            const bridge = window.LogisticsDriverBridge?.location;
            if (bridge && typeof bridge.acquireLease === "function") {
                const lease = await bridge.acquireLease("logistics-driver-gps-source", () => gen === this.generation);
                if (!lease || gen !== this.generation) {
                    try {
                        lease?.release?.();
                    } catch {
                        // Ignore release errors.
                    }
                    if (!lease) {
                        this.reason.textContent = bridge.getLeaseErrorMessage?.()
                            || "GPS đang hoạt động ở tab khác hoặc phiên đã thay đổi. Dừng tab đó rồi bấm Chạy lại.";
                    }
                    return false;
                }
                this.releaseLock = () => lease.release();
                return true;
            }

            if (!navigator.locks) {
                this.reason.textContent = "Trình duyệt chưa hỗ trợ khóa nguồn GPS giữa các tab. Hãy dùng trình duyệt hiện đại trên localhost/HTTPS.";
                return false;
            }
            return await new Promise(resolve => {
                navigator.locks.request("logistics-driver-gps-source", { mode: "exclusive", ifAvailable: true }, lock => {
                    if (!lock || gen !== this.generation) {
                        resolve(false);
                        return;
                    }
                    const held = new Promise(release => {
                        this.releaseLock = release;
                    });
                    resolve(true);
                    return held;
                }).catch(() => resolve(false));
            });
        }

        async start() {
            this.stop();
            const gen = this.generation;
            const binding = this.binding;
            this.sendError = null;

            if (this.needsReload) {
                this.reason.textContent = "Bấm Tải lại tiến trình để đối chiếu căn cứ đã thay đổi.";
                this.render();
                return;
            }
            if (!this.progress || document.hidden || !await this.refresh(binding) || gen !== this.generation) {
                return;
            }

            const j = this.journey;
            if (!j?.canSend) {
                return;
            }
            if (this.source === "Simulated" && (!j.enabled || !j.segment)) {
                this.reason.textContent = j.blockedReason || "Chưa có đoạn được phép chạy.";
                this.render();
                return;
            }

            const saved = this.saved();
            if (this.source === "Simulated" && !saved && !this.confirm.checked) {
                this.reason.textContent = "Xác nhận điểm xuất phát dự kiến trước khi chạy.";
                this.render();
                return;
            }

            if (!await this.acquire(gen)) {
                if (gen === this.generation && !this.reason.textContent) {
                    this.reason.textContent = "GPS đang hoạt động ở tab khác hoặc phiên đã thay đổi. Dừng tab đó rồi bấm Chạy lại.";
                }
                this.render();
                return;
            }
            if (gen !== this.generation || (document.hidden && !window.LogisticsDriverBridge?.location?.isBackgroundSupported?.())) {
                this.releaseLock?.();
                this.releaseLock = null;
                return;
            }

            const trip = this.progress.tripId;
            const isSimulated = this.source === "Simulated";
            const basis = j.basis;

            this.sender = new LogisticsExecutionGps.LatestSender(async (sample, signal) => {
                if (this.scenario === "NetworkError" && isSimulated) {
                    throw new Error("Kịch bản lỗi mạng: mẫu chưa được gửi hoặc xác nhận.");
                }
                return await this.request("gps/location", {
                    method: "POST",
                    signal,
                    headers: {
                        "Content-Type": "application/json",
                        RequestVerificationToken: this.csrf
                    },
                    body: JSON.stringify({
                        tripId: trip,
                        latitude: sample.coords.latitude,
                        longitude: sample.coords.longitude,
                        accuracyMeters: sample.coords.accuracy,
                        capturedAt: new Date(sample.timestamp).toISOString(),
                        sampleId: globalThis.LogisticsDriverUi?.newRequestId?.() || crypto.randomUUID(),
                        isSimulated,
                        journeyBasis: isSimulated ? basis : null
                    })
                });
            }, () => Date.now(), this.intervalMs ?? 30000);

            const accept = sample => {
                const bgOk = window.LogisticsDriverBridge?.location?.isBackgroundSupported?.();
                if (gen !== this.generation || (document.hidden && !bgOk) || !LogisticsExecutionGps.fresh(sample, Date.now())) {
                    return;
                }
                this.latest = sample;
                this.lastSample = sample;
                this.sender?.offer(sample);
                this.near(sample);
                this.render();
            };

            if (isSimulated) {
                try {
                    this.motion = new LogisticsGpsSimulation.Motion(j.segment, {
                        speed: this.speed,
                        fraction: saved?.fraction ?? 0
                    });
                    this.motion.scenario = this.scenario;
                    this.motion.start();
                } catch (err) {
                    this.stop();
                    this.reason.textContent = err.message;
                    this.render();
                    return;
                }
            } else {
                const fail = () => {
                    if (gen !== this.generation) {
                        return;
                    }
                    this.latest = null;
                    this.sender?.clear();
                    this.clearProximity();
                    this.state.textContent = "Mất GPS hoặc quyền vị trí bị từ chối.";
                    this.render();
                };
                const options = { enableHighAccuracy: true, maximumAge: 0, timeout: 15000 };
                const bridge = window.LogisticsDriverBridge?.location;
                if (bridge && typeof bridge.startTracking === "function") {
                    try {
                        this.stopNativeWatch = bridge.startTracking(
                            { tripId: trip, intervalMs: this.intervalMs ?? 30000, options },
                            accept,
                            fail);
                    } catch (err) {
                        this.stop();
                        this.reason.textContent = err.message;
                        this.render();
                        return;
                    }
                } else {
                    if (!navigator.geolocation) {
                        this.stop();
                        this.reason.textContent = "Thiết bị không hỗ trợ GPS.";
                        this.render();
                        return;
                    }
                    try {
                        this.watch = navigator.geolocation.watchPosition(accept, fail, options);
                        this.requestFix = () => {
                            if (gen === this.generation) {
                                navigator.geolocation.getCurrentPosition(accept, fail, options);
                            }
                        };
                        this.fixTimer = setInterval(this.requestFix, this.intervalMs ?? 30000);
                    } catch (err) {
                        this.stop();
                        this.reason.textContent = err.message;
                        this.render();
                        return;
                    }
                }
            }

            this.timer = setInterval(async () => {
                const bgOk = window.LogisticsDriverBridge?.location?.isBackgroundSupported?.();
                if (gen !== this.generation || (document.hidden && !bgOk)) {
                    return;
                }
                if (this.motion) {
                    const sample = this.motion.sample();
                    if (sample) {
                        accept(sample);
                    } else {
                        this.latest = null;
                        this.sender?.clear();
                        this.clearProximity();
                    }
                    this.save();
                    this.render();
                }
                if (this.inFlight || Date.now() - this.lastAttempt < (this.intervalMs ?? 30000) || !LogisticsExecutionGps.fresh(this.latest, Date.now())) {
                    return;
                }
                this.inFlight = true;
                this.lastAttempt = Date.now();
                try {
                    const result = await this.sender?.tick();
                    if (result && gen === this.generation) {
                        this.lastAcknowledged = Date.now();
                        this.sendError = null;
                        this.render();
                    }
                } catch (err) {
                    if (gen === this.generation) {
                        this.sendError = err.message;
                        if ([401, 403, 409].includes(err.status)) {
                            this.stop();
                            void this.refresh(binding);
                        }
                        this.state.textContent = "Lỗi gửi: " + err.message;
                        this.render();
                    }
                } finally {
                    this.inFlight = false;
                }
            }, 1000);

            this.reason.textContent = "";
            this.render();
        }

        near(sample) {
            const p = this.progress;
            const s = p?.stops.find(stop => !["Completed", "Partial", "Failed"].includes(stop.status));
            const held = p?.stops.some(stop => stop.cargo.some(c => c.collectedQuantity > c.deliveredQuantity));
            const noCargo = s?.kind === "Delivery" && s.cargo.every(c => c.collectedQuantity === 0);
            if (s?.arrivedAt || noCargo || (!s && p?.handover?.arrivedAt)) {
                this.clearProximity();
                return;
            }

            const segEnd = this.journey?.segment?.geometry.at(-1) ?? null;
            let meta = null;
            if (s) {
                const coords = segEnd ?? (s.latitude != null && s.longitude != null ? s : null);
                if (coords) {
                    meta = {
                        coords,
                        legacyId: s.id,
                        targetKey: `stop:${s.id}`,
                        kind: "stop",
                        stopId: s.id,
                        label: s.kind === "Pickup" ? "Điểm lấy" : "Điểm giao",
                        address: s.address || "",
                        actionLabel: "Đã đến"
                    };
                }
            } else if (p?.depotReturn?.canConfirm && p.depotReturn.latitude != null && p.depotReturn.longitude != null) {
                meta = {
                    coords: segEnd ?? { latitude: p.depotReturn.latitude, longitude: p.depotReturn.longitude },
                    legacyId: "depot",
                    targetKey: "depot",
                    kind: "depot",
                    stopId: null,
                    label: "Kho công ty",
                    address: p.depotReturn.address || p.companyAddress || "",
                    actionLabel: "Đã về Kho"
                };
            } else if (held && !p?.workCompletedAt && p?.companyLatitude != null && p?.companyLongitude != null) {
                meta = {
                    coords: segEnd ?? { latitude: p.companyLatitude, longitude: p.companyLongitude },
                    legacyId: "company",
                    targetKey: "company",
                    kind: "company",
                    stopId: null,
                    label: "Kho công ty",
                    address: p.companyAddress || "",
                    actionLabel: "Đã đến nơi bàn giao công ty"
                };
            } else if (segEnd) {
                meta = {
                    coords: segEnd,
                    legacyId: this.journey?.segment?.key ?? "segment",
                    targetKey: String(this.journey?.segment?.key ?? "segment"),
                    kind: "segment",
                    stopId: null,
                    label: "Điểm tiếp theo",
                    address: this.journey?.segment?.to || "",
                    actionLabel: "Đã đến"
                };
            }

            const radius = this.proximityMeters ?? 100;
            if (!meta || !LogisticsExecutionGps.near(sample, meta.coords, Date.now(), radius)) {
                this.clearProximity();
                return;
            }

            const rawDistance = LogisticsExecutionGps.distance(sample.coords, meta.coords);
            const atEnd = !!this.motion && this.motion.fraction >= 1;
            const distanceMeters = atEnd ? 0 : Math.max(0, Math.round(rawDistance));
            const arrivedZone = distanceMeters <= 25 || atEnd;
            const payload = {
                tripId: p.tripId,
                targetKey: meta.targetKey,
                kind: meta.kind,
                stopId: meta.stopId,
                label: meta.label,
                address: meta.address,
                actionLabel: meta.actionLabel,
                distanceMeters,
                arrivedZone,
                radiusMeters: radius,
                accuracyMeters: sample.coords.accuracy
            };
            try {
                this.onProximityChange?.(payload);
            } catch {
                // Keep GPS telemetry running even if UI callback fails.
            }

            const phaseKey = `${p.tripId}:${this.journey?.segment?.key ?? meta.targetKey}:${arrivedZone ? "arrived" : "near"}`;
            if (this.notifiedProximityPhaseKey !== phaseKey) {
                this.notifiedProximityPhaseKey = phaseKey;
                window.LogisticsDriverBridge?.notifications?.notifyProximity?.(payload);
            }

            const key = `log32-near:${p.tripId}:${this.journey?.segment?.key ?? meta.legacyId}`;
            try {
                if (sessionStorage.getItem(key)) {
                    return;
                }
                sessionStorage.setItem(key, "1");
            } catch {
                if (this.nearKey === key) {
                    return;
                }
            }
            this.nearKey = key;
            this.notice(arrivedZone
                ? `Bạn đã tới nơi (${meta.label}). Hãy tự xác nhận ${meta.actionLabel}.`
                : `Bạn đang còn khoảng ${distanceMeters} m tới ${meta.label}. Hãy tự xác nhận ${meta.actionLabel} khi tới nơi.`);
        }

        render() {
            const j = this.journey;
            const s = j?.segment;
            const m = this.motion;

            this.tools.hidden = !j?.enabled;
            this.device.hidden = !!j?.enabled;
            this.segmentText.textContent = s
                ? `${s.from} → ${s.to} · ${(s.durationSeconds / 60).toFixed(1)} phút di chuyển (${s.routeBasis.startsWith("SavedPlanning") ? "theo chặng kế hoạch" : "tuyến bổ sung đã xác nhận"})`
                : "Chưa có tuyến/vị trí được hệ thống xác nhận.";

            if (j?.blockedReason) {
                this.reason.textContent = j.blockedReason;
            }
            this.reason.hidden = !this.reason.textContent;

            if (this.timer && !m) {
                this.state.textContent = "Đang chia sẻ GPS thiết bị";
            }
            this.play.disabled = this.needsReload || !j?.canSend || (this.source === "Simulated" && !s) || !!this.timer;
            this.pause.disabled = !m;
            this.stopButton.disabled = !this.timer;
            this.speedSelect.disabled = this.scenarioSelect.disabled = this.source !== "Simulated";

            if (m) {
                this.state.textContent = this.scenario === "LostGps"
                    ? "Mất GPS — không phát mẫu mới"
                    : m.paused
                        ? "Đang đứng yên / tạm dừng"
                        : m.fraction >= 1
                            ? "Đã tới đích — đứng yên, chờ thao tác nghiệp vụ"
                            : "Đang chạy";
            }
            if (this.sendError) {
                this.state.textContent = "Lỗi gửi: " + this.sendError;
            }

            if (this.sendError) {
                this.statusChip.className = "gps-status-chip gps-status-error";
                this.statusChip.textContent = "Lỗi gửi";
            } else if (this.timer && m) {
                this.statusChip.className = "gps-status-chip gps-status-sim";
                this.statusChip.textContent = "Mô phỏng";
            } else if (this.timer) {
                this.statusChip.className = "gps-status-chip gps-status-running";
                this.statusChip.textContent = "Đang gửi";
            } else {
                this.statusChip.className = "gps-status-chip gps-status-stopped";
                this.statusChip.textContent = "Đã dừng";
            }

            this.metrics.textContent = m
                ? `Tiến độ ${(m.fraction * 100).toFixed(1)}% · Còn ${Math.round(m.remainingMetres)} m · Độ chính xác ${this.lastSample?.coords.accuracy ?? "—"} m`
                : "";
            this.stamp.textContent = `Mẫu mới nhất: ${this.lastSample ? new Date(this.lastSample.timestamp).toLocaleTimeString("vi-VN") : "—"} · Xác nhận gần nhất: ${this.lastAcknowledged ? new Date(this.lastAcknowledged).toLocaleTimeString("vi-VN") : "—"}`;
        }
    }

    window.LogisticsGpsPanel = DriverGpsPanel;
})();
