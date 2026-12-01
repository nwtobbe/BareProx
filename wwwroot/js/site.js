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

// Please see documentation at https://learn.microsoft.com/aspnet/core/client-side/bundling-and-minification
// for details on configuring this project to bundle and minify static web assets.

(() => {
    const navigationLinks = document.querySelectorAll('[data-cleanup-navigation]');
    if (navigationLinks.length === 0) return;

    let openingCleanup = false;
    document.addEventListener('click', event => {
        const link = event.target.closest('a[data-cleanup-navigation]');
        if (!link || event.defaultPrevented || event.button !== 0 ||
            event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;

        if (openingCleanup) {
            event.preventDefault();
            return;
        }

        openingCleanup = true;
        for (const item of navigationLinks) item.setAttribute('aria-disabled', 'true');
    });

    window.addEventListener('pageshow', () => {
        openingCleanup = false;
        for (const item of navigationLinks) item.removeAttribute('aria-disabled');
    });
})();


// Opt-in unsaved settings and long-running browser operations.
(() => {
    const dirty = new Set(), busy = new Set();
    const baselines = new WeakMap();
    function warn(event) {
        if (!dirty.size && !busy.size) return;
        event.preventDefault();
        event.returnValue = '';
    }
    function sync() {
        window.removeEventListener('beforeunload', warn);
        if (dirty.size || busy.size) window.addEventListener('beforeunload', warn);
    }
    function owner(node) { return node?.closest?.('[data-dirty-guard]'); }
    // Value comparison is opt-in for stable forms. Dynamic editors and explicit
    // mark() calls retain the existing conservative dirty protection.
    function snapshot(root) {
        return JSON.stringify(Array.from(root.querySelectorAll('input, select, textarea'))
            .filter(control => !control.matches('[data-dirty-ignore], input[type="hidden"], input[type="button"], input[type="submit"], input[type="reset"], input[type="image"]'))
            .map(control => [control.id, control.name, control.type,
                control.type === 'checkbox' || control.type === 'radio' ? control.checked :
                control instanceof HTMLSelectElement ? Array.from(control.selectedOptions, option => option.value) :
                control.type === 'file' ? Array.from(control.files || [], file => [file.name, file.size, file.lastModified]) :
                control.value]));
    }
    window.BareProxDirtyGuard = {
        mark(node) { const root = owner(node); if (root) { dirty.add(root); sync(); } },
        clear(node) { const root = owner(node); if (root) { dirty.delete(root); baselines.delete(root); sync(); } },
        reset(node) {
            const root = owner(node);
            if (!root) return;
            dirty.delete(root);
            if (root.hasAttribute('data-dirty-compare')) baselines.set(root, snapshot(root));
            sync();
        },
        isDirty(node) { return dirty.has(owner(node)); },
        setBusy(key, active) { if (active) busy.add(key); else busy.delete(key); sync(); }
    };
    for (const type of ['input', 'change']) document.addEventListener(type, event => {
        if (!event.isTrusted || event.target.matches('[data-dirty-ignore]')) return;
        const root = owner(event.target);
        if (!root) return;
        // Password managers and browser form restoration can emit trusted
        // changes in inactive settings panes and closed modals. Never arm a
        // new warning from those events; retain any existing dirty state.
        if (root.closest('.pane[data-pane]:not(.active), .modal:not(.show), [hidden], .d-none')) return;
        if (baselines.has(root) && snapshot(root) === baselines.get(root)) dirty.delete(root);
        else dirty.add(root);
        sync();
    });
    window.addEventListener('submit', event => {
        // Form-level validation and AJAX handlers execute before this listener.
        // Fetch-based editors explicitly clear only on a successful response.
        if (!event.defaultPrevented && event.target.matches('form[data-dirty-guard]'))
            window.BareProxDirtyGuard.clear(event.target);
    });
})();


// Native POST forms: lock on an accepted submit, but let the browser
// serialize its successful controls (including a named submitter) first.
(() => {
    const locked = new Map();
    const eligible = form => form instanceof HTMLFormElement &&
        form.method.toLowerCase() === 'post' && !form.hasAttribute('data-allow-resubmit');
    function release(form) {
        const state = locked.get(form);
        if (!state) return;
        clearTimeout(state.timer);
        for (const [button, wasDisabled] of state.buttons)
            if (button.isConnected) button.disabled = wasDisabled;
        locked.delete(form);
    }
    window.addEventListener('submit', event => {
        if (eligible(event.target) && locked.has(event.target)) {
            event.preventDefault();
            event.stopImmediatePropagation();
        }
    }, true);
    window.addEventListener('submit', event => {
        const form = event.target;
        if (!eligible(form) || event.defaultPrevented || locked.has(form)) return;
        // Client validation fires before this event, or cancels it. AJAX
        // submit handlers that preventDefault keep their own lifecycle.
        const buttons = Array.from(form.elements)
            .filter(control => ['submit', 'image'].includes(control.type))
            .map(control => [control, control.disabled]);
        const state = { buttons, timer: null };
        locked.set(form, state);
        state.timer = setTimeout(() => {
            if (event.defaultPrevented) { release(form); return; }
            for (const [button] of buttons) button.disabled = true;
        }, 0);
    });
    window.addEventListener('pageshow', () => {
        for (const form of Array.from(locked.keys())) release(form);
    });
})();
