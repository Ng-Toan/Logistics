document.querySelectorAll("[data-password-toggle]").forEach(button => {
    button.addEventListener("click", () => {
        const input = document.getElementById(button.dataset.passwordToggle);
        if (!input) return;
        const showing = input.type === "password";
        input.type = showing ? "text" : "password";
        button.textContent = showing ? "Ẩn" : "Hiện";
        button.setAttribute("aria-label", showing ? "Ẩn mật khẩu" : "Hiện mật khẩu");
    });
});
document.querySelectorAll("[data-loading-form]").forEach(form => {
    form.addEventListener("submit", () => {
        if (!form.checkValidity()) return;
        const button = form.querySelector("[type=submit]");
        button.disabled = true;
        button.textContent = button.dataset.loadingLabel || "Đang xử lý...";
    });
});

document.addEventListener("DOMContentLoaded", () => {
    document.querySelectorAll("[data-driver-password-input]").forEach(input => {
        const group = input.closest("[data-driver-password-group]");
        const guidance = group.querySelector("[data-driver-password-guidance]");
        const rules = guidance.querySelector("[data-password-rules]");
        group.classList.add("driver-password-live");

        const update = () => {
            const value = input.value;
            guidance.hidden = false;

            const checks = {
                nonempty: value.length > 0,
                length: value.length >= 8 && value.length <= 200,
                upper: /\p{Lu}/u.test(value),
                lower: /\p{Ll}/u.test(value),
                digit: /\p{Nd}/u.test(value),
                special: /[\p{P}\p{S}]/u.test(value)
            };
            rules.querySelectorAll("[data-password-rule]").forEach(item => {
                const passed = checks[item.dataset.passwordRule];
                item.classList.toggle("is-met", passed);
                item.querySelector("span").textContent = passed ? "✓" : "○";
            });
            return Object.values(checks).every(Boolean);
        };

        input.addEventListener("focus", update);
        input.addEventListener("input", update);
        input.form.querySelector("[type=submit]")?.addEventListener("click", () => {
            if (!input.value) update();
        });
        input.form.addEventListener("submit", event => {
            if (update()) return;
            event.preventDefault();
            event.stopImmediatePropagation();
            input.focus();
        }, true);

        if (group.querySelector("[data-valmsg-for=NewPassword]")?.textContent.trim()) {
            update();
        }
    });
});
