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
    "use strict";

    document.addEventListener("DOMContentLoaded", () => {
        const table = document.getElementById("backupSchedulesRows");
        const search = document.getElementById("backupScheduleSearch");
        const filters = Array.from(document.querySelectorAll("[data-schedule-filter]"));
        const visibleCount = document.getElementById("backupSchedulesVisible");
        const emptyMatches = document.getElementById("backupScheduleNoMatches");
        let selectedFilter = "all";

        // Popper's fixed strategy lets dropdown menus escape the table's
        // horizontal scroll box; the viewport-based flip keeps last-row
        // actions readable when there is no space below.
        if (window.bootstrap?.Dropdown) {
            document.querySelectorAll(".backup-dashboard-more").forEach(toggle => {
                bootstrap.Dropdown.getOrCreateInstance(toggle, {
                    popperConfig: config => ({
                        ...config,
                        strategy: "fixed",
                        modifiers: [
                            ...(config.modifiers || []),
                            {name: "flip", options: {boundary: "viewport"}},
                            {name: "preventOverflow", options: {boundary: "viewport"}}
                        ]
                    })
                });
            });
        }

        function updateTable() {
            if (!table) return;
            const needle = (search?.value || "").trim().toLocaleLowerCase();
            let shown = 0;
            for (const row of table.querySelectorAll(".backup-dashboard-row")) {
                const state = row.dataset.scheduleState;
                const attention = row.dataset.scheduleAttention === "true";
                const matchesFilter = selectedFilter === "all" ||
                    (selectedFilter === "active" && state === "active") ||
                    (selectedFilter === "paused" && state === "paused") ||
                    (selectedFilter === "attention" && attention);
                const matchesText = !needle || row.textContent.toLocaleLowerCase().includes(needle);
                const visible = matchesFilter && matchesText;
                row.classList.toggle("d-none", !visible);
                if (visible) shown++;
            }
            if (visibleCount) visibleCount.textContent = String(shown);
            emptyMatches?.classList.toggle("d-none", shown !== 0);
        }

        filters.forEach(button => button.addEventListener("click", () => {
            selectedFilter = button.dataset.scheduleFilter || "all";
            filters.forEach(option => {
                const active = option === button;
                option.classList.toggle("active", active);
                option.setAttribute("aria-pressed", String(active));
            });
            updateTable();
        }));
        search?.addEventListener("input", updateTable);

        // A single Bootstrap modal replaces browser-native delete confirmations.
        // Never insert schedule names as HTML.
        const modal = document.getElementById("deleteBackupScheduleModal");
        modal?.addEventListener("show.bs.modal", event => {
            const trigger = event.relatedTarget;
            if (!trigger?.matches(".backup-dashboard-delete")) return;
            const title = document.getElementById("deleteBackupScheduleTitle");
            const scheduleId = document.getElementById("deleteBackupScheduleId");
            if (title) title.textContent = "Delete “" + (trigger.dataset.scheduleName || "schedule") + "”?";
            if (scheduleId) scheduleId.value = trigger.dataset.scheduleId || "";
        });

        updateTable();
    });
})();
