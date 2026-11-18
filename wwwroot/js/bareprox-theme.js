/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 *
 * Copyright (C) 2025-2026 Tobias Modig
 *
 * This file is part of BareProx.
 *
 * BareProx is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * BareProx is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with BareProx. If not, see <https://www.gnu.org/licenses/>.
 */

/*
 * Signed-in appearance is user-scoped in ASP.NET Identity. Anonymous DEBUG
 * appearance is remembered only in this browser, independently of accounts.
 */

(function () {
    'use strict';
    const root = document.documentElement;
    const supported = ['dark', 'system', 'light'];
    const media = window.matchMedia('(prefers-color-scheme: dark)');
    const guestPreview = root.dataset.bareproxGuestPreview === 'true';
    const previewKey = 'bareprox.debug.appearance.preview';
    const userId = root.dataset.bareproxUserId || '';
    // Never consume the previous unscoped key: it may belong to another user.
    const browserPreferenceKey = userId ? 'bareprox.appearance.signed-in:' + userId : null;
    const rememberPreference = root.dataset.bareproxRememberPreference === 'true' && Boolean(userId);
    const useBrowserPreference = root.dataset.bareproxUseBrowserPreference === 'true' && Boolean(userId);
    // The HTML's server render time survives an HTTP-cache back/forward load.
    // A JavaScript startup timestamp would incorrectly outrank a newer save.
    let lastAppliedAt = Number(root.dataset.bareproxRenderedAt) || 0;
    let saved = supported.includes(root.dataset.bareproxPreference) ? root.dataset.bareproxPreference : 'system';
    let displayed;

    function readStored() {
        if (!browserPreferenceKey) return null;
        try {
            const raw = localStorage.getItem(browserPreferenceKey);
            if (!raw) return null;
            const entry = JSON.parse(raw);
            if (entry && supported.includes(entry.theme) &&
                Number.isSafeInteger(entry.savedAt) && entry.savedAt > 0)
                return entry;
        } catch (_) { /* Unavailable storage or old/malformed entry: ignore it. */ }
        return null;
    }

    // Standalone pages explicitly opt into browser preference on initial load.
    // Signed-in pages never override the server claim from localStorage at load.
    if (useBrowserPreference) {
        const remembered = readStored();
        if (remembered) saved = remembered.theme;
    }

    function remember(value, savedAt) {
        if (!rememberPreference) return;
        // Preserve a later confirmed save if another tab won the race.
        const existing = readStored();
        if (existing && existing.savedAt > savedAt) {
            // An in-flight save can finish after another tab's newer save.
            // Adopt that newer value even if its storage event ran already.
            lastAppliedAt = Math.max(lastAppliedAt, existing.savedAt);
            saved = existing.theme;
            root.dataset.bareproxPreference = saved;
            render(saved);
            return;
        }
        lastAppliedAt = Math.max(lastAppliedAt, savedAt);
        try { localStorage.setItem(browserPreferenceKey, JSON.stringify({ theme: value, savedAt })); }
        catch (_) { /* Server save succeeded; other tabs cannot be notified via storage. */ }
    }

    function applyStored() {
        if (guestPreview || (!rememberPreference && !useBrowserPreference)) return;
        const remembered = readStored();
        if (!remembered || remembered.savedAt <= lastAppliedAt) return;
        lastAppliedAt = remembered.savedAt;
        saved = remembered.theme;
        root.dataset.bareproxPreference = saved;
        render(saved);
        clearSaveErrors();
    }

    function clearSaveErrors() {
        for (const group of document.querySelectorAll('[data-theme-switch]')) {
            const error = document.getElementById(group.dataset.error);
            if (!error) continue;
            error.textContent = '';
            error.classList.add('d-none');
        }
    }

    function showSaveError(group, message) {
        const error = document.getElementById(group.dataset.error);
        if (!error) return;
        error.textContent = message;
        error.classList.remove('d-none');
    }
    // DEBUG anonymous access has no Identity user. Persist its local choice
    // across browser tabs/restarts without overriding signed-in DB preferences.
    if (guestPreview) {
        let preview;
        try { preview = localStorage.getItem(previewKey); }
        catch (_) { /* Private browsing may reject storage. */ }
        if (!supported.includes(preview)) {
            // Preserve an existing tab preview when upgrading the application.
            try { preview = sessionStorage.getItem(previewKey); } catch (_) { /* Optional fallback. */ }
            if (supported.includes(preview)) {
                try { localStorage.setItem(previewKey, preview); } catch (_) { /* Keep the tab preview. */ }
            }
        }
        if (supported.includes(preview)) saved = preview;
    }
    function render(value) {
        displayed = value;
        const resolved = value === 'system' ? (media.matches ? 'dark' : 'light') : value;
        root.dataset.bareproxTheme = resolved;
        root.setAttribute('data-bs-theme', resolved);
        root.style.colorScheme = resolved;
        const browserColor = document.querySelector('meta[name="theme-color"][data-bareprox-theme-color]');
        if (browserColor) browserColor.content = resolved === 'dark' ? '#0b1523' : '#eceeeb';
        for (const radio of document.querySelectorAll('[data-theme-switch] input[type="radio"]')) {
            radio.checked = radio.value === value;
        }
    }
    render(saved);
    // Runs while the head script executes, before the body paints. Handles
    // both bfcache restoration and fresh script execution with stale HTTP HTML.
    // On a genuinely fresh server render, its timestamp wins instead.
    applyStored();
    window.addEventListener('pageshow', function (event) {
        if (event.persisted) applyStored();
    });
    window.addEventListener('storage', function (event) {
        if (event.key === browserPreferenceKey) applyStored();
    });
    function systemChange() { if (displayed === 'system') render('system'); }
    if (media.addEventListener) media.addEventListener('change', systemChange);
    else if (media.addListener) media.addListener(systemChange);
    document.addEventListener('DOMContentLoaded', function () {
        const inputs = Array.from(document.querySelectorAll('[data-theme-switch] input[type="radio"]'));
        if (!inputs.length) return;
        render(saved);
        const disable = value => inputs.forEach(input => { input.disabled = value; });
        let working = false;
        document.addEventListener('change', async function (event) {
            if (working || !inputs.includes(event.target)) return;
            const group = event.target.closest('[data-theme-switch]');
            const status = document.getElementById(group.dataset.status);
            const requested = event.target.value;
            if (!supported.includes(requested)) return;
            const hadFocus = group.contains(document.activeElement);
            working = true;
            disable(true);
            render(requested);
            clearSaveErrors();
            for (const control of document.querySelectorAll('[data-theme-switch]')) {
                const feedback = document.getElementById(control.dataset.status);
                if (feedback) feedback.textContent = '';
            }
            if (status) status.textContent = 'Saving appearance…';
            if (guestPreview) {
                saved = requested;
                root.dataset.bareproxPreference = requested;
                let persisted = false;
                try { localStorage.setItem(previewKey, requested); persisted = true; }
                catch (_) { /* Fall back to this tab if persistent storage is blocked. */ }
                try { sessionStorage.setItem(previewKey, requested); } catch (_) { /* In-memory fallback. */ }
                if (status) status.textContent = persisted
                    ? 'Appearance saved in this browser.'
                    : 'Appearance applied for this session; persistent browser storage is unavailable.';
                working = false;
                disable(false);
                return;
            }
            try {
                const form = document.getElementById(group.dataset.saveForm);
                const formToken = form?.querySelector('input[name="__RequestVerificationToken"]');
                if (!formToken) throw new Error('Antiforgery token missing');
                const body = new URLSearchParams();
                body.set('theme', requested);
                body.set('__RequestVerificationToken', formToken.value);
                const response = await fetch(form.action, {
                    method: 'POST', credentials: 'same-origin', redirect: 'manual',
                    headers: { 'Content-Type': 'application/x-www-form-urlencoded', 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest' },
                    body: body.toString()
                });
                if (response.type === 'opaqueredirect') throw new Error('Login redirect. Sign in again.');
                const contentType = response.headers.get('content-type') || '';
                if (!contentType.includes('application/json'))
                    throw new Error('HTTP ' + response.status + ': server returned non-JSON content (authentication, antiforgery or server error).');
                const result = await response.json();
                if (!response.ok || !result.ok || result.theme !== requested)
                    throw new Error((result && result.message) || ('HTTP ' + response.status + ': appearance was not saved.'));
                // Only the server-generated timestamp can establish ordering
                // against pages restored from an older HTTP response.
                const savedAt = result.savedAt;
                if (!Number.isSafeInteger(savedAt) || savedAt <= 0)
                    throw new Error('Server did not confirm when the appearance was saved.');
                if (savedAt >= lastAppliedAt) {
                    saved = requested;
                    root.dataset.bareproxPreference = requested;
                    remember(saved, savedAt);
                } else {
                    applyStored();
                }
                render(saved);
                if (status) status.textContent = 'Appearance saved.';
            } catch (error) {
                render(saved);
                const message = 'Could not save appearance: ' +
                    (error && error.message ? error.message : 'Network error') +
                    ' Previous preference restored.';
                if (status) status.textContent = message;
                showSaveError(group, message);
            } finally {
                working = false;
                disable(false);
                if (hadFocus && document.activeElement === document.body)
                    group.querySelector('input:checked')?.focus({ preventScroll: true });
            }
        });
    });
})();

