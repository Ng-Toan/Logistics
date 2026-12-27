const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const authScript = fs.readFileSync(
    path.resolve(__dirname, '../../../src/Frontend/Logistics.Driver.Web/wwwroot/js/driver-auth.js'),
    'utf8');

function createElement(tag, attrs = {}) {
    const listeners = {};
    return {
        tag,
        type: attrs.type || '',
        textContent: attrs.textContent || '',
        dataset: { ...(attrs.dataset || {}) },
        disabled: Boolean(attrs.disabled),
        attributes: { ...attrs },
        addEventListener(name, fn) {
            (listeners[name] = listeners[name] || []).push(fn);
        },
        emit(name, event = {}) {
            for (const fn of listeners[name] || []) {
                fn(event);
            }
        },
        setAttribute(k, v) {
            this.attributes[k] = String(v);
        }
    };
}

function loadAuthFixture({ valid = true, jqValid = true, hasValidator = false, loadingLabel } = {}) {
    const button = createElement('button', {
        type: 'submit',
        textContent: 'Đăng nhập',
        dataset: loadingLabel ? { loadingLabel } : {}
    });
    const form = createElement('form');
    form.querySelector = sel => sel === '[type=submit]' ? button : null;
    form.checkValidity = () => valid;
    const windowListeners = {};
    const context = {
        document: {
            querySelectorAll(sel) {
                if (sel === '[data-loading-form]') return [form];
                return [];
            },
            addEventListener() {}
        },
        window: {
            addEventListener(name, fn) {
                (windowListeners[name] = windowListeners[name] || []).push(fn);
            },
            jQuery: hasValidator
                ? () => ({
                    data: k => k === 'validator' ? {} : null,
                    valid: () => jqValid
                })
                : undefined
        },
        getElementById: () => null
    };
    vm.createContext(context);
    vm.runInContext(authScript, context);
    return {
        form,
        button,
        emitPageshow() {
            for (const fn of windowListeners.pageshow || []) fn({});
        }
    };
}

test('Invalid native form never disables submit button', () => {
    const f = loadAuthFixture({ valid: false });
    f.form.emit('submit', { defaultPrevented: false });
    assert.equal(f.button.disabled, false);
    assert.equal(f.button.textContent, 'Đăng nhập');
});

test('Already defaultPrevented submit never disables submit button', () => {
    const f = loadAuthFixture({ valid: true });
    f.form.emit('submit', { defaultPrevented: true });
    assert.equal(f.button.disabled, false);
    assert.equal(f.button.textContent, 'Đăng nhập');
});

test('jQuery validator failure never disables submit button', () => {
    const f = loadAuthFixture({ valid: true, hasValidator: true, jqValid: false });
    f.form.emit('submit', { defaultPrevented: false });
    assert.equal(f.button.disabled, false);
    assert.equal(f.button.textContent, 'Đăng nhập');
});

test('Valid submit disables button and pageshow restores original label and enabled state', () => {
    const f = loadAuthFixture({ valid: true, hasValidator: true, jqValid: true, loadingLabel: 'Đang đăng nhập...' });
    f.form.emit('submit', { defaultPrevented: false });
    assert.equal(f.button.disabled, true);
    assert.equal(f.button.textContent, 'Đang đăng nhập...');
    f.emitPageshow();
    assert.equal(f.button.disabled, false);
    assert.equal(f.button.textContent, 'Đăng nhập');
});
