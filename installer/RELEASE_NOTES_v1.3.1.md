## Monitor Fermata ATAC Roma — v1.3.1

App desktop per Windows che mostra in tempo reale gli orari di arrivo dei mezzi ATAC / Roma TPL a una fermata, usando i feed **GTFS** e **GTFS-RT** open data di Roma Mobilità.

### Novità in questa versione

- 🔄 **Aggiornamento automatico dei dati di linee e fermate**: l'app ricontrolla il feed GTFS statico ogni 3 ore anche quando resta aperta nella system tray (prima lo verificava solo all'avvio, e solo se la copia locale aveva più di 7 giorni). La copia locale ora scade dopo 24 ore. Il controllo è una richiesta condizionale: se Roma Mobilità non ha ripubblicato il feed non viene scaricato nulla.
- 🧭 **Aggiornamento immediato quando serve**: se il tempo reale segnala una corsa che i dati locali non conoscono (segno che il feed statico è stato ripubblicato), l'app lo ricontrolla subito in background, al massimo una volta all'ora.
- 🗓️ **Data dei dati nelle Impostazioni**: la finestra mostra la data del feed in uso, l'ultimo controllo e l'eventuale errore dell'ultimo aggiornamento.

### Correzioni

- **Linea e capolinea errati all'avvio del monitoraggio**: con i dati locali non aggiornati, alcuni bus comparivano con l'identificativo grezzo della linea e senza capolinea, finché non si premeva a mano "Aggiorna dati". Ora i dati si riallineano da soli.
- **Rete non disponibile all'avvio** (tipico subito dopo l'accensione del PC): se esiste già una copia dei dati, l'app la usa invece di mostrare un errore, indica la data dei dati in uso e riprova ogni 10 minuti.
- Il pulsante "Aggiorna dati linee e fermate" ora aggiorna subito anche il nome e il tipo di mezzo della fermata mostrata nella finestra principale.
- Ricaricamento dati più sicuro: nessuna lettura di dati a metà e nessun indice delle fermate calcolato sul feed precedente.

### Funzionalità

- 🔍 **Ricerca fermate** per codice, nome o numero di linea, con suggerimenti live e ultime fermate monitorate (MRU)
- 🕒 **Orari di arrivo in tempo reale e schedulati**, raggruppati per linea, con stato del ritardo, e fallback automatico sull'orario del giorno successivo quando il servizio odierno è terminato
- 🔔 **Notifiche desktop** configurabili (minuti di preavviso e fascia oraria) quando un bus sta per arrivare
- 🚏 **Filtro per linea**, utile nelle fermate con molte linee — applicato sia agli arrivi/notifiche che al tracciamento sulla mappa
- 🗺️ **Mappa interattiva** (MapLibre GL JS + OpenFreeMap): cerca le fermate vicino a te sulla mappa, oppure segui in tempo reale posizione e stato (in movimento / fermo con orario di ripartenza / già passato) dei bus della fermata monitorata, con pulsante per fermare il monitoraggio senza chiudere la mappa
- 🗂️ **System tray**: l'app resta in esecuzione in background con icona nella tray
- ⚙️ Avvio automatico con Windows, aggiornamento dati linee/fermate automatico e su richiesta, sessione salvata tra un riavvio e l'altro

### Installazione

Scarica `MonitorFermataAtacRoma-Setup-1.3.1.exe` qui sotto ed eseguilo.
L'installer:
- non richiede prerequisiti aggiuntivi (l'app è self-contained, include il runtime .NET)
- richiede **Microsoft Edge WebView2 Runtime** per la funzione mappa — quasi sempre già presente su Windows 10/11 aggiornati; se mancante, l'installer te lo segnala con il link per scaricarlo
- installa per l'utente corrente (in `%LocalAppData%`): **non serve essere amministratori**

### Fonte dati

[Open data GTFS/GTFS-RT di Roma Mobilità](https://romamobilita.it/it/tecnologie/open-data/dataset) — nessuna API key richiesta. I dati di fermate e linee vengono aggiornati automaticamente in locale; gli orari di arrivo e le posizioni dei bus sono sempre in tempo reale.

La mappa usa le tile di [OpenFreeMap](https://openfreemap.org/), con dati cartografici © collaboratori di [OpenStreetMap](https://www.openstreetmap.org/copyright), distribuiti con licenza [ODbL](https://opendatacommons.org/licenses/odbl/).
