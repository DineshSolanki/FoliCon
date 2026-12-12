(() => {
    "use strict";

    const examples = document.getElementById("folder-examples");
    const controls = document.querySelector(".home-carousel-controls");
    const position = controls.querySelector("[data-example-position]");
    const total = examples.children.length;
    let active = 0;

    function updatePosition() {
        const index = Math.round(examples.scrollLeft / examples.clientWidth);
        if (index !== active) {
            active = index;
            position.textContent = `${active + 1} of ${total}`;
        }
    }

    function goTo(index) {
        const target = (index + total) % total;
        examples.scrollLeft = target * examples.clientWidth;
        updatePosition();
    }

    controls.querySelector("[data-previous-example]").addEventListener("click", () => goTo(active - 1));
    controls.querySelector("[data-next-example]").addEventListener("click", () => goTo(active + 1));
    examples.addEventListener("scroll", updatePosition, { passive: true });
    examples.addEventListener("keydown", event => {
        const targets = { ArrowLeft: active - 1, ArrowRight: active + 1, Home: 0, End: total - 1 };
        if (!Object.hasOwn(targets, event.key)) return;
        event.preventDefault();
        goTo(targets[event.key]);
    });
    controls.hidden = false;
    updatePosition();

    const range = document.querySelector(".home-compare-range");
    const stage = range.parentElement;
    function updateComparison() {
        const before = range.valueAsNumber;
        stage.style.setProperty("--compare-position", `${before}%`);
        range.setAttribute("aria-valuetext", `${before}% before, ${100 - before}% after`);
    }

    range.addEventListener("input", updateComparison);
    range.hidden = false;
    updateComparison();
})();
