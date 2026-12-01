// Handle navigation menu toggle
const navScrollable = document.getElementById("nav-scrollable");
const navToggler = document.querySelector(".navbar-toggler");

if (navScrollable && navToggler) {
    navScrollable.addEventListener("click", function() {
        navToggler.click();
    });
}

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
