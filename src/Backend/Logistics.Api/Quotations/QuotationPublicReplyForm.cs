using System.Net;

namespace Logistics.Api.Quotations;

internal static class QuotationPublicReplyForm
{
    private static string E(string? value) => WebUtility.HtmlEncode(value ?? "");

    public static string Render(string action, string token, string csrfName, string? csrfToken,
        string nonce, string? comment, string? commentError, string? decision)
    {
        var selected = decision is "ACCEPTED" or "REJECTED" or "REVISION_REQUESTED" ? decision : "";
        var hasComment = !string.IsNullOrWhiteSpace(comment);
        // An old/forged ACCEPTED+Comment POST must preserve the text for recovery, not discard it.
        if (selected == "ACCEPTED" && hasComment) selected = "";
        var needsReason = selected is "REJECTED" or "REVISION_REQUESTED" || hasComment;
        var hasDetails = selected != "" || hasComment;
        return $$$"""
        <style>
        .quotation-reply{margin-top:20px}
        .quotation-reply label{display:block;font-weight:600;margin-bottom:4px}
        .quotation-reply .reply-help{margin:0 0 10px;color:#64748b;font-size:13px}
        .quotation-reply textarea{display:block;box-sizing:border-box;width:100%;min-width:0;max-width:100%;min-height:48px;resize:none;overflow:hidden;margin:0;padding:10px 12px;border:1px solid #cbd8e8;border-radius:8px;background:#fff;color:#172b46;font:inherit;line-height:1.5}
        .quotation-reply textarea:focus{outline:none;border-color:#2563eb;box-shadow:0 0 0 3px #eff6ff}
        .quotation-reply textarea[aria-invalid="true"]{border-color:#b42318}
        .quotation-reply .reply-error{margin:6px 0 0;color:#b42318;font-size:13px}
        .quotation-reply .reply-actions{display:flex;flex-wrap:wrap;gap:10px;margin-top:18px}
        .quotation-reply fieldset{border:0;padding:0;margin:0}
        .quotation-reply legend{font-weight:600;padding:0;margin-bottom:10px}
        .quotation-reply .reply-choices{display:flex;flex-wrap:wrap;gap:10px}
        .quotation-reply label.reply-choice{position:relative;margin:0;cursor:pointer}
        .quotation-reply .reply-choice input{position:absolute;opacity:0;width:1px;height:1px}
        .quotation-reply .reply-choice span{display:block;border:1px solid #cbd8e8;border-radius:8px;padding:10px 16px;background:white;font-weight:500}
        .quotation-reply .reply-choice input:checked+span{border-color:#2563eb;background:#eff6ff;color:#1d4ed8}
        .quotation-reply .reply-choice input:focus-visible+span{outline:2px solid #2563eb;outline-offset:3px}
        .quotation-reply .reply-details{margin-top:16px;padding:16px;border:1px solid #dce5f1;border-radius:8px;background:#f8fafc}
        .quotation-reply [hidden]{display:none!important}
        .quotation-reply button:disabled{opacity:.55;cursor:default}
        .quotation-reply button{display:inline-flex;align-items:center;justify-content:center;gap:8px;box-sizing:border-box;min-height:44px;margin:0;padding:10px 16px;border:1px solid #cbd8e8;border-radius:8px;background:#fff;color:#254263;font:inherit;font-weight:600;cursor:pointer}
        .quotation-reply button:hover{background:#f1f5f9}
        .quotation-reply button:focus-visible{outline:2px solid #2563eb;outline-offset:3px}
        .quotation-reply .reply-primary{background:#2563eb;border-color:#2563eb;color:#fff}
        .quotation-reply .reply-primary:hover{background:#1d4ed8}
        .quotation-reply .reply-danger{border-color:#fecaca;color:#b42318}
        .quotation-reply .reply-danger:hover{background:#fef2f2}
        .quotation-reply button[aria-disabled="true"]{opacity:.55;cursor:wait;pointer-events:none}
        @media(max-width:520px){.quotation-reply button{flex:1 1 100%}}
        </style>
        <form method="post" class="review-action quotation-reply" id="quotation-reply" action="{{{E(action)}}}" novalidate>
        <input type="hidden" name="token" value="{{{E(token)}}}">
        <input type="hidden" name="{{{E(csrfName)}}}" value="{{{E(csrfToken)}}}">
        <fieldset><legend>1. Chọn cách phản hồi</legend><div class="reply-choices">
        <label class="reply-choice"><input type="radio" name="Decision" value="ACCEPTED"{{{(selected == "ACCEPTED" ? " checked" : "")}}}><span>✓ Chấp nhận báo giá</span></label>
        <label class="reply-choice"><input type="radio" name="Decision" value="REJECTED"{{{(selected == "REJECTED" ? " checked" : "")}}}><span>× Từ chối báo giá</span></label>
        <label class="reply-choice"><input type="radio" name="Decision" value="REVISION_REQUESTED"{{{(selected == "REVISION_REQUESTED" ? " checked" : "")}}}><span>✎ Yêu cầu chỉnh sửa</span></label>
        </div></fieldset>
        <p id="decision-error" class="reply-error" aria-live="polite" hidden></p>
        <div id="reply-details" class="reply-details"{{{(hasDetails ? "" : " hidden")}}}>
        <p style="margin:0 0 12px;font-weight:600">2. Kiểm tra và gửi phản hồi</p>
        <p id="accept-summary" class="reply-help"{{{(selected == "ACCEPTED" ? "" : " hidden")}}}>Bạn đồng ý với các khoản phí và tổng tiền trong báo giá. Bấm Chấp nhận báo giá để gửi phản hồi.</p>
        <div id="reason-section"{{{(needsReason ? "" : " hidden")}}}>
        <label id="comment-label" for="comment">{{{(selected == "REJECTED" ? "Lý do từ chối *" : selected == "REVISION_REQUESTED" ? "Nội dung cần chỉnh sửa *" : "Lý do đã nhập")}}}</label>
        <p class="reply-help" id="comment-help">Vui lòng nhập nội dung có chữ cái; có thể kèm số khi cần.</p>
        <textarea id="comment" name="Comment" rows="1" aria-describedby="comment-help comment-error" aria-invalid="{{{(string.IsNullOrEmpty(commentError) ? "false" : "true")}}}"{{{(needsReason ? "" : " disabled")}}}>{{{E(comment)}}}</textarea>
        <p id="comment-error" class="reply-error" aria-live="polite"{{{(string.IsNullOrEmpty(commentError) ? " hidden" : "")}}}>{{{E(commentError)}}}</p>
        </div>
        <div class="reply-actions">
        <button id="reply-submit" type="submit" class="{{{(selected == "REJECTED" ? "reply-danger" : selected == "REVISION_REQUESTED" ? "" : "reply-primary")}}}"{{{(selected == "" ? " disabled" : "")}}}>{{{(selected == "ACCEPTED" ? "Chấp nhận báo giá" : selected == "REJECTED" ? "Từ chối báo giá" : selected == "REVISION_REQUESTED" ? "Gửi yêu cầu chỉnh sửa" : "Gửi phản hồi")}}}</button>
        </div></div>
        <noscript><p>Vui lòng bật JavaScript để chọn loại phản hồi và nhập nội dung tương ứng.</p></noscript>
        </form>
        <script nonce="{{{E(nonce)}}}">{{{Script}}}</script>
        """;
    }

    private const string Script = """
        (() => {
            const form = document.getElementById('quotation-reply');
            const field = document.getElementById('comment');
            const error = document.getElementById('comment-error');
            const choices = Array.from(form.querySelectorAll('input[name="Decision"]'));
            const details = document.getElementById('reply-details');
            const reason = document.getElementById('reason-section');
            const label = document.getElementById('comment-label');
            const summary = document.getElementById('accept-summary');
            const submit = document.getElementById('reply-submit');
            const decisionError = document.getElementById('decision-error');
            let decision = choices.find(choice => choice.checked)?.value || '';
            let sending = false;
            const grow = () => {
                if (reason.hidden) return;
                field.style.height = 'auto';
                field.style.height = Math.ceil(field.scrollHeight + field.offsetHeight - field.clientHeight) + 'px';
            };
            const validate = () => {
                const text = field.value.trim();
                const required = decision === 'REJECTED' || decision === 'REVISION_REQUESTED';
                const message = decision === 'ACCEPTED' && text ? 'Chấp nhận báo giá không kèm lý do.'
                    : !text && required ? 'Cần nhập lý do từ chối hoặc yêu cầu chỉnh sửa.'
                    : text && !/\p{L}/u.test(text) ? 'Lý do phản hồi phải có ít nhất một chữ cái.' : '';
                error.textContent = message;
                error.hidden = !message;
                field.setAttribute('aria-invalid', message ? 'true' : 'false');
                return !message;
            };
            const renderDecision = () => {
                details.hidden = !decision && !field.value.trim();
                reason.hidden = decision === 'ACCEPTED' || (!decision && !field.value.trim());
                field.disabled = reason.hidden;
                field.required = decision === 'REJECTED' || decision === 'REVISION_REQUESTED';
                summary.hidden = decision !== 'ACCEPTED';
                label.textContent = decision === 'REJECTED' ? 'Lý do từ chối *'
                    : decision === 'REVISION_REQUESTED' ? 'Nội dung cần chỉnh sửa *' : 'Lý do đã nhập';
                submit.textContent = decision === 'ACCEPTED' ? 'Chấp nhận báo giá'
                    : decision === 'REJECTED' ? 'Từ chối báo giá'
                    : decision === 'REVISION_REQUESTED' ? 'Gửi yêu cầu chỉnh sửa' : 'Gửi phản hồi';
                submit.className = decision === 'ACCEPTED' ? 'reply-primary' : decision === 'REJECTED' ? 'reply-danger' : '';
                submit.disabled = !decision;
                grow();
            };
            for (const choice of choices) choice.addEventListener('change', () => {
                if (!choice.checked) return;
                if (sending || (choice.value === 'ACCEPTED' && field.value.trim()
                    && !window.confirm('Chuyển sang chấp nhận sẽ bỏ nội dung lý do đã nhập. Bạn muốn tiếp tục?'))) {
                    for (const item of choices) item.checked = item.value === decision;
                    return;
                }
                if (choice.value === 'ACCEPTED') field.value = '';
                decision = choice.value;
                decisionError.hidden = true;
                renderDecision();
                error.textContent = ''; error.hidden = true; field.setAttribute('aria-invalid', 'false');
                if (!reason.hidden) field.focus();
            });
            field.addEventListener('input', () => { grow(); validate(); });
            window.addEventListener('resize', grow);
            form.addEventListener('submit', event => {
                if (sending) { event.preventDefault(); return; }
                const selected = choices.find(choice => choice.checked)?.value || '';
                if (!decision || selected !== decision) {
                    event.preventDefault(); decisionError.textContent = 'Vui lòng chọn cách phản hồi.';
                    decisionError.hidden = false; choices[0].focus(); return;
                }
                if (!validate()) { event.preventDefault(); field.focus(); return; }
                sending = true;
                form.setAttribute('aria-busy', 'true');
                submit.disabled = true;
                // Keep the selected radio enabled so Decision remains in the native POST.
                for (const choice of choices) choice.setAttribute('aria-disabled', 'true');
            });
            renderDecision();
        })();
        """;
}
