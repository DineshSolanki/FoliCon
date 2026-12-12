(() => {
    "use strict";

    const storeBase = new URL("https://raw.githubusercontent.com/DineshSolanki/FoliCon-Overlays/main/");
    const catalogs = [
        { section: "themes", path: "themes/catalog.json", type: "theme" },
        { section: "overlays", path: "catalog.json", type: "overlay" },
        { section: "connectors", path: "connectors/catalog.json", type: "connector" },
        { section: "icon-packs", path: "icon-packs/catalog.json", type: "icon-pack", key: "iconPacks", label: "icon packs" }
    ];
    const tabs = [...document.querySelectorAll('.store-nav [role="tab"]')];

    function selectTab(selected) {
        for (const tab of tabs) {
            const active = tab === selected;
            const panel = document.getElementById(tab.getAttribute("aria-controls"));
            tab.setAttribute("aria-selected", String(active));
            tab.tabIndex = active ? 0 : -1;
            panel.hidden = !active;
            panel.tabIndex = active ? 0 : -1;
        }
    }

    function syncTabWithLocation() {
        selectTab(tabs.find(tab => tab.hash === window.location.hash) || tabs[0]);
    }

    function activateTab(tab) {
        selectTab(tab);
        if (window.location.hash !== tab.hash) window.history.pushState(null, "", tab.hash);
    }

    for (const [index, tab] of tabs.entries()) {
        tab.addEventListener("click", event => {
            if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
            event.preventDefault();
            activateTab(tab);
        });
        tab.addEventListener("keydown", event => {
            const direction = { ArrowLeft: -1, ArrowRight: 1 }[event.key];
            if (direction) {
                event.preventDefault();
                tabs[(index + direction + tabs.length) % tabs.length].focus();
            } else if (event.key === "Home" || event.key === "End") {
                event.preventDefault();
                (event.key === "Home" ? tabs[0] : tabs.at(-1)).focus();
            } else if (event.key === " ") {
                event.preventDefault();
                activateTab(tab);
            }
        });
    }
    window.addEventListener("hashchange", syncTabWithLocation);
    syncTabWithLocation();

    function element(tag, className, text) {
        const node = document.createElement(tag);
        if (className) node.className = className;
        if (text) node.textContent = text;
        return node;
    }

    function readText(value) {
        return typeof value === "string" ? value.trim() : "";
    }

    function previewUrl(value) {
        if (!readText(value)) return null;
        try {
            const url = new URL(value, storeBase);
            return url.origin === storeBase.origin && url.pathname.startsWith(storeBase.pathname) ? url : null;
        } catch {
            return null;
        }
    }

    function createPreview(item, type, title) {
        const preview = previewUrl(item.previewUrl);
        const palette = type === "theme" ? item.palette : null;
        if (!preview && !palette) return null;

        const frame = element("div", "store-preview");
        if (palette) {
            const colors = {
                "--preview-bg": palette.background,
                "--preview-surface": palette.cardSurface,
                "--preview-primary": palette.primary,
                "--preview-accent": palette.accent
            };
            for (const [property, value] of Object.entries(colors)) {
                if (/^#[0-9a-f]{6}$/i.test(readText(value))) frame.style.setProperty(property, value);
            }
            const sample = element("div", "theme-sample");
            sample.setAttribute("aria-hidden", "true");
            frame.append(sample);
        }

        if (preview) {
            const image = new Image();
            image.alt = `${title} preview`;
            image.loading = "lazy";
            image.decoding = "async";
            image.addEventListener("load", () => {
                if (palette && image.naturalWidth > image.naturalHeight * 3) image.classList.add("is-banner");
                image.classList.add("is-ready");
            }, { once: true });
            image.addEventListener("error", () => {
                if (palette) image.remove();
                else frame.remove();
            }, { once: true });
            frame.append(image);
            image.src = preview.href;
        }
        return frame;
    }

    function iconPackRepository(item) {
        const repository = readText(item.source?.repository);
        return /^[a-z\d][\w.-]*\/[a-z\d][\w.-]*$/i.test(repository) ? repository : "";
    }

    function createIconPackPreview(item, snapshot) {
        const repository = iconPackRepository(item);
        const directory = readText(item.source?.directory);
        if (!repository || !directory || !/^[a-f\d]{40}$/i.test(snapshot?.revision || "") ||
            !Array.isArray(snapshot.icons)) return null;

        const icons = snapshot.icons.filter(icon => {
            const path = readText(icon?.path);
            return path.startsWith(directory + "/") &&
                path.split("/").every(segment => /^[\w.-]+$/.test(segment) && segment !== "." && segment !== "..") &&
                /\.svg$/i.test(path);
        });
        if (!icons.length) return null;

        const frame = element("div", "store-icon-pack-preview");
        const examples = new Set([icons[0], icons[Math.floor(icons.length / 2)], icons.at(-1)]);
        for (const icon of examples) {
            const image = new Image(88, 88);
            image.alt = readText(icon.name) || "Folder icon preview";
            image.loading = "lazy";
            image.decoding = "async";
            image.referrerPolicy = "no-referrer";
            image.addEventListener("error", () => {
                image.remove();
                if (!frame.childElementCount) frame.remove();
            }, { once: true });
            frame.append(image);
            const path = readText(icon.path).split("/").map(encodeURIComponent).join("/");
            image.src = `https://raw.githubusercontent.com/${repository}/${snapshot.revision}/${path}`;
        }
        return frame;
    }

    function createCard(item, type, snapshot) {
        const title = readText(item.displayName) || readText(item.name) || item.id;
        const card = element("article", `store-card store-card--${type}`);
        const isIconPack = type === "icon-pack";
        const preview = isIconPack ? createIconPackPreview(item, snapshot) : createPreview(item, type, title);
        if (preview) card.append(preview);
        const body = element("div", "store-card-body");
        body.append(element("h3", "", title));
        const version = readText(item.version || item.overlayVersion);
        const meta = [readText(item.author), version && `v${version}`, isIconPack && readText(item.license)]
            .filter(Boolean).join(" · ");
        if (meta) body.append(element("p", "store-meta", meta));
        if (readText(item.description)) body.append(element("p", "store-description", item.description));
        if (Array.isArray(item.mediaKinds) && item.mediaKinds.length) {
            const list = element("ul", "store-kinds");
            for (const kind of item.mediaKinds.map(readText).filter(Boolean)) {
                list.append(element("li", "", kind.replaceAll("-", " ")));
            }
            body.append(list);
        }

        const action = element("div", "store-card-action");
        if (isIconPack) {
            const repository = iconPackRepository(item);
            const count = Array.isArray(snapshot?.icons) ? snapshot.icons.length : 0;
            if (count) action.append(element("p", "store-meta", `${count} ${count === 1 ? "icon" : "icons"}`));
            if (repository) {
                const source = element("a", "store-install", "Browse icons on GitHub");
                source.href = `https://github.com/${repository}`;
                action.append(source);
            }
            body.append(action);
            card.append(body);
            return card;
        }
        const minimum = readText(item.minimumAppVersion || item.minAppVersion);
        if (minimum) action.append(element("p", "store-meta", `Requires FoliCon ${minimum} or later`));
        const install = element("a", "store-install", "Install in FoliCon");
        install.setAttribute("aria-label", `Install in FoliCon: ${title}`);
        install.href = `folicon://${type}/install?id=${encodeURIComponent(item.id)}`;
        const arrow = element("span", "", "↗");
        arrow.setAttribute("aria-hidden", "true");
        install.append(arrow);
        action.append(install);
        body.append(action);
        card.append(body);
        return card;
    }

    async function loadCatalog(catalog, section, refresh = false) {
        const status = section.querySelector(".store-status");
        const grid = section.querySelector(".store-grid");
        const button = section.querySelector(".store-refresh");
        const count = document.querySelector(`[data-count="${catalog.section}"]`);
        const label = catalog.label || catalog.section;
        if (button.hasAttribute("aria-disabled")) return;

        button.setAttribute("aria-disabled", "true");
        status.textContent = `${refresh ? "Refreshing" : "Loading"} ${label}…`;
        try {
            const response = await fetch(new URL(catalog.path, storeBase), {
                cache: refresh ? "reload" : "default",
                signal: AbortSignal.timeout(15000)
            });
            if (!response.ok) throw new Error(`Catalog returned ${response.status}`);
            const data = await response.json();
            const entries = data[catalog.key || catalog.section];
            if (!Array.isArray(entries)) throw new Error("Invalid catalog");

            const valid = entries.filter(entry => typeof entry?.id === "string" && /^[a-z0-9_-]+$/i.test(entry.id));
            if (entries.length && !valid.length) throw new Error("Catalog contains no valid entries");
            const snapshots = catalog.type === "icon-pack" && Array.isArray(data.index)
                ? new Map(data.index.map(snapshot => [snapshot?.pack?.id, snapshot])) : new Map();
            grid.replaceChildren(...valid.map(item => createCard(item, catalog.type, snapshots.get(item.id))));
            count.textContent = valid.length;
            count.hidden = false;
            if (!valid.length) {
                status.textContent = `No ${label} are available yet.`;
            } else {
                status.textContent = refresh ? "Catalog refreshed." : "";
            }
        } catch {
            const action = refresh ? "refresh" : "load";
            const cached = grid.childElementCount ? " Showing the last loaded results." : "";
            status.textContent = `Could not ${action} ${label}.${cached}`;
        } finally {
            button.removeAttribute("aria-disabled");
        }
    }

    for (const catalog of catalogs) {
        const section = document.getElementById(catalog.section);
        const button = section.querySelector(".store-refresh");
        button.hidden = false;
        button.addEventListener("click", () => loadCatalog(catalog, section, true));
        loadCatalog(catalog, section);
    }
})();
