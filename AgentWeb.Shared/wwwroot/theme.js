// Tema scelto in Impostazioni → Aspetto: "system" (default), "light" o "dark", salvato solo su questo dispositivo.
// Caricato in <head> senza defer, così la pagina non lampeggia col tema sbagliato.
(() => {
    const key = "agentweb-theme";
    const read = () => { try { return localStorage.getItem(key) || "system"; } catch { return "system"; } };
    const media = window.matchMedia("(prefers-color-scheme: dark)");
    // L'app Android ascolta il tema effettivo (scelta in Aspetto o sistema) per il colore delle icone di stato.
    let listener = null;
    const isDark = () => (document.documentElement.dataset.theme ?? (media.matches ? "dark" : "light")) === "dark";
    const notify = () => listener?.invokeMethodAsync("ThemeApplied", isDark()).catch(() => { });
    const apply = () => {
        const t = read();
        if (t === "system") delete document.documentElement.dataset.theme;
        else document.documentElement.dataset.theme = t;
        notify();
    };
    media.addEventListener?.("change", notify);
    window.agentwebTheme = {
        get: read,
        set: t => { try { t === "system" ? localStorage.removeItem(key) : localStorage.setItem(key, t); } catch { } apply(); },
        watch: ref => { listener = ref; notify(); },
    };
    apply();
    // La navigazione "enhanced" di Blazor può riscrivere l'<html>: si riapplica dopo ogni pagina.
    window.addEventListener("load", () => window.Blazor?.addEventListener?.("enhancedload", apply));
})();
