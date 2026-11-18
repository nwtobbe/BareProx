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
    'use strict';
    for (const row of document.querySelectorAll('[data-template-row]')) {
        row.addEventListener('click', event => {
            if (event.defaultPrevented || event.button !== 0 || event.target.closest('a, button, input, select, textarea, label')) return;
            if (window.getSelection()?.toString()) return;
            const link = row.querySelector('a[data-template-edit]');
            if (link) window.location.assign(link.href);
        });
    }
    for (const form of document.querySelectorAll('[data-template-delete]')) {
        form.addEventListener('submit', event => {
            if (form.dataset.submitting === 'true') { event.preventDefault(); return; }
            const name = form.dataset.templateName || 'this template';
            if (!window.confirm('Delete "' + name + '" and all its saved versions and credentials? Queued migrations keep their saved settings.')) {
                event.preventDefault(); return;
            }
            form.dataset.submitting = 'true';
            form.querySelector('button[type="submit"]').disabled = true;
        });
    }
})();
