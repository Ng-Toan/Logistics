(() => {
    'use strict';
    const root = document.getElementById('incidentSection');
    if (!root) return;
    const tripSelect = document.getElementById('executionTrip');
    const formRoot = document.getElementById('incidentForm');
    const listRoot = document.getElementById('incidentList');
    const csrf = document.querySelector('[name="__RequestVerificationToken"]').value;
    const labels = { TRAFFIC: 'Giao thông hoặc chậm hành trình', VEHICLE_BREAKDOWN: 'Sự cố phương tiện',
        ACCIDENT: 'Tai nạn hoặc va chạm', STOP_ISSUE: 'Vướng mắc tại điểm lấy/giao',
        DELIVERY_FAILED: 'Giao hàng thất bại (lịch sử)', OTHER: 'Khác' };
    const statuses = { Open: 'Mới báo', InProgress: 'Đang xử lý', Resolved: 'Đã xử lý' };
    const continuationLabels = { UNKNOWN: 'Chưa xác định', CAN_CONTINUE: 'Vẫn tiếp tục được', CANNOT_CONTINUE: 'Hiện không thể tiếp tục' };
    const injuryLabels = { UNKNOWN: 'Chưa xác định', YES: 'Có', NO: 'Không' };
    function newRequestId() {
        if (crypto.randomUUID) return crypto.randomUUID();
        const bytes = crypto.getRandomValues(new Uint8Array(16));
        bytes[6] = (bytes[6] & 15) | 64;
        bytes[8] = (bytes[8] & 63) | 128;
        const value = Array.from(bytes, byte => byte.toString(16).padStart(2, '0')).join('');
        return `${value.slice(0, 8)}-${value.slice(8, 12)}-${value.slice(12, 16)}-${value.slice(16, 20)}-${value.slice(20)}`;
    }
    let requestId = newRequestId();
    let reports = [];
    let displayedTripId = null;

    function element(tag, text, className) {
        const item = document.createElement(tag);
        if (text !== undefined) item.textContent = text;
        if (className) item.className = className;
        return item;
    }
    function selectField(parent, label, choices) {
        const wrapper = element('label', label, 'incident-field');
        const select = element('select', undefined, 'form-select');
        for (const [value, title] of choices) {
            const option = element('option', title);
            option.value = value;
            select.append(option);
        }
        wrapper.append(select); parent.append(wrapper);
        return select;
    }
    async function request(url, options = {}) {
        const response = await fetch(url, { cache: 'no-store', ...options });
        const data = await response.json().catch(() => ({}));
        if (!response.ok) throw Object.assign(new Error(data.message || 'Không thể hoàn tất thao tác.'), { status: response.status });
        return data;
    }
    function renderList() {
        listRoot.replaceChildren();
        const heading = element('div', undefined, 'incident-panel-heading');
        const title = element('div');
        title.append(element('h3', 'Lịch sử báo cáo'), element('p', 'Theo dõi trạng thái các sự cố đã gửi.', 'incident-hint'));
        heading.append(title, element('span', `${reports.length}`, 'incident-count'));
        listRoot.append(heading);
        if (!reports.length) listRoot.append(element('p', 'Bạn chưa có báo cáo sự cố nào.', 'incident-empty'));
        for (const report of reports) {
            const card = element('article', undefined, 'incident-report');
            const cardHead = element('div', undefined, 'incident-report-heading');
            const cardTitle = element('div');
            cardTitle.append(element('h4', labels[report.type] || report.type), element('p', `Chuyến ${report.tripCode}`, 'incident-trip'));
            const status = element('span', statuses[report.status] || report.status, `incident-status incident-status-${report.status}`);
            cardHead.append(cardTitle, status);
            card.append(cardHead, element('p', `Đã báo lúc ${new Date(report.reportedAt).toLocaleString('vi-VN')}`, 'incident-time'));
            if (report.createdByRole) card.append(element('p', `Người tạo: ${report.createdByRole === 'Admin' ? 'Admin' : 'Tài xế'}`));
            if (report.continuation) card.append(element('p', `Khả năng tiếp tục: ${continuationLabels[report.continuation] || report.continuation}`));
            if (report.injuries) card.append(element('p', `Có người bị thương: ${injuryLabels[report.injuries] || report.injuries}`));
            if (report.stopAddress) card.append(element('p', `Điểm liên quan: ${report.stopAddress}`));
            if (report.latitude != null && report.longitude != null)
                card.append(element('p', `Vị trí khi báo: ${report.latitude}, ${report.longitude} · ${new Date(report.locationRecordedAt).toLocaleString('vi-VN')}`));
            card.append(element('p', report.description, 'incident-description'));
            for (const update of report.updates || []) card.append(element('p', `${new Date(update.createdAt).toLocaleString('vi-VN')} · ${update.description}`));
            for (const file of report.attachments || []) {
                const link = element('a', file.fileName);
                link.href = `/driver-data/incidents/${report.id}/attachments/${file.id}`;
                link.target = '_blank'; link.rel = 'noopener';
                card.append(link, element('br'));
            }
            if (report.resolution) card.append(element('p', `Kết quả xử lý: ${report.resolution}`, 'incident-resolution'));
            if (report.status !== 'Resolved') {
                const extra = element('details', undefined, 'incident-extra');
                extra.append(element('summary', 'Bổ sung thông tin hoặc ảnh'));
                const photo = element('input'); photo.type = 'file'; photo.accept = 'image/jpeg,image/png';
                const photoButton = element('button', 'Tải ảnh lên', 'btn btn-outline-secondary'); photoButton.type = 'button';
                const photoFeedback = element('p'); photoFeedback.setAttribute('role', 'status');
                photoButton.onclick = async () => {
                    if (!photo.files.length) { photoFeedback.textContent = 'Hãy chọn ảnh JPG hoặc PNG.'; return; }
                    photoButton.disabled = true;
                    try { await uploadPhoto(report.id, photo.files[0]); await load(); }
                    catch (error) { photoFeedback.textContent = `Ảnh chưa tải lên: ${error.message}`; }
                    finally { photoButton.disabled = false; }
                };
                extra.append(photo, photoButton, photoFeedback);
                const label = element('label', 'Nội dung bổ sung', 'incident-field');
                const input = element('textarea', undefined, 'form-control'); input.maxLength = 4000;
                label.append(input); extra.append(label);
                const feedback = element('p'); feedback.setAttribute('role', 'status'); extra.append(feedback);
                const send = element('button', 'Gửi bổ sung', 'btn btn-outline-secondary'); send.type = 'button';
                let updateId = newRequestId();
                send.onclick = async () => {
                    if (!input.value.trim()) { feedback.textContent = 'Hãy nhập nội dung bổ sung.'; return; }
                    send.disabled = true;
                    try {
                        await request(`/driver-data/incidents/${report.id}/updates`, { method: 'POST',
                            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': csrf },
                            body: JSON.stringify({ rowVersion: report.rowVersion, description: input.value, requestId: updateId }) });
                        updateId = newRequestId(); await load();
                    } catch (error) { feedback.textContent = error.message + ' Nội dung vẫn được giữ để kiểm tra lại.'; }
                    finally { send.disabled = false; }
                };
                extra.append(send); card.append(extra);
            }
            listRoot.append(card);
        }
    }
    async function load() {
        try { reports = await request('/driver-data/incidents'); renderList(); }
        catch (error) { listRoot.replaceChildren(element('p', error.message)); }
    }
    async function uploadPhoto(id, file) {
        const body = new FormData(); body.append('file', file);
        await request(`/driver-data/incidents/${id}/attachments`, { method: 'POST', headers: { 'RequestVerificationToken': csrf }, body });
    }
    async function renderForm() {
        const tripId = Number(tripSelect.value);
        if (tripId && displayedTripId === tripId && formRoot.firstChild) return;
        formRoot.replaceChildren();
        displayedTripId = null;
        if (!tripId) { formRoot.append(element('h3', 'Tạo báo cáo'), element('p', 'Chọn chuyến đang thực hiện ở phía trên để báo sự cố.', 'incident-empty')); return; }
        let trip;
        try { trip = await request(`/driver-data/execution/${tripId}`); }
        catch (error) { formRoot.append(element('p', error.message)); return; }
        if (Number(tripSelect.value) !== tripId) return;
        if (trip.status !== 'InProgress' || !trip.canWrite) { formRoot.append(element('h3', 'Tạo báo cáo'), element('p', 'Chọn chuyến đang thực hiện để gửi báo cáo mới.', 'incident-empty')); return; }
        const form = element('form', undefined, 'incident-form');
        form.append(element('h3', 'Tạo báo cáo'), element('p', `Chuyến ${trip.tripCode}`, 'incident-form-trip'));
        const fields = element('div', undefined, 'incident-fields'); form.append(fields);
        const type = selectField(fields, 'Loại sự cố', [['TRAFFIC', labels.TRAFFIC], ['VEHICLE_BREAKDOWN', labels.VEHICLE_BREAKDOWN],
            ['ACCIDENT', labels.ACCIDENT], ['STOP_ISSUE', labels.STOP_ISSUE], ['OTHER', labels.OTHER]]);
        const stop = selectField(fields, 'Điểm liên quan', [['', 'Không chọn'], ...trip.stops.map(s => [String(s.id), `${s.kind === 'Pickup' ? 'Lấy' : 'Giao'} · ${s.address}`])]);
        const continuation = selectField(fields, 'Khả năng tiếp tục', [['UNKNOWN', 'Chưa xác định'], ['CAN_CONTINUE', 'Vẫn tiếp tục được'], ['CANNOT_CONTINUE', 'Hiện không thể tiếp tục']]);
        const injuryLabel = element('div');
        const injuries = selectField(injuryLabel, 'Có người bị thương không?', [['UNKNOWN', 'Chưa xác định'], ['YES', 'Có'], ['NO', 'Không']]);
        fields.append(injuryLabel); injuryLabel.hidden = true;
        type.onchange = () => { injuryLabel.hidden = type.value !== 'ACCIDENT'; };
        const label = element('label', 'Mô tả tình hình', 'incident-field');
        const description = element('textarea', undefined, 'form-control'); description.required = true; description.maxLength = 4000;
        label.append(description); form.append(label);
        const photoLabel = element('label', 'Ảnh đính kèm (không bắt buộc)', 'incident-field');
        const photo = element('input'); photo.type = 'file'; photo.accept = 'image/jpeg,image/png';
        photoLabel.append(photo); form.append(photoLabel);
        let location = null;
        const locationButton = element('button', 'Thêm vị trí hiện tại', 'btn btn-outline-secondary'); locationButton.type = 'button';
        const locationMessage = element('p'); locationMessage.setAttribute('role', 'status');
        locationButton.onclick = () => {
            if (!navigator.geolocation) { locationMessage.textContent = 'Thiết bị không hỗ trợ lấy vị trí.'; return; }
            navigator.geolocation.getCurrentPosition(position => {
                location = { latitude: position.coords.latitude, longitude: position.coords.longitude, locationRecordedAt: new Date(position.timestamp).toISOString() };
                locationMessage.textContent = `Đã thêm vị trí ${location.latitude.toFixed(6)}, ${location.longitude.toFixed(6)}.`;
            }, () => { locationMessage.textContent = 'Chưa lấy được vị trí. Bạn vẫn có thể gửi báo cáo.'; }, { timeout: 10000, maximumAge: 0 });
        };
        form.append(locationButton, locationMessage);
        const feedback = element('p'); feedback.setAttribute('role', 'status'); form.append(feedback);
        const submit = element('button', 'Gửi báo cáo', 'btn btn-driver-primary'); submit.type = 'submit'; form.append(submit);
        const confirm = element('button', 'Xác nhận tạo báo cáo khác', 'btn btn-outline-secondary'); confirm.type = 'button'; confirm.hidden = true; form.append(confirm);
        async function send(confirmAdditional) {
            if (!description.value.trim()) { feedback.textContent = 'Hãy nhập mô tả sự cố.'; return; }
            if (type.value === 'STOP_ISSUE' && !stop.value) { feedback.textContent = 'Hãy chọn điểm lấy hoặc giao liên quan.'; return; }
            submit.disabled = confirm.disabled = true;
            const data = { tripId, tripStopId: stop.value ? Number(stop.value) : null, type: type.value,
                description: description.value, continuation: continuation.value, injuries: type.value === 'ACCIDENT' ? injuries.value : null,
                requestId, confirmAdditional, ...(location || {}) };
            try {
                const saved = await request('/driver-data/incidents', { method: 'POST', headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': csrf }, body: JSON.stringify(data) });
                let photoMessage = '';
                if (photo.files.length) {
                    try { await uploadPhoto(saved.id, photo.files[0]); }
                    catch { photoMessage = ' Ảnh chưa tải lên. Hãy thử lại trong hồ sơ sự cố.'; }
                }
                requestId = newRequestId(); description.value = ''; confirm.hidden = true;
                photo.value = ''; location = null; locationMessage.textContent = '';
                feedback.textContent = 'Đã gửi báo cáo sự cố.' + photoMessage; await load();
            } catch (error) {
                feedback.textContent = error.message + ' Nội dung vẫn được giữ để kiểm tra lại.';
                if (error.status === 409 && error.message.includes('đã có sự cố')) { await load(); confirm.hidden = false; }
            } finally { submit.disabled = confirm.disabled = false; }
        }
        form.onsubmit = event => { event.preventDefault(); void send(false); };
        confirm.onclick = () => void send(true);
        formRoot.append(form);
        displayedTripId = tripId;
    }
    tripSelect.addEventListener('change', () => void renderForm());
    new MutationObserver(() => void renderForm()).observe(tripSelect, { childList: true });
    document.getElementById('incidentRefresh').onclick = async () => { await load(); await renderForm(); };
    void load();
    void renderForm();
})();
