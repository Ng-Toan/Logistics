/* LOG-31 / redesigned Driver Web execution workspace: step-by-step flow, journey bar, 1-step photo upload, and progress event bus. */
(() => {
    'use strict';
    if (!document.querySelector('[data-execution]')) return;

    const ui = window.LogisticsDriverUi || null;
    const pageRoot = document.querySelector?.('[data-driver-page="overview"]');
    const currentAccountId = () => pageRoot?.dataset?.currentAccountId || '';
    const draftStore = ui?.createScopedDraftStore ? ui.createScopedDraftStore(currentAccountId) : null;
    const select = document.getElementById('executionTrip');
    const detail = document.getElementById('executionDetail');
    const message = document.getElementById('executionMessage');
    const gpsLabel = document.getElementById('executionGps');
    const refreshButton = document.getElementById('executionRefresh');
    const incidentShortcut = document.getElementById('executionIncidentShortcut');
    const incidentHint = document.getElementById('executionIncidentHint');
    const overviewWorkspace = document.getElementById('overviewWorkspace');
    const incidentSection = document.getElementById('incidentSection');
    const csrf = document.querySelector('input[name="__RequestVerificationToken"]').value;

    let progress = null;
    let activeProgress = null;
    let gpsBoundTripId = null;
    let viewingHistorical = false;
    let deepLinkHandled = false;
    let allTrips = [];
    let busy = false;
    let uncertain = false;
    let revision = 0;
    let uploadContextGen = 0;
    let limits = null;
    let activeUploaders = [];
    let uploadBlocking = false;
    let currentPrimarySubmit = null;
    let proximityAlert = null;
    let dismissedProximityKey = null;
    let proximityPopup = null;
    let proximityTitle = null;
    let proximitySubtitle = null;
    let proximityJumpBtn = null;

    const drafts = new Map();
    const handoverDrafts = new Map();
    const uploadQueues = new Map();

    const statuses = ui?.STATUS_LABELS || {
        Assigned: 'Chờ khởi hành',
        InProgress: 'Đang thực hiện',
        AwaitingReconciliation: 'Chờ đối soát',
        Completed: 'Đã hoàn thành',
        Failed: 'Giao thất bại',
        Paused: 'Tạm dừng'
    };
    const stopStatuses = ui?.STOP_STATUS_LABELS || {
        Completed: 'Đã xử lý đủ',
        Partial: 'Xử lý một phần',
        Failed: 'Không lấy/giao được'
    };
    const handoverStatuses = ui?.HANDOVER_STATUS_LABELS || {
        Pending: 'Đã đến nơi bàn giao',
        HandedOver: 'Tài xế đã bàn giao',
        Confirmed: 'Kho đã xác nhận'
    };
    const deliveryOutcomes = {
        Full: 'Giao đủ',
        Partial: 'Giao một phần',
        None: 'Không giao được',
        Unknown: 'Chưa xác định'
    };

    const terminal = s => ui ? ui.isTerminalStop(s) : ['Completed', 'Partial', 'Failed'].includes(s?.status);
    const time = v => ui ? ui.formatTime(v) : (v ? new Date(v).toLocaleString('vi-VN', { timeZone: 'Asia/Ho_Chi_Minh' }) : '—');
    const node = (tag, text, cls) => ui ? ui.el(tag, text, cls) : (() => {
        const n = document.createElement(tag);
        if (text !== undefined && text !== null) n.textContent = String(text);
        if (cls) n.className = cls;
        return n;
    })();
    const setAttr = (el, name, val) => {
        if (ui) { ui.setAttr(el, name, val); return; }
        if (typeof el?.setAttribute === 'function') {
            if (val == null) el.removeAttribute?.(name);
            else el.setAttribute(name, String(val));
        }
    };
    const sanitizePhone = raw => ui ? ui.sanitizePhone(raw) : { display: raw || '', href: null };
    const truncateFileName = (name, max = 28) => ui ? ui.truncateFileName(name, max) : String(name || '');
    const formatBytes = b => ui ? ui.formatBytes(b) : '';

    function buildMapUrl(lat, lng) {
        if (ui?.buildMapUrl) return ui.buildMapUrl(lat, lng);
        const bridgeBuilder = window.LogisticsDriverBridge?.navigation?.buildMapUrl;
        if (typeof bridgeBuilder === 'function') return bridgeBuilder(lat, lng);
        if (typeof lat !== 'number' || typeof lng !== 'number') return null;
        if (!Number.isFinite(lat) || !Number.isFinite(lng)) return null;
        if (lat < -90 || lat > 90 || lng < -180 || lng > 180) return null;
        if (lat === 0 && lng === 0) return null;
        return `https://www.google.com/maps/dir/?api=1&destination=${encodeURIComponent(String(lat))},${encodeURIComponent(String(lng))}`;
    }

    function appendMapLink(parent, lat, lng, label) {
        const url = buildMapUrl(lat, lng);
        if (!url) return null;
        const a = node('a', label || 'Chỉ đường (Google Maps)', 'driver-map-link');
        a.href = url;
        a.target = '_blank';
        a.rel = 'noopener noreferrer';
        setAttr(a, 'aria-label', label || 'Chỉ đường bằng Google Maps');
        parent.append(a);
        return a;
    }

    function findCargoInfo(p, cargoLotId) {
        for (const s of p?.stops || []) {
            for (const c of s.cargo || []) {
                if (c.id === cargoLotId) return c;
            }
        }
        return null;
    }

    function readDeepLinkTripId() {
        try {
            const raw = (typeof location !== 'undefined' && typeof location.search === 'string' && location.search)
                ? new URLSearchParams(location.search).get('tripId')
                : (typeof location !== 'undefined' && typeof location.href === 'string')
                    ? new URL(location.href).searchParams.get('tripId')
                    : null;
            if (!raw || !/^[1-9]\d*$/.test(raw)) return null;
            const parsed = Number(raw);
            return Number.isSafeInteger(parsed) && parsed > 0 ? parsed : null;
        } catch {
            return null;
        }
    }

    function readStopDraft(tripId, stopId, cargoLotId) {
        const key = `${tripId}:${stopId}:${cargoLotId}`;
        if (drafts.has(key)) return drafts.get(key);
        const rec = draftStore?.get(tripId, 'stop', `${stopId}:${cargoLotId}`);
        if (rec?.data) {
            const value = {
                quantity: typeof rec.data.quantity === 'string' ? rec.data.quantity : '',
                weightKg: typeof rec.data.weightKg === 'string' ? rec.data.weightKg : '',
                reason: typeof rec.data.reason === 'string' ? rec.data.reason : ''
            };
            drafts.set(key, value);
            return value;
        }
        return {};
    }

    function saveStopDraft(tripId, stopId, cargoLotId, value) {
        const key = `${tripId}:${stopId}:${cargoLotId}`;
        const clean = {
            quantity: String(value.quantity ?? ''),
            weightKg: String(value.weightKg ?? ''),
            reason: String(value.reason ?? '')
        };
        drafts.set(key, clean);
        draftStore?.set(tripId, 'stop', `${stopId}:${cargoLotId}`, clean);
    }

    function clearStopDrafts(tripId, stopId) {
        const prefix = `${tripId}:${stopId}:`;
        for (const key of [...drafts.keys()]) {
            if (key.startsWith(prefix)) {
                const cargoLotId = key.slice(prefix.length);
                drafts.delete(key);
                draftStore?.remove(tripId, 'stop', `${stopId}:${cargoLotId}`);
            }
        }
    }

    function readHandoverDraft(tripId, handoverId, cargoLotId) {
        const key = `${tripId}:${handoverId}:${cargoLotId}`;
        if (handoverDrafts.has(key)) return handoverDrafts.get(key);
        const rec = draftStore?.get(tripId, 'handover', `${handoverId}:${cargoLotId}`);
        if (rec?.data) {
            const value = {
                basis: typeof rec.data.basis === 'string' ? rec.data.basis : '',
                quantity: typeof rec.data.quantity === 'string' ? rec.data.quantity : '',
                reason: typeof rec.data.reason === 'string' ? rec.data.reason : ''
            };
            handoverDrafts.set(key, value);
            return value;
        }
        return null;
    }

    function saveHandoverDraft(tripId, handoverId, cargoLotId, value) {
        const key = `${tripId}:${handoverId}:${cargoLotId}`;
        const clean = {
            basis: String(value.basis ?? ''),
            quantity: String(value.quantity ?? ''),
            reason: String(value.reason ?? '')
        };
        handoverDrafts.set(key, clean);
        draftStore?.set(tripId, 'handover', `${handoverId}:${cargoLotId}`, clean);
    }

    function clearHandoverDrafts(tripId) {
        const prefix = `${tripId}:`;
        for (const key of [...handoverDrafts.keys()]) {
            if (key.startsWith(prefix)) {
                const rest = key.slice(prefix.length);
                handoverDrafts.delete(key);
                draftStore?.remove(tripId, 'handover', rest);
            }
        }
    }

    window.LogisticsDriverBridge?.auth?.onLogout?.(() => {
        drafts.clear();
        handoverDrafts.clear();
        draftStore?.clearMemory?.();
    });

    // Initialize client-side navigation between Overview and Incidents without new server routes
    const nav = ui?.initNavigation
        ? ui.initNavigation({
            overviewSection: overviewWorkspace,
            incidentSection: incidentSection
        })
        : null;
    if (nav) window.LogisticsDriverNav = nav;

    if (incidentShortcut) {
        incidentShortcut.onclick = () => {
            if (nav) nav.goTo('incidents', { focus: true });
            else if (typeof location !== 'undefined') location.hash = '#bao-cao-su-co';
        };
    }

    function publishProgress(reason) {
        updateIncidentShortcut();
        ui?.bus?.publishProgress(progress, { allTrips, limits, reason });
    }

    function updateIncidentShortcut() {
        if (incidentShortcut) {
            incidentShortcut.textContent = progress
                ? `⚠ Báo cáo sự cố cho ${progress.tripCode}`
                : '⚠ Báo cáo sự cố';
        }
        if (incidentHint) {
            const reports = ui?.bus?.getIncidentsSummary?.() || [];
            if (!progress) {
                incidentHint.hidden = true;
                incidentHint.textContent = '';
                return;
            }
            const openForTrip = reports.filter(r => r.tripId === progress.tripId && r.status !== 'Resolved').length;
            if (openForTrip > 0) {
                incidentHint.hidden = false;
                incidentHint.textContent = `${openForTrip} sự cố đang mở`;
            } else {
                incidentHint.hidden = true;
                incidentHint.textContent = '';
            }
        }
    }

    ui?.bus?.subscribeIncidentsSummary?.(() => updateIncidentShortcut());

    async function request(path, options = {}) {
        const controller = new AbortController();
        const timeout = setTimeout(() => controller.abort(), 30000);
        try {
            const signal = options.signal && typeof AbortSignal.any === 'function'
                ? AbortSignal.any([controller.signal, options.signal])
                : controller.signal;
            const response = await fetch('/driver-data/' + path, { cache: 'no-store', ...options, signal });
            if (options.signal?.aborted) throw new DOMException('Phiên nguồn đã dừng.', 'AbortError');
            if (response.redirected || response.status === 401) {
                throw Object.assign(new Error('Phiên đã thay đổi. Đăng nhập hoặc tải lại để kiểm tra.'), { status: response.status });
            }
            const body = await response.json();
            if (!response.ok) throw Object.assign(new Error(body.message || 'Thao tác chưa được xác nhận.'), { status: response.status });
            return body;
        } finally {
            clearTimeout(timeout);
        }
    }

    function setUploadBlocking(flag) {
        uploadBlocking = !!flag;
        if (currentPrimarySubmit) {
            currentPrimarySubmit.disabled = busy || uncertain || uploadBlocking;
        }
    }

    function actionsDisabled(value) {
        detail.querySelectorAll('button,input,textarea,select').forEach(n => {
            if (n.dataset?.journeyStep === '1') return; // Milestone navigation stays read-only/clickable
            n.disabled = value;
        });
        if (!value && currentPrimarySubmit && uploadBlocking) {
            currentPrimarySubmit.disabled = true;
        }
        select.disabled = value || busy;
        if (refreshButton) refreshButton.disabled = busy;
    }

    function disposeUploaders() {
        for (const u of activeUploaders) u.dispose?.();
        activeUploaders = [];
        uploadBlocking = false;
        currentPrimarySubmit = null;
    }

    async function mutate(path, data = {}) {
        if (busy || uncertain || uploadBlocking) return;
        const alreadyCompleted = !!progress.workCompletedAt;
        stopGps();
        busy = true;
        actionsDisabled(true);
        if (path === 'handover' || path === 'finish' || path.endsWith('/result')) {
            try { sessionStorage.setItem('log32-pending-completion', String(progress.tripId)); } catch { }
        }
        try {
            progress = await request(`execution/${progress.tripId}/${path}`, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': csrf },
                body: JSON.stringify({
                    rowVersion: progress.rowVersion,
                    commandId: globalThis.LogisticsDriverUi?.newRequestId?.() || crypto.randomUUID(),
                    ...data
                })
            });
            uploadContextGen++;
            if (progress.status === 'InProgress' && progress.canWrite) activeProgress = progress;
            else if (activeProgress?.tripId === progress.tripId) activeProgress = null;
            if (!progress.workCompletedAt) {
                try { sessionStorage.removeItem('log32-pending-completion'); } catch { }
            }
            const resultMatch = path.match(/^stops\/(\d+)\/result$/);
            if (resultMatch) clearStopDrafts(progress.tripId, resultMatch[1]);
            if (path === 'handover' || progress.workCompletedAt) clearHandoverDrafts(progress.tripId);
            updateSelectOptionLabel(progress);
            message.textContent = 'Đã lưu trên hệ thống.';
            render();
            syncGps();
            publishProgress('mutate:' + path);
            announceNext();
        } catch (e) {
            uncertain = !e.status || e.status === 409 || e.status >= 500;
            message.textContent = e.message + (uncertain ? ' Tải lại tiến trình để đối chiếu trước khi gửi tiếp.' : '');
            if (uncertain && !alreadyCompleted) {
                try {
                    const read = await request(`execution/${progress.tripId}`);
                    if (read.workCompletedAt || read.status === 'Failed') {
                        progress = read;
                        uploadContextGen++;
                        uncertain = false;
                        updateSelectOptionLabel(progress);
                        render();
                        syncGps();
                        publishProgress('reconcile-terminal');
                        announceNext();
                    }
                } catch { /* Do not replay an uncertain command or infer a completion. */ }
            }
        } finally {
            busy = false;
            actionsDisabled(uncertain);
        }
    }

    function updateSelectOptionLabel(p) {
        if (!p || !select?.options) return;
        const opt = [...select.options].find(o => o.value === String(p.tripId));
        if (opt) opt.textContent = `${p.tripCode} · ${statuses[p.status] || p.status}`;
    }

    // --- Next Trip Transition Dialog (preserved LOG-32/LOG-39 contract) ---
    const nextDialog = document.getElementById('nextWorkDialog');
    let nextPrompt = null;
    function transitionKey(p) { return `log32-next:${p.tripId}:${p.workCompletedAt}:${p.nextConnection?.assignmentId}`; }
    function announceNext() {
        if (!nextDialog || !progress?.workCompletedAt || !progress.nextConnection) return;
        const key = transitionKey(progress);
        try { if (localStorage.getItem(key) === 'acknowledged') return; } catch { }
        nextPrompt = { tripId: progress.tripId, next: progress.nextConnection, key };
        document.getElementById('nextWorkTitle').textContent = `Đã hoàn tất nhiệm vụ chuyến ${progress.tripCode}.`;
        const n = progress.nextConnection;
        document.getElementById('nextWorkDescription').textContent =
            `Bạn có chuyến tiếp theo ${n.tripCode}${n.startAt ? ' — ' + time(n.startAt) : ''}${n.pickupAddress ? ' · ' + n.pickupAddress : ''}.`;
        document.getElementById('nextWorkError').textContent = '';
        if (!nextDialog.open) nextDialog.showModal();
    }
    if (nextDialog) {
        nextDialog.addEventListener('cancel', e => e.preventDefault());
        nextDialog.addEventListener('keydown', e => {
            if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); }
        });
        document.getElementById('nextWorkContinue').onclick = async () => {
            const prompt = nextPrompt;
            const b = document.getElementById('nextWorkContinue');
            if (!prompt) return;
            b.disabled = true;
            try {
                const current = await request(`execution/${prompt.tripId}`);
                const n = current.nextConnection;
                if (!current.workCompletedAt || !n || n.tripId !== prompt.next.tripId || n.assignmentId !== prompt.next.assignmentId) {
                    nextDialog.close(); nextPrompt = null; await reload();
                    message.textContent = 'Phân công chuyến tiếp theo đã thay đổi. Đã tải lại công việc hiện hành.';
                    return;
                }
                const target = await request(`execution/${n.tripId}`);
                if (target.workCompletedAt || (!target.canStart && !target.canWrite)) {
                    nextDialog.close(); nextPrompt = null; await reload();
                    message.textContent = 'Chuyến tiếp theo không còn thuộc công việc được phép. Đã tải lại phân công.';
                    return;
                }
                stopGps();
                try {
                    localStorage.setItem(prompt.key, 'acknowledged');
                    sessionStorage.removeItem('log32-pending-completion');
                } catch { }
                nextDialog.close(); nextPrompt = null;
                if (![...select.options].some(o => o.value === String(target.tripId))) {
                    const o = node('option', `${target.tripCode} · ${statuses[target.status] || target.status}`);
                    o.value = target.tripId;
                    select.append(o);
                }
                select.value = String(target.tripId);
                progress = target;
                uploadContextGen++;
                uncertain = false;
                render();
                syncGps();
                publishProgress('next-trip');
                message.textContent = 'Đã chuyển chuyến. Hãy kiểm tra phương án nối chuyến và tự xác nhận Khởi hành khi đủ điều kiện.';
            } catch (e) {
                if ([401, 403, 404].includes(e.status)) {
                    nextDialog.close(); nextPrompt = null; stopGps();
                    message.textContent = e.message + ' Quyền/phân công đã thay đổi; hãy tải lại công việc hoặc đăng nhập lại.';
                } else {
                    document.getElementById('nextWorkError').textContent = e.message + ' Bấm chuyển lại để kiểm tra phân công.';
                }
            } finally {
                b.disabled = false;
            }
        };
    }

    // --- UI Primitives ---
    function button(parent, label, fn, cls = 'btn btn-driver-primary') {
        const b = node('button', label, cls);
        b.type = 'button';
        b.onclick = fn;
        parent.append(b);
        return b;
    }

    function field(parent, label, key, value, type = 'text', placeholder = '') {
        const l = node('label', label, 'exec-field');
        const input = node(type === 'textarea' ? 'textarea' : 'input');
        if (type !== 'textarea') input.type = type;
        input.value = value ?? '';
        input.dataset.key = key;
        if (placeholder) input.placeholder = placeholder;
        l.append(input);
        parent.append(l);
        return input;
    }

    function mapEvidenceFile(tripId, f) {
        return {
            id: f.id,
            name: f.name,
            size: f.size,
            hash: f.hash || null,
            url: `/driver-data/execution/${tripId}/evidence/${f.id}`
        };
    }

    function renderReadOnlyEvidence(parent, tripId, items) {
        if (!items || !items.length) return;
        const wrap = node('div', undefined, 'photo-grid photo-grid-readonly');
        for (const f of items) {
            const url = `/driver-data/execution/${tripId}/evidence/${f.id}`;
            const card = node('div', undefined, 'photo-card photo-card-saved');
            const thumb = node('div', undefined, 'photo-thumb');
            const img = node('img');
            img.src = url;
            img.alt = f.name || 'Ảnh bằng chứng';
            img.className = 'photo-thumb-img';
            img.loading = 'lazy';
            img.onerror = () => thumb.replaceChildren(node('span', 'IMG', 'photo-thumb-fallback'));
            thumb.append(img);
            ui?.bindLightboxTrigger?.(thumb, url, f.name);

            const meta = node('div', undefined, 'photo-card-meta');
            const a = node('a', truncateFileName(f.name), 'photo-card-name execution-file');
            a.href = url;
            a.target = '_blank';
            a.rel = 'noopener';
            a.title = f.name;
            if (url && ui?.openLightbox) {
                const onLinkClick = evt => {
                    if (window.LogisticsDriverBridge?.media?.openViewer) {
                        evt?.preventDefault?.();
                        ui.openLightbox(url, f.name, a);
                    }
                };
                if (typeof a.addEventListener === 'function') a.addEventListener('click', onLinkClick);
                else a.onclick = onLinkClick;
            }
            const sub = node('div', undefined, 'photo-card-sub');
            sub.append(node('span', 'Đã lưu', 'photo-badge photo-badge-saved'));
            if (f.size) sub.append(node('span', formatBytes(f.size), 'photo-size'));
            meta.append(a, sub);
            card.append(thumb, meta);
            wrap.append(card);
        }
        parent.append(wrap);
    }

    function mountEvidenceUploader(parent, p, stopId, evidenceArray) {
        const capturedTripId = p.tripId;
        const capturedGen = uploadContextGen;
        const contextKey = `exec:${capturedTripId}:${stopId ?? 'handover'}`;

        const isContextValid = () => {
            if (capturedGen !== uploadContextGen) return false;
            if (!progress || progress.tripId !== capturedTripId) return false;
            if (stopId != null) {
                if (progress.status !== 'InProgress' || !progress.canWrite) return false;
                const currentStop = progress.stops?.find(x => x.id === stopId);
                return !!currentStop && !terminal(currentStop);
            }
            // Handover evidence: allowed on InProgress with canWrite OR Failed with canHandover, while not completed
            return !progress.workCompletedAt && (progress.canHandover || (progress.canWrite && progress.status === 'InProgress'));
        };

        if (ui?.createPhotoUploader) {
            const uploader = ui.createPhotoUploader({
                mount: parent,
                mode: 'auto',
                multiple: true,
                label: 'Thêm ảnh / Chụp ảnh',
                note: 'Chọn ảnh sẽ tự tải lên ngay. Tải ảnh không tự hoàn tất lấy/giao hoặc bàn giao.',
                queueStore: uploadQueues,
                getSaved: () => (evidenceArray || []).map(f => mapEvidenceFile(capturedTripId, f)),
                getLimits: () => limits,
                getContext: () => ({ key: contextKey, isValid: isContextValid }),
                onBusyChange: blocking => setUploadBlocking(blocking),
                onSaved: (savedFile) => {
                    if (!isContextValid()) return;
                    if (!evidenceArray.some(x => x.id === savedFile.id)) {
                        evidenceArray.push({
                            id: savedFile.id,
                            name: savedFile.name,
                            size: savedFile.size,
                            hash: savedFile.hash
                        });
                    }
                },
                uploadFile: async (file, signal) => {
                    const form = new FormData();
                    form.append('file', file);
                    const data = await request(`execution/${capturedTripId}/evidence${stopId ? `?stopId=${stopId}` : ''}`, {
                        method: 'POST',
                        headers: { RequestVerificationToken: csrf },
                        body: form,
                        signal
                    });
                    return mapEvidenceFile(capturedTripId, data);
                },
                reconcile: async () => {
                    const latest = await request(`execution/${capturedTripId}`);
                    if (!progress || progress.tripId !== capturedTripId) return [];
                    // If trip became Failed/terminal during upload, sync state cleanly
                    if (stopId != null && (latest.status === 'Failed' || !latest.canWrite)) {
                        progress = latest;
                        uploadContextGen++;
                        render();
                        syncGps();
                        publishProgress('upload-reconcile-terminal');
                        return [];
                    }
                    const latestEvidence = stopId != null
                        ? (latest.stops?.find(x => x.id === stopId)?.evidence || [])
                        : (latest.handover?.evidence || []);
                    // Sync new items into local evidence array without discarding form inputs
                    for (const item of latestEvidence) {
                        if (!evidenceArray.some(x => x.id === item.id)) evidenceArray.push(item);
                    }
                    return latestEvidence.map(f => mapEvidenceFile(capturedTripId, f));
                }
            });
            activeUploaders.push(uploader);
            return uploader;
        }

        // Minimal fallback when driver-ui-shared.js is not loaded (e.g. legacy isolated unit test)
        const wrap = node('div', undefined, 'photo-uploader');
        const input = field(wrap, 'Thêm ảnh / Chụp ảnh (JPG/PNG)', '', '', 'file');
        input.accept = 'image/jpeg,image/png';
        input.multiple = true;
        const feedback = node('p', '', 'photo-uploader-feedback');
        wrap.append(feedback);
        renderReadOnlyEvidence(wrap, capturedTripId, evidenceArray);
        input.onchange = async () => {
            if (busy || uncertain) return;
            const selected = [...(input.files || [])];
            if (!selected.length) return;
            if (limits && (evidenceArray.length + selected.length > limits.maxFiles
                || selected.some(f => f.size <= 0 || f.size > limits.maxFileBytes)
                || evidenceArray.reduce((n, f) => n + f.size, 0) + selected.reduce((n, f) => n + f.size, 0) > limits.maxTotalBytes)) {
                feedback.textContent = 'Vượt giới hạn ảnh của bộ kết quả.';
                return;
            }
            setUploadBlocking(true);
            try {
                for (const f of selected) {
                    if (!isContextValid()) return;
                    const form = new FormData();
                    form.append('file', f);
                    const data = await request(`execution/${capturedTripId}/evidence${stopId ? `?stopId=${stopId}` : ''}`, {
                        method: 'POST',
                        headers: { RequestVerificationToken: csrf },
                        body: form
                    });
                    if (!isContextValid()) return;
                    if (!evidenceArray.some(x => x.id === data.id)) evidenceArray.push(data);
                }
                feedback.textContent = 'Đã tải ảnh, chưa hoàn tất kết quả.';
                input.value = '';
            } catch (e) {
                if (isContextValid()) {
                    uncertain = !e.status || e.status >= 500;
                    feedback.textContent = e.message + ' Tải lại để kiểm tra ảnh đã lưu.';
                }
            } finally {
                setUploadBlocking(false);
            }
        };
        parent.append(wrap);
        return null;
    }

    function focusMilestoneTarget(targetId) {
        if (!targetId) return;
        const target = document.getElementById?.(targetId);
        if (!target) return;
        if (target.tagName === 'DETAILS' || target.tag === 'details') {
            target.open = true;
        }
        target.scrollIntoView?.({ behavior: 'smooth', block: 'nearest' });
        if (typeof target.focus === 'function') {
            setAttr(target, 'tabindex', '-1');
            target.focus({ preventScroll: true });
        }
    }

    function renderJourneyBar(parent, p) {
        const steps = ui?.buildJourneySteps ? ui.buildJourneySteps(p) : [];
        if (!steps.length) return;

        const container = node('nav', undefined, 'exec-stepper-wrap');
        setAttr(container, 'aria-label', 'Tiến trình hành trình');
        const list = node('ol', undefined, 'exec-stepper');
        setAttr(list, 'role', 'list');

        for (const step of steps) {
            const li = node('li', undefined, `exec-step exec-step-${step.state}`);
            const btn = node('button', undefined, 'exec-step-btn');
            btn.type = 'button';
            btn.dataset.journeyStep = '1';
            btn.dataset.stepId = step.id;
            setAttr(btn, 'aria-label', step.ariaLabel);
            if (step.current) setAttr(btn, 'aria-current', 'step');

            const icon = node('span', step.icon, 'exec-step-icon');
            setAttr(icon, 'aria-hidden', 'true');
            const label = node('span', step.label, 'exec-step-label');
            const sub = node('span', step.sublabel, 'exec-step-sub');
            btn.append(icon, label, sub);
            btn.onclick = () => focusMilestoneTarget(step.targetId);
            li.append(btn);
            list.append(li);
        }

        container.append(list);
        parent.append(container);
    }

    function renderTripHeader(parent, p) {
        const header = node('section', undefined, 'execution-card exec-trip-header');
        header.id = 'executionTripHeader';

        const top = node('div', undefined, 'exec-trip-header-top');
        const titleBox = node('div', undefined, 'exec-trip-title-box');
        const headingRow = node('div', undefined, 'exec-trip-heading-row');
        headingRow.append(
            node('h2', p.tripCode, 'exec-trip-code'),
            node('span', statuses[p.status] || p.status, `exec-status-badge exec-status-${p.status}`)
        );
        titleBox.append(headingRow, node('p', `Khách thuê: ${p.customer}`, 'exec-trip-customer'));
        top.append(titleBox);

        const stops = p.stops || [];
        const pickupCount = stops.filter(s => s.kind === 'Pickup').length;
        const deliveryCount = stops.filter(s => s.kind === 'Delivery').length;
        const doneCount = stops.filter(s => terminal(s)).length;

        const stats = node('div', undefined, 'exec-trip-stats');
        stats.append(
            node('span', `${pickupCount} điểm lấy`, 'exec-stat-pill'),
            node('span', `${deliveryCount} điểm giao`, 'exec-stat-pill'),
            node('span', `Đã xong ${doneCount}/${stops.length} điểm`, 'exec-stat-pill exec-stat-pill-strong')
        );
        top.append(stats);
        header.append(top);

        // Planned vs Actual time blocks clearly distinguished
        const scheduleGrid = node('div', undefined, 'exec-time-grid');
        const planned = node('div', undefined, 'exec-time-block');
        planned.append(
            node('span', 'Kế hoạch', 'exec-time-kicker'),
            node('p', `Bốc: ${time(p.plannedStartAt)} · Giao xong: ${time(p.plannedCompletionAt)}`, 'exec-time-value')
        );
        const actual = node('div', undefined, 'exec-time-block');
        actual.append(
            node('span', 'Thực tế đã ghi nhận', 'exec-time-kicker'),
            node('p', `Khởi hành: ${time(p.departedAt)} · Xong điểm khách: ${time(p.customerCompletedAt)} · Kết thúc: ${time(p.workCompletedAt)}`, 'exec-time-value')
        );
        scheduleGrid.append(planned, actual);
        header.append(scheduleGrid);

        // Journey progress bar right below trip summary
        renderJourneyBar(header, p);
        parent.append(header);
    }

    function renderContactRow(parent, s) {
        const contactRow = node('div', undefined, 'exec-contact-row');
        const phone = sanitizePhone(s.contactPhone);
        const text = [s.contactName, phone.display].filter(Boolean).join(' · ') || 'Chưa có thông tin liên hệ';
        contactRow.append(node('span', text, 'exec-contact-text'));
        if (phone.href) {
            const call = node('a', `Gọi ${phone.display}`, 'btn btn-sm btn-outline-primary exec-call-btn');
            call.href = phone.href;
            setAttr(call, 'aria-label', `Gọi điện cho ${s.contactName || 'liên hệ'} số ${phone.display}`);
            contactRow.append(call);
        }
        parent.append(contactRow);
    }

    function renderStopDetailsToggle(parent, p, s, includeReadOnlyActuals = false) {
        const details = node('details', undefined, 'exec-stop-details');
        details.append(node('summary', 'Chi tiết lô hàng, thời điểm & ảnh'));
        const body = node('div', undefined, 'exec-stop-details-body');

        const timeLine = node('p',
            `Đã đến: ${time(s.arrivedAt)} · Bắt đầu bốc/dỡ: ${time(s.serviceStartedAt)} · Hoàn tất: ${time(s.completedAt)}`,
            'exec-detail-meta');
        body.append(timeLine);

        for (const c of s.cargo || []) {
            const item = node('div', undefined, 'exec-detail-cargo');
            item.append(
                node('p', `${c.name} (${c.code}) · Kế hoạch ${c.expectedQuantity} ${c.unit} / ${c.expectedWeightKg} kg · Đã lấy ${c.collectedQuantity}, đã giao ${c.deliveredQuantity}, chưa lấy ${c.expectedQuantity - c.collectedQuantity}, còn giữ ${c.collectedQuantity - c.deliveredQuantity}`, 'exec-detail-line')
            );
            if (includeReadOnlyActuals) {
                item.append(node('p', `Thực tế: ${c.actualQuantity ?? '—'} ${c.unit} / ${c.actualWeightKg ?? '—'} kg${c.reason ? ' · ' + c.reason : ''}`, 'exec-detail-actual'));
            }
            body.append(item);
        }

        if (s.evidence?.length) {
            const evList = node('div', undefined, 'exec-detail-evidence');
            evList.append(node('p', `Ảnh bằng chứng (${s.evidence.length})`, 'exec-detail-meta'));
            for (const f of s.evidence) {
                const row = node('div', undefined, 'exec-detail-file-row');
                const a = node('a', f.name, 'execution-file');
                a.href = `/driver-data/execution/${p.tripId}/evidence/${f.id}`;
                a.target = '_blank';
                a.rel = 'noopener';
                row.append(a);
                if (f.size) row.append(node('span', formatBytes(f.size), 'photo-size'));
                evList.append(row);
            }
            body.append(evList);
        }

        details.append(body);
        parent.append(details);
    }

    function renderActiveStopCard(parent, p, s, stopIndex, totalStops) {
        const card = node('section', undefined, 'execution-card exec-active-card');
        card.id = `execution-stop-${s.id}`;
        card.dataset.activeStop = String(s.id);

        const canWriteStop = p.canWrite && p.status === 'InProgress';
        const emptyNoCargo = s.kind === 'Delivery'
            && (s.cargo || []).length > 0
            && s.cargo.every(c => c.collectedQuantity === 0 && c.collectedWeightKg === 0);
        const noCargoShortcut = emptyNoCargo && !s.arrivedAt;

        const stageLabel = noCargoShortcut
            ? 'Không có hàng để giao'
            : s.serviceStartedAt
                ? 'Đang bốc/dỡ'
                : s.arrivedAt
                    ? 'Đã đến điểm'
                    : 'Đang tới điểm';
        const stageClass = noCargoShortcut
            ? 'exec-stage-warning'
            : s.serviceStartedAt
                ? 'exec-stage-service'
                : s.arrivedAt
                    ? 'exec-stage-arrived'
                    : 'exec-stage-enroute';

        const header = node('div', undefined, 'exec-card-header');
        const badges = node('div', undefined, 'exec-card-badges');
        badges.append(
            node('span', `${s.kind === 'Pickup' ? 'Điểm lấy' : 'Điểm giao'} ${stopIndex + 1}/${totalStops}`, 'exec-kind-badge'),
            node('span', stageLabel, `exec-stage-badge ${stageClass}`)
        );
        header.append(badges);
        card.append(header);

        card.append(node('h3', s.address, 'exec-stop-address'));
        renderContactRow(card, s);
        appendMapLink(card, s.latitude, s.longitude, 'Chỉ đường (Google Maps)');

        // Concise cargo summary strip (always visible without clutter)
        const cargoSummary = node('ul', undefined, 'exec-cargo-summary');
        for (const c of s.cargo || []) {
            const summaryText = s.kind === 'Delivery'
                ? `${c.name} · Kế hoạch ${c.expectedQuantity} ${c.unit} (${c.expectedWeightKg} kg) · Đang chở để giao: ${c.collectedQuantity} ${c.unit} (${c.collectedWeightKg} kg)`
                : `${c.name} · Kế hoạch ${c.expectedQuantity} ${c.unit} (${c.expectedWeightKg} kg)`;
            cargoSummary.append(node('li', summaryText));
        }
        card.append(cargoSummary);

        // Step-gated action & form area
        if (canWriteStop) {
            if (!s.arrivedAt && !noCargoShortcut) {
                // Stage 1: En route -> ONLY "Đã đến" button, NO actuals form!
                const actionBox = node('div', undefined, 'exec-primary-actions');
                const badge = node('p', '', 'exec-arrival-near-badge');
                badge.hidden = true;
                badge.dataset.arrivalBadge = `stop:${s.id}`;
                actionBox.append(badge);
                const arriveBtn = button(actionBox, 'Đã đến', () => mutate(`stops/${s.id}/arrive`), 'btn btn-driver-primary exec-main-btn');
                arriveBtn.dataset.arrivalTarget = `stop:${s.id}`;
                card.append(actionBox);
            } else if (s.arrivedAt && !s.serviceStartedAt) {
                // Stage 2: Arrived -> ONLY "Bắt đầu bốc/dỡ" button, NO actuals form!
                card.append(node('p', `Đã xác nhận đến điểm lúc ${time(s.arrivedAt)}. Bấm Bắt đầu bốc/dỡ khi bắt đầu xử lý hàng.`, 'exec-step-hint'));
                const actionBox = node('div', undefined, 'exec-primary-actions');
                button(actionBox, 'Bắt đầu bốc/dỡ', () => mutate(`stops/${s.id}/service`), 'btn btn-driver-primary exec-main-btn');
                card.append(actionBox);
            } else if (s.serviceStartedAt || noCargoShortcut) {
                // Stage 3: In service (confirmed by backend) OR Delivery with 0 collected cargo exception
                const formWrap = node('div', undefined, 'exec-result-form');
                if (noCargoShortcut) {
                    formWrap.append(node('p', 'Không có hàng để giao do không lấy được hàng. Ghi 0, không cần đến điểm hoặc ảnh mới.', 'exec-inline-alert exec-alert-warning'));
                } else {
                    formWrap.append(node('p', `Đang bốc/dỡ từ ${time(s.serviceStartedAt)}. Kiểm đếm thực tế, tải ảnh bằng chứng rồi bấm hoàn tất.`, 'exec-step-hint'));
                }

                const rows = [];
                for (const c of s.cargo || []) {
                    const key = `${p.tripId}:${s.id}:${c.id}`;
                    const saved = readStopDraft(p.tripId, s.id, c.id);
                    const lotCard = node('div', undefined, 'exec-lot-form');
                    lotCard.append(node('h4', `${c.name} (${c.code})`, 'exec-lot-title'));
                    const lotGrid = node('div', undefined, 'exec-lot-inputs');
                    const q = field(lotGrid, `Số lượng thực tế (${c.unit})`, key, noCargoShortcut ? '0' : (saved.quantity ?? ''), 'number');
                    const w = field(lotGrid, 'Khối lượng thực tế (kg)', key, noCargoShortcut ? '0' : (saved.weightKg ?? ''), 'number');
                    q.min = w.min = '0';
                    q.step = w.step = '0.001';
                    if (noCargoShortcut) { q.readOnly = true; w.readOnly = true; }
                    lotCard.append(lotGrid);

                    const r = field(
                        lotCard,
                        'Lý do thiếu/thất bại / ghi chú',
                        key,
                        saved.reason ?? '',
                        'textarea',
                        'Bắt buộc nhập lý do nếu lấy/giao thiếu hoặc không thực hiện được.'
                    );
                    const shortfallHint = node('p', '', 'exec-shortfall-hint');
                    shortfallHint.hidden = true;
                    lotCard.append(shortfallHint);

                    const updateHint = () => {
                        if (noCargoShortcut) return;
                        const qv = q.value === '' ? null : Number(q.value);
                        const wv = w.value === '' ? null : Number(w.value);
                        if ((qv !== null && qv < c.expectedQuantity) || (wv !== null && wv < c.expectedWeightKg)) {
                            shortfallHint.hidden = false;
                            shortfallHint.textContent = 'Số lượng/kg nhỏ hơn kế hoạch — nhớ ghi rõ lý do thiếu/thất bại.';
                        } else {
                            shortfallHint.hidden = true;
                            shortfallHint.textContent = '';
                        }
                    };
                    const save = () => {
                        saveStopDraft(p.tripId, s.id, c.id, { quantity: q.value, weightKg: w.value, reason: r.value });
                        updateHint();
                    };
                    q.oninput = w.oninput = r.oninput = save;
                    updateHint();
                    rows.push({ c, q, w, r });
                    formWrap.append(lotCard);
                }

                if (!noCargoShortcut) {
                    const helperRow = node('div', undefined, 'exec-helper-row');
                    button(helperRow, 'Điền số lượng theo kế hoạch', () => {
                        for (const row of rows) {
                            row.q.value = String(row.c.expectedQuantity);
                            row.q.oninput();
                        }
                        message.textContent = 'Chỉ điền ô nhập; hãy kiểm đếm và sửa đúng thực tế. Khối lượng phải nhập riêng.';
                    }, 'btn btn-outline-secondary btn-sm');
                    helperRow.append(node('span', 'Chỉ hỗ trợ điền nhanh ô số lượng; không tự lưu và không tự điền kg.', 'exec-helper-note'));
                    formWrap.append(helperRow);

                    const uploadWrap = node('div', undefined, 'exec-upload-section');
                    uploadWrap.append(node('h4', 'Ảnh bằng chứng', 'exec-upload-title'));
                    mountEvidenceUploader(uploadWrap, p, s.id, s.evidence);
                    formWrap.append(uploadWrap);
                } else if (s.evidence?.length) {
                    renderReadOnlyEvidence(formWrap, p.tripId, s.evidence);
                }

                const actionBox = node('div', undefined, 'exec-primary-actions');
                const submitBtn = button(
                    actionBox,
                    s.kind === 'Pickup' ? 'Hoàn tất lấy hàng' : 'Hoàn tất giao hàng',
                    () => {
                        if (uploadBlocking) {
                            message.textContent = 'Ảnh đang tải hoặc chưa đối chiếu xong. Vui lòng chờ trước khi hoàn tất.';
                            return;
                        }
                        if (rows.some(r => r.q.value === '' || r.w.value === '')) {
                            message.textContent = 'Cần nhập số lượng và kg, kể cả 0.';
                            return;
                        }
                        mutate(`stops/${s.id}/result`, {
                            noCargo: noCargoShortcut,
                            items: rows.map(r => ({
                                cargoLotId: r.c.id,
                                quantity: Number(r.q.value),
                                weightKg: Number(r.w.value),
                                reason: r.r.value
                            }))
                        });
                    },
                    'btn btn-driver-primary exec-main-btn'
                );
                currentPrimarySubmit = submitBtn;
                if (uploadBlocking) submitBtn.disabled = true;
                formWrap.append(actionBox);
                card.append(formWrap);
            }
        } else {
            renderReadOnlyEvidence(card, p.tripId, s.evidence);
        }

        renderStopDetailsToggle(card, p, s, !canWriteStop);
        parent.append(card);
    }

    function renderItinerary(parent, p, featuredStopId) {
        const stops = p.stops || [];
        const otherStops = stops.map((s, idx) => ({ s, idx })).filter(x => x.s.id !== featuredStopId);
        if (!otherStops.length) return;

        const section = node('section', undefined, 'exec-itinerary');
        section.append(node('h3', 'Hành trình các điểm', 'exec-section-title'));

        for (const { s, idx } of otherStops) {
            const done = terminal(s);
            const stateClass = done
                ? (s.status === 'Failed' ? 'failed' : s.status === 'Partial' ? 'partial' : 'done')
                : (p.status === 'Failed' ? 'stopped' : 'pending');
            const statusText = done
                ? (s.skippedNoCargo ? 'Không có hàng để giao' : (stopStatuses[s.status] || s.status))
                : p.status === 'Failed'
                    ? 'Đã dừng do sự cố'
                    : 'Chưa tới lượt';

            const item = node('details', undefined, `exec-itinerary-item exec-itinerary-${stateClass}`);
            item.id = `execution-stop-${s.id}`;

            const summary = node('summary', undefined, 'exec-itinerary-summary');
            const left = node('div', undefined, 'exec-itinerary-main');
            const titleLine = node('div', undefined, 'exec-itinerary-head');
            titleLine.append(
                node('span', `${s.kind === 'Pickup' ? 'Lấy' : 'Giao'} ${idx + 1}`, 'exec-kind-badge exec-kind-badge-sm'),
                node('span', statusText, `exec-mini-badge exec-mini-${stateClass}`)
            );
            left.append(
                titleLine,
                node('p', s.address, 'exec-itinerary-address'),
                node('p', `${(s.cargo || []).length} lô hàng${done ? ' · Hoàn tất ' + time(s.completedAt) : ''}`, 'exec-itinerary-meta')
            );
            summary.append(left, node('span', 'Chi tiết', 'exec-itinerary-cue'));
            item.append(summary);

            const body = node('div', undefined, 'exec-itinerary-body');
            renderContactRow(body, s);
            body.append(node('p', `Đã đến: ${time(s.arrivedAt)} · Bắt đầu bốc/dỡ: ${time(s.serviceStartedAt)} · Hoàn tất: ${time(s.completedAt)}`, 'exec-detail-meta'));
            for (const c of s.cargo || []) {
                body.append(
                    node('p', `${c.name} (${c.code}) · Kế hoạch ${c.expectedQuantity} ${c.unit} / ${c.expectedWeightKg} kg · Đã lấy ${c.collectedQuantity}, đã giao ${c.deliveredQuantity}, chưa lấy ${c.expectedQuantity - c.collectedQuantity}, còn giữ ${c.collectedQuantity - c.deliveredQuantity}`, 'exec-detail-line'),
                    node('p', `Thực tế: ${c.actualQuantity ?? '—'} ${c.unit} / ${c.actualWeightKg ?? '—'} kg${c.reason ? ' · ' + c.reason : ''}`, 'exec-detail-actual')
                );
            }
            renderReadOnlyEvidence(body, p.tripId, s.evidence);
            item.append(body);
            section.append(item);
        }

        parent.append(section);
    }

    function render() {
        disposeUploaders();
        const p = progress;
        detail.replaceChildren();
        if (!p) {
            detail.append(node('div', 'Chưa có chuyến được chọn.', 'execution-card exec-empty-state'));
            actionsDisabled(uncertain);
            return;
        }

        if (p.status === 'Failed') {
            // Clear only this trip's unresolved-completion hint, so a later
            // reload cannot pull the Driver back from a different selected trip.
            try {
                if (sessionStorage.getItem('log32-pending-completion') === String(p.tripId)) {
                    sessionStorage.removeItem('log32-pending-completion');
                }
            } catch { }
            const failedBanner = node('div', undefined, 'exec-inline-alert exec-alert-danger');
            failedBanner.id = 'execution-failed-banner';
            setAttr(failedBanner, 'role', 'alert');
            failedBanner.append(node('p', 'Admin đã kết thúc chuyến do sự cố. Không tiếp tục lấy/giao hoặc gửi GPS. Hàng còn giữ cần bàn giao công ty; đây không phải xác nhận giao đủ.'));
            detail.append(failedBanner);
        }

        // Trip header + journey progress bar
        renderTripHeader(detail, p);

        const stops = p.stops || [];
        const nextIdx = stops.findIndex(s => !terminal(s));
        const next = nextIdx >= 0 ? stops[nextIdx] : null;

        const lots = new Map();
        for (const s of stops) {
            for (const c of s.cargo || []) lots.set(c.id, c);
        }
        const inconsistent = [...lots.values()].filter(c =>
            c.deliveredQuantity > c.collectedQuantity
            || c.deliveredWeightKg > c.collectedWeightKg
            || (c.collectedQuantity === c.deliveredQuantity) !== (c.collectedWeightKg === c.deliveredWeightKg));
        const remaining = [...lots.values()].filter(c =>
            c.collectedQuantity > c.deliveredQuantity && c.collectedWeightKg > c.deliveredWeightKg);

        // Always surface data inconsistency warnings prominently (never hide in details!)
        if (inconsistent.length) {
            const warnBox = node('div', undefined, 'exec-inline-alert exec-alert-danger');
            setAttr(warnBox, 'role', 'alert');
            for (const c of inconsistent) {
                warnBox.append(node('p', `Lô ${c.code}: số lượng và kg còn giữ không nhất quán. Cần đối chiếu với Admin.`));
            }
            detail.append(warnBox);
        }

        let featuredStopId = null;

        // 1. Pre-departure featured card (Assigned -> Khởi hành only, no actuals form)
        if (p.status === 'Assigned' && p.canStart) {
            const startCard = node('section', undefined, 'execution-card exec-active-card');
            startCard.append(
                node('span', 'BƯỚC HIỆN TẠI · KHỞI HÀNH', 'exec-kind-badge'),
                node('h3', `Sẵn sàng khởi hành chuyến ${p.tripCode}`, 'exec-stop-address'),
                node('p', stops.length
                    ? `Điểm đầu tiên: ${stops[0].kind === 'Pickup' ? 'Điểm lấy' : 'Điểm giao'} · ${stops[0].address}`
                    : 'Xác nhận Khởi hành khi bạn thực tế bắt đầu chuyến.', 'exec-step-hint')
            );
            const actionBox = node('div', undefined, 'exec-primary-actions');
            button(actionBox, 'Khởi hành', () => mutate('start'), 'btn btn-driver-primary exec-main-btn');
            startCard.append(actionBox);
            detail.append(startCard);
        } else if (p.canStart) {
            const startCard = node('section', undefined, 'execution-card exec-active-card');
            button(startCard, 'Khởi hành', () => mutate('start'), 'btn btn-driver-primary exec-main-btn');
            detail.append(startCard);
        }

        // 2. Featured current stop card (when trip is InProgress and has an unfinished stop)
        if (p.status === 'InProgress' && next) {
            featuredStopId = next.id;
            renderActiveStopCard(detail, p, next, nextIdx, stops.length);
        }

        // 3. Handover / Finish work card (when all stops done OR Failed with canHandover)
        if ((!next && p.canWrite && p.status === 'InProgress') || p.canHandover) {
            const company = node('section', undefined, 'execution-card exec-active-card');
            company.id = 'execution-handover';
            company.append(
                node('span', p.status === 'Failed' ? 'BÀN GIAO HÀNG SAU SỰ CỐ' : 'BƯỚC CUỐI · KẾT THÚC / BÀN GIAO', 'exec-kind-badge'),
                node('h3', p.status === 'Failed' ? 'Bàn giao hàng sau khi chuyến đã kết thúc thất bại' : 'Kết thúc công việc', 'exec-stop-address'),
                node('p', p.companyAddress, 'exec-contact-text')
            );
            appendMapLink(
                company,
                p.handover ? p.handover.latitude : p.companyLatitude,
                p.handover ? p.handover.longitude : p.companyLongitude,
                'Chỉ đường về Kho công ty');

            if (remaining.length && ((p.handover ? p.handover.latitude : p.companyLatitude) == null || (p.handover ? p.handover.longitude : p.companyLongitude) == null)) {
                company.append(node('p', 'Chưa có tọa độ công ty đã xác minh. Có thể ghi nhận bàn giao, nhưng chưa đủ căn cứ kiểm di chuyển nối tiếp; liên hệ Admin để kiểm tra cấu hình địa điểm.', 'exec-inline-alert exec-alert-warning'));
            }

            if (inconsistent.length) {
                company.append(node('p', 'Chưa thể kết thúc hoặc bàn giao cho đến khi đối chiếu số liệu.', 'exec-inline-alert exec-alert-danger'));
            } else if (!remaining.length && p.status !== 'Failed') {
                const actionBox = node('div', undefined, 'exec-primary-actions');
                button(actionBox, 'Kết thúc công việc — không còn hàng', () => mutate('finish'), 'btn btn-driver-primary exec-main-btn');
                company.append(actionBox);
            } else if (!remaining.length) {
                company.append(node('p', 'Không có hàng đã lấy cần bàn giao Kho. Hàng chưa lấy vẫn tại nguồn gốc.', 'exec-step-hint'));
            } else if (!p.handover) {
                const actionBox = node('div', undefined, 'exec-primary-actions');
                const badge = node('p', '', 'exec-arrival-near-badge');
                badge.hidden = true;
                badge.dataset.arrivalBadge = 'company';
                actionBox.append(badge);
                const arriveCompanyBtn = button(actionBox, 'Đã đến nơi bàn giao công ty', () => mutate('company-arrive'), 'btn btn-driver-primary exec-main-btn');
                arriveCompanyBtn.dataset.arrivalTarget = 'company';
                company.append(actionBox);
            } else if (p.handover.isLegacy) {
                company.append(node('p', 'Bàn giao lịch sử thiếu căn cứ địa điểm. Cần đối soát với Admin trước khi tiếp tục.', 'exec-inline-alert exec-alert-warning'));
            } else if (p.handover.status === 'Pending' && p.handover.recordedSource === 'ADMIN') {
                company.append(node('p', 'Admin đang chuẩn bị hồ sơ nhận hàng. Điều này không xác nhận bạn đã đến Kho. Chỉ tự bàn giao khi bạn thực tế đã tới.', 'exec-inline-alert exec-alert-warning'));
                const actionBox = node('div', undefined, 'exec-primary-actions');
                const badge = node('p', '', 'exec-arrival-near-badge');
                badge.hidden = true;
                badge.dataset.arrivalBadge = 'company';
                actionBox.append(badge);
                const selfArriveBtn = button(actionBox, 'Tôi đã thực tế đến Kho để tự bàn giao', () => mutate('company-arrive'), 'btn btn-driver-primary exec-main-btn');
                selfArriveBtn.dataset.arrivalTarget = 'company';
                company.append(actionBox);
            } else if (p.handover.status === 'Pending') {
                const rows = [];
                for (const c of remaining) {
                    const key = `${p.tripId}:${p.handover.id}:${c.id}`;
                    const basis = JSON.stringify([
                        c.expectedQuantity, c.collectedQuantity, c.deliveredQuantity,
                        c.expectedWeightKg, c.collectedWeightKg, c.deliveredWeightKg,
                        p.handover.arrivedAt, p.handover.address, p.handover.latitude, p.handover.longitude
                    ]);
                    const saved = readHandoverDraft(p.tripId, p.handover.id, c.id);
                    const matches = !saved || saved.basis === basis;
                    const lotCard = node('div', undefined, 'exec-lot-form');
                    if (!matches) {
                        lotCard.append(node('p', `Căn cứ ${c.name} đã thay đổi. Kiểm đếm lại trước khi nhập mới. Nháp trước: ${saved.quantity}, ${saved.reason}.`, 'exec-inline-alert exec-alert-warning'));
                    }
                    lotCard.append(node('p', `${c.name}: còn giữ ${c.collectedQuantity - c.deliveredQuantity} ${c.unit}`, 'exec-lot-title'));
                    const q = field(lotCard, 'Lượng bàn giao', key, matches ? saved?.quantity : '', 'number');
                    const r = field(lotCard, 'Lý do/ghi chú bàn giao', key, matches ? saved?.reason : '', 'textarea');
                    q.min = '0';
                    q.step = '0.001';
                    const save = () => saveHandoverDraft(p.tripId, p.handover.id, c.id, { basis, quantity: q.value, reason: r.value });
                    q.oninput = r.oninput = save;
                    rows.push({ c, q, r, save });
                    company.append(lotCard);
                }

                const uploadWrap = node('div', undefined, 'exec-upload-section');
                uploadWrap.append(node('h4', 'Ảnh bằng chứng bàn giao', 'exec-upload-title'));
                mountEvidenceUploader(uploadWrap, p, null, p.handover.evidence);
                company.append(uploadWrap);

                const actionBox = node('div', undefined, 'exec-primary-actions');
                const confirmBtn = button(
                    actionBox,
                    p.status === 'Failed' ? 'Xác nhận bàn giao hàng còn giữ' : 'Xác nhận bàn giao và kết thúc công việc',
                    () => {
                        if (uploadBlocking) {
                            message.textContent = 'Ảnh đang tải hoặc chưa đối chiếu xong. Vui lòng chờ trước khi xác nhận bàn giao.';
                            return;
                        }
                        rows.forEach(r => r.save());
                        if (rows.some(r => r.q.value === '')) {
                            message.textContent = 'Cần kiểm đếm và nhập lượng bàn giao.';
                            return;
                        }
                        return mutate('handover', {
                            items: rows.map(r => ({
                                cargoLotId: r.c.id,
                                quantity: Number(r.q.value),
                                weightKg: 0,
                                reason: r.r.value
                            }))
                        });
                    },
                    'btn btn-driver-primary exec-main-btn'
                );
                currentPrimarySubmit = confirmBtn;
                if (uploadBlocking) confirmBtn.disabled = true;
                company.append(actionBox);
            }
            detail.append(company);
        }

        // 4. Handover summary (read-only info & Admin handover notice)
        if (p.handover) {
            const summaryCard = node('section', undefined, 'execution-card exec-handover-summary');
            if (!document.getElementById?.('execution-handover')) summaryCard.id = 'execution-handover';
            if (p.handover.recordedSource === 'ADMIN') {
                summaryCard.append(node('p', `Admin ${p.handover.recordedByName || ''} ${p.handover.status === 'Pending' ? 'chuẩn bị hồ sơ ghi thay' : 'ghi nhận thay tài xế'} · ${time(p.handover.recordedAt)} · ${p.handover.recordedReason || ''}. Đây là nhận lại hàng, không xác nhận tài xế đã về Kho.`, 'exec-inline-alert exec-alert-warning'));
            }
            summaryCard.append(node('p', `Bàn giao: ${handoverStatuses[p.handover.status] || p.handover.status} · ${time(p.handover.handedOverAt)} · Kho xác nhận: ${time(p.handover.confirmedAt)}`, 'exec-detail-line'));
            if (p.handover.status !== 'Pending' || !p.canWrite || p.workCompletedAt) {
                for (const item of p.handover.items || []) {
                    const cargoInfo = findCargoInfo(p, item.cargoLotId);
                    const cargoLabel = cargoInfo ? `${cargoInfo.name} (${cargoInfo.code})` : `Lô hàng #${item.cargoLotId}`;
                    const unitSuffix = cargoInfo?.unit ? ` ${cargoInfo.unit}` : '';
                    summaryCard.append(node('p', `${cargoLabel}: đã bàn giao ${item.quantity}${unitSuffix}${item.reason ? ' · ' + item.reason : ''}`, 'exec-detail-actual'));
                }
                if (p.handover.evidence?.length && p.handover.status !== 'Pending') {
                    renderReadOnlyEvidence(summaryCard, p.tripId, p.handover.evidence);
                }
                clearHandoverDrafts(p.tripId);
            }
            detail.append(summaryCard);
        }

        // 5. Depot Return card
        if (p.depotReturn && (p.workCompletedAt || p.status === 'Failed')) {
            const r = p.depotReturn;
            const actionable = r.canStart || r.canConfirm;
            const card = node('section', undefined, `execution-card${actionable ? ' exec-active-card' : ''}`);
            card.id = 'execution-depot-return';
            card.append(
                node('h3', 'Về Kho', 'exec-stop-address'),
                node('p', r.address, 'exec-contact-text'),
                node('p', `Bắt đầu về: ${time(r.startedAt)} · Dự kiến tới: ${time(r.estimatedAt)} · Xác nhận đã về: ${time(r.returnedAt)}`, 'exec-detail-meta')
            );
            appendMapLink(card, r.latitude, r.longitude, 'Chỉ đường về Kho');
            if (r.startedAt && !r.returnedAt) {
                card.append(node('p', 'Giờ tới Kho vẫn là dự kiến. Chỉ xác nhận Đã về Kho khi thực tế đã tới.', 'exec-step-hint'));
            }
            if (p.status === 'Failed' && !r.returnedAt) {
                card.append(node('p', 'Không còn hàng: sau khi xử lý sự cố và thực tế đã tới Kho, chọn Đã về Kho để xác nhận vị trí. Không xác nhận khi còn đang trên đường. Điều phối sẽ kiểm lại nối chuyến; chuyến này vẫn Giao thất bại.', 'exec-inline-alert exec-alert-warning'));
            }
            const actionBox = node('div', undefined, 'exec-primary-actions');
            if (r.canStart) button(actionBox, 'Bắt đầu về Kho', () => mutate('depot-return-start'), 'btn btn-driver-primary exec-main-btn');
            if (r.canConfirm) {
                const badge = node('p', '', 'exec-arrival-near-badge');
                badge.hidden = true;
                badge.dataset.arrivalBadge = 'depot';
                actionBox.append(badge);
                const depotBtn = button(actionBox, 'Đã về Kho', () => mutate('depot-return-confirm'), 'btn btn-driver-primary exec-main-btn');
                depotBtn.dataset.arrivalTarget = 'depot';
            }
            if (actionBox.children.length) card.append(actionBox);
            if (r.unavailableReason) card.append(node('p', r.unavailableReason, 'exec-detail-meta'));
            detail.append(card);
        }

        // 6. Collapsed Itinerary (other stops)
        renderItinerary(detail, p, featuredStopId);

        // 7. Next Connection card
        if (p.nextConnection) {
            const n = p.nextConnection;
            const card = node('section', undefined, 'execution-card exec-next-card');
            card.append(
                node('h3', `Chuyến tiếp theo · ${n.tripCode}`, 'exec-lot-title'),
                node('p', `${n.mode === 'Direct' ? 'Nối thẳng tới điểm lấy tiếp theo' : n.mode === 'ViaDepot' ? 'Qua Kho rồi tới điểm lấy tiếp theo' : 'Xuất phát từ Kho'} · Bắt đầu bốc (kế hoạch): ${time(n.startAt)}`, 'exec-detail-line')
            );
            if (n.pickupAddress) card.append(node('p', `Điểm lấy: ${n.pickupAddress}`, 'exec-detail-meta'));
            if (n.issue) card.append(node('p', n.issue, 'exec-inline-alert exec-alert-warning'));
            detail.append(card);
        }

        // 8. Trip outcome footer
        const summaryFooter = node('div', undefined, 'exec-outcome-bar');
        summaryFooter.id = 'execution-summary';
        summaryFooter.append(node('p', 'Kết quả giao hàng: ' + (deliveryOutcomes[p.deliveryOutcome] || 'Chưa xác định')));
        detail.append(summaryFooter);

        actionsDisabled(uncertain);
        syncProximityUi();
    }

    function addClass(el, cls) {
        if (!el) return;
        if (el.classList?.add) {
            el.classList.add(cls);
            return;
        }
        const parts = String(el.className || '').split(/\s+/).filter(Boolean);
        if (!parts.includes(cls)) {
            parts.push(cls);
            el.className = parts.join(' ');
        }
    }

    function removeClass(el, cls) {
        if (!el) return;
        if (el.classList?.remove) {
            el.classList.remove(cls);
            return;
        }
        const parts = String(el.className || '').split(/\s+/).filter(Boolean).filter(c => c !== cls);
        el.className = parts.join(' ');
    }

    function ensureProximityPopup() {
        if (proximityPopup) return proximityPopup;
        const host = document.body || overviewWorkspace || detail;
        if (!host || typeof host.append !== 'function') return null;

        const popup = node('div', undefined, 'exec-proximity-popup');
        setAttr(popup, 'role', 'status');
        setAttr(popup, 'aria-live', 'polite');
        popup.hidden = true;

        const copy = node('div', undefined, 'exec-proximity-copy');
        const title = node('p', '', 'exec-proximity-title');
        const subtitle = node('p', '', 'exec-proximity-subtitle');
        copy.append(title, subtitle);

        const actions = node('div', undefined, 'exec-proximity-actions');
        const jumpBtn = node('button', 'Tới nút xác nhận', 'btn btn-sm btn-driver-primary');
        jumpBtn.type = 'button';
        jumpBtn.onclick = () => {
            if (!proximityAlert) return;
            const targetBtn = findArrivalButton(proximityAlert.targetKey);
            if (!targetBtn) return;
            targetBtn.scrollIntoView?.({ behavior: 'smooth', block: 'center' });
            targetBtn.focus?.();
        };

        const closeBtn = node('button', 'Đóng', 'btn btn-sm btn-outline-secondary');
        closeBtn.type = 'button';
        closeBtn.onclick = () => {
            if (proximityAlert) {
                dismissedProximityKey = `${proximityAlert.targetKey}:${proximityAlert.arrivedZone ? 'arrived' : 'near'}`;
            }
            popup.hidden = true;
        };

        actions.append(jumpBtn, closeBtn);
        popup.append(copy, actions);
        host.append(popup);

        proximityPopup = popup;
        proximityTitle = title;
        proximitySubtitle = subtitle;
        proximityJumpBtn = jumpBtn;
        return popup;
    }

    function findArrivalButton(targetKey) {
        if (!targetKey || !detail?.querySelectorAll) return null;
        const buttons = Array.from(detail.querySelectorAll('button') || []);
        return buttons.find(b => b.dataset?.arrivalTarget === targetKey) || null;
    }

    function syncProximityUi() {
        const buttons = detail?.querySelectorAll ? Array.from(detail.querySelectorAll('button') || []) : [];
        for (const btn of buttons) {
            removeClass(btn, 'exec-arrival-glow');
            removeClass(btn, 'exec-arrival-ready');
        }
        const badges = detail?.querySelectorAll ? Array.from(detail.querySelectorAll('p') || []) : [];
        for (const badge of badges) {
            if (badge.dataset?.arrivalBadge) {
                badge.hidden = true;
                badge.textContent = '';
            }
        }

        const active = proximityAlert && !viewingHistorical && progress && proximityAlert.tripId === progress.tripId
            ? proximityAlert
            : null;
        if (!active) {
            if (proximityPopup) proximityPopup.hidden = true;
            return;
        }

        const targetBtn = findArrivalButton(active.targetKey);
        if (targetBtn) {
            addClass(targetBtn, 'exec-arrival-glow');
            if (active.arrivedZone) {
                addClass(targetBtn, 'exec-arrival-ready');
            }
        }

        const matchingBadge = badges.find(b => b.dataset?.arrivalBadge === active.targetKey);
        if (matchingBadge) {
            matchingBadge.hidden = false;
            matchingBadge.textContent = active.arrivedZone
                ? 'Đã tới nơi — Bấm để xác nhận'
                : `Gần điểm (~${active.distanceMeters} m) — Bấm khi tới nơi`;
        }

        const phaseKey = `${active.targetKey}:${active.arrivedZone ? 'arrived' : 'near'}`;
        if (dismissedProximityKey === phaseKey) {
            if (proximityPopup) proximityPopup.hidden = true;
            return;
        }

        const popup = ensureProximityPopup();
        if (!popup) return;
        removeClass(popup, 'exec-proximity-popup-arrived');
        if (active.arrivedZone) {
            addClass(popup, 'exec-proximity-popup-arrived');
            proximityTitle.textContent = `Bạn đã tới nơi — Bấm ${active.actionLabel}`;
        } else {
            proximityTitle.textContent = active.distanceMeters === 0
                ? `Bạn đã tới nơi — Bấm ${active.actionLabel}`
                : `Còn khoảng ${active.distanceMeters} m nữa tới nơi`;
        }
        const detailPlace = [active.label, active.address].filter(Boolean).join(' · ');
        proximitySubtitle.textContent = detailPlace || 'Hãy tự xác nhận khi thực tế tới nơi.';
        proximityJumpBtn.textContent = `Tới nút ${active.actionLabel}`;
        popup.hidden = false;
    }

    function clearProximityUi() {
        proximityAlert = null;
        dismissedProximityKey = null;
        syncProximityUi();
    }

    function renderHistoricalView(p) {
        disposeUploaders();
        clearProximityUi();
        detail.replaceChildren();
        const notice = node('div', undefined, 'exec-inline-alert exec-alert-warning');
        notice.append(node('p', `Đang xem chuyến ${p.tripCode} ở chế độ chỉ đọc. Tác nghiệp và GPS hiện tại không bị thay đổi.`));
        if (activeProgress && activeProgress.tripId !== p.tripId) {
            button(notice, `Về chuyến đang chạy (${activeProgress.tripCode})`, () => {
                viewingHistorical = false;
                select.value = String(activeProgress.tripId);
                progress = activeProgress;
                uploadContextGen++;
                render();
                syncGps();
                publishProgress('return-active');
            }, 'btn btn-outline-secondary btn-sm');
        }
        detail.append(notice);
        if (ui?.renderTripReadOnly) {
            detail.append(ui.renderTripReadOnly(p));
        } else {
            detail.append(node('p', `Chuyến ${p.tripCode} · ${statuses[p.status] || p.status}`, 'execution-card'));
        }
        select.disabled = busy;
        if (refreshButton) refreshButton.disabled = busy;
    }

    function renderDeepLinkError(tripId, errMessage) {
        disposeUploaders();
        detail.replaceChildren();
        const card = node('div', undefined, 'execution-card exec-empty-state');
        card.append(node('h2', `Không thể mở chuyến #${tripId}`, 'exec-trip-code'));
        card.append(node('p', errMessage || 'Chuyến không tồn tại hoặc bạn không có quyền xem chuyến này.'));
        if (activeProgress || allTrips.length) {
            button(card, 'Quay về chuyến hiện hành', () => {
                viewingHistorical = false;
                const fallback = activeProgress || allTrips[0];
                if (fallback) {
                    select.value = String(fallback.tripId);
                    progress = fallback;
                    uploadContextGen++;
                    render();
                    syncGps();
                    publishProgress('deeplink-fallback');
                }
            }, 'btn btn-driver-primary');
        }
        detail.append(card);
        message.textContent = errMessage || 'Không mở được chuyến theo liên kết.';
    }

    function isBackgroundGpsSupported() {
        return !!window.LogisticsDriverBridge?.location?.isBackgroundSupported?.();
    }

    function isActionableTrip(target) {
        return Boolean(
            target
            && (target.canWrite
                || target.canStart
                || target.canHandover
                || target.depotReturn?.canStart
                || target.depotReturn?.canConfirm));
    }

    function applyDeepLinkTarget(target, reason) {
        select.value = String(target.tripId);
        const isReadOnlyTrip = !isActionableTrip(target);
        viewingHistorical = isReadOnlyTrip;
        progress = target;
        uploadContextGen++;
        uncertain = false;
        if (isReadOnlyTrip) {
            message.textContent = `Đang xem chuyến ${target.tripCode} (chỉ đọc).`;
            renderHistoricalView(target);
            if (activeProgress && gpsBoundTripId !== activeProgress.tripId) {
                void gpsPanel?.setProgress(activeProgress);
                gpsBoundTripId = activeProgress.tripId;
            }
        } else {
            message.textContent = 'Đã mở chuyến từ liên kết.';
            render();
            syncGps();
            announceNext();
        }
        publishProgress(reason);
    }

    async function reload({ preserveNativeGps = false } = {}) {
        if (busy) return;
        const gen = ++revision;
        const deepLinkTripId = !deepLinkHandled ? readDeepLinkTripId() : null;
        const preservedHistoricalId = !deepLinkTripId && viewingHistorical && progress ? progress.tripId : null;
        if (!deepLinkTripId && !preservedHistoricalId && !(preserveNativeGps && isBackgroundGpsSupported())) {
            stopGps();
        }
        try {
            limits = await request('execution/limits');
            const all = await request('execution');
            if (gen !== revision) return;
            allTrips = all;
            let id = select.value;
            try { id = sessionStorage.getItem('log32-pending-completion') || id; } catch { }
            select.replaceChildren();
            for (const p of all) {
                const o = node('option', `${p.tripCode} · ${statuses[p.status] || p.status}`);
                o.value = p.tripId;
                if (!isActionableTrip(p)) {
                    o.dataset.historical = '1';
                }
                select.append(o);
            }
            const active = all.filter(p => p.canWrite && p.status === 'InProgress');
            activeProgress = active.length === 1 ? active[0] : null;

            const targetId = deepLinkTripId || preservedHistoricalId;
            if (targetId) {
                if (deepLinkTripId) deepLinkHandled = true;
                const reasonPrefix = deepLinkTripId ? 'deeplink' : 'reload-historical';
                const existing = all.find(p => p.tripId === targetId);
                if (existing) {
                    applyDeepLinkTarget(existing, `${reasonPrefix}-list`);
                    return;
                }
                try {
                    const target = await request(`execution/${targetId}`);
                    if (gen !== revision) return;
                    const o = node('option', `${target.tripCode} · ${statuses[target.status] || target.status} (lịch sử)`);
                    o.value = target.tripId;
                    o.dataset.historical = '1';
                    select.append(o);
                    applyDeepLinkTarget(target, `${reasonPrefix}-fetched`);
                    return;
                } catch (e) {
                    if (gen !== revision) return;
                    viewingHistorical = true;
                    progress = null;
                    renderDeepLinkError(targetId, e.message);
                    if (activeProgress && gpsBoundTripId !== activeProgress.tripId) {
                        void gpsPanel?.setProgress(activeProgress);
                        gpsBoundTripId = activeProgress.tripId;
                    }
                    return;
                }
            }

            viewingHistorical = false;
            if (all.some(p => String(p.tripId) === id)) select.value = id;
            else if (activeProgress) select.value = String(activeProgress.tripId);
            const previousTripId = progress?.tripId;
            progress = all.find(p => String(p.tripId) === select.value) || null;
            if (previousTripId !== progress?.tripId) uploadContextGen++;
            uncertain = false;
            message.textContent = active.length > 1
                ? 'Có nhiều công việc đang thực hiện; cần đối chiếu phân công trước khi gửi GPS.'
                : all.length ? 'Tiến trình đã đồng bộ.' : 'Chưa có công việc được giao.';
            render();
            if (!(preserveNativeGps && isBackgroundGpsSupported() && activeProgress && gpsBoundTripId === activeProgress.tripId)) {
                syncGps();
            }
            publishProgress('reload');
            announceNext();
        } catch (e) {
            message.textContent = e.message;
        }
    }

    ui?.bus?.setReloadHandler?.(reload);

    const gpsRoot = document.getElementById('executionGpsPanel');
    const gpsPanel = gpsRoot && typeof window.LogisticsGpsPanel === 'function'
        ? new window.LogisticsGpsPanel(gpsRoot, {
            request,
            csrf,
            notice: text => { message.textContent = text; },
            onProximityChange: payload => {
                proximityAlert = payload || null;
                if (!payload) dismissedProximityKey = null;
                syncProximityUi();
            }
        })
        : null;
    function stopGps() {
        gpsPanel?.dispose();
        gpsBoundTripId = null;
        clearProximityUi();
    }
    function syncGps() {
        void gpsPanel?.setProgress(progress);
        gpsBoundTripId = progress?.tripId ?? null;
        gpsLabel.textContent = progress?.status === 'Failed'
            ? 'Chuyến Giao thất bại; GPS của chuyến đã dừng.'
            : progress?.workCompletedAt
                ? 'Công việc đã kết thúc; chỉ nguồn về Kho hợp lệ mới được tiếp tục.'
                : 'GPS chỉ hỗ trợ giám sát, không tự xác nhận đã đến. Chủ động bật lại sau khi tải trang.';
    }

    select.onchange = async () => {
        if (busy) return;
        const selectedOption = select.options ? [...select.options].find(o => o.value === String(select.value)) : null;
        const targetIsHistorical = selectedOption?.dataset?.historical === '1';
        if (!targetIsHistorical) stopGps();
        else clearProximityUi();
        uploadContextGen++;
        const gen = ++revision;
        try {
            const p = await request(`execution/${select.value}`);
            if (gen !== revision) return;
            progress = p;
            if (targetIsHistorical && !isActionableTrip(p)) {
                viewingHistorical = true;
                uncertain = false;
                renderHistoricalView(p);
                publishProgress('select-historical');
                return;
            }
            viewingHistorical = false;
            if (activeProgress?.tripId === p.tripId) activeProgress = p;
            uncertain = false;
            render();
            syncGps();
            publishProgress('select-change');
            announceNext();
        } catch (e) {
            message.textContent = e.message;
        }
    };

    if (refreshButton) refreshButton.onclick = () => reload();
    document.addEventListener('visibilitychange', () => {
        if (document.hidden) {
            if (!isBackgroundGpsSupported()) {
                stopGps();
                gpsLabel.textContent = 'Trang đang ẩn; GPS có thể dừng.';
            } else {
                gpsLabel.textContent = 'Ứng dụng đang chạy nền; GPS tiếp tục gửi theo phiên hiện hành.';
            }
        } else {
            void reload({ preserveNativeGps: true });
        }
    });

    // Read-only refresh of the bound trip stops stale actions/GPS after an Admin termination.
    // Preserve input drafts; never replay a command or restart a GPS source on a timer.
    const readTerminal = async () => {
        if (busy || document.hidden || !progress || progress.status === 'Failed') return;
        const id = progress.tripId;
        const gen = revision;
        try {
            const latest = await request(`execution/${id}`);
            if (!busy && gen === revision && progress?.tripId === id && latest.status === 'Failed') {
                stopGps();
                progress = latest;
                uploadContextGen++;
                uncertain = false;
                if (activeProgress?.tripId === id) activeProgress = null;
                updateSelectOptionLabel(progress);
                message.textContent = 'Chuyến đã được Admin kết thúc thất bại. Đã dừng tác nghiệp và GPS của chuyến này.';
                render();
                syncGps();
                publishProgress('terminal-failed');
            }
        } catch { /* Backend still rejects every stale command and late GPS packet. */ }
    };
    let terminalPoll = setInterval(readTerminal, 5000);
    window.addEventListener('pageshow', () => {
        clearInterval(terminalPoll);
        terminalPoll = setInterval(readTerminal, 5000);
    });
    window.addEventListener('pagehide', () => {
        stopGps();
        clearInterval(terminalPoll);
    });
    reload();
})();
