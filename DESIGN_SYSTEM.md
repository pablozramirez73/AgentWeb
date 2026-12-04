# AgentWeb — Design System "Pastel Pop & Bubbly Bento"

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
| `--border` / `--border-strong` | `rgba(168,85,247,.14)` / `.30` | Bordo "candito" |
| `--text` | `#1E1633` | Titoli e testo principale (17:1 sul crema) |
| `--muted` | `#645B7C` | Etichette secondarie (AA: 6.2:1 sul crema, 5.3:1 sul lilla) |
| `--ink` / `--ink-hover` | `#9333EA` / `#7E22CE` | Primario Bubblegum Violet (testo bianco 5.4:1 / 7:1) |
| `--accent-2` | `#F472B6` | Pink Marshmallow |
| `--peach` · `--mint` · `--lemon` · `--sky` | `#FF8A7A` · `#34D399` · `#FACC15` · `#38BDF8` | Accenti per stati, grafici e badge (testo `--on-pastel`) |
| `--success` · `--danger` · `--warning` · `--info` | `#047857` · `#BE123C` · `#B45309` · `#0284C7` | Testo di stato: AA su bianco e sui fondi pastello |

**Tema scuro** ("uva notturna"): stessi token con valori scuri, attivo con `prefers-color-scheme: dark` o `data-theme="dark"`. Il primario diventa `#C084FC`, con testo `#1E1633`.

**Colori degli stati dei task** (pallini `.sq`):

| Stato | Colore |
|---|---|
| Da fare | pesca |
| In corso | cielo |
| Fatto | menta |
| Chiuso | lilla spento |
| Fallito | `--danger` |
| Backlog | solo contorno |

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
- **Focus**: anello morbido `box-shadow: 0 0 0 4px var(--focus)` (purple-400/40). Segue il raggio dell'elemento.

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
- [ ] Focus visibile (l'anello globale basta, se non lo togli).
- [ ] A 390px di larghezza nessuno scroll orizzontale.

## App per iPhone (layout "nativo")
Su iPhone/iPad l'app MAUI ha l'aspetto di un'app di messaggistica nativa; Android e sito restano come sopra.
- **Quando**: `AppRoot` passa a cascata `NativeShell` (`AgentWeb.Shared/Services/NativeShell.cs`); con `IsIos` le pagine condivise disegnano il markup iOS. Lo script in `AgentWeb/wwwroot/index.html` mette `class="ios"` su `<html>` prima del primo disegno.
- **Stile**: tutto in `AgentWeb/wwwroot/ios.css`, solo sotto `html.ios`. Ridefinisce i token: carbone caldo (`#231C16`) nel tema scuro, bianco nel chiaro, primario neutro (niente viola), badge corallo.
- **Struttura**: tab bar in basso (Canali, Messaggi, Attività, Task, Dibattito, Altro); elenco canali a tutto schermo; la conversazione copre lo schermo con barra in alto (indietro · nome · task · menu "…" con Cerca, Memoria e file, Dettagli e impostazioni), messaggi piatti con avatar squircle e compositore in basso (galleria, fotocamera, documento, "Come task", invia).
- **Task**: testata pesca a tutta larghezza (`--ios-band`) con titolo, conteggio e "+"; barra Miei/Tutti · cerca · "…" (ordinamento); filtri a pillola scorrevoli che si aprono come foglio in basso; elenco a sezioni "Assegnati a te", "Creati da te" (e "Altri" con Tutti) con righe `#id titolo` e sotto canale · assegnatario · stato · quando. Il dettaglio si apre come foglio dal basso. Niente board su iPhone.
- **Tastiera**: la conversazione segue `visualViewport` (`--vvh`/`--vvt`), così il compositore resta sopra la tastiera. Va verificato sul device.
