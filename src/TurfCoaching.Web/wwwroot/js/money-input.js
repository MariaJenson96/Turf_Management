// Amount fields (<input class="money-input">): digits only, one decimal point, max 2 decimals,
// max 10 integer digits, optional leading minus when data-allow-negative="true".
// Shown in Indian format (1,50,000.00) when not focused; commas are removed while editing.
// Uses document-level listeners so it also works for inputs Blazor renders later.
(function () {
    const MAX_INT_DIGITS = 10;
    const fmt = new Intl.NumberFormat('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    const isMoney = el => el instanceof HTMLInputElement && el.classList.contains('money-input');
    const allowNeg = el => el.dataset.allowNegative === 'true';

    function pattern(el) {
        return new RegExp('^' + (allowNeg(el) ? '-?' : '') + '\\d{0,' + MAX_INT_DIGITS + '}(\\.\\d{0,2})?$');
    }

    function sanitize(el, raw) {
        let v = (raw || '').replace(/[₹,\s]/g, '');
        const negative = allowNeg(el) && v.startsWith('-');
        v = v.replace(/[^\d.]/g, '');
        const dot = v.indexOf('.');
        let intPart = dot >= 0 ? v.slice(0, dot) : v;
        let decPart = dot >= 0 ? v.slice(dot + 1).replace(/\./g, '').slice(0, 2) : null;
        intPart = intPart.slice(0, MAX_INT_DIGITS);
        return (negative ? '-' : '') + intPart + (decPart !== null ? '.' + decPart : '');
    }

    function format(el) {
        const v = sanitize(el, el.value);
        if (v === '' || v === '-' || v === '.' || v === '-.') { el.value = ''; return; }
        const n = Number(v);
        if (!Number.isNaN(n)) el.value = fmt.format(n);
    }

    // Block invalid keystrokes / pastes before they reach the field.
    document.addEventListener('beforeinput', e => {
        const el = e.target;
        if (!isMoney(el) || !e.inputType.startsWith('insert')) return;
        const data = e.inputType === 'insertFromPaste' ? sanitize(el, e.data ?? '') : (e.data ?? '');
        const start = el.selectionStart ?? el.value.length, end = el.selectionEnd ?? el.value.length;
        const candidate = el.value.slice(0, start) + data + el.value.slice(end);
        if (!pattern(el).test(candidate.replace(/,/g, ''))) e.preventDefault();
    }, true);

    // Safety net (autofill, drag-drop, IME): strip anything invalid.
    document.addEventListener('input', e => {
        const el = e.target;
        if (!isMoney(el)) return;
        const clean = sanitize(el, el.value);
        if (clean !== el.value) el.value = clean;
    }, true);

    document.addEventListener('paste', e => {
        const el = e.target;
        if (!isMoney(el)) return;
        e.preventDefault();
        const text = sanitize(el, (e.clipboardData || window.clipboardData).getData('text'));
        const start = el.selectionStart ?? el.value.length, end = el.selectionEnd ?? el.value.length;
        const candidate = sanitize(el, el.value.slice(0, start) + text + el.value.slice(end));
        el.value = candidate;
        // Programmatic edits do not raise a native 'change' on blur, so remember to raise it ourselves.
        el.dataset.pending = '1';
        el.dispatchEvent(new Event('input', { bubbles: true }));
    }, true);

    // Whole-number fields (<input class="int-input">, e.g. number of persons): digits only, max length from maxlength.
    const isInt = el => el instanceof HTMLInputElement && el.classList.contains('int-input');
    document.addEventListener('beforeinput', e => {
        if (isInt(e.target) && e.inputType.startsWith('insert') && /\D/.test(e.data ?? '')) e.preventDefault();
    }, true);
    document.addEventListener('input', e => {
        const el = e.target;
        if (!isInt(el)) return;
        const clean = el.value.replace(/\D/g, '').replace(/^0+(?=\d)/, '');
        if (clean !== el.value) el.value = clean;
    }, true);

    // Mobile fields (<input class="mobile-input">): digits only, 10 digits. Pasted "+91 98765 43210" keeps the last 10 digits.
    const isMobile = el => el instanceof HTMLInputElement && el.classList.contains('mobile-input');
    document.addEventListener('beforeinput', e => {
        const el = e.target;
        if (!isMobile(el) || e.inputType !== 'insertText') return;
        const noSelection = el.selectionStart === el.selectionEnd;
        if (/\D/.test(e.data ?? '') || (noSelection && el.value.replace(/\D/g, '').length >= 10)) e.preventDefault();
    }, true);
    document.addEventListener('input', e => {
        const el = e.target;
        if (!isMobile(el)) return;
        let digits = el.value.replace(/\D/g, '');
        if (digits.length > 10) digits = digits.slice(-10);
        if (digits !== el.value) el.value = digits;
    }, true);

    // Email fields (<input class="email-input">): only characters valid in an email address, a single @, no spaces.
    const isEmail = el => el instanceof HTMLInputElement && el.classList.contains('email-input');
    document.addEventListener('beforeinput', e => {
        const el = e.target;
        if (!isEmail(el) || e.inputType !== 'insertText') return;
        const data = e.data ?? '';
        // Judge the text as it will be after replacing the current selection.
        const start = el.selectionStart ?? el.value.length, end = el.selectionEnd ?? el.value.length;
        const candidate = el.value.slice(0, start) + data + el.value.slice(end);
        if (/[^A-Za-z0-9._%+\-@]/.test(data) || (candidate.match(/@/g) || []).length > 1) e.preventDefault();
    }, true);
    document.addEventListener('input', e => {
        const el = e.target;
        if (!isEmail(el)) return;
        let v = el.value.replace(/[^A-Za-z0-9._%+\-@]/g, '');
        const at = v.indexOf('@');
        if (at >= 0) v = v.slice(0, at + 1) + v.slice(at + 1).replace(/@/g, '');
        if (v !== el.value) el.value = v;
    }, true);

    document.addEventListener('focusin', e => {
        const el = e.target;
        if (isMoney(el) && el.value) { el.value = el.value.replace(/,/g, ''); el.select(); }
    });

    // A native change (typed edits) fires before focusout; clear the pending flag so it is not sent twice.
    document.addEventListener('change', e => { if (isMoney(e.target)) delete e.target.dataset.pending; }, true);

    document.addEventListener('focusout', e => {
        const el = e.target;
        if (!isMoney(el)) return;
        format(el);
        if (el.dataset.pending) {
            delete el.dataset.pending;
            el.dispatchEvent(new Event('change', { bubbles: true }));
        }
    });
})();
