// Menu a tendina su telefono, solo nel guscio statico del sito (data-static): nell'app interattiva lo gestisce Blazor.
// Delegazione sul documento: regge ai ridisegni della navigazione avanzata, che sostituiscono gli elementi.
document.addEventListener("click", e => {
    const toggler = document.querySelector(".navbar-toggler[data-static]");
    if (!toggler) return;
    if (toggler.contains(e.target)) {
        toggler.setAttribute("aria-expanded", toggler.getAttribute("aria-expanded") === "true" ? "false" : "true");
    } else if (e.target.closest("#nav-scrollable a")) {
        toggler.setAttribute("aria-expanded", "false");
    }
});

// ⌘K / Ctrl+K: porta il cursore nella ricerca globale della barra in alto (se visibile).
document.addEventListener("keydown", e => {
    if ((e.metaKey || e.ctrlKey) && !e.altKey && e.key.toLowerCase() === "k") {
        const search = document.getElementById("global-search");
        if (search && search.offsetParent !== null) {
            e.preventDefault();
            search.focus();
            search.select();
        }
    }
});

// La scorciatoia è ⌘K solo sui sistemi Apple; altrove l'etichetta dice Ctrl K.
// Si riapplica dopo la navigazione avanzata, che riporta il markup a quello del server.
const isApple = /mac|iphone|ipad/i.test(navigator.userAgentData?.platform ?? navigator.platform ?? "");
function shortcutLabel() {
    if (!isApple) document.querySelectorAll(".top-search-key").forEach(k => k.textContent = "Ctrl K");
}
shortcutLabel();
window.Blazor?.addEventListener?.("enhancedload", shortcutLabel);
