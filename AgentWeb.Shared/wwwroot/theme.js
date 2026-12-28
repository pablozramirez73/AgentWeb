// Tema e contrasto scelti in Impostazioni → Aspetto: salvati solo su questo dispositivo.
// Caricato in <head> senza defer, così la pagina non lampeggia col tema o contrasto sbagliato.
(() => {
    const key = "agentweb-theme";
    const contrastKey = "agentweb-contrast";
    const read = () => { try { return localStorage.getItem(key) || "system"; } catch { return "system"; } };
    const readContrast = () => {
        try {
            const v = localStorage.getItem(contrastKey);
            return v === "high" || v === "standard" ? v : "system";
        } catch { return "system"; }
    };
    const media = window.matchMedia("(prefers-color-scheme: dark)");
    const contrastMedia = window.matchMedia("(prefers-contrast: more)");
    // L'app Android ascolta il tema effettivo (scelta in Aspetto o sistema) per il colore delle icone di stato.
    let listener = null;
    const isDark = () => (document.documentElement.dataset.theme ?? (media.matches ? "dark" : "light")) === "dark";
    const notify = () => listener?.invokeMethodAsync("ThemeApplied", isDark()).catch(() => { });
    const apply = () => {
        const t = read();
        if (t === "system") delete document.documentElement.dataset.theme;
        else document.documentElement.dataset.theme = t;

        const c = readContrast();
        if (c === "high" || (c === "system" && contrastMedia.matches)) {
            document.documentElement.dataset.contrast = "high";
        } else if (c === "standard") {
            document.documentElement.dataset.contrast = "standard";
        } else {
            delete document.documentElement.dataset.contrast;
        }
        notify();
    };
    media.addEventListener?.("change", notify);
    contrastMedia.addEventListener?.("change", apply);
    window.agentwebTheme = {
        get: read,
        set: t => { try { t === "system" ? localStorage.removeItem(key) : localStorage.setItem(key, t); } catch { } apply(); },
        getContrast: readContrast,
        setContrast: c => { try { c === "system" ? localStorage.removeItem(contrastKey) : localStorage.setItem(contrastKey, c); } catch { } apply(); },
        watch: ref => { listener = ref; notify(); },
    };
    apply();
    // La navigazione "enhanced" di Blazor può riscrivere l'<html>: si riapplica dopo ogni pagina.
    window.addEventListener("load", () => window.Blazor?.addEventListener?.("enhancedload", apply));
})();
