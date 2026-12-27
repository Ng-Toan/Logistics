/* Shared Driver Web UI helpers: event bus, client hash nav, journey steps, identity formatting, and 1-step photo uploader. */
(function (root, factory) {
    const api = factory();
    if (typeof module === 'object' && module.exports) module.exports = api;
    else {
        root.LogisticsDriverUi = api;
        if (root.window && root.window !== root) root.window.LogisticsDriverUi = api;
    }
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
    'use strict';

    const STATUS_LABELS = {
        Assigned: 'Chờ khởi hành',
        InProgress: 'Đang thực hiện',
        AwaitingReconciliation: 'Chờ đối soát',
        Completed: 'Đã hoàn thành',
        Failed: 'Giao thất bại',
        Paused: 'Tạm dừng'
    };

    const STOP_STATUS_LABELS = {
        Completed: 'Đã xử lý đủ',
        Partial: 'Xử lý một phần',
        Failed: 'Không lấy/giao được'
    };

    const HANDOVER_STATUS_LABELS = {
        Pending: 'Đã đến nơi bàn giao',
        HandedOver: 'Tài xế đã bàn giao',
        Confirmed: 'Kho đã xác nhận'
    };

    const TERMINAL_STOP_STATUSES = ['Completed', 'Partial', 'Failed'];
    const ALLOWED_IMAGE_TYPES = ['image/jpeg', 'image/png'];
    const DRAFT_TTL_MS = 24 * 60 * 60 * 1000;

    function buildMapUrl(lat, lng) {
        const bridgeBuilder = globalThis.LogisticsDriverBridge?.navigation?.buildMapUrl;
        if (typeof bridgeBuilder === 'function') {
            return bridgeBuilder(lat, lng);
        }
        if (typeof lat !== 'number' || typeof lng !== 'number') return null;
        if (!Number.isFinite(lat) || !Number.isFinite(lng)) return null;
        if (lat < -90 || lat > 90 || lng < -180 || lng > 180) return null;
        if (lat === 0 && lng === 0) return null;
        return `https://www.google.com/maps/dir/?api=1&destination=${encodeURIComponent(String(lat))},${encodeURIComponent(String(lng))}`;
    }

    function openLightbox(url, title, triggerEl) {
        if (!url) return false;
        const bridgeViewer = globalThis.LogisticsDriverBridge?.media?.openViewer;
        if (typeof bridgeViewer === 'function') {
            return bridgeViewer(url, title, triggerEl);
        }
        globalThis.open?.(url, '_blank', 'noopener,noreferrer');
        return true;
    }

    function createScopedDraftStore(getAccountId, customStorage) {
        const memory = new Map();

        function storage() {
            if (customStorage) return customStorage;
            if (globalThis.LogisticsDriverBridge?.storage) return globalThis.LogisticsDriverBridge.storage;
            return null;
        }

        function buildKey(tripId, scope, subKey) {
            const accountId = String(getAccountId?.() || '').trim();
            const trip = String(tripId ?? '').trim();
            const sc = String(scope || '').trim();
            const sub = String(subKey ?? '').trim();
            if (!accountId || !trip || !sc || !sub) return null;
            return `driver-draft:v1:${accountId}:${trip}:${sc}:${sub}`;
        }

        function safeGetRaw(key) {
            const s = storage();
            if (s && typeof s.getJson === 'function') return s.getJson(key);
            if (typeof localStorage !== 'undefined') {
                try {
                    const raw = localStorage.getItem(key);
                    return raw ? JSON.parse(raw) : null;
                } catch {
                    try { localStorage.removeItem(key); } catch { /* ignore */ }
                    return null;
                }
            }
            return memory.has(key) ? memory.get(key) : null;
        }

        function safeSetRaw(key, value) {
            memory.set(key, value);
            const s = storage();
            if (s && typeof s.setJson === 'function') {
                s.setJson(key, value);
                return;
            }
            if (typeof localStorage !== 'undefined') {
                try { localStorage.setItem(key, JSON.stringify(value)); } catch { /* memory fallback */ }
            }
        }

        function safeRemoveRaw(key) {
            memory.delete(key);
            const s = storage();
            if (s && typeof s.remove === 'function') {
                s.remove(key);
                return;
            }
            if (typeof localStorage !== 'undefined') {
                try { localStorage.removeItem(key); } catch { /* ignore */ }
            }
        }

        return {
            get(tripId, scope, subKey) {
                const key = buildKey(tripId, scope, subKey);
                if (!key) return null;
                const accountId = String(getAccountId()).trim();
                const rec = safeGetRaw(key);
                if (!rec || typeof rec !== 'object' || rec.version !== 1 || rec.accountId !== accountId) {
                    return null;
                }
                if (typeof rec.expiresAt === 'number' && rec.expiresAt <= Date.now()) {
                    safeRemoveRaw(key);
                    return null;
                }
                return rec;
            },
            set(tripId, scope, subKey, payload) {
                const key = buildKey(tripId, scope, subKey);
                if (!key || !payload || typeof payload !== 'object') return false;
                const now = Date.now();
                const record = {
                    version: 1,
                    accountId: String(getAccountId()).trim(),
                    tripId: String(tripId).trim(),
                    scope: String(scope).trim(),
                    subKey: String(subKey).trim(),
                    updatedAt: now,
                    expiresAt: now + DRAFT_TTL_MS,
                    data: payload
                };
                safeSetRaw(key, record);
                return true;
            },
            remove(tripId, scope, subKey) {
                const key = buildKey(tripId, scope, subKey);
                if (!key) return;
                safeRemoveRaw(key);
            },
            clearMemory() {
                memory.clear();
            },
            clearAll() {
                memory.clear();
                const s = storage();
                if (s && typeof s.clearPrefix === 'function') {
                    s.clearPrefix('driver-draft:v1:');
                    return;
                }
                if (typeof localStorage !== 'undefined') {
                    try {
                        for (let i = localStorage.length - 1; i >= 0; i--) {
                            const k = localStorage.key(i);
                            if (k && k.startsWith('driver-draft:v1:')) localStorage.removeItem(k);
                        }
                    } catch { /* ignore */ }
                }
            }
        };
    }

    function bindLightboxTrigger(elNode, url, title) {
        if (!elNode || !url) return;
        setAttr(elNode, 'role', 'button');
        setAttr(elNode, 'tabindex', '0');
        setAttr(elNode, 'aria-label', `Xem ảnh ${title || 'bằng chứng'}`);
        const activate = evt => {
            evt?.preventDefault?.();
            openLightbox(url, title, elNode);
        };
        if (typeof elNode.addEventListener === 'function') {
            elNode.addEventListener('click', activate);
            elNode.addEventListener('keydown', evt => {
                if (evt.key === 'Enter' || evt.key === ' ') activate(evt);
            });
        } else {
            elNode.onclick = activate;
        }
    }

    function isTerminalStop(stop) {
        return !!stop && TERMINAL_STOP_STATUSES.includes(stop.status);
    }

    function el(tag, text, cls) {
        const node = document.createElement(tag);
        if (text !== undefined && text !== null) node.textContent = String(text);
        if (cls) node.className = cls;
        return node;
    }

    function setAttr(node, name, value) {
        if (!node) return;
        if (typeof node.setAttribute === 'function') {
            if (value === null || value === undefined) node.removeAttribute?.(name);
            else node.setAttribute(name, String(value));
        } else {
            node.attributes = node.attributes || {};
            if (value === null || value === undefined) delete node.attributes[name];
            else node.attributes[name] = String(value);
        }
    }

    function formatTime(value) {
        if (!value) return '—';
        try {
            return new Date(value).toLocaleString('vi-VN', { timeZone: 'Asia/Ho_Chi_Minh' });
        } catch {
            return String(value);
        }
    }

    function formatShortTime(value) {
        if (!value) return '—';
        try {
            return new Date(value).toLocaleTimeString('vi-VN', {
                timeZone: 'Asia/Ho_Chi_Minh',
                hour: '2-digit',
                minute: '2-digit'
            });
        } catch {
            return String(value);
        }
    }

    function formatBytes(bytes) {
        const n = Number(bytes);
        if (!Number.isFinite(n) || n < 0) return '';
        if (n < 1024) return `${n} B`;
        if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
        return `${(n / (1024 * 1024)).toFixed(2)} MB`;
    }

    function sanitizePhone(raw) {
        if (typeof raw !== 'string') return { display: '', href: null };
        const trimmed = raw.trim();
        if (!trimmed) return { display: '', href: null };
        if (!/^[0-9+\s().-]+$/.test(trimmed)) return { display: trimmed, href: null };
        const compact = trimmed.replace(/[\s().-]/g, '');
        const digits = compact.replace(/\D/g, '');
        if (digits.length < 7 || digits.length > 15) return { display: trimmed, href: null };
        const tel = compact.startsWith('+') ? '+' + digits : digits;
        return { display: trimmed, href: `tel:${tel}` };
    }

    function truncateFileName(name, maxLength = 28) {
        const text = String(name || 'anh.jpg');
        if (text.length <= maxLength) return text;
        const dot = text.lastIndexOf('.');
        const ext = dot > 0 && text.length - dot <= 6 ? text.slice(dot) : '';
        const keep = Math.max(8, maxLength - ext.length - 1);
        const head = Math.ceil(keep * 0.65);
        const tail = keep - head;
        return `${text.slice(0, head)}…${tail > 0 ? text.slice(text.length - ext.length - tail, text.length - ext.length) : ''}${ext}`;
    }

    function shortSnippet(text, maxLength = 120) {
        const clean = String(text || '').replace(/\s+/g, ' ').trim();
        if (clean.length <= maxLength) return clean;
        return clean.slice(0, maxLength - 1).trimEnd() + '…';
    }

    async function computeSha256Hex(file) {
        try {
            if (!file || typeof file.arrayBuffer !== 'function' || !globalThis.crypto?.subtle?.digest) return null;
            const buffer = await file.arrayBuffer();
            const digest = await globalThis.crypto.subtle.digest('SHA-256', buffer);
            return Array.from(new Uint8Array(digest), b => b.toString(16).padStart(2, '0')).join('');
        } catch {
            return null;
        }
    }

    /**
     * Format incident creator truthfully from available response + current signed-in identity.
     * NEVER uses report.driverName as creator name for Admin or unverified Driver accounts.
     */
    function formatIncidentCreator(report, identity) {
        if (!report) return 'Chưa rõ người tạo';
        const role = report.createdByRole || '';
        const roleLabel = role === 'Admin' ? 'Admin' : role === 'Driver' ? 'Tài xế' : '';
        const accountId = report.createdByAccountId;
        const explicitName = typeof report.createdByName === 'string' && report.createdByName.trim()
            ? report.createdByName.trim()
            : null;
        const currentId = identity?.accountId != null && String(identity.accountId).trim() !== ''
            ? String(identity.accountId).trim()
            : null;
        const isSelf = currentId !== null && accountId != null && String(accountId) === currentId;

        if (explicitName) {
            return isSelf ? `Bạn (${explicitName})` : (roleLabel ? `${roleLabel} · ${explicitName}` : explicitName);
        }
        if (isSelf) {
            const selfName = (identity?.fullName && String(identity.fullName).trim())
                || (identity?.username && String(identity.username).trim())
                || null;
            return selfName ? `Bạn (${selfName})` : `Bạn · tài khoản #${accountId}`;
        }
        if (roleLabel) {
            return accountId != null ? `${roleLabel} · tài khoản #${accountId}` : roleLabel;
        }
        if (accountId != null) return `Tài khoản #${accountId}`;
        return 'Chưa rõ người tạo';
    }

    /**
     * Build ordered journey milestones strictly from backend ExecutionProgress.
     * Never infers ETA or distance percentage; never treats Failed as completed.
     */
    function buildJourneySteps(progress) {
        if (!progress) return [];
        const steps = [];
        const isFailed = progress.status === 'Failed';
        const stops = Array.isArray(progress.stops) ? progress.stops : [];
        const nextStop = stops.find(s => !isTerminalStop(s)) || null;
        const lots = new Map();
        for (const s of stops) {
            for (const c of s.cargo || []) lots.set(c.id, c);
        }
        const remaining = [...lots.values()].filter(c => c.collectedQuantity > c.deliveredQuantity && c.collectedWeightKg > c.deliveredWeightKg);
        const inconsistent = [...lots.values()].filter(c =>
            c.deliveredQuantity > c.collectedQuantity
            || c.deliveredWeightKg > c.collectedWeightKg
            || (c.collectedQuantity === c.deliveredQuantity) !== (c.collectedWeightKg === c.deliveredWeightKg));

        // 1. Departure milestone
        const departed = !!progress.departedAt || (progress.status !== 'Assigned' && !isFailed);
        const startState = departed
            ? 'done'
            : isFailed
                ? 'stopped'
                : (progress.status === 'Assigned' ? 'active' : 'pending');
        steps.push({
            id: 'start',
            kind: 'start',
            icon: startState === 'done' ? '✓' : startState === 'active' ? '▶' : startState === 'stopped' ? '—' : '○',
            label: 'Khởi hành',
            sublabel: progress.departedAt
                ? formatShortTime(progress.departedAt)
                : isFailed ? 'Đã dừng' : progress.canStart ? 'Chờ khởi hành' : 'Chưa khởi hành',
            state: startState,
            current: startState === 'active',
            targetId: 'executionTripHeader',
            ariaLabel: `Khởi hành: ${progress.departedAt ? 'đã khởi hành lúc ' + formatTime(progress.departedAt) : isFailed ? 'chuyến đã kết thúc thất bại' : 'chờ khởi hành'}`
        });

        // 2. Pickup & delivery stop milestones
        let pickupIdx = 0;
        let deliveryIdx = 0;
        for (const stop of stops) {
            const isPickup = stop.kind === 'Pickup';
            const seq = isPickup ? ++pickupIdx : ++deliveryIdx;
            const shortKind = isPickup ? `Lấy ${seq}` : `Giao ${seq}`;
            let state = 'pending';
            let sublabel = 'Chưa tới lượt';
            let icon = '○';
            let current = false;

            if (isTerminalStop(stop)) {
                if (stop.skippedNoCargo) {
                    state = 'done';
                    sublabel = 'Không có hàng';
                    icon = '✓';
                } else if (stop.status === 'Completed') {
                    state = 'done';
                    sublabel = 'Xong';
                    icon = '✓';
                } else if (stop.status === 'Partial') {
                    state = 'partial';
                    sublabel = 'Một phần';
                    icon = '◐';
                } else {
                    state = 'failed';
                    sublabel = 'Thất bại';
                    icon = '!';
                }
            } else if (isFailed) {
                state = 'stopped';
                sublabel = 'Đã dừng';
                icon = '—';
            } else if (progress.status === 'InProgress' && nextStop?.id === stop.id) {
                state = 'active';
                current = true;
                if (stop.serviceStartedAt) {
                    sublabel = 'Đang bốc/dỡ';
                    icon = '●';
                } else if (stop.arrivedAt) {
                    sublabel = 'Đã đến';
                    icon = '◉';
                } else {
                    sublabel = 'Đang tới';
                    icon = '➔';
                }
            }

            steps.push({
                id: `stop:${stop.id}`,
                stopId: stop.id,
                kind: isPickup ? 'pickup' : 'delivery',
                icon,
                label: shortKind,
                sublabel,
                state,
                current,
                targetId: `execution-stop-${stop.id}`,
                ariaLabel: `${isPickup ? 'Điểm lấy' : 'Điểm giao'} ${seq} (${stop.address}): ${sublabel}`
            });
        }

        // 3. Warehouse handover milestone (only when backend has handover/canHandover, or all stops ended with cargo remaining)
        const showHandover = !!progress.handover || !!progress.canHandover || (!nextStop && remaining.length > 0);
        if (showHandover) {
            const h = progress.handover;
            let state = 'pending';
            let sublabel = 'Cần bàn giao';
            let icon = '○';
            let current = false;
            if (h?.status === 'Confirmed') {
                state = 'done'; sublabel = 'Kho xác nhận'; icon = '✓';
            } else if (h?.status === 'HandedOver') {
                state = 'done'; sublabel = h.recordedSource === 'ADMIN' ? 'Admin ghi thay' : 'Đã bàn giao'; icon = '✓';
            } else if (h?.status === 'Pending') {
                state = 'active'; current = true; icon = '●';
                sublabel = h.recordedSource === 'ADMIN' ? 'Admin chuẩn bị' : 'Đang bàn giao';
            } else if ((!nextStop && progress.status === 'InProgress') || progress.canHandover) {
                state = 'active'; current = true; icon = '➔';
                sublabel = inconsistent.length ? 'Cần đối chiếu' : 'Đến Kho bàn giao';
            }
            steps.push({
                id: 'handover',
                kind: 'handover',
                icon,
                label: 'Bàn giao Kho',
                sublabel,
                state,
                current,
                targetId: 'execution-handover',
                ariaLabel: `Bàn giao Kho: ${sublabel}`
            });
        }

        // 4. Depot return milestone (when backend provides depotReturn)
        if (progress.depotReturn) {
            const r = progress.depotReturn;
            let state = 'pending';
            let sublabel = 'Về Kho';
            let icon = '○';
            let current = false;
            if (r.returnedAt) {
                state = 'done'; sublabel = 'Đã về Kho'; icon = '✓';
            } else if (r.startedAt || r.canConfirm) {
                state = 'active'; current = true; sublabel = 'Đang về Kho'; icon = '➔';
            } else if (r.canStart) {
                state = 'active'; current = true; sublabel = 'Chờ về Kho'; icon = '●';
            }
            steps.push({
                id: 'depot-return',
                kind: 'depot-return',
                icon,
                label: 'Về Kho',
                sublabel,
                state,
                current,
                targetId: 'execution-depot-return',
                ariaLabel: `Về Kho: ${sublabel}`
            });
        }

        // 5. Final outcome milestone
        if (isFailed) {
            steps.push({
                id: 'end',
                kind: 'failed-end',
                icon: '✕',
                label: 'Giao thất bại',
                sublabel: 'Kết thúc do sự cố',
                state: 'failed',
                current: false,
                targetId: 'execution-failed-banner',
                ariaLabel: 'Trạng thái chuyến: Giao thất bại do sự cố, không phải hoàn thành thành công'
            });
        } else {
            const finished = !!progress.workCompletedAt || progress.status === 'Completed' || progress.status === 'AwaitingReconciliation';
            const readyFinish = !finished && !nextStop && progress.status === 'InProgress' && !showHandover;
            const endState = finished ? 'done' : readyFinish ? 'active' : 'pending';
            steps.push({
                id: 'end',
                kind: 'end',
                icon: finished ? '✓' : readyFinish ? '●' : '○',
                label: 'Kết thúc',
                sublabel: finished ? (STATUS_LABELS[progress.status] || 'Hoàn tất') : readyFinish ? 'Chờ xác nhận' : 'Chưa xong',
                state: endState,
                current: readyFinish,
                targetId: readyFinish ? 'execution-handover' : 'execution-summary',
                ariaLabel: `Kết thúc công việc: ${finished ? (STATUS_LABELS[progress.status] || 'đã hoàn tất') : readyFinish ? 'chờ xác nhận kết thúc' : 'chưa hoàn tất'}`
            });
        }

        return steps;
    }

    // --- Shared Client Event Bus ---
    function createBus() {
        let state = { progress: null, allTrips: [], limits: null, reason: 'init' };
        let incidentsSummary = [];
        let reloadHandler = null;
        const progressListeners = new Set();
        const incidentListeners = new Set();

        return {
            publishProgress(progress, meta = {}) {
                state = {
                    progress: progress || null,
                    allTrips: Array.isArray(meta.allTrips) ? meta.allTrips : state.allTrips,
                    limits: meta.limits !== undefined ? meta.limits : state.limits,
                    reason: meta.reason || 'update'
                };
                for (const fn of [...progressListeners]) {
                    try { fn(state); } catch { /* isolate subscriber errors */ }
                }
                try {
                    if (typeof window !== 'undefined' && typeof window.dispatchEvent === 'function' && typeof CustomEvent === 'function') {
                        window.dispatchEvent(new CustomEvent('driver:progress-changed', { detail: state }));
                    }
                } catch { /* ignore in minimal DOM */ }
            },
            subscribeProgress(fn) {
                progressListeners.add(fn);
                return () => progressListeners.delete(fn);
            },
            getState() {
                return state;
            },
            setReloadHandler(fn) {
                reloadHandler = fn;
            },
            async requestProgressReload() {
                if (typeof reloadHandler === 'function') return await reloadHandler();
                return null;
            },
            publishIncidentsSummary(reports) {
                incidentsSummary = Array.isArray(reports) ? reports : [];
                for (const fn of [...incidentListeners]) {
                    try { fn(incidentsSummary); } catch { /* isolate */ }
                }
            },
            subscribeIncidentsSummary(fn) {
                incidentListeners.add(fn);
                return () => incidentListeners.delete(fn);
            },
            getIncidentsSummary() {
                return incidentsSummary;
            }
        };
    }

    const bus = createBus();

    // --- Client-side Overview <-> Incidents Navigation ---
    function isIncidentHash(hash) {
        const clean = String(hash || '').replace(/^#/, '').trim().toLowerCase();
        return clean === 'bao-cao-su-co' || clean === 'incidents' || clean === 'incidentsection';
    }

    function initNavigation(options = {}) {
        const { overviewSection, incidentSection, onViewChange } = options;
        let activeView = 'overview';

        function closeMobileMenu() {
            try {
                const nav = document.getElementById('driverNavigation');
                if (nav && globalThis.bootstrap?.Offcanvas) {
                    const inst = globalThis.bootstrap.Offcanvas.getInstance(nav);
                    inst?.hide();
                }
            } catch { /* ignore */ }
        }

        function applyView(view, { focus = false } = {}) {
            activeView = view === 'incidents' ? 'incidents' : 'overview';
            if (overviewSection) overviewSection.hidden = activeView !== 'overview';
            if (incidentSection) incidentSection.hidden = activeView !== 'incidents';

            const navLinks = document.querySelectorAll?.('[data-driver-nav]') || [];
            for (const link of navLinks) {
                const target = link.dataset?.driverNav;
                const match = target === activeView;
                if (link.classList) {
                    link.classList.toggle('is-active', match);
                } else {
                    const base = String(link.className || '').replace(/\bis-active\b/g, '').trim();
                    link.className = match ? `${base} is-active`.trim() : base;
                }
                setAttr(link, 'aria-current', match ? 'page' : null);
            }

            const bottomLinks = document.querySelectorAll?.('[data-driver-bottom-nav]') || [];
            for (const link of bottomLinks) {
                const target = link.dataset?.driverBottomNav;
                const match = target === activeView;
                if (link.classList) {
                    link.classList.toggle('is-active', match);
                } else {
                    const base = String(link.className || '').replace(/\bis-active\b/g, '').trim();
                    link.className = match ? `${base} is-active`.trim() : base;
                }
                setAttr(link, 'aria-current', match ? 'page' : null);
            }

            const topTitle = document.querySelector?.('.driver-topbar-title');
            if (topTitle) topTitle.textContent = activeView === 'incidents' ? 'Báo cáo sự cố' : 'Tổng quan';
            if (typeof document !== 'undefined' && document.title && !document.title.includes('preview')) {
                document.title = (activeView === 'incidents' ? 'Báo cáo sự cố' : 'Tổng quan') + ' - Logistics Driver';
            }

            if (typeof onViewChange === 'function') {
                try { onViewChange(activeView); } catch { /* ignore */ }
            }

            if (focus) {
                const heading = activeView === 'incidents'
                    ? document.getElementById?.('incidentTitle')
                    : document.getElementById?.('overviewTitle');
                if (heading) {
                    setAttr(heading, 'tabindex', '-1');
                    heading.focus?.({ preventScroll: false });
                }
                try { window.scrollTo?.({ top: 0, behavior: 'auto' }); } catch { /* ignore */ }
            }
        }

        function syncFromLocation(focus = false) {
            const hash = typeof location !== 'undefined' ? location.hash : '';
            applyView(isIncidentHash(hash) ? 'incidents' : 'overview', { focus });
        }

        function goTo(view, { focus = true } = {}) {
            const targetView = view === 'incidents' ? 'incidents' : 'overview';
            const targetHash = targetView === 'incidents' ? '#bao-cao-su-co' : '#tong-quan';
            closeMobileMenu();
            if (typeof location !== 'undefined' && location.hash !== targetHash) {
                try {
                    if (typeof history !== 'undefined' && typeof history.pushState === 'function') {
                        history.pushState({ driverView: targetView }, '', targetHash);
                        applyView(targetView, { focus });
                        return;
                    }
                } catch { /* fallback to hash assignment */ }
                location.hash = targetHash;
            }
            applyView(targetView, { focus });
        }

        // Intercept sidebar navigation clicks when already on Overview page
        const navLinks = document.querySelectorAll?.('[data-driver-nav]') || [];
        for (const link of navLinks) {
            const handler = event => {
                const target = link.dataset?.driverNav;
                if (target !== 'overview' && target !== 'incidents') return;
                event.preventDefault?.();
                goTo(target, { focus: true });
            };
            if (typeof link.addEventListener === 'function') link.addEventListener('click', handler);
            else link.onclick = handler;
        }

        if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
            window.addEventListener('hashchange', () => syncFromLocation(false));
            window.addEventListener('popstate', () => syncFromLocation(false));
        }

        syncFromLocation(false);
        return {
            goTo,
            getView: () => activeView,
            syncFromLocation
        };
    }

    // --- Unified 1-Step Photo Uploader ---
    /**
     * Controlled photo uploader:
     * - Single trigger button ("Thêm ảnh / Chụp ảnh") -> opens file picker -> auto-uploads on selection (mode: 'auto')
     *   or queues cleanly for creation submit (mode: 'deferred').
     * - Cancel picker sends zero requests.
     * - Sequential upload (concurrency = 1) to respect trip/incident backend locks and limits.
     * - Prechecks strictly using backend limits when supplied.
     * - Preserves partially-uploaded photos; retry only retries failed items.
     * - On timeout / 5xx / network error: reconciles against backend before allowing retry.
     * - Context token prevents cross-trip / cross-stop / post-Failed contamination.
     * - Never deletes already-saved backend photos.
     */
    function createPhotoUploader(config) {
        const {
            mount,
            mode = 'auto',
            multiple = true,
            label = 'Thêm ảnh / Chụp ảnh',
            note = '',
            getSaved = () => [],
            getLimits = () => null,
            getContext = () => ({ key: 'default', isValid: () => true }),
            uploadFile,
            reconcile,
            onBusyChange,
            onSaved,
            queueStore = new Map()
        } = config;

        const ctxKey = getContext().key;
        if (!queueStore.has(ctxKey)) queueStore.set(ctxKey, []);
        const items = queueStore.get(ctxKey);

        let running = false;
        let preparingCount = 0;
        let disposed = false;
        let localSeq = 0;

        const root = el('div', undefined, 'photo-uploader');
        setAttr(root, 'data-photo-uploader', ctxKey);

        const toolbar = el('div', undefined, 'photo-uploader-bar');
        const input = el('input');
        input.type = 'file';
        input.accept = 'image/jpeg,image/png';
        input.multiple = !!multiple;
        input.className = 'photo-uploader-input';
        setAttr(input, 'aria-label', label);

        const cameraBtn = el('button', '+ Chụp ảnh', 'btn btn-outline-primary photo-uploader-btn driver-touch-btn');
        cameraBtn.type = 'button';
        cameraBtn.onclick = () => {
            if (cameraBtn.disabled) return;
            input.multiple = false;
            setAttr(input, 'capture', 'environment');
            input.click?.();
        };

        const galleryBtn = el('button', '+ Chọn từ thư viện', 'btn btn-outline-secondary photo-uploader-btn driver-touch-btn');
        galleryBtn.type = 'button';
        galleryBtn.onclick = () => {
            if (galleryBtn.disabled) return;
            input.multiple = !!multiple;
            setAttr(input, 'capture', null);
            input.click?.();
        };

        const trigger = cameraBtn;

        const limitHint = el('span', '', 'photo-uploader-limit');
        toolbar.append(cameraBtn, galleryBtn, input, limitHint);
        root.append(toolbar);

        if (note) {
            root.append(el('p', note, 'photo-uploader-note'));
        }

        const feedback = el('p', '', 'photo-uploader-feedback');
        setAttr(feedback, 'role', 'status');
        setAttr(feedback, 'aria-live', 'polite');
        root.append(feedback);

        const grid = el('div', undefined, 'photo-grid');
        root.append(grid);

        if (mount) mount.append(root);

        function isContextStillValid(capturedCtx) {
            if (disposed) return false;
            try {
                return capturedCtx.isValid();
            } catch {
                return false;
            }
        }

        function hasBlockingState() {
            return running || preparingCount > 0 || items.some(it => it.status === 'uploading' || it.status === 'queued' || it.status === 'uncertain');
        }

        function notifyBusy() {
            if (typeof onBusyChange === 'function') {
                try { onBusyChange(hasBlockingState()); } catch { /* ignore */ }
            }
        }

        function revokePreview(item) {
            if (item?.previewUrl && typeof URL !== 'undefined' && typeof URL.revokeObjectURL === 'function') {
                try { URL.revokeObjectURL(item.previewUrl); } catch { /* ignore */ }
                item.previewUrl = null;
            }
        }

        function updateLimitHint() {
            const saved = getSaved() || [];
            const lim = getLimits();
            const pendingCount = items.filter(it => it.status === 'pending' || it.status === 'queued' || it.status === 'uploading').length;
            if (lim && lim.maxFiles) {
                const used = saved.length + pendingCount;
                limitHint.textContent = `${used}/${lim.maxFiles} ảnh · tối đa ${formatBytes(lim.maxFileBytes)}/ảnh`;
            } else {
                limitHint.textContent = saved.length ? `${saved.length} ảnh đã lưu` : 'JPG / PNG';
            }
        }

        function renderThumb(fileUrl, fileName, interactive = false) {
            const wrap = el('div', undefined, 'photo-thumb');
            if (fileUrl) {
                const img = el('img');
                img.src = fileUrl;
                img.alt = fileName || 'Ảnh bằng chứng';
                img.className = 'photo-thumb-img';
                img.loading = 'lazy';
                img.onerror = () => {
                    wrap.replaceChildren(el('span', 'IMG', 'photo-thumb-fallback'));
                };
                wrap.append(img);
                if (interactive) bindLightboxTrigger(wrap, fileUrl, fileName);
            } else {
                wrap.append(el('span', 'IMG', 'photo-thumb-fallback'));
            }
            return wrap;
        }

        function render() {
            if (disposed) return;
            grid.replaceChildren();
            updateLimitHint();

            const saved = getSaved() || [];
            for (const f of saved) {
                const card = el('div', undefined, 'photo-card photo-card-saved');
                const thumb = renderThumb(f.url, f.name, true);
                const meta = el('div', undefined, 'photo-card-meta');
                const link = el('a', truncateFileName(f.name), 'photo-card-name');
                link.href = f.url;
                link.target = '_blank';
                link.rel = 'noopener';
                link.title = f.name;
                if (f.url) {
                    const onLinkClick = evt => {
                        if (globalThis.LogisticsDriverBridge?.media?.openViewer) {
                            evt?.preventDefault?.();
                            openLightbox(f.url, f.name, link);
                        }
                    };
                    if (typeof link.addEventListener === 'function') link.addEventListener('click', onLinkClick);
                    else link.onclick = onLinkClick;
                }
                const sub = el('div', undefined, 'photo-card-sub');
                sub.append(
                    el('span', 'Đã lưu', 'photo-badge photo-badge-saved'),
                    el('span', formatBytes(f.size), 'photo-size')
                );
                meta.append(link, sub);
                card.append(thumb, meta);
                grid.append(card);
            }

            for (const item of items) {
                const card = el('div', undefined, `photo-card photo-card-${item.status}`);
                const thumb = renderThumb(item.previewUrl, item.name);
                const meta = el('div', undefined, 'photo-card-meta');
                const nameEl = el('span', truncateFileName(item.name), 'photo-card-name');
                nameEl.title = item.name;

                const sub = el('div', undefined, 'photo-card-sub');
                const badgeText = item.status === 'uploading' ? 'Đang tải…'
                    : item.status === 'queued' ? 'Chờ tải…'
                    : item.status === 'pending' ? 'Chờ gửi kèm'
                    : item.status === 'uncertain' ? 'Chưa rõ kết quả'
                    : 'Lỗi';
                sub.append(
                    el('span', badgeText, `photo-badge photo-badge-${item.status}`),
                    el('span', formatBytes(item.size), 'photo-size')
                );
                meta.append(nameEl, sub);

                if (item.error) {
                    meta.append(el('p', item.error, 'photo-card-error'));
                }

                const actions = el('div', undefined, 'photo-card-actions');
                if (item.status === 'failed' && mode === 'auto') {
                    const retryBtn = el('button', 'Thử lại', 'btn btn-sm btn-outline-primary');
                    retryBtn.type = 'button';
                    retryBtn.disabled = running;
                    retryBtn.onclick = () => void retryItem(item);
                    actions.append(retryBtn);
                }
                if (item.status === 'uncertain') {
                    const checkBtn = el('button', 'Kiểm tra ảnh đã lưu', 'btn btn-sm btn-outline-secondary');
                    checkBtn.type = 'button';
                    checkBtn.disabled = running;
                    checkBtn.onclick = () => void reconcileUncertainItems(getContext());
                    actions.append(checkBtn);
                }
                if (item.status === 'pending' || item.status === 'failed') {
                    const removeBtn = el('button', 'Bỏ', 'btn btn-sm btn-outline-secondary');
                    removeBtn.type = 'button';
                    removeBtn.disabled = running;
                    removeBtn.onclick = () => {
                        const idx = items.indexOf(item);
                        if (idx >= 0) items.splice(idx, 1);
                        revokePreview(item);
                        render();
                        notifyBusy();
                    };
                    actions.append(removeBtn);
                }
                if (actions.children.length) meta.append(actions);

                card.append(thumb, meta);
                grid.append(card);
            }

            cameraBtn.disabled = running || preparingCount > 0;
            galleryBtn.disabled = running || preparingCount > 0;
            input.disabled = running || preparingCount > 0;
            notifyBusy();
        }

        function precheckFiles(selected) {
            const lim = getLimits();
            const saved = getSaved() || [];
            const activeQueued = items.filter(it => it.status === 'pending' || it.status === 'queued' || it.status === 'uploading' || it.status === 'uncertain');
            const errors = [];
            const accepted = [];

            let runningCount = saved.length + activeQueued.length;
            let runningBytes = saved.reduce((sum, f) => sum + (Number(f.size) || 0), 0)
                + activeQueued.reduce((sum, f) => sum + (Number(f.size) || 0), 0);

            for (const file of selected) {
                const fileType = (file.type || '').toLowerCase();
                if (fileType && !ALLOWED_IMAGE_TYPES.includes(fileType)) {
                    errors.push(`${truncateFileName(file.name, 20)}: chỉ hỗ trợ ảnh JPG hoặc PNG.`);
                    continue;
                }
                const size = Number(file.size) || 0;
                if (size <= 0) {
                    errors.push(`${truncateFileName(file.name, 20)}: tệp rỗng không hợp lệ.`);
                    continue;
                }
                if (lim && lim.maxFileBytes && size > lim.maxFileBytes) {
                    errors.push(`${truncateFileName(file.name, 20)}: vượt quá ${formatBytes(lim.maxFileBytes)}/ảnh.`);
                    continue;
                }
                if (lim && lim.maxFiles && runningCount + 1 > lim.maxFiles) {
                    errors.push(`${truncateFileName(file.name, 20)}: vượt quá tối đa ${lim.maxFiles} ảnh.`);
                    continue;
                }
                if (lim && lim.maxTotalBytes && runningBytes + size > lim.maxTotalBytes) {
                    errors.push(`${truncateFileName(file.name, 20)}: vượt tổng dung lượng ${formatBytes(lim.maxTotalBytes)}.`);
                    continue;
                }
                runningCount++;
                runningBytes += size;
                accepted.push(file);
            }
            return { accepted, errors };
        }

        function matchCommittedFile(item, refreshedSaved, savedIdsBefore) {
            if (!Array.isArray(refreshedSaved)) return null;
            if (item.hash) {
                const byHash = refreshedSaved.find(f => f.hash && String(f.hash).toLowerCase() === item.hash);
                if (byHash) return byHash;
            }
            return refreshedSaved.find(f =>
                !savedIdsBefore.has(f.id)
                && f.name === item.name
                && Number(f.size) === Number(item.size)
            ) || null;
        }

        async function reconcileUncertainItems(capturedCtx, reconcileOverride) {
            const fn = reconcileOverride || reconcile;
            if (typeof fn !== 'function') return;
            const uncertainItems = items.filter(it => it.status === 'uncertain');
            if (!uncertainItems.length) return;
            running = true;
            feedback.textContent = 'Đang đối chiếu ảnh đã lưu trên máy chủ…';
            render();
            try {
                const refreshed = await fn();
                if (!isContextStillValid(capturedCtx)) return;
                let confirmedCount = 0;
                for (const item of [...uncertainItems]) {
                    const matched = matchCommittedFile(item, refreshed, item.savedIdsBefore || new Set());
                    if (matched) {
                        const idx = items.indexOf(item);
                        if (idx >= 0) items.splice(idx, 1);
                        revokePreview(item);
                        confirmedCount++;
                        if (typeof onSaved === 'function') onSaved(matched, refreshed);
                    } else {
                        item.status = 'failed';
                        item.error = 'Chưa thấy trên máy chủ sau khi đối chiếu. Bấm Thử lại để gửi lại ảnh này.';
                    }
                }
                const remainingFailed = items.filter(it => it.status === 'failed').length;
                if (confirmedCount && !remainingFailed) {
                    feedback.textContent = `Đã đối chiếu: ${confirmedCount} ảnh đã được lưu trên máy chủ.`;
                } else if (confirmedCount && remainingFailed) {
                    feedback.textContent = `Đã giữ ${confirmedCount} ảnh đã lưu; còn ${remainingFailed} ảnh lỗi cần thử lại.`;
                } else if (remainingFailed) {
                    feedback.textContent = `Đã đối chiếu: ${remainingFailed} ảnh chưa được lưu. Bạn có thể bấm Thử lại.`;
                }
            } catch (err) {
                if (!isContextStillValid(capturedCtx)) return;
                for (const item of uncertainItems) {
                    item.error = 'Chưa đối chiếu được ảnh đã lưu. Hãy kiểm tra kết nối rồi bấm Kiểm tra ảnh đã lưu.';
                }
                feedback.textContent = (err?.message || 'Không thể đối chiếu ảnh đã lưu.') + ' Chưa gửi lại để tránh trùng lặp.';
            } finally {
                running = false;
                if (isContextStillValid(capturedCtx)) render();
            }
        }

        async function processQueue(capturedCtx, customUploadFn, customReconcileFn) {
            if (running) return { uploaded: 0, failed: 0, uncertain: 0 };
            const uploader = customUploadFn || uploadFile;
            if (typeof uploader !== 'function') return { uploaded: 0, failed: 0, uncertain: 0 };

            const toRun = items.filter(it => it.status === 'queued');
            if (!toRun.length) return { uploaded: 0, failed: 0, uncertain: 0 };

            running = true;
            let uploadedCount = 0;
            let failedCount = 0;
            let uncertainCount = 0;
            render();

            for (const item of toRun) {
                if (!isContextStillValid(capturedCtx)) {
                    running = false;
                    return { uploaded: uploadedCount, failed: failedCount, uncertain: uncertainCount, aborted: true };
                }
                item.status = 'uploading';
                item.error = '';
                item.savedIdsBefore = new Set((getSaved() || []).map(f => f.id));
                if (!item.hash) item.hash = await computeSha256Hex(item.file);
                if (!isContextStillValid(capturedCtx)) {
                    running = false;
                    return { uploaded: uploadedCount, failed: failedCount, uncertain: uncertainCount, aborted: true };
                }
                render();

                const controller = typeof AbortController === 'function' ? new AbortController() : null;
                item.controller = controller;
                try {
                    const savedFile = await uploader(item.file, controller?.signal);
                    item.controller = null;
                    if (!isContextStillValid(capturedCtx)) {
                        running = false;
                        return { uploaded: uploadedCount, failed: failedCount, uncertain: uncertainCount, aborted: true };
                    }
                    const idx = items.indexOf(item);
                    if (idx >= 0) items.splice(idx, 1);
                    revokePreview(item);
                    uploadedCount++;
                    if (typeof onSaved === 'function') onSaved(savedFile);
                    render();
                } catch (err) {
                    item.controller = null;
                    if (!isContextStillValid(capturedCtx)) {
                        running = false;
                        return { uploaded: uploadedCount, failed: failedCount, uncertain: uncertainCount, aborted: true };
                    }
                    const isUncertain = !err?.status || err.status >= 500 || err.name === 'AbortError';
                    if (isUncertain) {
                        item.status = 'uncertain';
                        item.error = 'Mất phản hồi từ máy chủ. Đang đối chiếu ảnh đã lưu…';
                        uncertainCount++;
                    } else {
                        item.status = 'failed';
                        item.error = err?.message || 'Tải ảnh không thành công.';
                        failedCount++;
                    }
                    render();
                    // If server rejected due to terminal state / auth / conflict, stop remaining queued items cleanly
                    if (err?.status && [401, 403, 404, 409].includes(err.status)) {
                        for (const rest of toRun) {
                            if (rest.status === 'queued') {
                                rest.status = 'failed';
                                rest.error = err.message || 'Ngữ cảnh đã thay đổi.';
                                failedCount++;
                            }
                        }
                        break;
                    }
                }
            }

            running = false;
            if (!isContextStillValid(capturedCtx)) return { uploaded: uploadedCount, failed: failedCount, uncertain: uncertainCount, aborted: true };

            if (uncertainCount > 0) {
                await reconcileUncertainItems(capturedCtx, customReconcileFn);
                if (!isContextStillValid(capturedCtx)) return { uploaded: uploadedCount, failed: failedCount, uncertain: uncertainCount, aborted: true };
            } else {
                const stillFailed = items.filter(it => it.status === 'failed').length;
                if (uploadedCount > 0 && stillFailed === 0) {
                    feedback.textContent = `Đã lưu ${uploadedCount} ảnh. Chưa tự hoàn tất kết quả.`;
                } else if (uploadedCount > 0 && stillFailed > 0) {
                    feedback.textContent = `Đã lưu ${uploadedCount} ảnh; còn ${stillFailed} ảnh lỗi. Ảnh đã lưu vẫn được giữ nguyên.`;
                } else if (stillFailed > 0) {
                    feedback.textContent = `${stillFailed} ảnh chưa tải được. Kiểm tra lỗi và bấm Thử lại.`;
                }
                render();
            }

            return {
                uploaded: uploadedCount,
                failed: items.filter(it => it.status === 'failed').length,
                uncertain: items.filter(it => it.status === 'uncertain').length
            };
        }

        async function retryItem(item) {
            if (running || !item || item.status !== 'failed') return;
            const capturedCtx = getContext();
            item.status = 'queued';
            item.error = '';
            render();
            await processQueue(capturedCtx);
        }

        function enqueuePreparedFiles(accepted, errors) {
            if (errors.length && !accepted.length) {
                feedback.textContent = errors.join(' ');
                render();
                return;
            }
            if (errors.length) {
                feedback.textContent = errors.join(' ');
            } else {
                feedback.textContent = '';
            }

            for (const file of accepted) {
                let previewUrl = null;
                try {
                    if (typeof URL !== 'undefined' && typeof URL.createObjectURL === 'function' && (typeof Blob === 'undefined' || file instanceof Blob)) {
                        previewUrl = URL.createObjectURL(file);
                    }
                } catch { /* ignore */ }
                items.push({
                    id: `local-${++localSeq}`,
                    file,
                    name: file.name || `anh-${localSeq}.jpg`,
                    size: Number(file.size) || 0,
                    hash: null,
                    previewUrl,
                    status: mode === 'auto' ? 'queued' : 'pending',
                    error: '',
                    savedIdsBefore: null,
                    controller: null
                });
            }

            render();
            if (mode === 'auto') {
                void processQueue(getContext());
            }
        }

        function handleFiles(fileList) {
            const selected = fileList ? [...fileList] : [];
            try {
                input.value = '';
                input.multiple = !!multiple;
                setAttr(input, 'capture', null);
            } catch { /* ignore in mock */ }
            if (!selected.length) return; // Cancelled picker: zero requests

            const prepareFn = globalThis.LogisticsDriverBridge?.media?.preparePhoto;
            if (typeof prepareFn !== 'function') {
                const { accepted, errors } = precheckFiles(selected);
                enqueuePreparedFiles(accepted, errors);
                return;
            }

            const capturedCtx = getContext();
            const lim = getLimits();
            preparingCount++;
            feedback.textContent = 'Đang chuẩn bị ảnh…';
            render();
            void (async () => {
                try {
                    const preparedList = [];
                    const prepErrors = [];
                    for (const rawFile of selected) {
                        const res = await prepareFn(rawFile, lim || {});
                        if (!isContextStillValid(capturedCtx)) return;
                        if (!res || !res.ok || !res.file) {
                            prepErrors.push(`${truncateFileName(rawFile?.name || 'anh', 20)}: ${res?.error || 'không thể xử lý ảnh.'}`);
                        } else {
                            preparedList.push(res.file);
                        }
                    }
                    if (!isContextStillValid(capturedCtx)) return;
                    const { accepted, errors } = precheckFiles(preparedList);
                    enqueuePreparedFiles(accepted, [...prepErrors, ...errors]);
                } finally {
                    preparingCount = Math.max(0, preparingCount - 1);
                    if (isContextStillValid(capturedCtx)) render();
                    else notifyBusy();
                }
            })();
        }

        input.onchange = () => handleFiles(input.files);

        render();

        return {
            root,
            input,
            trigger,
            cameraBtn,
            galleryBtn,
            feedback,
            grid,
            render,
            handleFiles,
            hasBlockingState,
            getPendingFiles: () => items.filter(it => it.status === 'pending' || it.status === 'failed'),
            async uploadPendingWith(customUploadFn, customReconcileFn) {
                const capturedCtx = getContext();
                for (const it of items) {
                    if (it.status === 'pending' || it.status === 'failed') {
                        it.status = 'queued';
                        it.error = '';
                    }
                }
                return await processQueue(capturedCtx, customUploadFn, customReconcileFn);
            },
            clearPending() {
                for (const it of items) {
                    it.controller?.abort?.();
                    revokePreview(it);
                }
                items.length = 0;
                render();
            },
            dispose() {
                disposed = true;
                for (const it of items) {
                    it.controller?.abort?.();
                }
            }
        };
    }

    function findCargoInfo(progress, cargoLotId) {
        for (const s of progress?.stops || []) {
            for (const c of s.cargo || []) {
                if (c.id === cargoLotId) return c;
            }
        }
        return null;
    }

    function appendReadOnlyEvidence(parent, tripId, items) {
        if (!Array.isArray(items) || !items.length) return;
        const wrap = el('div', undefined, 'photo-grid photo-grid-readonly');
        for (const f of items) {
            const url = `/driver-data/execution/${tripId}/evidence/${f.id}`;
            const card = el('div', undefined, 'photo-card photo-card-saved');
            const thumb = el('div', undefined, 'photo-thumb');
            const img = el('img');
            img.src = url;
            img.alt = f.name || 'Ảnh bằng chứng';
            img.className = 'photo-thumb-img';
            img.loading = 'lazy';
            img.onerror = () => thumb.replaceChildren(el('span', 'IMG', 'photo-thumb-fallback'));
            thumb.append(img);
            bindLightboxTrigger(thumb, url, f.name);

            const meta = el('div', undefined, 'photo-card-meta');
            const a = el('a', truncateFileName(f.name), 'photo-card-name execution-file');
            a.href = url;
            a.target = '_blank';
            a.rel = 'noopener';
            a.title = f.name;
            const onLinkClick = evt => {
                if (globalThis.LogisticsDriverBridge?.media?.openViewer) {
                    evt?.preventDefault?.();
                    openLightbox(url, f.name, a);
                }
            };
            if (typeof a.addEventListener === 'function') a.addEventListener('click', onLinkClick);
            else a.onclick = onLinkClick;
            const sub = el('div', undefined, 'photo-card-sub');
            sub.append(el('span', 'Đã lưu', 'photo-badge photo-badge-saved'));
            if (f.size) sub.append(el('span', formatBytes(f.size), 'photo-size'));
            meta.append(a, sub);
            card.append(thumb, meta);
            wrap.append(card);
        }
        parent.append(wrap);
    }

    /**
     * Pure read-only trip detail renderer for History modal and historical Overview deep-links.
     * Sends zero mutations, touches zero GPS state, and emits zero event-bus updates.
     */
    function renderTripReadOnly(progress) {
        const container = el('div', undefined, 'exec-readonly-view');
        if (!progress) {
            container.append(el('p', 'Không có dữ liệu chuyến để hiển thị.', 'execution-card exec-empty-state'));
            return container;
        }

        const deliveryOutcomes = {
            Full: 'Giao đủ',
            Partial: 'Giao một phần',
            None: 'Không giao được',
            Unknown: 'Chưa xác định'
        };

        const header = el('section', undefined, 'execution-card exec-trip-header');
        const headingRow = el('div', undefined, 'exec-trip-heading-row');
        headingRow.append(
            el('h2', progress.tripCode, 'exec-trip-code'),
            el('span', STATUS_LABELS[progress.status] || progress.status, `exec-status-badge exec-status-${progress.status}`),
            el('span', 'Chỉ xem', 'exec-stat-pill')
        );
        header.append(headingRow);
        if (progress.customer) header.append(el('p', `Khách thuê: ${progress.customer}`, 'exec-trip-customer'));

        const timeGrid = el('div', undefined, 'exec-time-grid');
        const planned = el('div', undefined, 'exec-time-block');
        planned.append(
            el('span', 'Kế hoạch', 'exec-time-kicker'),
            el('p', `Bốc: ${formatTime(progress.plannedStartAt)} · Giao xong: ${formatTime(progress.plannedCompletionAt)}`, 'exec-time-value')
        );
        const actual = el('div', undefined, 'exec-time-block');
        actual.append(
            el('span', 'Thực tế đã ghi nhận', 'exec-time-kicker'),
            el('p', `Khởi hành: ${formatTime(progress.departedAt)} · Xong điểm khách: ${formatTime(progress.customerCompletedAt)} · Kết thúc: ${formatTime(progress.workCompletedAt)}`, 'exec-time-value')
        );
        timeGrid.append(planned, actual);
        header.append(timeGrid);

        const steps = buildJourneySteps(progress);
        if (steps.length) {
            const list = el('ol', undefined, 'exec-stepper');
            for (const step of steps) {
                const li = el('li', undefined, `exec-step exec-step-${step.state}`);
                const wrap = el('div', undefined, 'exec-step-btn');
                wrap.append(
                    el('span', step.icon, 'exec-step-icon'),
                    el('span', step.label, 'exec-step-label'),
                    el('span', step.sublabel, 'exec-step-sub')
                );
                li.append(wrap);
                list.append(li);
            }
            header.append(list);
        }
        container.append(header);

        if (progress.status === 'Failed') {
            const alert = el('div', undefined, 'exec-inline-alert exec-alert-danger');
            alert.append(el('p', 'Chuyến đã kết thúc thất bại do sự cố. Đây không phải xác nhận giao đủ.'));
            container.append(alert);
        }

        const stops = progress.stops || [];
        if (stops.length) {
            const stopSection = el('section', undefined, 'exec-itinerary');
            stopSection.append(el('h3', 'Các điểm dừng', 'exec-section-title'));
            stops.forEach((s, idx) => {
                const card = el('article', undefined, 'execution-card exec-readonly-stop');
                const badges = el('div', undefined, 'exec-card-badges');
                const statusText = s.skippedNoCargo
                    ? 'Không có hàng để giao'
                    : (STOP_STATUS_LABELS[s.status] || (s.status === 'Pending' ? 'Chưa thực hiện' : s.status));
                badges.append(
                    el('span', `${s.kind === 'Pickup' ? 'Điểm lấy' : 'Điểm giao'} ${idx + 1}`, 'exec-kind-badge exec-kind-badge-sm'),
                    el('span', statusText, 'exec-stat-pill')
                );
                card.append(badges, el('h4', s.address || '—', 'exec-stop-address'));
                const mapUrl = buildMapUrl(s.latitude, s.longitude);
                if (mapUrl) {
                    const a = el('a', 'Chỉ đường (Google Maps)', 'driver-map-link');
                    a.href = mapUrl;
                    a.target = '_blank';
                    a.rel = 'noopener noreferrer';
                    card.append(a);
                }
                const phone = sanitizePhone(s.contactPhone);
                if (s.contactName || phone.display) {
                    card.append(el('p', [s.contactName, phone.display].filter(Boolean).join(' · '), 'exec-detail-meta'));
                }
                card.append(el('p', `Đã đến: ${formatTime(s.arrivedAt)} · Bắt đầu bốc/dỡ: ${formatTime(s.serviceStartedAt)} · Hoàn tất: ${formatTime(s.completedAt)}`, 'exec-detail-meta'));
                for (const c of s.cargo || []) {
                    card.append(
                        el('p', `${c.name} (${c.code}) · Kế hoạch ${c.expectedQuantity} ${c.unit} / ${c.expectedWeightKg} kg · Đã lấy ${c.collectedQuantity}, đã giao ${c.deliveredQuantity}`, 'exec-detail-line'),
                        el('p', `Thực tế: ${c.actualQuantity ?? '—'} ${c.unit} / ${c.actualWeightKg ?? '—'} kg${c.reason ? ' · ' + c.reason : ''}`, 'exec-detail-actual')
                    );
                }
                appendReadOnlyEvidence(card, progress.tripId, s.evidence);
                stopSection.append(card);
            });
            container.append(stopSection);
        }

        if (progress.handover) {
            const h = progress.handover;
            const hCard = el('section', undefined, 'execution-card exec-handover-summary');
            hCard.append(el('h3', 'Bàn giao Kho công ty', 'exec-lot-title'));
            if (h.recordedSource === 'ADMIN') {
                hCard.append(el('p', `Admin ${h.recordedByName || ''} ghi nhận thay tài xế · ${formatTime(h.recordedAt)} · ${h.recordedReason || ''}`, 'exec-inline-alert exec-alert-warning'));
            }
            hCard.append(el('p', `Trạng thái: ${HANDOVER_STATUS_LABELS[h.status] || h.status} · Bàn giao: ${formatTime(h.handedOverAt)} · Kho xác nhận: ${formatTime(h.confirmedAt)}`, 'exec-detail-line'));
            for (const item of h.items || []) {
                const info = findCargoInfo(progress, item.cargoLotId);
                const label = info ? `${info.name} (${info.code})` : `Lô hàng #${item.cargoLotId}`;
                const unitSuffix = info?.unit ? ` ${info.unit}` : '';
                hCard.append(el('p', `${label}: đã bàn giao ${item.quantity}${unitSuffix}${item.reason ? ' · ' + item.reason : ''}`, 'exec-detail-actual'));
            }
            appendReadOnlyEvidence(hCard, progress.tripId, h.evidence);
            container.append(hCard);
        }

        if (progress.depotReturn) {
            const r = progress.depotReturn;
            const rCard = el('section', undefined, 'execution-card');
            rCard.append(
                el('h3', 'Về Kho', 'exec-lot-title'),
                el('p', r.address || '—', 'exec-contact-text'),
                el('p', `Bắt đầu về: ${formatTime(r.startedAt)} · Dự kiến tới: ${formatTime(r.estimatedAt)} · Xác nhận đã về: ${formatTime(r.returnedAt)}`, 'exec-detail-meta')
            );
            const mapUrl = buildMapUrl(r.latitude, r.longitude);
            if (mapUrl) {
                const a = el('a', 'Chỉ đường về Kho', 'driver-map-link');
                a.href = mapUrl;
                a.target = '_blank';
                a.rel = 'noopener noreferrer';
                rCard.append(a);
            }
            container.append(rCard);
        }

        const footer = el('div', undefined, 'exec-outcome-bar');
        footer.append(el('p', 'Kết quả giao hàng: ' + (deliveryOutcomes[progress.deliveryOutcome] || 'Chưa xác định')));
        container.append(footer);
        return container;
    }

    function newRequestId() {
        const cryptoApi = globalThis.crypto;
        if (typeof cryptoApi?.randomUUID === 'function') {
            return cryptoApi.randomUUID();
        }
        if (typeof cryptoApi?.getRandomValues === 'function') {
            const bytes = cryptoApi.getRandomValues(new Uint8Array(16));
            bytes[6] = (bytes[6] & 15) | 64;
            bytes[8] = (bytes[8] & 63) | 128;
            const hex = Array.from(bytes, byte => byte.toString(16).padStart(2, '0')).join('');
            return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
        }
        return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, ch => {
            const rand = Math.floor(Math.random() * 16);
            const value = ch === 'x' ? rand : (rand & 3) | 8;
            return value.toString(16);
        });
    }

    return {
        STATUS_LABELS,
        STOP_STATUS_LABELS,
        HANDOVER_STATUS_LABELS,
        newRequestId,
        isTerminalStop,
        buildMapUrl,
        openLightbox,
        bindLightboxTrigger,
        createScopedDraftStore,
        el,
        setAttr,
        formatTime,
        formatShortTime,
        formatBytes,
        sanitizePhone,
        truncateFileName,
        shortSnippet,
        computeSha256Hex,
        formatIncidentCreator,
        buildJourneySteps,
        bus,
        isIncidentHash,
        initNavigation,
        createPhotoUploader,
        renderTripReadOnly
    };
});
