/* Driver Web incidents workspace: client-navigatable reporting & history, progress bus sync, creator identity, 1-step photo upload. */
(() => {
    'use strict';
    const root = document.getElementById('incidentSection');
    if (!root) return;

    const ui = window.LogisticsDriverUi || null;
    const pageRoot = document.querySelector?.('[data-driver-page="overview"]');
    const tripSelect = document.getElementById('executionTrip');
    const formRoot = document.getElementById('incidentForm');
    const listRoot = document.getElementById('incidentList');
    const refreshBtn = document.getElementById('incidentRefresh');
    const backBtn = document.getElementById('incidentBackToTrip');
    const csrf = document.querySelector('[name="__RequestVerificationToken"]').value;

    const INCIDENT_LIMITS = { maxFiles: 10, maxFileBytes: 5_000_000, maxTotalBytes: 10_000_000 };
    const labels = {
        TRAFFIC: 'Giao thông hoặc chậm hành trình',
        VEHICLE_BREAKDOWN: 'Sự cố phương tiện',
        ACCIDENT: 'Tai nạn hoặc va chạm',
        STOP_ISSUE: 'Vướng mắc tại điểm lấy/giao',
        DELIVERY_FAILED: 'Giao hàng thất bại (lịch sử)',
        OTHER: 'Khác'
    };
    const statuses = { Open: 'Mới báo', InProgress: 'Đang xử lý', Resolved: 'Đã xử lý' };
    const tripStatuses = ui?.STATUS_LABELS || {
        Assigned: 'Chờ khởi hành',
        InProgress: 'Đang thực hiện',
        AwaitingReconciliation: 'Chờ đối soát',
        Completed: 'Đã hoàn thành',
        Failed: 'Giao thất bại',
        Paused: 'Tạm dừng'
    };
    const continuationLabels = {
        UNKNOWN: 'Chưa xác định',
        CAN_CONTINUE: 'Vẫn tiếp tục được',
        CANNOT_CONTINUE: 'Hiện không thể tiếp tục'
    };
    const injuryLabels = { UNKNOWN: 'Chưa xác định', YES: 'Có', NO: 'Không' };

    const currentIdentity = {
        accountId: pageRoot?.dataset?.currentAccountId || null,
        username: pageRoot?.dataset?.currentUsername || null,
        fullName: null
    };
    const draftStore = ui?.createScopedDraftStore ? ui.createScopedDraftStore(() => currentIdentity.accountId || '') : null;

    let reports = [];
    let currentTrip = null;
    let displayedTripId = null;
    let displayedTripCode = null;
    let displayedFormEditable = false;
    let formContextGen = 0;
    let activeFormUploader = null;
    let activeCardUploaders = [];
    let draftSwitchNotice = null;
    let profileLoaded = false;

    const incidentDrafts = new Map();
    const incidentUploadQueues = new Map();
    const cardUploadQueues = new Map();
    const updateDrafts = new Map();
    const expandedReportIds = new Set();

    function persistIncidentDraft(tripId, draft) {
        if (!draftStore || !tripId || !draft) return;
        draftStore.set(tripId, 'incident', 'new', {
            type: String(draft.type || 'TRAFFIC'),
            stopId: String(draft.stopId || ''),
            continuation: String(draft.continuation || 'UNKNOWN'),
            injuries: String(draft.injuries || 'UNKNOWN'),
            description: String(draft.description || ''),
            requestId: String(draft.requestId || newRequestId()),
            confirmAdditional: !!draft.confirmAdditional,
            uncertain: !!draft.uncertain
        });
    }

    function clearPersistedIncidentDraft(tripId) {
        incidentDrafts.delete(tripId);
        incidentUploadQueues.delete(`incident-new:${tripId}`);
        draftStore?.remove(tripId, 'incident', 'new');
    }

    function readUpdateDraft(report) {
        if (updateDrafts.has(report.id)) return updateDrafts.get(report.id);
        const rec = draftStore?.get(report.tripId, 'incident-update', String(report.id));
        if (rec?.data && typeof rec.data.description === 'string') {
            const val = {
                description: rec.data.description,
                requestId: typeof rec.data.requestId === 'string' && rec.data.requestId ? rec.data.requestId : newRequestId()
            };
            updateDrafts.set(report.id, val);
            return val;
        }
        const empty = { description: '', requestId: newRequestId() };
        updateDrafts.set(report.id, empty);
        return empty;
    }

    function persistUpdateDraft(report, value) {
        updateDrafts.set(report.id, value);
        draftStore?.set(report.tripId, 'incident-update', String(report.id), {
            description: String(value.description || ''),
            requestId: String(value.requestId || newRequestId())
        });
    }

    window.LogisticsDriverBridge?.auth?.onLogout?.(() => {
        incidentDrafts.clear();
        updateDrafts.clear();
        draftStore?.clearMemory?.();
    });

    const filterState = {
        search: '',
        status: 'ALL',
        scope: 'ALL'
    };

    function newRequestId() {
        if (typeof ui?.newRequestId === 'function') return ui.newRequestId();
        if (globalThis.crypto?.randomUUID) return globalThis.crypto.randomUUID();
        const bytes = globalThis.crypto.getRandomValues(new Uint8Array(16));
        bytes[6] = (bytes[6] & 15) | 64;
        bytes[8] = (bytes[8] & 63) | 128;
        const value = Array.from(bytes, byte => byte.toString(16).padStart(2, '0')).join('');
        return `${value.slice(0, 8)}-${value.slice(8, 12)}-${value.slice(12, 16)}-${value.slice(16, 20)}-${value.slice(20)}`;
    }

    const element = (tag, text, className) => ui ? ui.el(tag, text, className) : (() => {
        const item = document.createElement(tag);
        if (text !== undefined && text !== null) item.textContent = String(text);
        if (className) item.className = className;
        return item;
    })();
    const setAttr = (node, name, val) => {
        if (ui) { ui.setAttr(node, name, val); return; }
        if (typeof node?.setAttribute === 'function') {
            if (val == null) node.removeAttribute?.(name);
            else node.setAttribute(name, String(val));
        }
    };
    const formatTime = v => ui ? ui.formatTime(v) : (v ? new Date(v).toLocaleString('vi-VN') : '—');
    const formatBytes = b => ui ? ui.formatBytes(b) : '';
    const truncateFileName = (name, max = 28) => ui ? ui.truncateFileName(name, max) : String(name || '');
    const shortSnippet = (text, max = 115) => ui ? ui.shortSnippet(text, max) : String(text || '');
    const formatCreator = report => ui
        ? ui.formatIncidentCreator(report, currentIdentity)
        : (report.createdByRole === 'Admin'
            ? (report.createdByAccountId != null ? `Admin · tài khoản #${report.createdByAccountId}` : 'Admin')
            : report.createdByRole === 'Driver'
                ? (report.createdByAccountId != null ? `Tài xế · tài khoản #${report.createdByAccountId}` : 'Tài xế')
                : 'Chưa rõ người tạo');

    function selectField(parent, label, choices, initialValue) {
        const wrapper = element('label', label, 'incident-field');
        const select = element('select', undefined, 'form-select');
        for (const [value, title] of choices) {
            const option = element('option', title);
            option.value = value;
            select.append(option);
        }
        if (initialValue !== undefined && initialValue !== null) select.value = String(initialValue);
        wrapper.append(select);
        parent.append(wrapper);
        return select;
    }

    async function request(url, options = {}) {
        const response = await fetch(url, { cache: 'no-store', ...options });
        if (response.redirected || response.status === 401) {
            throw Object.assign(new Error('Phiên đăng nhập đã thay đổi. Hãy tải lại hoặc đăng nhập lại.'), { status: response.status });
        }
        const data = await response.json().catch(() => ({}));
        if (!response.ok) throw Object.assign(new Error(data.message || 'Không thể hoàn tất thao tác.'), { status: response.status });
        return data;
    }

    async function loadProfileIdentityOnce() {
        if (profileLoaded) return;
        profileLoaded = true;
        try {
            const profile = await request('/driver-data/profile');
            if (profile?.fullName) currentIdentity.fullName = profile.fullName;
            if (!currentIdentity.username && profile?.username) currentIdentity.username = profile.username;
            if (reports.length) renderList();
        } catch {
            // Optional enrichment only; falls back cleanly to Claims username / account ID.
        }
    }

    function updateBackButton() {
        if (!backBtn) return;
        backBtn.textContent = currentTrip?.tripCode
            ? `← Quay lại chuyến ${currentTrip.tripCode}`
            : '← Quay lại Tổng quan chuyến';
    }

    if (backBtn) {
        backBtn.onclick = () => {
            if (window.LogisticsDriverNav) window.LogisticsDriverNav.goTo('overview', { focus: true });
            else if (typeof location !== 'undefined') location.hash = '#tong-quan';
        };
    }

    function isDraftDirty(draft, tripId) {
        if (!draft) return false;
        const queued = incidentUploadQueues.get(`incident-new:${tripId}`) || [];
        return Boolean(
            (draft.description && draft.description.trim())
            || draft.stopId
            || (draft.type && draft.type !== 'TRAFFIC')
            || (draft.continuation && draft.continuation !== 'UNKNOWN')
            || draft.location
            || queued.length > 0
        );
    }

    function getOrCreateDraft(tripId) {
        if (!incidentDrafts.has(tripId)) {
            const stored = draftStore?.get(tripId, 'incident', 'new')?.data;
            incidentDrafts.set(tripId, {
                type: stored?.type || 'TRAFFIC',
                stopId: stored?.stopId || '',
                continuation: stored?.continuation || 'UNKNOWN',
                injuries: stored?.injuries || 'UNKNOWN',
                description: stored?.description || '',
                location: null,
                requestId: stored?.requestId || newRequestId(),
                confirmAdditional: !!stored?.confirmAdditional,
                uncertain: !!stored?.uncertain
            });
        }
        return incidentDrafts.get(tripId);
    }

    function mapAttachment(incidentId, file) {
        return {
            id: file.id,
            name: file.fileName,
            size: file.sizeBytes,
            hash: null,
            url: `/driver-data/incidents/${incidentId}/attachments/${file.id}`
        };
    }

    async function uploadAttachment(incidentId, file, signal) {
        const body = new FormData();
        body.append('file', file);
        const saved = await request(`/driver-data/incidents/${incidentId}/attachments`, {
            method: 'POST',
            headers: { 'RequestVerificationToken': csrf },
            body,
            signal
        });
        return mapAttachment(incidentId, saved);
    }

    function renderReadOnlyAttachments(parent, report) {
        const attachments = report.attachments || [];
        if (!attachments.length) return;
        const wrap = element('div', undefined, 'photo-grid photo-grid-readonly');
        for (const file of attachments) {
            const url = `/driver-data/incidents/${report.id}/attachments/${file.id}`;
            const card = element('div', undefined, 'photo-card photo-card-saved');
            const thumb = element('div', undefined, 'photo-thumb');
            const img = element('img');
            img.src = url;
            img.alt = file.fileName || 'Ảnh sự cố';
            img.className = 'photo-thumb-img';
            img.loading = 'lazy';
            img.onerror = () => thumb.replaceChildren(element('span', 'IMG', 'photo-thumb-fallback'));
            thumb.append(img);
            ui?.bindLightboxTrigger?.(thumb, url, file.fileName);

            const meta = element('div', undefined, 'photo-card-meta');
            const link = element('a', truncateFileName(file.fileName), 'photo-card-name');
            link.href = url;
            link.target = '_blank';
            link.rel = 'noopener';
            link.title = file.fileName;
            if (url && ui?.openLightbox) {
                const onLinkClick = evt => {
                    if (window.LogisticsDriverBridge?.media?.openViewer) {
                        evt?.preventDefault?.();
                        ui.openLightbox(url, file.fileName, link);
                    }
                };
                if (typeof link.addEventListener === 'function') link.addEventListener('click', onLinkClick);
                else link.onclick = onLinkClick;
            }
            const sub = element('div', undefined, 'photo-card-sub');
            sub.append(element('span', 'Đã lưu', 'photo-badge photo-badge-saved'));
            if (file.sizeBytes) sub.append(element('span', formatBytes(file.sizeBytes), 'photo-size'));
            meta.append(link, sub);
            card.append(thumb, meta);
            wrap.append(card);
        }
        parent.append(wrap);
    }

    function filterReports(all) {
        const q = filterState.search.trim().toLowerCase();
        return all.filter(r => {
            if (filterState.status !== 'ALL' && r.status !== filterState.status) return false;
            if (filterState.scope === 'CURRENT' && currentTrip && r.tripId !== currentTrip.tripId) return false;
            if (!q) return true;
            const hay = [
                r.tripCode,
                labels[r.type] || r.type,
                r.description,
                r.stopAddress,
                r.resolution
            ].filter(Boolean).join(' ').toLowerCase();
            return hay.includes(q);
        });
    }

    function disposeCardUploaders() {
        for (const u of activeCardUploaders) u.dispose?.();
        activeCardUploaders = [];
    }

    function renderList() {
        disposeCardUploaders();
        listRoot.replaceChildren();

        const heading = element('div', undefined, 'incident-panel-heading');
        const title = element('div');
        title.append(
            element('h3', 'Lịch sử báo cáo'),
            element('p', 'Bấm Chi tiết ở từng thẻ để xem đầy đủ nội dung, người tạo, ảnh và bổ sung.', 'incident-hint')
        );
        const filtered = filterReports(reports);
        heading.append(title, element('span', `${filtered.length}/${reports.length}`, 'incident-count'));
        listRoot.append(heading);

        // Search & filter toolbar using existing API data
        const filterBar = element('div', undefined, 'incident-filters');
        const searchInput = element('input', undefined, 'form-control incident-search-input');
        searchInput.type = 'search';
        searchInput.placeholder = 'Tìm theo mã chuyến, mô tả, điểm…';
        searchInput.value = filterState.search;
        setAttr(searchInput, 'aria-label', 'Tìm kiếm lịch sử sự cố');
        searchInput.oninput = () => {
            filterState.search = searchInput.value;
            renderReportCards(cardsWrap);
        };

        const statusFilter = element('select', undefined, 'form-select incident-filter-select');
        setAttr(statusFilter, 'aria-label', 'Lọc theo trạng thái xử lý');
        for (const [val, txt] of [['ALL', 'Tất cả trạng thái'], ['Open', 'Mới báo'], ['InProgress', 'Đang xử lý'], ['Resolved', 'Đã xử lý']]) {
            const o = element('option', txt); o.value = val; statusFilter.append(o);
        }
        statusFilter.value = filterState.status;
        statusFilter.onchange = () => {
            filterState.status = statusFilter.value;
            renderReportCards(cardsWrap);
        };

        const scopeFilter = element('select', undefined, 'form-select incident-filter-select');
        setAttr(scopeFilter, 'aria-label', 'Lọc theo chuyến');
        const scopeOpts = [['ALL', 'Tất cả chuyến']];
        if (currentTrip) scopeOpts.push(['CURRENT', `Chuyến ${currentTrip.tripCode}`]);
        else if (filterState.scope === 'CURRENT') filterState.scope = 'ALL';
        for (const [val, txt] of scopeOpts) {
            const o = element('option', txt); o.value = val; scopeFilter.append(o);
        }
        scopeFilter.value = filterState.scope;
        scopeFilter.onchange = () => {
            filterState.scope = scopeFilter.value;
            renderReportCards(cardsWrap);
        };

        filterBar.append(searchInput, statusFilter, scopeFilter);
        listRoot.append(filterBar);

        const cardsWrap = element('div', undefined, 'incident-cards');
        listRoot.append(cardsWrap);
        renderReportCards(cardsWrap);
    }

    function renderReportCards(cardsWrap) {
        disposeCardUploaders();
        cardsWrap.replaceChildren();
        const filtered = filterReports(reports);
        const countBadge = listRoot.querySelector?.('.incident-count');
        if (countBadge) countBadge.textContent = `${filtered.length}/${reports.length}`;

        if (!reports.length) {
            cardsWrap.append(element('p', 'Bạn chưa có báo cáo sự cố nào.', 'incident-empty'));
            return;
        }
        if (!filtered.length) {
            cardsWrap.append(element('p', 'Không có báo cáo nào khớp với bộ lọc hiện tại.', 'incident-empty'));
            return;
        }

        for (const report of filtered) {
            const card = element('article', undefined, 'incident-report');
            card.dataset.incidentId = String(report.id);

            // Compact default view: type, trip code, status badge, reported time, short snippet
            const cardHead = element('div', undefined, 'incident-report-heading');
            const cardTitle = element('div');
            cardTitle.append(
                element('h4', labels[report.type] || report.type),
                element('p', `Chuyến ${report.tripCode} · ${formatTime(report.reportedAt)}`, 'incident-trip')
            );
            const status = element('span', statuses[report.status] || report.status, `incident-status incident-status-${report.status}`);
            cardHead.append(cardTitle, status);
            card.append(cardHead);
            card.append(element('p', shortSnippet(report.description, 115), 'incident-summary-snippet'));

            // Expandable Chi tiết section
            const details = element('details', undefined, 'incident-detail-toggle');
            if (expandedReportIds.has(report.id)) details.open = true;
            const summary = element('summary', report.status !== 'Resolved' ? 'Chi tiết & bổ sung' : 'Chi tiết');
            details.append(summary);
            const onToggle = () => {
                if (details.open) expandedReportIds.add(report.id);
                else expandedReportIds.delete(report.id);
            };
            if (typeof details.addEventListener === 'function') details.addEventListener('toggle', onToggle);

            const body = element('div', undefined, 'incident-detail-body');
            body.append(element('p', report.description, 'incident-description'));

            const metaGrid = element('div', undefined, 'incident-meta-list');
            metaGrid.append(element('p', `Người tạo: ${formatCreator(report)}`, 'incident-meta-item'));
            if (report.driverName) {
                metaGrid.append(element('p', `Tài xế liên quan: ${report.driverName}`, 'incident-meta-item'));
            }
            if (report.stopAddress) {
                metaGrid.append(element('p', `Điểm liên quan: ${report.stopAddress}`, 'incident-meta-item'));
            }
            if (report.continuation) {
                metaGrid.append(element('p', `Khả năng tiếp tục: ${continuationLabels[report.continuation] || report.continuation}`, 'incident-meta-item'));
            }
            if (report.injuries) {
                metaGrid.append(element('p', `Có người bị thương: ${injuryLabels[report.injuries] || report.injuries}`, 'incident-meta-item'));
            }
            if (report.latitude != null && report.longitude != null) {
                metaGrid.append(element('p', `Vị trí khi báo: ${report.latitude}, ${report.longitude} · ${formatTime(report.locationRecordedAt)}`, 'incident-meta-item'));
            }
            body.append(metaGrid);

            if (report.updates?.length) {
                const updatesWrap = element('div', undefined, 'incident-updates-list');
                updatesWrap.append(element('p', 'Cập nhật bổ sung', 'incident-subhead'));
                for (const update of report.updates) {
                    updatesWrap.append(element('p', `${formatTime(update.createdAt)} · ${update.description}`, 'incident-update-item'));
                }
                body.append(updatesWrap);
            }

            if (report.resolution) {
                body.append(element('p', `Kết quả xử lý: ${report.resolution}${report.resolvedAt ? ' · ' + formatTime(report.resolvedAt) : ''}`, 'incident-resolution'));
            }

            if (report.status === 'Resolved') {
                renderReadOnlyAttachments(body, report);
            } else {
                const extra = element('div', undefined, 'incident-extra');
                extra.append(element('p', 'Bổ sung ảnh bằng chứng', 'incident-subhead'));

                if (ui?.createPhotoUploader) {
                    const ctxKey = `incident-existing:${report.id}`;
                    const uploader = ui.createPhotoUploader({
                        mount: extra,
                        mode: 'auto',
                        multiple: true,
                        label: 'Thêm ảnh / Chụp ảnh',
                        note: 'Chọn ảnh sẽ tự tải lên hồ sơ sự cố.',
                        queueStore: cardUploadQueues,
                        getSaved: () => (report.attachments || []).map(f => mapAttachment(report.id, f)),
                        getLimits: () => INCIDENT_LIMITS,
                        getContext: () => ({
                            key: ctxKey,
                            isValid: () => {
                                const latest = reports.find(r => r.id === report.id);
                                return !!latest && latest.status !== 'Resolved';
                            }
                        }),
                        uploadFile: (file, signal) => uploadAttachment(report.id, file, signal),
                        onSaved: (savedFile) => {
                            if (!report.attachments) report.attachments = [];
                            if (!report.attachments.some(a => a.id === savedFile.id)) {
                                report.attachments.push({
                                    id: savedFile.id,
                                    fileName: savedFile.name,
                                    sizeBytes: savedFile.size,
                                    contentType: 'image/jpeg'
                                });
                            }
                        },
                        reconcile: async () => {
                            const refreshed = await request('/driver-data/incidents');
                            reports = refreshed;
                            ui?.bus?.publishIncidentsSummary?.(reports);
                            const latest = reports.find(r => r.id === report.id);
                            if (!latest) return [];
                            report.attachments = latest.attachments || [];
                            report.status = latest.status;
                            report.rowVersion = latest.rowVersion;
                            return report.attachments.map(f => mapAttachment(report.id, f));
                        }
                    });
                    activeCardUploaders.push(uploader);
                } else {
                    renderReadOnlyAttachments(extra, report);
                }

                // Append text update form (preserves draft & rowVersion/requestId)
                const updateState = readUpdateDraft(report);
                const label = element('label', 'Nội dung bổ sung', 'incident-field');
                const input = element('textarea', undefined, 'form-control');
                input.maxLength = 4000;
                input.value = updateState.description || '';
                input.oninput = () => {
                    updateState.description = input.value;
                    persistUpdateDraft(report, updateState);
                };
                label.append(input);
                extra.append(label);

                const feedback = element('p', '', 'incident-feedback');
                setAttr(feedback, 'role', 'status');
                extra.append(feedback);

                const send = element('button', 'Gửi bổ sung', 'btn btn-outline-primary btn-sm');
                send.type = 'button';
                send.onclick = async () => {
                    if (!input.value.trim()) {
                        feedback.textContent = 'Hãy nhập nội dung bổ sung.';
                        return;
                    }
                    send.disabled = true;
                    try {
                        await request(`/driver-data/incidents/${report.id}/updates`, {
                            method: 'POST',
                            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': csrf },
                            body: JSON.stringify({
                                rowVersion: report.rowVersion,
                                description: input.value,
                                requestId: updateState.requestId
                            })
                        });
                        updateDrafts.delete(report.id);
                        draftStore?.remove(report.tripId, 'incident-update', String(report.id));
                        expandedReportIds.add(report.id);
                        await load();
                    } catch (error) {
                        feedback.textContent = error.message + ' Nội dung vẫn được giữ để kiểm tra lại.';
                    } finally {
                        send.disabled = false;
                    }
                };
                extra.append(send);
                body.append(extra);
            }

            details.append(body);
            card.append(details);
            cardsWrap.append(card);
        }
    }

    async function load() {
        try {
            reports = await request('/driver-data/incidents');
            ui?.bus?.publishIncidentsSummary?.(reports);
            renderList();
        } catch (error) {
            listRoot.replaceChildren(element('p', error.message, 'incident-empty'));
        }
    }

    function statusEmptyMessage(trip) {
        if (!trip) {
            return 'Hiện chưa có chuyến được phân công để tạo báo cáo sự cố. Khi có chuyến đang thực hiện, bạn có thể gửi báo cáo tại đây.';
        }
        const statusLabel = tripStatuses[trip.status] || trip.status;
        if (trip.status === 'Assigned') {
            return `Chuyến ${trip.tripCode} đang chờ khởi hành nên chưa đủ điều kiện tạo báo cáo sự cố. Chỉ gửi báo cáo sau khi đã xác nhận Khởi hành.`;
        }
        if (trip.status === 'Failed' || trip.status === 'Completed' || trip.status === 'AwaitingReconciliation' || trip.workCompletedAt) {
            return `Chuyến ${trip.tripCode} đã kết thúc (${statusLabel}). Bạn chỉ có thể xem lịch sử hoặc bổ sung thông tin/ảnh cho sự cố chưa đóng theo quyền hiện hành.`;
        }
        return `Chuyến ${trip.tripCode} hiện ở trạng thái "${statusLabel}" hoặc không còn quyền tạo báo cáo mới. Bạn vẫn có thể theo dõi lịch sử bên cạnh.`;
    }

    function disposeFormUploader() {
        activeFormUploader?.dispose?.();
        activeFormUploader = null;
    }

    function renderFormForTrip(trip, { force = false } = {}) {
        const prevTripId = displayedTripId;
        const nextTripId = trip?.tripId ?? null;
        const canCreate = !!trip && trip.status === 'InProgress' && !!trip.canWrite && !trip.workCompletedAt;

        // If switching to a DIFFERENT trip while the old trip has a dirty draft, keep old draft isolated and notify
        if (prevTripId && prevTripId !== nextTripId) {
            const oldDraft = incidentDrafts.get(prevTripId);
            if (isDraftDirty(oldDraft, prevTripId)) {
                draftSwitchNotice = {
                    tripId: prevTripId,
                    tripCode: displayedTripCode || `#${prevTripId}`
                };
            }
            formContextGen++;
        }

        // Preserve active editable form if same trip stayed editable and not forced
        if (!force && nextTripId && prevTripId === nextTripId && displayedFormEditable && canCreate && formRoot.firstChild) {
            return;
        }

        disposeFormUploader();
        formRoot.replaceChildren();
        displayedTripId = nextTripId;
        displayedTripCode = trip?.tripCode || null;
        displayedFormEditable = canCreate;

        if (!canCreate) {
            formRoot.append(
                element('h3', 'Tạo báo cáo sự cố'),
                trip ? element('p', `Ngữ cảnh hiện tại: Chuyến ${trip.tripCode} · ${tripStatuses[trip.status] || trip.status}`, 'incident-form-trip') : element('p', 'Chưa có chuyến đang mở', 'incident-form-trip'),
                element('p', statusEmptyMessage(trip), 'incident-empty')
            );
            return;
        }

        const draft = getOrCreateDraft(trip.tripId);
        const capturedTripId = trip.tripId;
        const capturedGen = formContextGen;

        const form = element('form', undefined, 'incident-form');
        const headingWrap = element('div', undefined, 'incident-form-head');
        headingWrap.append(
            element('h3', 'Tạo báo cáo sự cố'),
            element('span', `Chuyến ${trip.tripCode}`, 'incident-trip-pill')
        );
        form.append(headingWrap);
        form.append(element('p', `Báo cáo sẽ tự gắn vào chuyến ${trip.tripCode} (${trip.customer || 'đang thực hiện'}).`, 'incident-form-trip'));

        // Explicit notice when a previous trip had an isolated draft (never silently transferred)
        if (draftSwitchNotice && draftSwitchNotice.tripId !== trip.tripId) {
            const noticeTripId = draftSwitchNotice.tripId;
            const noticeBox = element('div', undefined, 'exec-inline-alert exec-alert-warning incident-draft-notice');
            noticeBox.append(element('p', `Bản nháp báo cáo cho chuyến ${draftSwitchNotice.tripCode} đã được lưu tách riêng và không chuyển sang chuyến ${trip.tripCode}.`));
            const discardBtn = element('button', 'Xóa nháp chuyến cũ', 'btn btn-sm btn-outline-secondary');
            discardBtn.type = 'button';
            discardBtn.onclick = () => {
                clearPersistedIncidentDraft(noticeTripId);
                draftSwitchNotice = null;
                noticeBox.remove?.();
            };
            noticeBox.append(discardBtn);
            form.append(noticeBox);
        }

        const fields = element('div', undefined, 'incident-fields');
        form.append(fields);

        const type = selectField(fields, 'Loại sự cố', [
            ['TRAFFIC', labels.TRAFFIC],
            ['VEHICLE_BREAKDOWN', labels.VEHICLE_BREAKDOWN],
            ['ACCIDENT', labels.ACCIDENT],
            ['STOP_ISSUE', labels.STOP_ISSUE],
            ['OTHER', labels.OTHER]
        ], draft.type);

        // Only stops belonging to THIS trip
        const tripStops = Array.isArray(trip.stops) ? trip.stops : [];
        const validStopIds = new Set(tripStops.map(s => String(s.id)));
        if (draft.stopId && !validStopIds.has(String(draft.stopId))) draft.stopId = '';

        const stop = selectField(fields, 'Điểm liên quan (thuộc chuyến này)', [
            ['', 'Không chọn'],
            ...tripStops.map(s => [String(s.id), `${s.kind === 'Pickup' ? 'Lấy' : 'Giao'} · ${s.address}`])
        ], draft.stopId);

        const continuation = selectField(fields, 'Khả năng tiếp tục', [
            ['UNKNOWN', 'Chưa xác định'],
            ['CAN_CONTINUE', 'Vẫn tiếp tục được'],
            ['CANNOT_CONTINUE', 'Hiện không thể tiếp tục']
        ], draft.continuation);

        const injuryLabel = element('div');
        const injuries = selectField(injuryLabel, 'Có người bị thương không?', [
            ['UNKNOWN', 'Chưa xác định'],
            ['YES', 'Có'],
            ['NO', 'Không']
        ], draft.injuries);
        fields.append(injuryLabel);
        injuryLabel.hidden = type.value !== 'ACCIDENT';

        type.onchange = () => {
            draft.type = type.value;
            injuryLabel.hidden = type.value !== 'ACCIDENT';
            persistIncidentDraft(capturedTripId, draft);
        };
        stop.onchange = () => {
            draft.stopId = stop.value;
            persistIncidentDraft(capturedTripId, draft);
        };
        continuation.onchange = () => {
            draft.continuation = continuation.value;
            persistIncidentDraft(capturedTripId, draft);
        };
        injuries.onchange = () => {
            draft.injuries = injuries.value;
            persistIncidentDraft(capturedTripId, draft);
        };

        const label = element('label', 'Mô tả tình hình', 'incident-field');
        const description = element('textarea', undefined, 'form-control');
        description.required = true;
        description.maxLength = 4000;
        description.value = draft.description || '';
        description.placeholder = 'Mô tả sự việc, tình trạng hàng hóa và hỗ trợ cần thiết…';
        description.oninput = () => {
            draft.description = description.value;
            persistIncidentDraft(capturedTripId, draft);
        };
        label.append(description);
        form.append(label);

        // Unified 1-step photo picker (deferred auto-upload immediately after incident creation)
        const photoWrap = element('div', undefined, 'exec-upload-section incident-upload-section');
        photoWrap.append(element('p', 'Ảnh đính kèm (không bắt buộc)', 'incident-subhead'));
        let formUploader = null;
        if (ui?.createPhotoUploader) {
            formUploader = ui.createPhotoUploader({
                mount: photoWrap,
                mode: 'deferred',
                multiple: true,
                label: 'Thêm ảnh / Chụp ảnh',
                note: 'Chọn sẵn một hoặc nhiều ảnh JPG/PNG. Ảnh sẽ tự tải lên ngay sau khi gửi báo cáo.',
                queueStore: incidentUploadQueues,
                getSaved: () => [],
                getLimits: () => INCIDENT_LIMITS,
                getContext: () => ({
                    key: `incident-new:${capturedTripId}`,
                    isValid: () => capturedGen === formContextGen && currentTrip?.tripId === capturedTripId
                })
            });
            activeFormUploader = formUploader;
        }
        form.append(photoWrap);

        const locRow = element('div', undefined, 'incident-location-row');
        const locationButton = element('button', 'Thêm vị trí hiện tại', 'btn btn-outline-secondary btn-sm');
        locationButton.type = 'button';
        const locationMessage = element('p', draft.location ? `Đã gắn vị trí ${draft.location.latitude.toFixed(6)}, ${draft.location.longitude.toFixed(6)}.` : '', 'incident-feedback');
        setAttr(locationMessage, 'role', 'status');
        locationButton.onclick = () => {
            const onPosition = position => {
                if (capturedGen !== formContextGen || currentTrip?.tripId !== capturedTripId) return;
                draft.location = {
                    latitude: position.coords.latitude,
                    longitude: position.coords.longitude,
                    locationRecordedAt: new Date(position.timestamp).toISOString()
                };
                locationMessage.textContent = `Đã thêm vị trí ${draft.location.latitude.toFixed(6)}, ${draft.location.longitude.toFixed(6)}.`;
            };
            const onError = () => {
                locationMessage.textContent = 'Chưa lấy được vị trí. Bạn vẫn có thể gửi báo cáo.';
            };
            const locOptions = { timeout: 10000, maximumAge: 0 };
            const bridgeLoc = window.LogisticsDriverBridge?.location;
            if (bridgeLoc && typeof bridgeLoc.getCurrentPosition === 'function') {
                if (!bridgeLoc.getCurrentPosition(locOptions, onPosition, onError)) {
                    locationMessage.textContent = 'Thiết bị không hỗ trợ lấy vị trí.';
                }
                return;
            }
            if (!navigator.geolocation) {
                locationMessage.textContent = 'Thiết bị không hỗ trợ lấy vị trí.';
                return;
            }
            navigator.geolocation.getCurrentPosition(onPosition, onError, locOptions);
        };
        locRow.append(locationButton, locationMessage);
        form.append(locRow);

        const feedback = element('p', draft.uncertain ? 'Lần gửi trước chưa rõ phản hồi từ máy chủ. Hãy bấm Kiểm tra lịch sử để đối chiếu trước khi gửi tiếp; mã yêu cầu vẫn được giữ để tránh tạo trùng.' : '', 'incident-feedback incident-submit-feedback');
        setAttr(feedback, 'role', 'status');
        feedback.dataset.incidentFeedback = 'main';
        form.append(feedback);

        const submitRow = element('div', undefined, 'incident-submit-row');
        const submit = element('button', 'Gửi báo cáo', 'btn btn-driver-primary');
        submit.type = 'submit';
        const confirm = element('button', 'Xác nhận tạo báo cáo khác', 'btn btn-outline-secondary');
        confirm.type = 'button';
        confirm.hidden = !draft.confirmAdditional;
        submitRow.append(submit, confirm);
        form.append(submitRow);

        const uncertainRow = element('div', undefined, 'incident-uncertain-actions');
        const reconcileBtn = element('button', 'Kiểm tra lịch sử để đối chiếu', 'btn btn-outline-primary btn-sm');
        reconcileBtn.type = 'button';
        const clearDraftBtn = element('button', 'Xóa nháp này', 'btn btn-outline-secondary btn-sm');
        clearDraftBtn.type = 'button';
        uncertainRow.append(reconcileBtn, clearDraftBtn);
        form.append(uncertainRow);

        function applyUncertainLock() {
            const locked = !!draft.uncertain;
            type.disabled = locked;
            stop.disabled = locked;
            continuation.disabled = locked;
            injuries.disabled = locked;
            description.disabled = locked;
            locationButton.disabled = locked;
            submit.disabled = locked;
            confirm.disabled = locked;
            uncertainRow.hidden = !locked;
        }

        reconcileBtn.onclick = async () => {
            reconcileBtn.disabled = true;
            try {
                const refreshed = await request('/driver-data/incidents');
                reports = refreshed;
                ui?.bus?.publishIncidentsSummary?.(reports);
                renderList();
                if (capturedGen !== formContextGen || currentTrip?.tripId !== capturedTripId) return;
                draft.uncertain = false;
                persistIncidentDraft(capturedTripId, draft);
                applyUncertainLock();
                feedback.textContent = 'Đã tải lại lịch sử để đối chiếu. Nếu báo cáo đã có trong danh sách, bấm "Xóa nháp này"; nếu chưa có, bạn có thể gửi lại thủ công với mã yêu cầu đã giữ.';
            } catch (error) {
                if (capturedGen !== formContextGen || currentTrip?.tripId !== capturedTripId) return;
                feedback.textContent = (error.message || 'Chưa tải được lịch sử để đối chiếu.') + ' Biểu mẫu vẫn bị khóa cho đến khi đối chiếu thành công.';
            } finally {
                reconcileBtn.disabled = false;
            }
        };

        clearDraftBtn.onclick = () => {
            clearPersistedIncidentDraft(capturedTripId);
            renderFormForTrip(currentTrip, { force: true });
        };

        applyUncertainLock();

        async function send(confirmAdditional) {
            if (draft.uncertain) {
                feedback.textContent = 'Hãy bấm Kiểm tra lịch sử để đối chiếu trước khi gửi tiếp.';
                applyUncertainLock();
                return;
            }
            if (!description.value.trim()) {
                feedback.textContent = 'Hãy nhập mô tả sự cố.';
                return;
            }
            if (type.value === 'STOP_ISSUE' && !stop.value) {
                feedback.textContent = 'Hãy chọn điểm lấy hoặc giao liên quan.';
                return;
            }
            if (currentTrip?.tripId !== capturedTripId || currentTrip.status !== 'InProgress' || !currentTrip.canWrite) {
                feedback.textContent = 'Trạng thái chuyến đã thay đổi. Đang cập nhật lại ngữ cảnh…';
                await ui?.bus?.requestProgressReload?.();
                return;
            }

            submit.disabled = confirm.disabled = true;
            const data = {
                tripId: capturedTripId,
                tripStopId: stop.value ? Number(stop.value) : null,
                type: type.value,
                description: description.value,
                continuation: continuation.value,
                injuries: type.value === 'ACCIDENT' ? injuries.value : null,
                requestId: draft.requestId,
                confirmAdditional,
                ...(draft.location || {})
            };

            try {
                const saved = await request('/driver-data/incidents', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': csrf },
                    body: JSON.stringify(data)
                });

                let photoMessage = '';
                const pendingFiles = formUploader?.getPendingFiles?.() || [];
                if (pendingFiles.length && formUploader) {
                    const uploadResult = await formUploader.uploadPendingWith(
                        (file, signal) => uploadAttachment(saved.id, file, signal),
                        async () => {
                            const refreshed = await request('/driver-data/incidents');
                            reports = refreshed;
                            ui?.bus?.publishIncidentsSummary?.(reports);
                            const found = reports.find(r => r.id === saved.id);
                            return (found?.attachments || []).map(f => mapAttachment(saved.id, f));
                        }
                    );
                    if (uploadResult.failed > 0 || uploadResult.uncertain > 0) {
                        photoMessage = ` Đã tải ${uploadResult.uploaded} ảnh; còn ${uploadResult.failed + uploadResult.uncertain} ảnh lỗi — hãy thử lại trong Chi tiết sự cố vừa tạo.`;
                    } else if (uploadResult.uploaded > 0) {
                        photoMessage = ` Đã tải kèm ${uploadResult.uploaded} ảnh.`;
                    }
                    formUploader.clearPending();
                }

                // Reset draft for this trip after successful creation
                clearPersistedIncidentDraft(capturedTripId);
                expandedReportIds.add(saved.id);
                await load();
                if (capturedGen === formContextGen && currentTrip?.tripId === capturedTripId) {
                    renderFormForTrip(currentTrip, { force: true });
                    const newFeedback = formRoot.querySelector?.('.incident-submit-feedback')
                        || Array.from(formRoot.querySelectorAll?.('p') || []).find(p => p.dataset?.incidentFeedback === 'main')
                        || feedback;
                    if (newFeedback) newFeedback.textContent = 'Đã gửi báo cáo sự cố.' + photoMessage;
                }
            } catch (error) {
                if (error.status === 409 && error.message.includes('đã có sự cố')) {
                    draft.confirmAdditional = true;
                    persistIncidentDraft(capturedTripId, draft);
                    confirm.hidden = false;
                    feedback.textContent = error.message + ' Nội dung vẫn được giữ để kiểm tra lại.';
                    await load();
                } else if ([401, 403, 404, 409].includes(error.status)) {
                    // Status or permission changed on server: re-read progress & incidents, never auto-switch & resubmit
                    feedback.textContent = error.message;
                    await Promise.allSettled([
                        ui?.bus?.requestProgressReload?.(),
                        load()
                    ]);
                } else {
                    const isUncertain = !error.status || error.status >= 500 || error.name === 'AbortError';
                    if (isUncertain) {
                        draft.uncertain = true;
                        persistIncidentDraft(capturedTripId, draft);
                        applyUncertainLock();
                    }
                    feedback.textContent = error.message + (isUncertain
                        ? ' Chưa rõ kết quả gửi; biểu mẫu đã tạm khóa để tránh tạo trùng. Hãy bấm Kiểm tra lịch sử để đối chiếu.'
                        : ' Nội dung vẫn được giữ để kiểm tra lại.');
                }
            } finally {
                submit.disabled = confirm.disabled = !!draft.uncertain;
                applyUncertainLock();
            }
        }

        form.onsubmit = event => { event.preventDefault(); void send(false); };
        confirm.onclick = () => void send(true);
        formRoot.append(form);
    }

    function handleProgressUpdate(nextTrip) {
        const previousTrip = currentTrip;
        if (previousTrip && nextTrip && previousTrip.tripId !== nextTrip.tripId) {
            const oldDraft = incidentDrafts.get(previousTrip.tripId);
            if (isDraftDirty(oldDraft, previousTrip.tripId)) {
                draftSwitchNotice = {
                    tripId: previousTrip.tripId,
                    tripCode: previousTrip.tripCode
                };
            }
        }
        currentTrip = nextTrip || null;
        updateBackButton();
        renderFormForTrip(currentTrip);
        // Refresh scope dropdown label ("Chuyến TRIP-...") while preserving list
        if (reports.length || listRoot.firstChild) renderList();
    }

    // Subscribe to shared progress event bus (handles start, reload, select change, next trip, Failed poll)
    if (ui?.bus?.subscribeProgress) {
        ui.bus.subscribeProgress(state => handleProgressUpdate(state.progress));
        const initial = ui.bus.getState?.();
        if (initial?.progress) handleProgressUpdate(initial.progress);
        else renderFormForTrip(null);
    } else if (tripSelect) {
        // Standalone fallback when bus is not loaded
        const syncFallback = async () => {
            const tripId = Number(tripSelect.value);
            if (!tripId) { handleProgressUpdate(null); return; }
            try {
                const trip = await request(`/driver-data/execution/${tripId}`);
                if (Number(tripSelect.value) === tripId) handleProgressUpdate(trip);
            } catch (err) {
                formRoot.replaceChildren(element('p', err.message, 'incident-empty'));
            }
        };
        tripSelect.addEventListener?.('change', () => void syncFallback());
        void syncFallback();
    }

    if (refreshBtn) {
        refreshBtn.onclick = async () => {
            await Promise.allSettled([
                load(),
                ui?.bus?.requestProgressReload?.()
            ]);
            if (currentTrip) renderFormForTrip(currentTrip, { force: false });
        };
    }

    void loadProfileIdentityOnce();
    void load();
})();
