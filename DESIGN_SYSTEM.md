# AgentWeb — Design System

Tre aspetti, stessi componenti:
- **Sito web**: guscio "Carbone" (sotto), in `AgentWeb.Shared/wwwroot/web.css`.
- **App MAUI (iPhone e Android)**: layout da telefono, in `AgentWeb/wwwroot/ios.css` (sezione in fondo).
- **Base comune** "Pastel Pop & Bubbly Bento": token e primitivi in `app.css`, descritti qui sotto. Il sito e l'app ne ridefiniscono i token.

## Sito web: guscio "Carbone"
Cornice quasi nera, superfici grafite, **giallo limone** come accento, dettagli in **monospace** (stato, handle, conteggi, orari). Raggi stretti: riquadri, non pillole (`--pill: 6px` sul sito). Tema scuro e chiaro, dal sistema o da Impostazioni → Aspetto.
- **Token** (scuro / chiaro): `--chrome` `#141414`/`#F5F4F0` (barra in alto e binario), `--sidebar` `#191919`/`#FAF9F6`, `--bg` `#1E1E1E`/`#FFFFFF`, `--border` `#7A7A7A`/`#848179` e `--chrome-border` `#707070`/`#807D75` (≥ 3:1 su tutte le superfici), `--highlight` `#F5C84B`/`#F2C230` con testo `--on-highlight` scuro, `--accent-2` azzurro per i non letti, `--link` per i link (nel chiaro il giallo è solo riempimento), `--focus` `#F5C84B`/`#8A6400`.
- **Barra in alto**: area di lavoro (quadrato giallo + nome), avanti/indietro, ricerca globale ⌘K al centro, attività (campanella), utente.
- **Binario**: sole icone (nome come `title` e testo per i lettori di schermo); voce attiva = tessera gialla con bordo scuro; impostazioni in fondo.
- **Elenco** (`.channels`): sezioni Canali e Messaggi diretti con titolo comprimibile, conteggio in monospace, "+" per un nuovo canale; voce attiva gialla.
- **Conversazione**: intestazione con glifo/avatar a riquadro, nome, meta in monospace e azioni a icone (Task, Memoria e file, Dettagli, tutta larghezza); stato vuoto "Ancora nessun messaggio"; compositore a riquadro (`.composer-box`) con il testo sopra e gli strumenti sotto (immagine, documento, "Come task", invia giallo quando attivo).
- **Pannello di dettaglio** (`.details`): intestazione con nome e handle, schede Dettagli · Task · Memoria (attiva gialla), card piatte (Notifiche, Agenti, Membri). Aperto in automatico da 1280px (`panel-auto`), con le icone si apre o chiude (`panel-open`/`panel-closed`); tra 768 e 1100px scorre sopra la conversazione, su telefono è un foglio a tutto schermo. `focus-mode` nasconde elenco e pannello.
- Regole del sito scritte in `web.css` con il prefisso `.shell` (vincono sul CSS isolato dei componenti); l'app MAUI non carica `web.css`.

## Base comune "Pastel Pop & Bubbly Bento"

Interfaccia luminosa, morbida e tutta arrotondata. Le fonti sono:
- **`AgentWeb.Shared/wwwroot/app.css`**: token e primitivi;
- **i file `.razor.css`** accanto a ogni componente: layout delle singole pagine, sempre costruito sui token.

Stack: Blazor (web e MAUI condividono `AgentWeb.Shared`), CSS vanilla con custom properties, Bootstrap 5 solo per griglia e utility. I colori e i raggi di Bootstrap sono rimappati sui token. Non c'è Tailwind.

## Regole d'oro
1. **Solo token**: niente colori esadecimali o raggi in px nei componenti. Si usa `var(--…)`.
2. **Niente angoli vivi**: nessun raggio tra 0 e 6 px. L'unica eccezione è la base delle barre dei grafici, piatta di proposito.
3. **Raggi concentrici**: un elemento annidato ha `R_interno = R_esterno − padding`. Esempi:
   - feed da 28px con 8px di padding → messaggi da 20px;
   - menu a discesa da 20px con `.35rem` di padding → opzioni da `calc(var(--radius) - .35rem)`.
4. **Testo mai `#000`**: si usa `--text` (Deep Grape Ink). Sui pastelli vivaci (limone, menta, cielo, rosa) il testo è `--on-pastel`.
5. **Movimento con la molla**: `--spring` per hover, pressione e comparse. `prefers-reduced-motion` lo spegne.

## Colori

| Token | Chiaro | Uso |
|---|---|---|
| `--bg` → `--bg-2` | `#FFFDF9` → `#F7F3FF` | Sfondo dell'app (gradiente Creamy Cloud → Lavender Mist) |
| `--surface` | `#FFFFFF` | Card, modali, pannelli |
| `--surface-2` | `#F3E8FF` | Lilac Frost: contenitori tinti, hover, squircle delle icone |
| `--surface-3` | `#E9D5FF` | Stato premuto o selezionato |
| `--mint-milk` / `--peach-cream` | `#ECFDF5` / `#FFF1F2` | Fondi di successo ed errore, tile bento |
| `--border` / `--border-strong` | `#866EA8` / `#6D5494` | Bordo "candito" (WCAG 2.2 SC 1.4.11: ≥ 3:1 su sfondo, card e lilla) |
| `--text` | `#1E1633` | Titoli e testo principale (17:1 sul crema) |
| `--muted` | `#645B7C` | Etichette secondarie (AA: ≥ 4.5:1 su tutte le superfici, senza riduzioni di `opacity`) |
| `--ink` / `--ink-hover` | `#9333EA` / `#7E22CE` | Primario Bubblegum Violet (testo bianco 5.4:1 / 7:1) |
| `--accent-2` | `#F472B6` | Pink Marshmallow |
| `--agent-a` / `--agent-b` | `#7E22CE` / `#BE185D` | Gradiente avatar agenti e marchio login (≥ 6:1 con testo bianco) |
| `--focus` | `#7C3AED` | Contorno di focus nativo (≥ 4.5:1 su `--bg`, `--surface`, `--chrome`) |
| `--peach` · `--mint` · `--lemon` · `--sky` | `#FF8A7A` · `#34D399` · `#FACC15` · `#38BDF8` | Accenti per riempimenti pastello e fasi (testo sempre `--on-pastel`, ≥ 4.5:1) |
| `--success` · `--danger` · `--warning` · `--info` | `#047857` · `#BE123C` · `#9A4506` · `#0369A1` | Testo, badge e pallini di stato: WCAG 2.2 AA (≥ 4.5:1) su bianco e sui fondi tinti |

**Tema scuro** ("uva notturna"): stessi token con valori scuri, attivo con `prefers-color-scheme: dark` o `data-theme="dark"`. Il primario diventa `#C084FC` (testo `#1E1633`), i bordi `#8E7EC0` / `#A99AD6` (≥ 3:1), il focus `#D8B4FE`. I badge `.badge.bg-warning` e `.badge.bg-info` usano testo chiaro (`--warning` / `--info`) su fondo scuro tinto.

**Regole WCAG 2.2 AA sui token**:
- Testo normale ≥ 4.5:1 (SC 1.4.3 / G18), testo grande ≥ 3:1 (G145). Non applicare riduzioni di `opacity` a testo secondario (`--muted`), segnaposto (`::placeholder`) o nodi saltati.
- Bordi dei controlli, icone SVG, pallini di stato, archi del grafo e indicatori di focus ≥ 3:1 (SC 1.4.11) su tutte le superfici adiacenti (`--bg`, `--surface`, `--surface-2`, `--chrome`).

**Colori degli stati dei task** (pallini `.sq`, ≥ 3:1 su `--surface` e `--surface-2`):

| Stato | Colore |
|---|---|
| Da fare | `--warning` |
| In corso | `--info` |
| Fatto | `--success` |
| Chiuso | `--muted` |
| Fallito | `--danger` |
| Backlog | solo contorno (`--muted`) |

## Raggi

| Token | Valore | Dove |
|---|---|---|
| `--pill` | 9999px | Pulsanti, badge, tab, ricerche, voci di navigazione, chip, select piccoli |
| `--radius-xl` | 32px | Modali e dialoghi, login, stato vuoto |
| `--radius-lg` | 28px | Card di layout e bento: sidebar, elenco canali, feed, toolbar, colonne kanban |
| `--radius` | 20px | Card annidate, messaggi, task, miniature, alert, menu a discesa |
| `--radius-sm` | 16px | Input e textarea, pannelli piccoli |
| `--r-xs` | 10px | Chip minimi: codice in riga, segmenti dei grafici |

## Elevazione

| Token | Uso |
|---|---|
| `--shadow-sm` | Elementi in riga: chip, pulsanti secondari, messaggi in card |
| `--shadow` | Card bento: `0 14px 32px -8px rgba(168,85,247,.14)` + `0 6px 16px -4px rgba(244,114,182,.10)` |
| `--shadow-lg` | Elementi sospesi: menu, drawer, dialoghi, barra di salvataggio |

## Tipografia
- **Font**: Plus Jakarta Sans, a peso variabile 200–800. È servito dall'app (`wwwroot/fonts`, licenza OFL), senza richieste a Google: funziona offline nell'app MAUI.
- **Titoli**: peso 750–800, `letter-spacing: -.02em`.
- **Corpo**: 16px, `line-height: 1.6`.
- **Codice**: `--mono`.

## Movimento
- `--spring: cubic-bezier(.34, 1.56, .64, 1)` per trasformazioni (rimbalzo); `--ease` per colori e ombre.
- **Hover**: `translateY(-2px)` su pulsanti e card, `translateX(3px)` sulle voci di elenco.
- **Pressione**: `scale(.95)`.
- **Tab attiva**: animazione `pill-in`.
- **Nuovi elementi**: `.fade-in`, che sale con la molla.
- **Focus (WCAG 2.2 SC 2.4.7, 1.4.11, G195, C40)**: indicatore a due colori con `outline: 2px solid var(--focus); outline-offset: 2px; box-shadow: 0 0 0 2px var(--bg);`. L'`outline` nativo segue `border-radius` in tutti i browser moderni e resta visibile in Windows Forced Colors mode (dove `box-shadow` viene rimosso). Non usare `outline: none` sui selettori `:focus-visible` (per input interni a contenitori `:focus-within`, usare `outline: 2px solid transparent` come fallback Forced-Colors-safe e applicare l'`outline` visibile al contenitore).

## Classi riutilizzabili

| Classe | Cosa |
|---|---|
| `.btn-primary`, `.btn-outline-*`, `.btn-icon` | Pulsanti a pillola con rimbalzo |
| `.card` | Card bento (28px, `--shadow`); dentro `.settings-body` diventa un pannello annidato (20px, senza ombra) |
| `.nav-tabs` | Controllo a segmenti a pillola |
| `.icon-pill` | Icona a tratto arrotondato dentro uno squircle lilla |
| `.badge.bg-*` | Badge pastello a pillola |
| `.avatar`, `.avatar-agent` | Avatar rotondi (gli agenti hanno il gradiente viola→rosa) |
| `.fade-in` | Comparsa con molla |

## Checklist per un nuovo componente
- [ ] Contenitore principale con `--radius-lg` e `--shadow`; ciò che sta dentro con il raggio concentrico.
- [ ] Interattivi a pillola, con `transition: transform .35s var(--spring)`, hover sollevato e `:active` con `scale(.95)`.
- [ ] Testo con `--text`/`--muted`; sui pastelli vivaci `--on-pastel`.
- [ ] Focus visibile: niente `outline: none` su `:focus-visible`, usa l'`outline` nativo a due colori (`--focus` + `--bg`) compatibile con Forced Colors.
- [ ] A 390px di larghezza nessuno scroll orizzontale.

## App per iPhone e Android (layout "nativo")
Su iPhone/iPad e Android l'app MAUI ha l'aspetto di un'app di messaggistica nativa; il sito usa il guscio "Carbone".
- **Quando**: `AppRoot` passa a cascata `NativeShell` (`AgentWeb.Shared/Services/NativeShell.cs`); con `UsesMobileLayout` (iOS o Android) le pagine condivise disegnano il markup da telefono. Lo script in `AgentWeb/wwwroot/index.html` mette `class="ios"` (e su Android anche `android`) su `<html>` prima del primo disegno.
- **Stile**: tutto in `AgentWeb/wwwroot/ios.css`, solo sotto `html.ios`. Ridefinisce i token: carbone caldo (`#231C16`) nel tema scuro, bianco nel chiaro, primario neutro (niente viola), bordi `#867E77`/`#6E665E` (chiaro) e `#8E8276`/`#A89C90` (scuro), badge non letti corallo `#C83E30` con testo `#FFFFFF` (≥ 5.1:1), focus `#3A322B` (chiaro) e `#F3EFEA` (scuro).
- **Struttura**: tab bar in basso (Canali, Messaggi, Attività, Task, Dibattito, Altro); elenco canali a tutto schermo; la conversazione copre lo schermo con barra in alto (indietro · nome · task · menu "…" con Cerca, Memoria e file, Dettagli e impostazioni), messaggi piatti con avatar squircle e compositore in basso (galleria, fotocamera, documento, "Come task", invia).
- **Task**: testata pesca a tutta larghezza (`--ios-band`) con titolo, conteggio e "+"; barra Miei/Tutti · cerca · "…" (ordinamento); filtri a pillola scorrevoli che si aprono come foglio in basso; elenco a sezioni "Assegnati a te", "Creati da te" (e "Altri" con Tutti) con righe `#id titolo` e sotto canale · assegnatario · stato · quando. Il dettaglio si apre come foglio dal basso. Niente board su iPhone.
- **Tastiera**: la conversazione segue `visualViewport` (`--vvh`/`--vvt`), così il compositore resta sopra la tastiera. Va verificato sul device.
