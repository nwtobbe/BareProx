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

(() => {
    const viewer = document.getElementById('systemLogViewer');
    const table = document.getElementById('systemLogEntries');
    const status = document.getElementById('systemLogStatus');
    const toggle = document.getElementById('systemLogToggle');
    const search = document.getElementById('systemLogSearch');
    const filter = document.getElementById('systemLogFilter');
    const category = document.getElementById('systemLogCategory');
    const sourceFilter = document.getElementById('systemLogSource');
    if (!viewer || !table || !status || !toggle || !search || !filter || !category || !sourceFilter) return;

    const date = new Intl.DateTimeFormat(undefined, {
        dateStyle: 'short', timeStyle: 'medium', hourCycle: 'h23'
    });
    const styles = { Warning: 'text-warning', Error: 'text-danger', Fatal: 'text-danger' };
    let events = [];
    let instance = null;
    let cursor = 0;
    let timer = null;
    let pending = null;
    let paused = false;
    let expired = false;
    let reloadNeeded = true;
    let sources = [];

    function render() {
        const rows = document.createDocumentFragment();
        for (let index = events.length - 1; index >= 0; index--) {
            const entry = events[index];

            const row = document.createElement('tr');
            const time = row.insertCell();
            time.className = 'text-nowrap';
            time.textContent = date.format(new Date(entry.timestamp));
            const severity = row.insertCell();
            severity.className = styles[entry.level] || 'text-muted';
            severity.textContent = entry.level;
            const source = row.insertCell();
            source.className = 'small system-log-source';
            source.textContent = entry.source.split('.').at(-1);
            source.title = entry.source;
            const content = row.insertCell();
            const message = document.createElement('div');
            message.className = 'system-log-message font-monospace small';
            message.textContent = entry.message;
            content.append(message);
            rows.append(row);
        }
        if (!rows.childElementCount) {
            const cell = rows.appendChild(document.createElement('tr')).insertCell();
            cell.colSpan = 4;
            cell.className = 'text-muted';
            cell.textContent = category.value === 'HttpApi' && !['Verbose', 'Debug'].includes(filter.value)
                ? 'Choose Debug or All levels to see HTTP API calls.'
                : 'No matching entries in the live buffer.';
        }
        table.replaceChildren(rows);
    }

    function updateSources(names) {
        if (names.length === sources.length && names.every((name, i) => name === sources[i])) return;
        const selected = sourceFilter.value;
        sources = names;
        sourceFilter.replaceChildren(new Option('All services', ''));
        const groups = new Map();
        const available = selected && !names.includes(selected) ? [...names, selected] : names;
        function groupOf(name) {
            if (name.startsWith('BareProx.Services.')) {
                const parts = name.slice('BareProx.Services.'.length).split('.');
                return parts.length > 1 ? parts[0] : 'BareProx services';
            }
            if (name.startsWith('BareProx.Controllers.')) return 'Controllers';
            if (name.startsWith('BareProx.')) return 'BareProx';
            if (name.startsWith('Microsoft.')) return 'Microsoft';
            if (name.startsWith('System.')) return 'System';
            return 'Other';
        }
        for (const name of available) {
            const group = groupOf(name);
            if (!groups.has(group)) groups.set(group, []);
            groups.get(group).push(name);
        }
        for (const [label, members] of [...groups].sort(([a], [b]) => a.localeCompare(b))) {
            const group = document.createElement('optgroup');
            group.label = label;
            const counts = new Map();
            for (const name of members) {
                const short = name.split('.').at(-1);
                counts.set(short, (counts.get(short) || 0) + 1);
            }
            for (const name of [...members].sort((a, b) =>
                a.split('.').at(-1).localeCompare(b.split('.').at(-1)) || a.localeCompare(b))) {
                const short = name.split('.').at(-1);
                const option = new Option(counts.get(short) > 1
                    ? name.replace(/^BareProx\.Services\./, '').replace(/^BareProx\./, '')
                    : short, name);
                option.title = name;
                group.append(option);
            }
            sourceFilter.append(group);
        }
        sourceFilter.value = selected;
    }

    function schedule(delay) {
        clearTimeout(timer);
        if ((!paused || reloadNeeded) && !expired && !document.hidden && !pending)
            timer = setTimeout(refresh, delay);
    }

    async function refresh() {
        if ((paused && !reloadNeeded) || expired || document.hidden || pending) return;
        reloadNeeded = false;
        const request = new AbortController();
        pending = request;
        const url = new URL(viewer.dataset.liveUrl, location.href);
        if (instance) url.searchParams.set('instance', instance);
        url.searchParams.set('after', String(cursor));
        url.searchParams.set('minimumLevel', filter.value);
        if (sourceFilter.value) url.searchParams.set('source', sourceFilter.value);
        if (category.value) url.searchParams.set('category', category.value);
        if (search.value.trim()) url.searchParams.set('search', search.value.trim());
        let delay = 2000;

        try {
            const response = await fetch(url, {
                cache: 'no-store', credentials: 'same-origin', redirect: 'manual',
                headers: { Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest' },
                signal: AbortSignal.any([request.signal, AbortSignal.timeout(10000)])
            });
            if (request.signal.aborted) return;
            if (response.type === 'opaqueredirect' || response.status === 401 || response.status === 403) {
                expired = true;
                events = [];
                updateSources([]);
                render();
                toggle.disabled = true;
                status.textContent = 'Session ended or access changed. Reload to continue.';
                return;
            }
            if (!response.ok) throw new Error('System log request failed.');
            const batch = await response.json();
            if (request.signal.aborted) return;

            const wasReset = instance !== null && batch.reset;
            instance = batch.instance;
            cursor = batch.cursor;
            updateSources(batch.sources);
            if (batch.reset) events = [];
            if (batch.reset || batch.entries.length) {
                events = events.concat(batch.entries).slice(-1000);
                render();
            }
            delay = batch.hasMore ? 0 : 2000;
            if (paused)
                status.textContent = 'Paused';
            else if (wasReset)
                status.textContent = 'Live · earlier entries aged out or the application restarted';
            else if (!status.textContent.startsWith('Live ·'))
                status.textContent = 'Live';
        } catch (error) {
            if (!request.signal.aborted) {
                status.textContent = 'Connection interrupted. Retrying…';
                delay = 5000;
            }
        } finally {
            pending = null;
            schedule(request.signal.aborted ? 0 : delay);
        }
    }

    function changeFilters(delay = 0) {
        if (expired) return;
        events = [];
        instance = null;
        cursor = 0;
        reloadNeeded = true;
        pending?.abort();
        status.textContent = 'Loading matching entries…';
        schedule(delay);
    }

    search.addEventListener('input', () => changeFilters(250));
    filter.addEventListener('change', () => changeFilters());
    sourceFilter.addEventListener('change', () => changeFilters());
    category.addEventListener('change', () => {
        if (category.value === 'HttpApi' && !['Verbose', 'Debug'].includes(filter.value))
            filter.value = 'Debug';
        changeFilters();
    });
    toggle.addEventListener('click', () => {
        paused = !paused;
        toggle.textContent = paused ? 'Resume' : 'Pause';
        if (paused) {
            clearTimeout(timer);
            reloadNeeded = false;
            pending?.abort();
            status.textContent = 'Paused';
        } else {
            status.textContent = 'Connecting…';
            schedule(0);
        }
    });
    document.addEventListener('visibilitychange', () => {
        if (document.hidden) {
            clearTimeout(timer);
            pending?.abort();
        } else {
            schedule(0);
        }
    });
    window.addEventListener('pagehide', () => {
        clearTimeout(timer);
        pending?.abort();
    });
    window.addEventListener('pageshow', () => schedule(0));
    schedule(0);
})();
