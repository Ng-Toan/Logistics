/* Unified Web / Hybrid Mobile bridge for Driver Web (Option A Capacitor-ready). */
(function (root) {
    "use strict";

    const MAX_IMAGE_SIDE = 1920;
    const MAX_PIXEL_BUDGET = 25000000;
    const COMPRESS_THRESHOLD_BYTES = 2000000;
    const DEFAULT_MAX_FILE_BYTES = 5000000;

    function buildMapUrl(lat, lng) {
        if (typeof lat !== "number" || typeof lng !== "number") {
            return null;
        }
        if (!Number.isFinite(lat) || !Number.isFinite(lng)) {
            return null;
        }
        if (lat < -90 || lat > 90 || lng < -180 || lng > 180) {
            return null;
        }
        if (lat === 0 && lng === 0) {
            return null;
        }
        return `https://www.google.com/maps/dir/?api=1&destination=${encodeURIComponent(String(lat))},${encodeURIComponent(String(lng))}`;
    }

    function createStorageAdapter(nativeStorage, webStorage) {
        const memory = new Map();

        function safeWebGet(key) {
            if (!webStorage || typeof webStorage.getItem !== "function") {
                return undefined;
            }
            try {
                const raw = webStorage.getItem(key);
                return raw === null ? null : raw;
            } catch {
                return undefined;
            }
        }

        function safeWebSet(key, raw) {
            if (!webStorage || typeof webStorage.setItem !== "function") {
                return false;
            }
            try {
                webStorage.setItem(key, raw);
                return true;
            } catch {
                return false;
            }
        }

        function safeWebRemove(key) {
            if (!webStorage || typeof webStorage.removeItem !== "function") {
                return;
            }
            try {
                webStorage.removeItem(key);
            } catch {
                // Ignore storage removal errors.
            }
        }

        return {
            getJson(key) {
                if (typeof key !== "string" || !key) {
                    return null;
                }
                let raw;
                if (nativeStorage && typeof nativeStorage.getItem === "function") {
                    try {
                        raw = nativeStorage.getItem(key);
                    } catch {
                        raw = undefined;
                    }
                }
                if (raw === undefined) {
                    raw = safeWebGet(key);
                }
                if ((raw === undefined || raw === null) && memory.has(key)) {
                    raw = memory.get(key);
                }
                if (!raw || typeof raw !== "string") {
                    return null;
                }
                try {
                    return JSON.parse(raw);
                } catch {
                    safeWebRemove(key);
                    memory.delete(key);
                    return null;
                }
            },

            setJson(key, value) {
                if (typeof key !== "string" || !key) {
                    return false;
                }
                let raw;
                try {
                    raw = JSON.stringify(value);
                } catch {
                    return false;
                }
                if (nativeStorage && typeof nativeStorage.setItem === "function") {
                    try {
                        nativeStorage.setItem(key, raw);
                        memory.delete(key);
                        return true;
                    } catch {
                        // Fall through to web storage / memory.
                    }
                }
                if (safeWebSet(key, raw)) {
                    memory.delete(key);
                    return true;
                }
                memory.set(key, raw);
                return true;
            },

            remove(key) {
                if (typeof key !== "string" || !key) {
                    return;
                }
                memory.delete(key);
                if (nativeStorage && typeof nativeStorage.removeItem === "function") {
                    try {
                        nativeStorage.removeItem(key);
                    } catch {
                        // Ignore native remove errors.
                    }
                }
                safeWebRemove(key);
            },

            clearPrefix(prefix) {
                if (typeof prefix !== "string" || !prefix) {
                    return;
                }
                for (const key of [...memory.keys()]) {
                    if (key.startsWith(prefix)) {
                        memory.delete(key);
                    }
                }
                if (nativeStorage && typeof nativeStorage.clearPrefix === "function") {
                    try {
                        nativeStorage.clearPrefix(prefix);
                    } catch {
                        // Ignore native clearPrefix errors.
                    }
                }
                if (webStorage && typeof webStorage.key === "function" && typeof webStorage.length === "number") {
                    try {
                        for (let i = webStorage.length - 1; i >= 0; i--) {
                            const key = webStorage.key(i);
                            if (key && key.startsWith(prefix)) {
                                webStorage.removeItem(key);
                            }
                        }
                    } catch {
                        // Ignore web storage iteration errors.
                    }
                }
            }
        };
    }

    function createNetworkAdapter(win, nav) {
        const listeners = new Set();

        function isOnline() {
            if (nav && typeof nav.onLine === "boolean") {
                return nav.onLine;
            }
            return true;
        }

        function emit() {
            const online = isOnline();
            for (const fn of listeners) {
                try {
                    fn(online);
                } catch {
                    // Ignore subscriber exceptions.
                }
            }
        }

        if (win && typeof win.addEventListener === "function") {
            win.addEventListener("online", emit);
            win.addEventListener("offline", emit);
        }

        return {
            isOnline,
            onStatusChange(callback) {
                if (typeof callback !== "function") {
                    return () => {};
                }
                listeners.add(callback);
                try {
                    callback(isOnline());
                } catch {
                    // Ignore initial notification errors.
                }
                return () => listeners.delete(callback);
            }
        };
    }

    function toJpegFileName(name) {
        const clean = String(name || "photo").trim() || "photo";
        const dot = clean.lastIndexOf(".");
        const stem = dot > 0 ? clean.slice(0, dot) : clean;
        return `${stem}.jpg`;
    }

    function canvasToJpegBlob(canvas, quality) {
        return new Promise((resolve, reject) => {
            if (typeof canvas.toBlob !== "function") {
                reject(new Error("Canvas toBlob unavailable."));
                return;
            }
            try {
                canvas.toBlob(blob => {
                    if (blob) {
                        resolve(blob);
                    } else {
                        reject(new Error("Canvas produced empty blob."));
                    }
                }, "image/jpeg", quality);
            } catch (err) {
                reject(err);
            }
        });
    }

    function decodeImageWithElement(file, win) {
        return new Promise((resolve, reject) => {
            if (!win?.Image || !win?.URL?.createObjectURL) {
                reject(new Error("Image decode unavailable."));
                return;
            }
            const url = win.URL.createObjectURL(file);
            const img = new win.Image();
            img.onload = () => {
                try {
                    win.URL.revokeObjectURL(url);
                } catch {
                    // Ignore revoke errors.
                }
                resolve({
                    width: img.naturalWidth || img.width || 0,
                    height: img.naturalHeight || img.height || 0,
                    drawTo: (ctx, w, h) => ctx.drawImage(img, 0, 0, w, h),
                    close: () => {}
                });
            };
            img.onerror = () => {
                try {
                    win.URL.revokeObjectURL(url);
                } catch {
                    // Ignore revoke errors.
                }
                reject(new Error("Không đọc được dữ liệu ảnh."));
            };
            img.src = url;
        });
    }

    async function decodeImage(file, win) {
        if (typeof win?.createImageBitmap === "function") {
            const bitmap = await win.createImageBitmap(file);
            return {
                width: bitmap.width || 0,
                height: bitmap.height || 0,
                drawTo: (ctx, w, h) => ctx.drawImage(bitmap, 0, 0, w, h),
                close: () => {
                    try {
                        bitmap.close?.();
                    } catch {
                        // Ignore close errors.
                    }
                }
            };
        }
        return decodeImageWithElement(file, win);
    }

    function createMediaAdapter(win, doc) {
        let lightboxDialog = null;
        let lightboxImg = null;
        let lightboxTitle = null;
        let lastTrigger = null;

        function ensureLightbox() {
            if (lightboxDialog || !doc || typeof doc.createElement !== "function" || !doc.body) {
                return lightboxDialog;
            }
            const dialog = doc.createElement("dialog");
            dialog.id = "driverPhotoLightbox";
            dialog.className = "driver-lightbox-dialog";
            dialog.setAttribute?.("aria-modal", "true");
            dialog.setAttribute?.("aria-labelledby", "driverPhotoLightboxTitle");

            const header = doc.createElement("div");
            header.className = "d-flex align-items-center justify-content-between gap-2";

            const title = doc.createElement("h2");
            title.id = "driverPhotoLightboxTitle";
            title.className = "h6 mb-0 text-truncate";

            const closeBtn = doc.createElement("button");
            closeBtn.type = "button";
            closeBtn.className = "btn btn-outline-secondary driver-touch-btn";
            closeBtn.textContent = "Đóng";
            closeBtn.addEventListener("click", () => dialog.close?.());

            header.append(title, closeBtn);

            const img = doc.createElement("img");
            img.className = "driver-lightbox-img";
            img.alt = "";

            dialog.append(header, img);
            dialog.addEventListener("click", event => {
                if (event.target === dialog) {
                    dialog.close?.();
                }
            });
            dialog.addEventListener("close", () => {
                img.removeAttribute?.("src");
                if (lastTrigger && typeof lastTrigger.focus === "function") {
                    try {
                        lastTrigger.focus();
                    } catch {
                        // Ignore focus errors if element unmounted.
                    }
                }
                lastTrigger = null;
            });

            doc.body.append(dialog);
            lightboxDialog = dialog;
            lightboxImg = img;
            lightboxTitle = title;
            return dialog;
        }

        return {
            async preparePhoto(file, limits = {}) {
                const maxFileBytes = Number.isFinite(limits.maxFileBytes) && limits.maxFileBytes > 0
                    ? limits.maxFileBytes
                    : DEFAULT_MAX_FILE_BYTES;
                if (!file) {
                    return { ok: false, error: "Chưa chọn tệp ảnh hợp lệ." };
                }

                const mime = String(file.type || "").toLowerCase();
                const isSupportedDirect = mime === "image/jpeg" || mime === "image/png";
                const isConvertibleImage = mime.startsWith("image/");

                if (!isConvertibleImage && mime !== "") {
                    return { ok: false, error: "Chỉ hỗ trợ ảnh JPG hoặc PNG." };
                }

                const hasCanvas = Boolean(doc && typeof doc.createElement === "function" && (win?.createImageBitmap || win?.Image));
                if (!hasCanvas) {
                    if (!isSupportedDirect) {
                        return { ok: false, error: "Chỉ hỗ trợ ảnh JPG hoặc PNG." };
                    }
                    return { ok: true, file, transformed: false };
                }

                const needsTransform = !isSupportedDirect || file.size > COMPRESS_THRESHOLD_BYTES;
                if (!needsTransform) {
                    return { ok: true, file, transformed: false };
                }

                let decoded = null;
                try {
                    decoded = await decodeImage(file, win);
                    const width = decoded.width;
                    const height = decoded.height;
                    if (width <= 0 || height <= 0) {
                        throw new Error("Kích thước ảnh không hợp lệ.");
                    }
                    if (width * height > MAX_PIXEL_BUDGET) {
                        return { ok: false, error: "Độ phân giải ảnh quá lớn (vượt giới hạn 25 MP)." };
                    }

                    const scale = Math.min(1, MAX_IMAGE_SIDE / Math.max(width, height));
                    const targetWidth = Math.max(1, Math.round(width * scale));
                    const targetHeight = Math.max(1, Math.round(height * scale));
                    const canvas = doc.createElement("canvas");
                    canvas.width = targetWidth;
                    canvas.height = targetHeight;
                    const ctx = canvas.getContext?.("2d");
                    if (!ctx) {
                        throw new Error("Trình duyệt không hỗ trợ nén ảnh.");
                    }
                    decoded.drawTo(ctx, targetWidth, targetHeight);

                    let blob = await canvasToJpegBlob(canvas, 0.82);
                    if (blob.size > COMPRESS_THRESHOLD_BYTES) {
                        blob = await canvasToJpegBlob(canvas, 0.65);
                    }
                    if (blob.size > maxFileBytes) {
                        return { ok: false, error: `Ảnh sau khi nén vẫn vượt giới hạn ${Math.floor(maxFileBytes / 1000000)} MB.` };
                    }

                    const fileName = toJpegFileName(file.name);
                    const prepared = typeof win?.File === "function"
                        ? new win.File([blob], fileName, { type: "image/jpeg", lastModified: Date.now() })
                        : Object.assign(blob, { name: fileName, type: "image/jpeg" });
                    return { ok: true, file: prepared, transformed: true };
                } catch {
                    if (isSupportedDirect && file.size <= maxFileBytes) {
                        return { ok: true, file, transformed: false };
                    }
                    return {
                        ok: false,
                        error: isSupportedDirect
                            ? `Ảnh vượt giới hạn ${Math.floor(maxFileBytes / 1000000)} MB và không thể nén tự động.`
                            : "Không thể chuyển đổi định dạng ảnh này. Vui lòng chọn ảnh JPG hoặc PNG."
                    };
                } finally {
                    decoded?.close?.();
                }
            },

            openViewer(url, title, triggerEl) {
                if (!url) {
                    return false;
                }
                const dialog = ensureLightbox();
                if (!dialog || typeof dialog.showModal !== "function") {
                    win?.open?.(url, "_blank", "noopener,noreferrer");
                    return true;
                }
                lastTrigger = triggerEl || null;
                lightboxTitle.textContent = String(title || "Xem ảnh bằng chứng");
                lightboxImg.alt = String(title || "Ảnh bằng chứng");
                lightboxImg.src = String(url);
                if (!dialog.open) {
                    dialog.showModal();
                }
                return true;
            }
        };
    }

    function createLocationBridge(nativeRoot, win, nav) {
        const nativeLocation = nativeRoot?.location;
        const hasNativeBackground = Boolean(
            nativeLocation
            && nativeLocation.version === 1
            && nativeLocation.capabilities?.backgroundTracking === true
            && typeof nativeLocation.startTracking === "function"
            && typeof nativeLocation.stopTracking === "function"
            && typeof nativeLocation.getCurrentPosition === "function");

        let nativeLeaseHeld = false;
        let lastLeaseError = null;

        return {
            isNative: hasNativeBackground,
            isBackgroundSupported: () => hasNativeBackground,
            getLeaseErrorMessage: () => lastLeaseError,

            async acquireLease(key, isCurrent) {
                lastLeaseError = null;
                if (hasNativeBackground) {
                    if (nativeLeaseHeld || (typeof isCurrent === "function" && !isCurrent())) {
                        lastLeaseError = "GPS đang hoạt động trên phiên khác.";
                        return null;
                    }
                    nativeLeaseHeld = true;
                    let released = false;
                    return {
                        release() {
                            if (released) {
                                return;
                            }
                            released = true;
                            nativeLeaseHeld = false;
                        }
                    };
                }

                if (!nav?.locks || typeof nav.locks.request !== "function") {
                    lastLeaseError = "Trình duyệt chưa hỗ trợ khóa nguồn GPS giữa các tab. Hãy dùng trình duyệt hiện đại trên localhost/HTTPS.";
                    return null;
                }

                return await new Promise(resolve => {
                    nav.locks.request(key, { mode: "exclusive", ifAvailable: true }, lock => {
                        if (!lock || (typeof isCurrent === "function" && !isCurrent())) {
                            lastLeaseError = "GPS đang hoạt động ở tab khác hoặc phiên đã thay đổi. Dừng tab đó rồi bấm Chạy lại.";
                            resolve(null);
                            return;
                        }
                        let released = false;
                        let releaseFn = null;
                        const held = new Promise(done => {
                            releaseFn = done;
                        });
                        resolve({
                            release() {
                                if (released) {
                                    return;
                                }
                                released = true;
                                releaseFn?.();
                            }
                        });
                        return held;
                    }).catch(() => {
                        lastLeaseError = "Không thể khóa nguồn GPS trên trình duyệt này.";
                        resolve(null);
                    });
                });
            },

            startTracking(context, onSample, onError) {
                let active = true;
                const safeSample = sample => {
                    if (active) {
                        onSample(sample);
                    }
                };
                const safeError = err => {
                    if (active) {
                        onError(err);
                    }
                };

                if (hasNativeBackground) {
                    const token = nativeLocation.startTracking(context, safeSample, safeError);
                    return () => {
                        if (!active) {
                            return;
                        }
                        active = false;
                        try {
                            nativeLocation.stopTracking(token);
                        } catch {
                            // Ignore native stop errors.
                        }
                    };
                }

                if (!nav?.geolocation) {
                    throw new Error("Thiết bị không hỗ trợ GPS.");
                }

                const options = context?.options || { enableHighAccuracy: true, maximumAge: 0, timeout: 15000 };
                const intervalMs = context?.intervalMs || 30000;
                const watchId = nav.geolocation.watchPosition(safeSample, safeError, options);
                const fixTimer = (win?.setInterval || setInterval)(() => {
                    if (active) {
                        nav.geolocation.getCurrentPosition(safeSample, safeError, options);
                    }
                }, intervalMs);

                return () => {
                    if (!active) {
                        return;
                    }
                    active = false;
                    try {
                        nav.geolocation.clearWatch(watchId);
                    } catch {
                        // Ignore clearWatch errors.
                    }
                    (win?.clearInterval || clearInterval)(fixTimer);
                };
            },

            getCurrentPosition(options, onSuccess, onError) {
                if (hasNativeBackground) {
                    nativeLocation.getCurrentPosition(options, onSuccess, onError);
                    return true;
                }
                if (!nav?.geolocation) {
                    return false;
                }
                nav.geolocation.getCurrentPosition(onSuccess, onError, options);
                return true;
            }
        };
    }

    function createBridge(env = {}) {
        const win = env.window !== undefined ? env.window : (typeof window !== "undefined" ? window : null);
        const doc = env.document !== undefined ? env.document : (typeof document !== "undefined" ? document : null);
        const nav = env.navigator !== undefined ? env.navigator : (typeof navigator !== "undefined" ? navigator : null);
        const nativeRoot = env.nativeBridge !== undefined
            ? env.nativeBridge
            : (win ? win.__LOGISTICS_NATIVE_BRIDGE__ : null);

        let webStorage = null;
        if (env.storage !== undefined) {
            webStorage = env.storage;
        } else if (win) {
            try {
                webStorage = win.localStorage;
            } catch {
                webStorage = null;
            }
        }

        const storage = createStorageAdapter(nativeRoot?.storage, webStorage);
        const network = createNetworkAdapter(win, nav);
        const media = createMediaAdapter(win, doc);
        const location = createLocationBridge(nativeRoot, win, nav);
        const logoutHandlers = new Set();

        const auth = {
            onLogout(handler) {
                if (typeof handler !== "function") {
                    return () => {};
                }
                logoutHandlers.add(handler);
                return () => logoutHandlers.delete(handler);
            },
            notifyLogout() {
                storage.clearPrefix("driver-draft:v1:");
                for (const handler of logoutHandlers) {
                    try {
                        handler();
                    } catch {
                        // Ignore logout listener errors.
                    }
                }
                if (nativeRoot?.auth && typeof nativeRoot.auth.onLogout === "function") {
                    try {
                        nativeRoot.auth.onLogout();
                    } catch {
                        // Ignore native logout errors.
                    }
                }
            }
        };

        const navigation = {
            buildMapUrl,
            openExternalMap(lat, lng, label) {
                const url = buildMapUrl(lat, lng);
                if (!url) {
                    return false;
                }
                if (nativeRoot?.navigation && typeof nativeRoot.navigation.openExternalMap === "function") {
                    try {
                        nativeRoot.navigation.openExternalMap(lat, lng, String(label || ""));
                        return true;
                    } catch {
                        // Fall back to Google Maps URL.
                    }
                }
                win?.open?.(url, "_blank", "noopener,noreferrer");
                return true;
            }
        };

        const notifications = {
            notifyProximity(payload) {
                if (!payload || typeof payload !== "object") {
                    return false;
                }
                if (nativeRoot?.notifications && typeof nativeRoot.notifications.showProximityAlert === "function") {
                    try {
                        nativeRoot.notifications.showProximityAlert(payload);
                        return true;
                    } catch {
                        return false;
                    }
                }
                return false;
            }
        };

        return {
            storage,
            network,
            media,
            location,
            navigation,
            notifications,
            auth,
            lifecycle: {
                isBackgroundTrackingSupported: () => location.isBackgroundSupported()
            }
        };
    }

    const api = {
        createBridge,
        buildMapUrl
    };

    if (typeof module !== "undefined" && module.exports) {
        module.exports = api;
    } else {
        const instance = createBridge();
        instance.createBridge = createBridge;
        instance.buildMapUrl = buildMapUrl;
        root.LogisticsDriverBridge = instance;

        if (typeof document !== "undefined") {
            const banner = document.getElementById("driverOfflineBanner");
            if (banner) {
                instance.network.onStatusChange(online => {
                    banner.hidden = online;
                });
            }

            document.addEventListener("submit", event => {
                const action = event.target?.action;
                if (!action) {
                    return;
                }
                try {
                    const pathname = new URL(action, location.href).pathname.toLowerCase();
                    if (pathname.includes("/account/logout")) {
                        instance.auth.notifyLogout();
                    }
                } catch {
                    // Ignore invalid URL.
                }
            }, true);
        }
    }
})(typeof window !== "undefined" ? window : globalThis);
