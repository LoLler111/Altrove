# Protocollo Altrove (v1)

Un **trasmettitore** (l'app Windows, più avanti anche l'app Android) manda lo schermo a un **ricevitore**
(l'APK Android su tablet, telefono o Fire TV; più avanti il ricevitore web per Chromecast e LG).

Il protocollo è lo stesso in tutti i casi; cambia solo chi apre la connessione:

| Ricevitore | Chi ascolta | Chi si collega |
|---|---|---|
| APK Android (fase 1) | il ricevitore, porta TCP **47800** | il trasmettitore |
| Ricevitore web (fase 3) | il trasmettitore (il browser non può ascoltare) | il ricevitore |

Una volta aperta la connessione WebSocket i messaggi sono identici: testo JSON per il controllo,
binario per il video.

Ogni connessione è un trasmettitore e un ricevitore. Dalla 0.8 il trasmettitore Windows può trasmettere a più ricevitori
insieme (per esempio due tablet come due monitor estesi): sono connessioni indipendenti, ognuna con i suoi messaggi.

## Scoperta

Il ricevitore si annuncia in mDNS/DNS-SD come servizio **`_altrove._tcp`** sulla sua porta.
Il record TXT contiene:

| Chiave | Esempio | Significato |
|---|---|---|
| `id` | `5b0c…` | identificativo stabile del dispositivo |
| `name` | `Tab A` | nome da mostrare |
| `protocol` | `1` | versione del protocollo |

Il trasmettitore Windows interroga `_altrove._tcp.local` da una porta qualsiasi (non la 5353),
così i ricevitori rispondono direttamente a lui ("legacy unicast", RFC 6762 §6.7).
La stessa domanda va sia al gruppo multicast sia, ogni 30 s, direttamente alla porta 5353 di ogni altro
indirizzo della rete locale (reti private, al massimo la /24 del PC): molti router scartano il multicast tra
due dispositivi Wi-Fi ma non il traffico normale, e Android risponde anche a una domanda diretta. Chi ha
risposto viene poi interrogato direttamente a ogni giro (3 s), così resta nell'elenco. Il ricevitore non deve
fare niente di nuovo: basta l'annuncio mDNS di sempre.
Se la scoperta non funziona si può sempre scrivere l'indirizzo a mano: `192.168.1.20` o `192.168.1.20:47800`.

## Connessione

`ws://<ricevitore>:47800/` — nessun percorso particolare.

Il ricevitore accetta un trasmettitore alla volta: se ne arriva un secondo mentre uno sta già
trasmettendo, il nuovo prende il posto del vecchio (che riceve `bye` con `reason: "replaced"`).
Dalla 0.5 il nuovo prende il posto del vecchio solo dopo il suo `hello` e, se il ricevitore chiede l'abbinamento,
solo dopo `paired`: fino ad allora il ricevitore gli risponde solo a `hello`, `pair` e `ping`.

Il trasmettitore considera persa la connessione anche quando per 8 s non arriva niente dal ricevitore (che
risponde a un `ping` ogni secondo): un Wi-Fi che cade lascia il socket aperto per minuti.
Se la connessione si perde, o il ricevitore se ne va con `bye` e `reason: "away"`, il trasmettitore Windows
riprova da solo per 2 minuti con le stesse scelte (il monitor virtuale di Estendi resta attaccato).

## Messaggi di controllo (testo JSON)

Ogni messaggio ha un campo `type`. I campi sconosciuti vanno ignorati, così le versioni future
possono aggiungerne senza rompere le vecchie.

### `hello` — entrambi, appena aperta la connessione
```json
{ "type": "hello", "protocol": 1, "role": "sender", "id": "…", "name": "PC-FISSO", "app": "0.1.0" }
```
Il ricevitore risponde con il suo `hello`, che dice anche cosa sa mostrare:
```json
{ "type": "hello", "protocol": 1, "role": "receiver", "id": "…", "name": "Tab A", "app": "0.1.0",
  "display": { "width": 1920, "height": 1200, "refreshRate": 60 },
  "codecs": ["h264"], "maxWidth": 1920, "maxHeight": 1080, "audioCodecs": ["opus", "pcm"] }
```
- `display`: risoluzione dello schermo del ricevitore, in pixel reali; `refreshRate` (dalla 0.8.2) è la frequenza più alta
  a cui lo schermo può andare a quella risoluzione, non quella del momento (i telefoni a frequenza variabile da fermi dicono 60).
  Il trasmettitore non offre fps oltre questa frequenza.
- `maxWidth` / `maxHeight`: il flusso più grande che il decoder regge (in orizzontale).
- `codecs`: i formati video che il ricevitore sa decodificare: `h264` sempre, `hevc` (H.265, dalla 0.8) se ha un decoder
  hardware per HEVC.
- `audioCodecs` (dalla 0.4): i formati audio che il ricevitore sa riprodurre; senza, niente audio.

Se `protocol` dell'altro è diverso dal proprio, si chiude con `bye` e `reason: "protocol"`.

#### Funzioni facoltative (`features`)
Nel proprio `hello` ciascun lato può elencare le funzioni facoltative che gestisce:
```json
{ "type": "hello", "protocol": 1, "role": "sender", "id": "…", "name": "PC-FISSO", "app": "0.2.0",
  "features": ["touch", "configure"] }
```
| Funzione | Chi la annuncia | Cosa vuol dire |
|---|---|---|
| `touch` | trasmettitore | accetta i messaggi `touch`: il ricevitore può comandare il PC con il tocco |
| `configure` | trasmettitore | manda `settings` e accetta `configure`: il ricevitore può cambiare modalità e qualità |
| `mouse` | trasmettitore | accetta i messaggi `mouse`: il ricevitore fa da trackpad (dalla 0.3) |
| `scale` | trasmettitore | in `extend` il ricevitore può scegliere la scala (DPI) dello schermo virtuale (dalla 0.3) |
| `audio` | trasmettitore | manda l'audio del PC (se il ricevitore ha `audioCodecs`) e accetta `configure` con `audio` (dalla 0.4) |
| `mic` | trasmettitore | accetta la voce del microfono del ricevitore e la presenta a Windows come «Microfono Altrove» (dalla 0.4) |
| `pairing` | ricevitore | prima di tutto il resto il trasmettitore deve abbinarsi (`pair` → `paired`, vedi sotto) (dalla 0.5) |
| `pairing` | trasmettitore | sa abbinarsi; un ricevitore che chiede l'abbinamento chiude con `bye` `update` chi non lo annuncia (dalla 0.5) |
| `keyboard` | trasmettitore | accetta i messaggi `key`: il ricevitore scrive sul PC (dalla 0.5) |
| `textInput` | ricevitore | accetta i messaggi `textInput`: apre la sua tastiera quando un tocco sul PC finisce in un campo di testo (dalla 0.6) |
| `cursor` | ricevitore | disegna da sé il puntatore del PC, dai messaggi `cursor` e dalle forme (binario tipo 4) (dalla 0.8) |

Un messaggio facoltativo si manda solo se l'altro lato ha annunciato la funzione. Chi non manda
`features` (le versioni 0.1) non ne gestisce nessuna. Le funzioni nuove non cambiano `protocol`.

### Abbinamento: `pair` / `pinRequired` / `paired` (funzione `pairing`, dalla 0.5)
Se l'`hello` del ricevitore ha `pairing`, il trasmettitore manda subito, prima di `start`:
```json
{ "type": "pair", "token": "9f2c…" }
```
con il `token` di un abbinamento precedente con quel ricevitore (chiave: l'`id` del suo `hello`), oppure senza
`token` la prima volta. Il ricevitore risponde:
```json
{ "type": "paired", "token": "9f2c…" }
{ "type": "pinRequired", "wrong": false }
```
- `paired`: il trasmettitore è ammesso; tiene `token` per le prossime volte (32 cifre esadecimali casuali).
- `pinRequired`: il ricevitore mostra un PIN di 6 cifre; il trasmettitore lo chiede all'utente e lo manda con
  `{ "type": "pair", "pin": "482913" }`. Se è sbagliato arriva un altro `pinRequired` con `wrong: true`; al terzo
  sbagliato, o se sul ricevitore si preme «Rifiuta», o dopo 2 minuti, arriva `bye` con `reason: "pairing"`.
  Un `pinRequired` in risposta a un `token` vuol dire che il ricevitore non lo conosce più: il trasmettitore lo dimentica.
- Il ricevitore tiene per ogni trasmettitore (chiave: l'`id` del suo `hello`) solo lo SHA-256 del token.
  Un PIN vale solo per il trasmettitore a cui è stato mostrato, e uno alla volta.
- Chi rinuncia a scrivere il PIN chiude con `bye` `user`.

Il ricevitore Android chiede l'abbinamento salvo che l'utente lo spenga («Chiedi un PIN ai PC nuovi: No»).
Token e PIN viaggiano in chiaro come il resto: proteggono da chi si collega per sbaglio o per dispetto, non da chi
legge il traffico della rete.

### `start` — trasmettitore → ricevitore
```json
{ "type": "start", "codec": "h264", "width": 1920, "height": 1080, "fps": 60, "mode": "mirror" }
```
`mode`: `mirror` (duplica) oppure `extend` (schermo virtuale, dalla fase 2). Dopo `start` arrivano i pacchetti video.
Un nuovo `start` durante la trasmissione (es. risoluzione cambiata) fa ripartire il decoder.

`codec`: `h264`, oppure dalla 0.8 `hevc` se il ricevitore lo elenca nei suoi `codecs`. Se il PC non ha un encoder HEVC, o
quello che aveva si rompe durante la trasmissione, passa a H.264 da solo: manda un nuovo `start` con `codec: "h264"` subito
prima del primo fotogramma H.264 (che è un fotogramma chiave).

`cursor` e `cursorScale` (facoltativi, dalla 0.8, solo verso un ricevitore con la funzione `cursor`): `cursor: true` vuol dire
che il puntatore non è nell'immagine e arriva nei messaggi `cursor`, da disegnare sopra il video. `cursorScale` dice quanti
pixel dell'immagine fa un pixel delle forme del puntatore (le forme sono nei pixel dello schermo del PC: duplicando uno
schermo 2560×1440 in un flusso 1920×1080 vale 0,75; in Estendi 1). Senza `cursor` il puntatore è nell'immagine, come prima.
```json
{ "type": "start", "codec": "hevc", "width": 1920, "height": 1200, "fps": 60, "mode": "extend", "cursor": true, "cursorScale": 1 }
```

`lowLatency` (facoltativo, dalla 0.7; assente = `false`): «Riduci la latenza al minimo». Il trasmettitore usa
l'encoder nella modalità più veloce e scarta la coda già da 3 fotogrammi (invece di 8). Il ricevitore fa lo stesso con la sua coda, tiene il Wi-Fi sveglio fra
un fotogramma e l'altro (Android: `WifiLock` a bassa latenza) e mostra un fotogramma appena il decoder lo restituisce.
```json
{ "type": "start", "codec": "h264", "width": 1920, "height": 1080, "fps": 60, "mode": "mirror", "lowLatency": true }
```

### `keyframe` — ricevitore → trasmettitore
```json
{ "type": "keyframe" }
```
Chiede un fotogramma completo (IDR). Va mandato quando il decoder riparte o perde il filo.

### `ping` / `pong` — entrambi
```json
{ "type": "ping", "t": 123456789 }
{ "type": "pong", "t": 123456789 }
```
`t` è un orologio qualsiasi di chi manda il ping, in millisecondi; il `pong` lo rimanda identico.
Serve a misurare il tempo di andata e ritorno.

Dalla 0.7 il trasmettitore, quando risponde a un `ping` del ricevitore, aggiunge `now`: il suo orologio degli istanti
dei pacchetti video, in microsecondi, nel momento in cui risponde.
```json
{ "type": "pong", "t": 123456789, "now": 418812345678 }
```
Il ricevitore Android manda un `ping` ogni mezzo secondo mentre riceve e stima la differenza fra i due orologi come
in NTP: l'istante `now` sta a metà del giro, e degli ultimi 30 giri vale quello più breve (l'errore è al massimo
metà del giro). Così sa quando è stato catturato ogni fotogramma e misura la latenza (vedi `stats`).

### `stats` — ricevitore → trasmettitore, circa una volta al secondo
```json
{ "type": "stats", "fps": 59.8, "decodeMs": 4.1, "dropped": 0, "latencyMs": 27.6, "receiverMs": 8.9 }
```
Dalla 0.7, medie dell'ultimo secondo, solo se misurabili:
- `latencyMs`: dalla cattura sul PC (l'istante del pacchetto) all'immagine sullo schermo del ricevitore. Serve
  `pong.now`. Android prende il momento in cui il fotogramma è arrivato davvero sullo schermo
  (`OnFrameRenderedListener`), o, dove il sistema non lo dice, quello in cui il decoder lo consegna.
- `receiverMs`: la parte del ricevitore, dall'arrivo del pacchetto allo schermo.

Il trasmettitore Windows misura la sua parte (dalla cattura al pacchetto consegnato alla rete) e mostra
«latenza 28 ms (PC 11 · rete 9 · ricevitore 8)», dove la rete è quello che resta.

### `stop` — trasmettitore → ricevitore
```json
{ "type": "stop" }
```
Fine della trasmissione; la connessione può restare aperta per un nuovo `start`.

### `settings` — trasmettitore → ricevitore (funzione `configure`)
```json
{ "type": "settings", "mode": "mirror", "screen": "\\\\.\\DISPLAY1", "maxHeight": 0, "fps": 60, "bitrateKbps": 12000,
  "choices": {
    "modes": ["mirror", "extend"],
    "screens": [{ "id": "\\\\.\\DISPLAY1", "name": "Schermo 1 – 3440×1440" }],
    "maxHeights": [0, 1080, 720], "fps": [60, 30], "bitratesKbps": [6000, 12000, 20000, 30000],
    "resolutions": [{ "maxHeight": 1200, "width": 1920, "height": 1200, "recommended": true },
                    { "maxHeight": 1600, "width": 2560, "height": 1600, "recommended": false }],
    "scales": [100, 125, 150, 175, 200] },
  "scale": 125,
  "notice": "…" }
```
Cosa si sta trasmettendo e cosa il ricevitore può chiedere. Arriva dopo ogni `start` e ogni volta che
qualcosa cambia.
- `maxHeight`: il limite di risoluzione scelto, `0` = automatica (lo schermo del ricevitore).
- `screen`: lo schermo duplicato (in `extend` è quello di prima, per tornare in `mirror`).
- `choices.modes` contiene `extend` solo se sul PC lo schermo virtuale è installato.
- `notice` (facoltativo): un testo per l'utente, es. perché l'ultima richiesta non è stata applicata.
- `choices.resolutions` (dalla 0.3): le risoluzioni possibili adesso, già calcolate per la modalità e lo schermo
  correnti (`width`×`height` è quello che arriverà davvero), dalla più grande alla più piccola. `recommended` è la
  più grande che sta nello schermo del ricevitore. Con `resolutions`, `maxHeight` è quello della risoluzione in uso
  (mai `0`); il ricevitore la chiede con `configure` e `maxHeight`. `maxHeights` resta per i ricevitori 0.2.
- `touch` (dalla 0.4): `false` se sul PC tocco e trackpad sono spenti (i messaggi `touch` e `mouse` vengono ignorati).
- `lowLatency` (dalla 0.7): se «Riduci la latenza al minimo» è acceso. Assente nei trasmettitori che non ce l'hanno:
  il ricevitore mostra l'interruttore solo se c'è.
- `choices.fps` (dalla 0.8.2 fra 30, 60, 90 e 120): solo quelli che il ricevitore può avere adesso, cioè non oltre il
  `refreshRate` del suo schermo né oltre la frequenza dello schermo trasmesso (in `extend` lo schermo virtuale, che ha la
  frequenza dello schermo principale del PC); il più basso c'è sempre. `fps` è quello trasmesso davvero.
- `scale` e `choices.scales` (dalla 0.3, funzione `scale`): la scala di Windows dello schermo virtuale in
  percentuale. Solo in `extend`; in `mirror` `scales` è vuoto e `scale` manca.
- `codec` e `choices.codecs` (dalla 0.8): il formato video in uso e quelli fra cui il ricevitore può scegliere (`hevc` solo
  se il PC ha un encoder HEVC e il ricevitore lo decodifica).
- `position` e `choices.positions` (dalla 0.8): dove sta lo schermo virtuale rispetto agli schermi del PC: `right`, `left`,
  `above`, `below`. Solo in `extend`; in `mirror` `positions` è vuoto e `position` manca.
- `orientation` e `choices.orientations` (dalla 0.8.7): lo schermo virtuale sdraiato (`landscape`) o in piedi (`portrait`).
  È una scelta del flusso, non di come è tenuto il ricevitore: in `portrait` ogni risoluzione di `choices.resolutions`
  arriva girata (1080×1920 invece di 1920×1080) con lo stesso `maxHeight`, cioè il lato corto. Il ricevitore mostra
  l'immagine intera comunque sia girato, con le bande nere se le forme non coincidono. Solo in `extend`; in `mirror`
  manca, e l'immagine ha la forma dello schermo duplicato (se lo si gira in Windows durante la trasmissione arriva
  un nuovo `start` con la misura nuova).

### `configure` — ricevitore → trasmettitore (funzione `configure`)
```json
{ "type": "configure", "mode": "extend", "maxHeight": 720 }
```
Solo i campi da cambiare, fra `mode`, `screen`, `maxHeight`, `fps`, `bitrateKbps`, `scale`, con valori presi da
`choices`, dalla 0.7 `lowLatency` (`true`/`false`, solo se `settings` lo contiene) e dalla 0.8 `codec` e `position`
(da `choices.codecs` e `choices.positions`), dalla 0.8.7 `orientation` (da `choices.orientations`). Il trasmettitore Windows ricorda le scelte per ogni ricevitore (chiave: il suo `id`):
la volta dopo quel ricevitore riparte con le sue. Il trasmettitore applica senza chiudere la connessione: manda un nuovo `start` (il
ricevitore fa ripartire il decoder) e un nuovo `settings`. Se non può, rimanda il `settings` di prima
con un `notice`.

### `touch` — ricevitore → trasmettitore (funzione `touch`)
```json
{ "type": "touch", "pointers": [{ "id": 0, "x": 0.4182, "y": 0.625, "state": "down" }] }
```
Un messaggio a ogni cambiamento, con tutte le dita appoggiate in quel momento.
- `x`, `y`: posizione sull'immagine del flusso, da 0 a 1, con 0,0 in alto a sinistra. Non dipende dalla
  risoluzione né dalle bande nere: il ricevitore conta solo i tocchi sull'immagine.
- `id`: lo stesso finché il dito resta appoggiato.
- `state`: `down` (appena appoggiato), `move`, `up` (appena sollevato: compare in questo messaggio e
  poi non più), `cancel` (gesto annullato, per tutte le dita insieme).

Il trasmettitore Windows li trasforma in tocco di Windows sullo schermo trasmesso (in `mirror`) o sul
monitor virtuale (in `extend`): un tocco è un clic, tenere premuto è il clic destro, due dita scorrono e
ingrandiscono dove l'applicazione lo gestisce. Mentre un dito è fermo il trasmettitore ripete da sé
l'ultima posizione, così Windows non considera il tocco interrotto: il ricevitore non deve farlo.

### `mouse` — ricevitore → trasmettitore (funzione `mouse`, dalla 0.3)
```json
{ "type": "mouse", "action": "move", "dx": 0.0125, "dy": -0.004 }
{ "type": "mouse", "action": "down", "button": "left" }
{ "type": "mouse", "action": "up", "button": "left" }
{ "type": "mouse", "action": "click", "button": "right" }
{ "type": "mouse", "action": "scroll", "dx": 0, "dy": 1.5 }
```
Il ricevitore come trackpad: i gesti li riconosce lui, il trasmettitore muove il puntatore e preme i tasti.
- `move`: spostamento relativo del puntatore, in frazioni della larghezza (`dx`) e dell'altezza (`dy`) dell'immagine.
  Il puntatore resta dentro lo schermo trasmesso.
- `down` / `up` / `click`: tasto `left`, `right` o `middle`; `click` è premi e rilascia.
- `scroll`: rotellina in scatti (anche frazionari); `dy` positivo scorre verso l'alto, `dx` positivo verso destra.

Gesti del ricevitore Android: un dito muove; un tocco è un clic; un tocco con due dita è il clic destro; due
dita che scorrono sono la rotellina; doppio tocco tenendo giù il secondo trascina. Il tocco del secondo dito vale anche
se il primo era appoggiato da prima o stava muovendo il puntatore.

### `key` — ricevitore → trasmettitore (funzione `keyboard`, dalla 0.5)
```json
{ "type": "key", "text": "ciao è" }
{ "type": "key", "key": "backspace" }
{ "type": "key", "key": "c", "modifiers": ["ctrl"] }
```
La tastiera del ricevitore sul PC, nella finestra che ha il fuoco.
- `text`: da scrivere così com'è (qualsiasi carattere, anche accenti ed emoji); `\n` è Invio, `\t` è Tab.
- `key`: un tasto premuto e rilasciato: `enter`, `backspace`, `delete`, `tab`, `escape`, `space`, `left`, `right`,
  `up`, `down`, `home`, `end`, `pageUp`, `pageDown`, `win`, oppure una lettera o una cifra (in minuscolo) o un altro
  carattere singolo, per le scorciatoie. `modifiers` (facoltativo): `ctrl`, `alt`, `shift`, `win`, tenuti premuti intorno al tasto.
- Un tasto sconosciuto si ignora. Come `touch` e `mouse`, vale solo se in `settings` `touch` non è `false`.

Il ricevitore Android manda le parole della tastiera sullo schermo man mano: quando la tastiera corregge una parola,
manda tanti `backspace` quanti i caratteri cambiati e poi il resto nuovo.

### `textInput` — trasmettitore → ricevitore (funzione `textInput` del ricevitore, dalla 0.6)
```json
{ "type": "textInput", "active": true }
```
Dopo un tocco o un clic del trackpad arrivati dal ricevitore, il trasmettitore guarda che cosa ha preso il fuoco sullo
schermo trasmesso. `active: true`: un campo dove si scrive (il ricevitore apre la sua tastiera, o la rimostra se è già
aperta). `active: false`: altro, e arriva solo dopo un `true`; il ricevitore chiude la tastiera se l'aveva aperta da sé.
Il trasmettitore Windows lo chiede a UI Automation: un campo di testo non di sola lettura, una cella, un documento modificabile.

### `cursor` — trasmettitore → ricevitore (funzione `cursor` del ricevitore, dalla 0.8)
```json
{ "type": "cursor", "shape": 3, "x": 0.4182, "y": 0.625, "visible": true }
```
Il puntatore del PC, quando lo `start` aveva `cursor: true`. Arriva a ogni movimento o cambio di forma (al più circa
120 volte al secondo); se la rete rallenta valgono solo le posizioni più recenti, mai una coda.
- `shape`: l'id di una forma già arrivata (binario tipo 4, vedi sotto). Il trasmettitore manda ogni forma una volta sola
  per connessione e prima del primo `cursor` che la nomina; il ricevitore le tiene finché la connessione resta aperta.
  Se una forma manca, il ricevitore aspetta di riceverla.
- `x`, `y`: dove sta il punto attivo del puntatore (hotspot) sull'immagine, da 0 a 1 come nei `touch`. Fuori da 0–1 quando
  il puntatore è su un altro schermo del PC: allora non si disegna.
- `visible`: `false` quando Windows lo nasconde (mentre si scrive in certe app, durante il tocco, nei giochi), e quando
  il trasmettitore lo mette nell'immagine (vedi sotto).

I puntatori che invertono lo schermo (il cursore di testo, certi puntatori in bianco e nero) il ricevitore non li può
disegnare uguali: il video non lo può rileggere per invertirlo. Per quelli il trasmettitore rimette il puntatore
nell'immagine e manda `visible: false`; tornato un puntatore normale, lo toglie di nuovo dall'immagine.

Il ricevitore disegna la forma con il suo hotspot in (`x`, `y`), grande `cursorScale` pixel dell'immagine per pixel della
forma: così ha esattamente la misura e l'aspetto che ha sullo schermo del PC, anche con puntatori personalizzati, ingranditi
nelle impostazioni di accessibilità o animati. Il movimento arriva senza aspettare l'encoder.

### `audioStart` / `audioStop` — trasmettitore → ricevitore (funzione `audio`, dalla 0.4)
```json
{ "type": "audioStart", "codec": "opus", "sampleRate": 48000, "channels": 2, "frameMs": 10 }
{ "type": "audioStop" }
```
Dopo `audioStart` arrivano i pacchetti audio (binario, tipo `2`) in quel formato, fino ad `audioStop` o a un
nuovo `audioStart`. `codec` è uno di quelli del `hello` del ricevitore: `opus` (consigliato, ~128 kbit/s) oppure
`pcm` (16 bit little-endian, campioni dei canali alternati, ~1,5 Mbit/s). Il PC manda l'audio che sta suonando
(tutto il mix di Windows). Quando non suona niente non arrivano pacchetti.

In `settings` il campo `audio` dice se l'audio è acceso; il ricevitore lo cambia con `configure`:
```json
{ "type": "configure", "audio": false }
```

### `micStart` / `micStop` — ricevitore → trasmettitore (funzione `mic`, dalla 0.4)
```json
{ "type": "micStart", "codec": "opus", "sampleRate": 48000, "channels": 1, "frameMs": 20 }
{ "type": "micStop" }
```
La voce del microfono del ricevitore verso il PC. Dopo `micStart` arrivano pacchetti binari di tipo `3` in quel
formato (Opus, oppure `pcm` a 16 bit little-endian), fino a `micStop`.

Chi decide è il trasmettitore: in `settings` il campo `mic` vale `null` se il PC non può usare la voce (manca il
componente per il microfono), `false` se è spento, `true` se è acceso. Il ricevitore lo chiede con `configure` e
`mic`, e registra solo finché `settings.mic` è `true`. Sul PC la voce diventa il «Microfono Altrove», un microfono
USB che le app vedono come gli altri (USB/IP in locale con usbip-win2, vedi README).

### `bye` — entrambi
```json
{ "type": "bye", "reason": "user" }
```
Chi lo manda chiude subito dopo. `reason`: `user`, `replaced`, `protocol`, `error`; dalla 0.5 anche `away` (il
ricevitore è passato in secondo piano o ha spento lo schermo: tornerà ad ascoltare, il trasmettitore può riprovare),
`pairing` (abbinamento fallito o rifiutato) e `update` (l'altro lato è troppo vecchio, per esempio senza `pairing`).

## Pacchetti video e audio (binario)

Un messaggio WebSocket binario = un fotogramma compresso o un pezzo di audio:

| Byte | Contenuto |
|---|---|
| 0 | tipo: `1` = video, `2` = audio del PC, `3` = voce del ricevitore (dalla 0.4), `4` = forma del puntatore (dalla 0.8) |
| 1 | flag (video): bit 0 = fotogramma chiave (IDR), bit 1 = contiene i parameter set; altri tipi: 0 |
| 2–9 | istante di presentazione in microsecondi, intero a 64 bit big-endian (dalla 0.7 il trasmettitore Windows ci mette l'istante della cattura, sullo stesso orologio di `pong.now`); tipo 4: l'id della forma |
| 10… | video: il fotogramma nel `codec` dell'ultimo `start` (H.264 o HEVC) in formato Annex B (NAL separati da `00 00 00 01`); audio: un pacchetto Opus o un blocco PCM; tipo 4: vedi sotto |

- Ogni fotogramma chiave è preceduto dai parameter set nello stesso pacchetto (H.264: SPS e PPS; HEVC: VPS, SPS e PPS):
  un ricevitore può agganciarsi a qualsiasi fotogramma chiave. In HEVC sono fotogrammi chiave i NAL di tipo 16–21 (IDR, CRA, BLA).
- Niente B-frame: i fotogrammi arrivano già nell'ordine in cui vanno mostrati.
- Se la rete rallenta, il trasmettitore scarta fotogrammi fino al prossimo IDR invece di accumulare ritardo.
- Dalla 0.5 il trasmettitore Windows abbassa anche il bitrate (di un terzo, al più ogni 2 s, mai sotto un quinto della
  scelta né sotto 1,5 Mbit/s) quando la coda si riempie o i `ping` tornano molto più lenti del loro meglio, e lo
  riporta su un decimo alla volta dopo 5 s buoni, fino a quello scelto. Il ricevitore non deve fare niente: `settings`
  continua a dire il bitrate scelto.
- L'audio passa prima del video. Un ricevitore che non conosce un tipo ignora il pacchetto.
- Il ricevitore suona l'audio appena arriva, con una piccola riserva: se ne accumula troppo (oltre ~150 ms) scarta il vecchio, come il video.

### Forma del puntatore (tipo 4, dalla 0.8)

Dopo i 10 byte dell'intestazione (con l'id della forma al posto dell'istante):

| Byte | Contenuto |
|---|---|
| 10–11 | larghezza in pixel (uint16 big-endian) |
| 12–13 | altezza di un fotogramma |
| 14–15, 16–17 | hotspot: x, y |
| 18–19 | fotogrammi (1, o più per i puntatori animati come la clessidra) |
| 20–21 | millisecondi fra un fotogramma e l'altro (0 se uno solo) |
| 22… | i pixel compressi con zlib (RFC 1950): R, G, B, A per pixel, alfa non premoltiplicato, i fotogrammi uno sotto l'altro |

Un pixel bianco con alfa 0 (`FF FF FF 00`) inverte quello che c'è sotto, come fa il cursore di testo di Windows;
un pixel trasparente normale è `00 00 00 00`. Le forme sono nei pixel dello schermo del PC, della misura con cui Windows
le disegna su quello schermo (scala dello schermo e dimensione del puntatore comprese).
