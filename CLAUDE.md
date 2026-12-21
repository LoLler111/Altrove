# Altrove – note per lo sviluppo

Testi per l'utente in italiano, commenti e nomi nel codice in inglese (come in SoundBoardKing).

## Architettura
- Il protocollo è la fonte di verità: `docs/PROTOCOLLO.md`. Ogni modifica va fatta in tutti e due i lati
  (`src/Altrove.Core/Protocol` e `android/.../protocol/Protocol.kt`) e nei rispettivi test, che usano gli stessi messaggi.
- Fase 1: il ricevitore Android è il server WebSocket (porta 47800, annunciato `_altrove._tcp`), il PC si collega.
  I ricevitori web (fase 3) invertiranno i ruoli di rete, non i messaggi.
- Pipeline Windows: `ScreenCapture` (WGC, frame BGRA) → `INv12Converter` (video processor GPU, oppure CPU) →
  `H264Encoder` (MFT hardware asincrono con texture D3D11, oppure MFT software sincrono da memoria) →
  `SenderSession` (coda con scarto fino al prossimo IDR quando la rete rallenta).
- Cadenza: Windows consegna i fotogrammi al ritmo del monitor (90/120/144 Hz). `Core/Video/FramePacer` (testato) tiene una
  griglia fissa a 1/fps con tolleranza di un quarto di periodo, e a WGC si chiede un intervallo minimo di 0,45/fps.
  Con un intervallo di esattamente 1/60 s un portatile a 120 Hz saltava un vsync ogni tanto e usciva a ~40 fps.
  Il pacer scarta un fotogramma su due a 120 Hz: se lo scartato era l'ultimo prima che lo schermo si fermasse, il tablet
  restava indietro finché qualcosa non cambiava (il menu del tasto destro compariva solo muovendo il mouse).
  `Core/Video/FrameScheduler` (testato) lo tiene (`ScreenVideoSource` trattiene il fotogramma WGC stesso, `CapturedFrame.Keep`, niente copia; il pool di WGC ha 3 buffer) e lo manda mezzo periodo dopo il suo
  turno se non ne arriva uno nuovo; dopo l'ultimo cambiamento ripete 2 volte l'ultima immagine (`H264Encoder.Repeat`),
  per i decoder che trattengono un fotogramma finché non arriva il successivo.
- Estendi: `VirtualDisplay/` comanda il Virtual Display Driver (`third_party/`, file firmati: non modificarli,
  sono binari in git). Il driver non scende sotto 1 monitor: il monitor non si elimina, si stacca dal desktop
  (`DisplaySettings.Detach`), oppure il servizio spegne tutto il dispositivo (punto sotto). `RELOAD_DRIVER` rilegge `vdd_settings.xml` al volo; la pipe accetta comandi ma non risponde.
  I monitor virtuali ci sono solo mentre Estendi trasmette: si stacca all'avvio, in Duplica, a fine trasmissione e quando Windows
  lo rimette da sé (`DisplaySettingsChanged` da fermo); mai se è l'unico schermo. Si riconosce dai percorsi di
  `QueryDisplayConfig` (`DisplayConfigApi`, monitor `MTT1337`): l'API classica non vede un virtuale che *duplica* il monitor
  vero (Win+P «Duplica»), che allora restava acceso e faceva sembrare virtuale il monitor vero (lista vuota, «Nessuno schermo»).
  `VirtualMonitor.Detach` toglie quei percorsi con `SetDisplayConfig`; `AttachAsync` rompe la duplicazione prima di estendere.
  Va verificato sul fisso (`altrove-cli vdd` scrive se il virtuale è staccato, estende o duplica).
  Cambio di risoluzione in trasmissione: `RELOAD_DRIVER` ricrea il monitor e Windows rifiutava la modalità nuova chiesta al
  vecchio («ha rifiutato la modalità dello schermo virtuale», trasmissione ferma). Ora `StartStreamAsync` mette in
  `vdd_settings.xml` tutte le risoluzioni × fps del ricevitore (file ordinato: stesse modalità, stesso testo, nessun reload),
  se serve un reload stacca prima il virtuale, e `AttachAsync` aspetta che Windows elenchi la modalità (`DisplaySettings.HasMode`)
  e riprova l'attacco fino a 10 volte. Va verificato sul fisso.
- Servizio dello schermo virtuale (`src/Altrove.Service` → `AltroveService.exe`, servizio `AltroveDisplay` come sistema):
  un programma utente non può disattivare un dispositivo, il servizio sì. Disattiva `Root\MttVDD` (come Gestione
  dispositivi, `VddDevice`, file condiviso con Capture che ne legge solo lo stato) e lo riattiva finché qualcuno tiene
  aperta la sua pipe `Altrove.VirtualDisplay` (protocollo in `Core/VirtualDisplay/DisplayServiceProtocol`, testato: alla
  connessione accende e risponde una riga, il client non manda niente). Si spegne 2 s dopo l'ultima connessione chiusa,
  comunque si chiuda (uscita, crash, Gestione attività, fine sessione), e all'avvio del servizio con Windows: il monitor
  virtuale non può sopravvivere ad Altrove. `MainViewModel` apre la pipe al primo stream in Estendi
  (`TurnOnVirtualDisplayAsync`; a dispositivo spento scrive prima in `vdd_settings.xml` esattamente i monitor e le
  modalità che servono, `VirtualMonitor.PrepareOff`, che il driver legge all'avvio: niente reload) e la chiude quando
  nessuno stream ha più un monitor virtuale (`TurnOffVirtualDisplayIfUnused`); con il servizio non serve `ShrinkToOne`.
  L'exe viaggia nel pacchetto in `service\` (publish.ps1, file singolo ridotto, ~11 MB) e Altrove lo copia in
  `Programmi\Altrove` (il sistema non esegue mai un file da una cartella che l'utente può scrivere): stessa cosa per
  installato e portable. Si installa con il driver (`--install-virtual-display`) o, per chi aveva già il driver, alla
  prima Estendi (`EnsureVirtualDisplayServiceAsync` → `--install-display-service`, permesso di amministratore una volta).
  `DisplayServiceProtocol.Revision` va aumentata a ogni modifica del servizio (le copie installate chiedono di
  aggiornarlo), non a ogni versione di Altrove. Rifiutato: Estendi come prima (stacca) e non lo richiede finché la
  revisione non cambia (`DisplayServiceDeclined`), salvo dispositivo già spento (solo il servizio lo riaccende).
  Disinstallazione: hook di Velopack (`VirtualDisplayService.StartUninstall`, chiede il permesso), il dispositivo resta
  spento; il portable non si disinstalla: `altrove-cli service-uninstall`. Log in `Programmi\Altrove\AltroveService.log`.
  Prove: `altrove-cli service-hold` (anche chiudendolo da Gestione attività), `altrove-cli vdd`. Va verificato sul fisso:
  tempi di accensione, schermi che lampeggiano, il riavvio durante una trasmissione. Limite: un PC senza monitor acceso
  non ha più il virtuale da duplicare fuori da Estendi.
  Senza servizio, a fine sessione di Windows (`SessionEnding`: la finestra non riceve `Closing`, `DisposeAsync` non gira)
  `MainViewModel.OnSessionEnding` stacca il monitor virtuale, e `DisposeAsync` lo stacca comunque alla fine (uno stream
  che si stava collegando poteva averlo attaccato senza averlo ancora segnato come suo).
- Prima scelta sempre l'encoder hardware della GPU che pilota lo schermo; `ParameterSetCache` garantisce SPS/PPS (VPS/SPS/PPS in HEVC) davanti a ogni IDR.
- HEVC (dalla 0.8): `H264Encoder` (il nome è rimasto) prova prima gli encoder hardware HEVC, poi H.264; ogni `EncodedFrame` porta il
  suo codec e `SenderSession` manda un nuovo `start` se cambia (ripiego in trasmissione). Android annuncia `hevc` solo con un
  decoder hardware (`VideoDecoder.supportedCodecs`, VPS+SPS+PPS insieme in csd-0). AMF/NVENC in HEVC vanno provati sul fisso.
- Più ricevitori insieme (dalla 0.8): `MainViewModel` tiene un `ReceiverStream` per ricevitore (connessione, immagine, tocco,
  trackpad, puntatore, riconnessione, `configure`); audio (`AudioHub`, una cattura per tutti), microfono (`MicHub`, del primo
  che manda la voce) e tastiera sono condivisi. Un solo stream alla volta tocca schermi e monitor virtuali (`DisplayLock`).
  Ogni ricevitore ha il suo `ReceiverProfile` (modalità, schermo, risoluzione, fps, bitrate, codec, posizione, scala) in
  `settings.json` → `Profiles`, per id; i pulsanti mostrano quello del ricevitore selezionato.
- Un monitor virtuale per ogni ricevitore in Estendi: `vdd_settings.xml` ha `count` = quanti ne servono e le modalità di tutti;
  si ricarica il driver solo se manca un monitor o una modalità (`Core/Video/VirtualDisplayPlan`, testato), e allora gli
  altri stream in Estendi fermano l'immagine e la riprendono sul loro monitor riattaccato (`AttachVirtualAsync`).
  `VirtualMonitor.Detach(device)` stacca quello di un ricevitore solo, `DetachExcept` quelli che nessuno usa (Duplica).
  Finita l'ultima trasmissione (e all'avvio di Altrove) `MainViewModel.ShrinkVirtualMonitorsAsync` riporta il driver a
  1 monitor (`VirtualMonitor.ShrinkToOne`, reload con `DisplayLock` preso, poi stacca quello ricreato): i monitor in più
  spariscono davvero invece di restare staccati. Costo: con due ricevitori in Estendi il reload all'arrivo del secondo
  avviene a ogni sessione. All'uscita no (`_disposing`): lo fa l'avvio dopo.
  Posizione rispetto allo schermo principale: `Core/Video/MonitorPlacement` (testato). Due tablet in Estendi vanno provati sul fisso.
  Ogni volta che un monitor virtuale si attacca o si stacca Windows dà agli schermi handle nuovi: il secondo ricevitore
  in Estendi falliva con «Parametro non corretto» (cattura WGC chiesta con l'handle di prima del riattacco del primo) e,
  staccando il suo monitor, fermava l'immagine del primo. Ora `ScreenVideoSource` cerca lo schermo per nome a ogni
  costruzione, ricrea la sola cattura se WGC la chiude (`ScreenCapture.Closed`) o se l'handle è cambiato
  (`RefreshCapture`, da `DisplaySettingsChanged` durante la trasmissione → `ReceiverStream.OnDesktopChanged`), e
  `AttachVirtualAsync` rimette sempre gli altri stream dopo un reload, anche se il nuovo non si attacca. Un video che
  si ferma del tutto (`Failed`) riparte una volta (`RestartPictureAsync`), poi la trasmissione si chiude con il motivo.
  I monitor virtuali hanno la frequenza dello schermo principale (`VirtualMonitor.MatchingRefreshRate`, 60–240 Hz), non gli
  fps del flusso: a 30 Hz accanto a un 144 Hz le finestre trascinate sui virtuali scattavano anche sul PC (Windows
  compone male schermi a frequenze diverse); i fotogrammi in più li scarta il pacer. Va verificato sul fisso.
- Orientamento (dalla 0.8.7): il tablet e il flusso sono indipendenti. Android mostra sempre l'immagine intera
  (bande nere se le forme non coincidono) e non dice al PC come è girato. In Estendi il profilo ha `Orientation`
  (`orientation` in `configure`/`settings`, scelta «Orizzontale/Verticale» sul PC e nel pannello): in verticale
  `ResolutionPlanner.ExtendSize`/`Extend` girano la stessa misura (1080×1920), la chiave resta il lato corto, e
  `vdd_settings.xml` ha già le modalità nei due versi (cambiare orientamento non ricarica il driver). Va verificato sul
  fisso che il driver accetti le modalità verticali e che i decoder Android le decodifichino (`maxWidth`/`maxHeight` sono
  in orizzontale). In Duplica l'immagine ha la forma dello schermo; se lo si gira (o cambia risoluzione) in trasmissione,
  `ReceiverStream.OnDesktopChanged` → `FollowScreenSizeAsync` fa ripartire l'immagine alla misura nuova.
- Fps per ricevitore (dalla 0.8.2): 30, 60, 90, 120. `ReceiverStream.FpsLimits` toglie quelli oltre il `refreshRate` del
  ricevitore (Android manda la frequenza più alta del suo schermo, `MainActivity.displayInfo`) e oltre lo schermo trasmesso
  (duplicato, o in Estendi il virtuale = principale); `StreamFps` trasmette il più alto non oltre quello scelto, il profilo
  tiene la scelta. Android chiede allo schermo la frequenza del flusso (`Surface.setFrameRate` in `VideoDecoder`).
  Finestra del PC e pannello Android: impostazioni del ricevitore e impostazioni per tutti in due gruppi separati.
- Puntatore disegnato dal ricevitore (funzione `cursor`, dalla 0.8, casella «Il ricevitore disegna il puntatore»):
  `Capture/Input/CursorTracker` legge il cursore di Windows (un solo thread per tutti i ricevitori: 250 volte al secondo mentre si muove, 60 da fermo), lo fa disegnare a Windows (`DrawIconEx`) alla
  misura che ha su quel monitor (DPI del monitor / DPI di sistema) su nero e su bianco (`Core/Input/CursorPixels`, testato:
  colore, alfa, pixel che invertono), con tutti i fotogrammi dei puntatori animati (`GetCursorFrameInfo`, non documentata).
  Le forme hanno id per processo (stessi pixel, stesso id). WGC cattura senza puntatore; quelli che invertono (cursore di testo)
  il tablet non li può disegnare sopra un SurfaceView, quindi tornano nell'immagine (`Core/Input/CursorRoute`,
  `ScreenCapture.SetIncludeCursor` riavvia la sessione di cattura, se no il puntatore restava nell'ultimo fotogramma).
  Solo quelli in bianco e nero, però: un cursore *a colori* con pixel che invertono (la I del testo nella sessione avanzata
  di Hyper-V, creata dal client di Desktop remoto) WGC non lo disegnava e spariva sopra le caselle di testo; ora lo disegna
  il ricevitore, nero con contorno bianco (`CursorPixels.OutlineInverted`, testato; `CursorTracker.Draw`). Verificato sul fisso (0.8.6).
  Lo stesso per i cursori in bianco e nero caricati da un'app (la barra con le frecce dei separatori di riquadri: Office,
  Visual Studio, Chrome), che WGC non disegnava: nell'immagine restano solo quelli di Windows (`CursorTracker.IsSystemCursor`,
  handle condivisi di `LoadCursor(NULL, IDC_*)`, cioè la I del testo). Va verificato sul fisso.
  Android: `receiver/RemoteCursor.kt` (testato) e `ui/CursorOverlay.kt` sopra il video, sul tablet e sulla TV.
  Va verificato sul fisso: che il monitor virtuale (cursore software del driver) non lo metta comunque nell'immagine, e che la
  misura coincida (`altrove-cli cursor` salva le forme in PNG; `altrove-cli send … --cursor`).
- Efficienza (0.8.3), per i PC deboli e i portatili a batteria:
  `GpuNv12Converter` crea le viste del video processor direttamente sui buffer di WGC (una per buffer, in cache) invece di
  copiare ogni fotogramma nella sua texture; se il driver le rifiuta torna per sempre alla copia (nel log «GPU con copia»).
  Va verificato sul fisso (AMF) e sull'Intel Arc. `H264Encoder` lascia 10 byte liberi davanti al fotogramma
  (`VideoPacket.WithHeadroom`, anche `ParameterSetCache`) e `SenderSession` ci scrive l'intestazione senza copiarlo (testato).
  `MdnsBrowser.Quiet` (finestra nascosta o ridotta a icona e nessuna trasmissione, `MainViewModel.SetWindowShown`):
  domanda ogni 20 s e giro della /24 ogni 5 min, nessun ricevitore tolto finché è quieto; anche gli indirizzi a mano ogni 30 s.
  Senza encoder H.264 hardware (`H264Encoder.HasHardwareH264`) il primo avvio parte da 720p, 30 fps, 6 Mbit/s
  (`ApplyLightDefaults`, una volta sola) e con l'encoder software gli fps si fermano a 60 (`ReceiverStream.FpsLimits`).
  Android: `VideoDecoder` con il decoder vuoto dorme sulla coda (250 ms, un pacchetto lo sveglia subito) invece di
  guardarla ogni 5 ms; un decoder che si tiene un fotogramma per 500 ms non lo tiene più sveglio.
  GC (0.8.4): su Windows quello predefinito per il desktop (workstation, in background; niente Server GC), e durante
  le trasmissioni `GCSettings.LatencyMode = SustainedLowLatency` (`MainViewModel.UpdateQuiet`), niente raccolte complete
  bloccanti. Android: `VideoPacket.parse` legge il pacchetto nel buffer di Java-WebSocket senza copiarlo (la libreria
  ne alloca uno nuovo per ogni messaggio, verificato sulla 1.5.7: se si aggiorna la libreria va ricontrollato).
- Turni dell'encoder: `Core/Video/EncoderFeed` (testato) decide se dare un fotogramma o prenderne uno. Gli encoder hardware
  chiedono spesso il fotogramma dopo prima di aver dato quello di adesso: con un thread solo che aspettava lo schermo, quello
  pronto restava dentro fino al cambiamento successivo (un fotogramma di ritardo). Ora un thread ascolta gli eventi
  (`H264Encoder.EventLoop`) e un altro dà e prende (`EncodeLoop`, l'unico che tocca il MFT), prima le uscite. Va misurato sul
  fisso: la voce «PC» della latenza prima e dopo.
- Smontaggio: `RequestKeyframe` non prende `_frameLock` (lo chiama anche il thread dell'encoder, che `TearDown` aspetta con quel
  lock in mano); un encoder i cui thread non si fermano in tempo resta in memoria invece di essere liberato sotto di loro.
  Il semaforo di `SenderSession` non si libera mai (audio, puntatore ed encoder possono essere ancora dentro). `AudioHub` non
  chiude mai una cattura con il lock preso: NAudio aspetta senza limite il suo thread, che poteva aspettare quel lock.
- GPU persa (driver aggiornato o riavviato, `GraphicsDevice.IsLost`): la prima volta la catena si ricostruisce con gli stessi
  pezzi, senza segnarli come rotti (prima restava l'encoder software fino alla chiusura di Altrove). Va verificato sul fisso
  (Win+Ctrl+Maiusc+B riavvia il driver video).
- Audio: se l'uscita predefinita di Windows cambia o sparisce (cuffie), `AudioHub` riavvia la cattura su quella nuova con lo
  stesso formato, riprovando ogni 2 s finché qualcuno ascolta. Va verificato sul fisso.
- Android: un decoder che si rompe in trasmissione viene rifatto (`receiver/DecoderRecovery.kt`, testato: attese crescenti, dal
  secondo guasto di fila senza le opzioni a bassa latenza e con il decoder scelto dal sistema) e chiede un IDR; prima
  l'immagine restava ferma fino a una nuova trasmissione. `AudioPlayer.queuedFrames`: il contatore di Android è a 32 bit.
- Spazio su disco: `altrove.log` passa ad `altrove.old.log` oltre 1 MB (`App.RotateLog`, anche all'avvio), quindi al massimo ~2 MB;
  uno molto più grande (versioni prima della 0.8.4) tiene in `altrove.old.log` solo l'ultimo MB, da una riga intera. Nessun file
  temporaneo; impostazioni e token in `settings.json` (pochi KB), su Android solo SharedPreferences. Installazione ~190 MB
  (.NET autonomo; `SatelliteResourceLanguages` = it toglie le altre 12 lingue di .NET, ~17 MB) più l'ultimo pacchetto
  completo che Velopack tiene in `packages`. Windows Forms (~25 MB) c'è solo per l'icona nell'area di notifica.
- Ripiego: se encoder o conversione GPU falliscono in trasmissione, `ScreenVideoSource` ricostruisce la catena senza
  il pezzo rotto (encoder hardware successivo, poi software; conversione CPU), stessa connessione, al massimo 3 volte;
  i pezzi rotti restano esclusi finché il processo vive. Conta come rotto anche un encoder che riceve fotogrammi ma
  per ~2 s non produce nulla. `altrove-cli record|send --simulate-failure N` (o `--simulate-stall N`) lo prova anche
  dove l'encoder funziona.
- Encoder asincroni (tutti quelli hardware): `ProcessOutput` una sola volta per ogni `METransformHaveOutput`, anche dopo
  `MF_E_TRANSFORM_STREAM_CHANGE`; una chiamata in più dà E_UNEXPECTED (Intel Arc lo fa, AMD lo tollerava).
- L'encoder software scrive nel campione che gli passiamo: `H264Encoder` ne riusa uno solo. Uno nuovo per ogni
  uscita non veniva liberato e mandava il processo fuori memoria in ~30 s (`altrove-cli stress encode` lo verifica).
- Funzioni facoltative del protocollo (`features` nell'hello): `touch` (`Capture/Input/TouchInjector`, device di
  tocco sintetico di Windows, ripete da sé la posizione di un dito fermo) e `configure` (il ricevitore cambia le
  impostazioni: `MainViewModel.ConfigureAsync` → `StartStreamAsync` → `SenderSession.SwitchSourceAsync`, stessa connessione).
- Windows ha un solo cursore e lo sposta su ogni tocco: `TouchInjector` lo rimette dov'era (logica in `Core/Input/CursorReturn`,
  testata) un doppio clic dopo l'ultimo dito, solo se prima era su un altro monitor e ci è rimasto sopra il monitor toccato
  (non se nel frattempo l'ha spostato il mouse o il trackpad del ricevitore). Va verificato sul fisso.
  In Estendi il cursore non salta sul tablet all'avvio: ce lo porta il primo gesto del trackpad (`MouseInjector`).
- Tastiera da sola: il ricevitore annuncia `textInput`; dopo ogni tocco (ultimo dito su) o clic del trackpad
  `MainViewModel.CheckTextFocus` chiede a UI Automation il fuoco (`TextFocusProbe`, regola in `Core/Input/TextFields`, testata)
  a 250 e 750 ms e manda `textInput`; Android apre `KeyboardBar` e la richiude solo se l'aveva aperta da sé (`ReceiverScreen`).
  Chrome accende il suo albero di accessibilità solo alla prima domanda: il primo tocco in una pagina può non bastare.
  Dentro una VM (sessione avanzata di Hyper-V) o un Desktop remoto UI Automation vede solo la finestra del client: lì
  (`TextFields.IsRemoteScreen`, per nome del processo: vmconnect, mstsc, msrdc, VirtualBox, VMware) conta come casella di
  testo il cursore di testo sopra la finestra (`CursorTracker.TextCursorNow`: la I di Windows o un cursore con pixel che
  invertono, come quello che il client crea per la I della VM). Verificato sul fisso (0.8.6) con il tocco e con il trackpad.
- `ScreenVideoSource`: il fotogramma in conversione e lo smontaggio sono esclusivi (`_frameLock`).
- Area di notifica: la X nasconde la finestra (`MainWindow.OnClosing`), si esce da `TrayIcon` → Esci (NotifyIcon di
  Windows Forms: `UseWindowsForms` solo per questo, senza i suoi using globali). `SingleInstance`: una seconda copia
  di Altrove.exe fa riapparire la finestra della prima ed esce (non per gli aiutanti `--install-*`).
- Bitrate adattivo: `Core/Streaming/AdaptiveBitrate` (logica pura, testata) decide ogni secondo nel ciclo dei ping di
  `SenderSession` (coda piena o RTT molto sopra il minimo → giù di un terzo; 5 s buoni → su); `H264Encoder.SetBitrate`
  lo applica con ICodecAPI sul thread dell'encoder prima del fotogramma successivo. Sul fisso va ancora verificato che
  AMF accetti il cambio al volo (`altrove-cli send … --adaptive` stampa i kbit/s dell'encoder).
- «Riduci la latenza al minimo» (`EncoderSettings.LowLatency`, `lowLatency` in `start`/`settings`/`configure`): sul PC
  preset più veloce (`CodecQualityVsSpeed` 0) in `H264Encoder`, coda di invio di 3 fotogrammi (`SenderSession.LowLatencyQueuedFrames`); su Android
  `WifiLock` a bassa latenza tenuto finché lo `start` lo chiede (`ReceiverController.setStream`), coda di 3 e, finché il
  decoder ha fotogrammi dentro, attesa sulla sua uscita (2 ms) invece che sulla coda (`VideoDecoder`). Cambiarlo fa
  ripartire il flusso. Niente VBV di un fotogramma (`AVEncCommonBufferSize`): un IDR stretto in un fotogramma finiva i bit
  a metà immagine, le righe in basso uscivano a blocchi (la barra di Windows spariva) e a schermo fermo restavano così.
- Misura della latenza: l'istante di ogni pacchetto video è la cattura su `Core/Streaming/MediaClock` (contatore delle
  prestazioni in µs, uno per processo; `ScreenVideoSource` usa `Stopwatch.GetTimestamp()`, il fotogramma trattenuto
  porta il suo istante). Il ricevitore fa `ping` ogni 500 ms, il PC risponde con `pong.now`; `receiver/ClockSync.kt`
  (testato) stima lo scarto degli orologi; `VideoDecoder` misura cattura → schermo (`OnFrameRenderedListener`, altrimenti
  il rilascio) e arrivo → schermo, e li manda in `stats` (`latencyMs`, `receiverMs`). Il PC aggiunge la sua parte
  (cattura → socket, `SenderStats.SenderMs`) e scrive «latenza 28 ms (PC 11 · rete 9 · ricevitore 8)». Prova con la foto:
  `tools/prova/cronometro.html` (vedi LEGGIMI). Quanto la stima si allontani dalla foto va ancora verificato sul fisso.
- Riconnessione: `SenderSession.CanReconnect` (rete persa, 8 s senza risposte, `bye` `away` quando l'APK va in
  secondo piano) → `MainViewModel.ReconnectAsync` riprova per 2 minuti, stato `Reconnecting`, monitor virtuale tenuto.
- Abbinamento con PIN: il ricevitore annuncia `pairing`; `ReceiverServer` tiene le connessioni nuove in attesa finché
  `ReceiverController` non le ammette (`admit`), quindi un estraneo non scalza più il PC che trasmette. Logica in
  `receiver/Pairing.kt` (solo l'hash dei token), sul PC `IPairingHandler` (`PcPairing`, token in settings.json, `PinWindow`).
- Tastiera: `ui/RemoteKeyboard.kt` (campo invisibile + barra con Esc/Tab/Ctrl/Alt/Win/frecce), traduzione in
  `receiver/KeyboardMapper.kt`; sul PC `Core/Input/KeyStrokes` (testato) → `Capture/Input/KeyboardInjector` (SendInput, testo Unicode).
- Risoluzioni: `Core/Video/ResolutionPlanner` (Duplica: lo schermo rimpicciolito, mai ingrandito; Estendi: forma del
  ricevitore, anche più grande). Ogni scelta ha come chiave l'altezza risultante. Il ricevitore riporta in `maxWidth`/`maxHeight`
  il limite del decoder, non del proprio schermo. Trackpad: gesti in `receiver/TrackpadGestures.kt`, puntatore in
  `Capture/Input/MouseInjector`. Scala di Estendi: `VirtualDisplay/DisplayScale` (richieste DPI non documentate -3/-4).
- Audio: `Capture/Audio/LoopbackAudio` (WASAPI loopback con NAudio, Opus a 10 ms con Concentus, oppure PCM) →
  `SenderSession.SendAudio` (coda propria, prima del video) → pacchetti binari tipo 2 → `receiver/AudioPlayer.kt`
  (decoder Opus di Android, AudioTrack a bassa latenza, scarta oltre 150 ms). `altrove-cli audio` lo prova senza tablet.
- Microfono: `receiver/MicCapture.kt` (VOICE_COMMUNICATION, Opus di Android o PCM, pacchetti tipo 3) → `SenderSession.MicPacketReceived`
  → `Capture/Microphone/MicBridge` → `Core/UsbMic` (jitter buffer, microfono USB Audio 2.0) → `UsbIpMicServer` su 127.0.0.1:47809
  → usbip-win2 → usbaudio2.sys di Windows. Adattato da celmic (MIT). Di usbip-win2 0.9.8.1 Altrove porta con sé solo
  driver UDE, filtro e usbip.exe (`third_party/usbip-win2`, firmati: non modificarli); `UsbIpSetup.Install` (Altrove.exe
  `--install-mic` da amministratore, o `altrove-cli mic-install`) fa come l'installatore: `DiInstallDriver` del filtro,
  poi nodo radice `ROOT\USBIP_WIN2\UDE` (`Native/RootDevice`, lo stesso del monitor virtuale). Un usbip-win2 completo
  già installato in Programmi ha la precedenza (il suo usbip.exe va con il suo driver).
  Nella VM in Desktop remoto il microfono si collega e Windows lo riconosce, ma le app vedono solo «Audio remoto».

- Proietta su TV (Miracast; la TV o la Fire TV resta nella sua modalità integrata, lì non si installa niente). Un'app non
  può aprire Miracast da sola (`setWfdInfo` è di sistema): Android → `ui/CastSettings` apre la proiezione di sistema,
  poi `ui/TvOutput` mette il video del PC sul display di presentazione (Presentation) e il tablet resta per pannello e
  dita; `ReceiverController.detachSurface(surface)` ignora la superficie già sostituita. Windows → `CastPanel` preme Win+K
  (il fisso non ha Wi-Fi: lì un messaggio rimanda al tablet). Se Smart View di Samsung offra il display di presentazione
  va ancora verificato su un dispositivo vero (`adb shell dumpsys display`, cercare `FLAG_PRESENTATION`).

## Rilasci e aggiornamenti
- Sito di presentazione: `docs/index.html` (una pagina sola, senza file esterni oltre ai font Google), pubblicato su GitHub Pages
  da `.github/workflows/pages.yml` (a ogni push su main che tocca `docs/`; in Settings → Pages la sorgente è «GitHub Actions») su https://loller111.github.io/Altrove/. I link di download puntano a
  `releases/latest/download/…`, quindi non vanno toccati a ogni versione; le funzioni nuove vanno aggiunte nell'elenco `feats`.
- Repository pubblico `LoLler111/Altrove`; un tag `vX.Y.Z` uguale a `version.txt` fa partire `.github/workflows/release.yml`
  (`publish.ps1` + `vpk upload github`, APK aggiunto prima di togliere la bozza). Schema copiato da SoundBoardKing.
- Dalle sessioni cloud il push dei tag non passa: si avvia lo stesso workflow a mano su main
  (`gh api -X POST repos/LoLler111/Altrove/actions/workflows/release.yml/dispatches -f ref=main`), che prende la
  versione da `version.txt` e crea il tag su quel commit prima di pubblicare.
- Windows: Velopack (`Program.Main` → `VelopackApp.Build().Run()`, `UpdateService`). Si aggiorna solo se installato
  con Setup.exe o dallo zip Portable. Controlla all'avvio e ogni 6 ore; i passi (controllo, download in %, pronta) sono scritti
  sotto la versione (`MainViewModel.UpdateStatus`), dove «Controlla aggiornamenti» (`CheckForUpdatesCommand`) controlla subito. Prova locale: `ALTROVE_UPDATE_SOURCE=<cartella di artifacts\releases>`.
- Android: pacchetto `com.altrove.app` (definitivo). Niente aggiornamento dentro l'app: niente `REQUEST_INSTALL_PACKAGES`
  né download di APK (un'app che installa altre app insospettisce Play Protect). Solo «Controlla aggiornamenti»
  (`ui/UpdateSection.kt`, nel pannello e nella schermata d'attesa): `update/UpdateController` legge, quando glielo si chiede,
  `releases/latest/download/releases.win.json` (lo stesso feed di Velopack) e, se c'è una versione nuova, apre subito nel browser
  `releases/latest/download/Altrove-android.apk`, che lo scarica e lo passa all'installer di Android (anche se il controllo fallisce).
  Mai l'API REST di GitHub (`api.github.com`): senza token permette 60 richieste l'ora per indirizzo IP, in comune fra tutti i
  dispositivi dietro lo stesso router; i link `releases/latest/download/…` non hanno quel limite. Vale anche per Windows
  (`UpdateService` usa `SimpleWebSource` sulla stessa cartella, non `GithubSource`). Chiave in `~/.altrove` (o variabili `ALTROVE_KEYSTORE*` in CI): senza, l'APK di
  release esce firmato debug e non aggiorna quello pubblicato. Prova locale: build debug con
  `-PupdateUrl=http://10.0.2.2:8765/` e `artifacts\releases` servita lì (`python -m http.server 8765`; HTTP in chiaro permesso solo in `src/debug`).

## Test
- `dotnet test tests/Altrove.Core.Tests`; Android: `./gradlew testDebugUnitTest` (JDK di Android Studio).
- Da Linux (sessioni cloud) compila tutta la soluzione: `apt-get install dotnet-sdk-10.0`, poi
  `dotnet build Altrove.slnx -p:EnableWindowsTargeting=true`. Il workflow Test si avvia a mano su un ramo
  (`…/workflows/ci.yml/dispatches -f ref=<ramo>`): prova anche encoder software, cattura e ripiego su Windows.
- `tools/Altrove.Cli` prova cattura ed encoder senza interfaccia: `record` ridecodifica con il decoder di Windows e salva un fotogramma.
- Encoder hardware, prima e dopo: `tools/prova/confronto-encoder.cmd` alterna `altrove-cli record` di due versioni (cartelle
  `precedente` e `nuova`, stesso `Program.cs` della CLI in tutte e due) e scrive `risultato-NOMEPC.txt`; `record` stampa
  «Cattura → codificato» (mediana, 95%) e la CPU. La CI prova solo lo script: i suoi PC non hanno GPU.
- Ricevitore Android nell'emulatore: `adb forward tcp:47800 tcp:47800`, poi `altrove-cli send localhost:47800`.
  La ricerca mDNS dall'emulatore non si vede (rete NAT): per provarla usare `altrove-cli announce` + `discover`.
  Neanche `adb emu redir` della 5353 serve: porta a eth0, mentre Android annuncia solo su wlan0.
- Ricerca: `MdnsBrowser` chiede in multicast e anche direttamente a ogni indirizzo della /24 (nata da un
  portatile Wi-Fi che non vedeva il tablet Wi-Fi: il router scartava il multicast). `altrove-cli discover --direct`
  prova solo la via diretta. Gli indirizzi scritti a mano hanno il pallino verde se la porta risponde
  (`ReceiverProbe`, connessione TCP chiusa subito: il ricevitore non la conta come trasmettitore).
- La VM di sviluppo non ha GPU (Microsoft Basic Render Driver): lì gira solo il percorso CPU + encoder software.
  Il percorso hardware (GPU, AMF della RX 6750 XT) va provato sul PC fisso.
- La VM si usa in sessione remota: il driver virtuale è installato lì, ma il suo monitor resta nella sessione
  console e non si vede. Attacco/stacco e cattura del monitor virtuale si provano solo sul fisso.
- Prova del pannello e del tocco nell'emulatore: girarlo in orizzontale, avviare `Altrove.exe` con Start-Process
  (un processo lanciato dentro un comando Bash muore con il comando) e guidarlo con UI Automation; sull'emulatore
  `adb shell uiautomator dump` trova i pulsanti per testo. Gli errori dell'app finiscono in `%LOCALAPPDATA%\Altrove\altrove.log`.
- TV simulata nell'emulatore: `adb shell settings put global overlay_display_devices 1280x720/240` (ha `FLAG_PRESENTATION`
  come uno schermo Miracast; `null` la toglie); `adb shell dumpsys SurfaceFlinger --display-id` dà l'id per `screencap -d`.
- Zip di prova per il fisso: `dotnet publish` autonomo (win-x64) di App e Cli in `artifacts/Altrove-prova`,
  `src/Altrove.Service` in `artifacts/Altrove-prova/service`, più `tools/prova/*` e l'APK.

## Rilasci e aggiornamento automatico (da rispettare a ogni pubblicazione)

Le app non usano mai l'API REST di GitHub (`api.github.com`) per gli aggiornamenti: senza token permette 60 richieste l'ora per indirizzo IP, in comune fra tutti i dispositivi della stessa rete. Leggono solo link di github.com senza quel limite, e quei link si costruiscono dal **tag** e dai **nomi fissi dei file**: se una release non rispetta le regole qui sotto, le copie installate non la vedono o non riescono a scaricarla. Non reintrodurre l'API (né `GithubSource` di Velopack) per comodità.

Come controllano:
- Windows: Velopack con `SimpleWebSource` su `https://github.com/LoLler111/Altrove/releases/latest/download/`
  (`UpdateService`), cioè i file dell'ultima release.
- Android: legge `releases/latest/download/releases.win.json` (lo stesso feed) e apre/scarica
  `releases/latest/download/Altrove-android.apk`.
- Delta: l'ultima release contiene solo il delta dalla versione subito precedente. `UpdateService.WithSafeDeltasAsync`
  lo usa solo se la versione installata è quella precedente (letta dal feed pubblico `releases.atom`,
  `Core/Updates/ReleaseFeed`); altrimenti scarica il pacchetto completo.

Regole per ogni release:
1. Tag `vX.Y.Z` uguale a `version.txt` (il workflow lo controlla). Niente altri formati di tag: `releases.atom` e il
   confronto delle versioni leggono `vX.Y.Z`.
2. **Mai pre-release** e mai lasciata in bozza: `releases/latest` considera solo l'ultima release pubblicata non
   pre-release, che deve essere anche segnata come «Latest» (il workflow fa `gh release edit … --draft=false --latest`).
3. Nella release devono esserci, con questi nomi esatti: `releases.win.json`, `Altrove-X.Y.Z-full.nupkg`
   (e `-delta.nupkg` se c'è), e **`Altrove-android.apk`**. L'APK va aggiunto *prima* di togliere la bozza (già così nel workflow),
   altrimenti per qualche minuto il telefono trova una release senza APK.
4. Non rinominare né togliere questi file da una release già pubblicata e non cambiare i nomi in `publish.ps1`:
   i nomi sono scritti nel codice (`AppUpdater.APK`, `UpdateService`).
5. Il delta va creato dalla release immediatamente precedente (`publish.ps1 -DownloadPrevious` / `vpk download github`),
   come fa già il workflow.
6. Se cambia il repository o il nome dell'app, vanno aggiornati `UpdateService.RepositoryUrl`, il `updateUrl`
   predefinito in `android/app/build.gradle.kts` e i nomi qui sopra.

Prova prima di pubblicare: Windows `ALTROVE_UPDATE_SOURCE=<artifacts\releases>`, Android build debug con
`-PupdateUrl=http://10.0.2.2:8765/` e `artifacts\releases` servita lì.
