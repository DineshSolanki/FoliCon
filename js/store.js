(() => {
    "use strict";

    const storeBase = new URL("https://raw.githubusercontent.com/DineshSolanki/FoliCon-Overlays/main/");
    const catalogs = [
        { section: "themes", path: "themes/catalog.json", type: "theme" },
        { section: "overlays", path: "catalog.json", type: "overlay" },
        { section: "connectors", path: "connectors/catalog.json", type: "connector" }
    ];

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

    function createCard(item, type) {
        const title = readText(item.displayName) || readText(item.name) || item.id;
        const card = element("article", "store-card");
        const preview = previewUrl(item.previewUrl);
        if (preview) {
            const image = new Image();
            image.alt = `${title} preview`;
            image.loading = "lazy";
            image.decoding = "async";
            image.addEventListener("error", () => image.remove(), { once: true });
            image.src = preview.href;
            card.append(image);
        }

        const body = element("div", "store-card-body");
        body.append(element("h3", "", title));
        const version = readText(item.version || item.overlayVersion);
        const meta = [readText(item.author), version && `v${version}`].filter(Boolean).join(" · ");
        if (meta) body.append(element("p", "store-meta", meta));
        if (readText(item.description)) body.append(element("p", "", item.description));
        if (Array.isArray(item.mediaKinds)) {
            const kinds = item.mediaKinds.map(readText).filter(Boolean).map(kind => kind.replaceAll("-", " "));
            if (kinds.length) body.append(element("p", "store-kinds", kinds.join(" · ")));
        }

        const action = element("div", "store-card-action");
        const minimum = readText(item.minimumAppVersion || item.minAppVersion);
        if (minimum) action.append(element("p", "store-meta", `Requires FoliCon ${minimum} or later`));
        const install = element("a", "store-install", "Install in FoliCon");
        install.setAttribute("aria-label", `Install in FoliCon: ${title}`);
        install.href = `folicon://${type}/install?id=${encodeURIComponent(item.id)}`;
        action.append(install);
        body.append(action);
        card.append(body);
        return card;
    }

    async function loadCatalog(catalog, section) {
        const status = section.querySelector(".store-status");
        const grid = section.querySelector(".store-grid");
        const retry = section.querySelector(".store-retry");
        status.textContent = `Loading ${catalog.section}…`;
        retry.hidden = true;
        try {
            const response = await fetch(new URL(catalog.path, storeBase), { signal: AbortSignal.timeout(15000) });
            if (!response.ok) throw new Error(`Catalog returned ${response.status}`);
            const entries = (await response.json())[catalog.section];
            if (!Array.isArray(entries)) throw new Error("Invalid catalog");

            const valid = entries.filter(entry => typeof entry?.id === "string" && /^[a-z0-9_-]+$/i.test(entry.id));
            if (entries.length && !valid.length) throw new Error("Catalog contains no valid entries");
            grid.replaceChildren(...valid.map(item => createCard(item, catalog.type)));
            status.textContent = valid.length ? "" : `No ${catalog.section} are available yet.`;
        } catch {
            status.textContent = `Could not load ${catalog.section}.`;
            retry.hidden = false;
        }
    }

    for (const catalog of catalogs) {
        const section = document.getElementById(catalog.section);
        section.querySelector(".store-retry").addEventListener("click", () => loadCatalog(catalog, section));
        loadCatalog(catalog, section);
    }
})();
