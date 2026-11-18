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
    const host = document.getElementById('clusterStatusLive');
    if (!host) return;
    let active = false;
    let request;
    async function refresh() {
        if (document.hidden || active || !host.isConnected) return;
        active = true;
        request = new AbortController();
        try {
            const response = await fetch(host.dataset.refreshUrl, {
                credentials: 'same-origin', cache: 'no-store', signal: request.signal
            });
            if (!response.ok) throw new Error('Cluster status unavailable');
            const html = await response.text();
            if (request.signal.aborted || !host.isConnected) return;
            if (html !== host.innerHTML) host.innerHTML = html;
        } catch {
            // Preserve the last confirmed state. A failed browser refresh is
            // not evidence that a Proxmox node went offline.
        } finally {
            request = null;
            active = false;
        }
    }
    const timer = setInterval(() => { void refresh(); }, 10000);
    document.addEventListener('visibilitychange', () => {
        if (document.hidden) request?.abort();
        else void refresh();
    });
    window.addEventListener('pagehide', () => {
        request?.abort();
        clearInterval(timer);
    }, { once: true });
})();
