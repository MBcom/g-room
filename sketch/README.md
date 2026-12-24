# MeetRoom – Google-Meet-Raumsystem auf Standard-Hardware

Ein Linux-PC, drei Monitore, zwei IP-Kameras (RTSP), USB-Sprechermikro und Shure Stem.
Gesteuert wird per Touch-Kalender, konfiguriert im Web-Admin-Portal. Es wird **keine** Google-Meet-Hardware-Lizenz benötigt: Das System steuert echte Chrome-Instanzen im Kiosk-Modus.

```
 PTZ-Kamera ──RTSP──► ffmpeg ──► /dev/video10 ("MeetRoom Cam 1") ──► Chrome A  ──► Monitor 1: Teilnehmer   (Mic + Ton)
 Kamera 2   ──RTSP──► ffmpeg ──► /dev/video11 ("MeetRoom Cam 2") ──► Chrome B  ──► Monitor 2: Präsentation (stumm)
 USB-Mic ─┐                                                           Chrome C  ──► Monitor 3: Touch-Kalender
 Stem Hub ┴─► PipeWire-Mix ─► WebRTC-AEC ─► "MeetRoom-Mic" (Default) ─► Chrome A
                                                       ▲
      MeetRoom (.NET 8): CDP-Steuerung · Google Calendar API · Admin-Portal :5080
```

## Funktionsweise

| Baustein | Umsetzung |
|---|---|
| Kameras | `ffmpeg` zieht RTSP und schreibt in `v4l2loopback`. Chrome sieht dadurch normale Webcams. Fällt eine Kamera aus, läuft ein Platzhalterbild weiter, damit Meet die Kamera nicht verliert. Danach folgt ein automatischer Reconnect. |
| Kamerazuordnung | Pro Instanz wird ein Init-Skript injiziert, das `enumerateDevices`/`getUserMedia` auf die konfigurierte Kamera filtert. Chrome A sieht so nur Kamera 1, Chrome B nur Kamera 2. |
| Audio | PipeWire mischt alle Eingänge in `meetroom_mix`, optional mit WebRTC-Echounterdrückung. Ergebnis ist die Standardquelle „MeetRoom-Mic“. |
| Browser | 3 Chrome-Prozesse mit eigenem Profil, eigenem CDP-Port und Kiosk-Fenster auf der jeweiligen Monitorposition. Es gibt keine Automation-Flags, deshalb funktionieren Google-Login und Meet normal. Ein Watchdog startet abgestürzte Instanzen neu. |
| Meet-Steuerung | Ein eigener CDP-Client (ohne Playwright). Ein DOM-Agent (`Assets/meet-agent.js`) erledigt Dialoge, Mic/Kamera-Vorauswahl, „Jetzt teilnehmen“, Layout, Status und Verlassen. Meet wird mit `?hl=de` geladen, damit die Beschriftungen stabil bleiben. |
| Selektoren | `meet-selectors.json` enthält Regex-Listen und ist im Admin-Portal editierbar. Ändert Google die Oberfläche, reicht ein Eintrag, kein Rebuild. |
| Kalender | Google Calendar REST mit Service-Account und Domain-Wide-Delegation. Das JWT wird selbst signiert. Private Termine erscheinen als „Privater Termin“. Meet-Links gehen nie an den Client: Gestartet wird über die Termin-ID, Ad-hoc nur mit validiertem Meet-Code. |
| Überwachung | Beendet der Host das Meeting oder ist das Terminende plus Karenz erreicht, verlässt der Raum das Meeting automatisch, und die Screens gehen zurück auf Idle. |

## Installation (Ubuntu Server 24.04)

```bash
git clone … meetroom && cd meetroom
sudo ./deploy/setup.sh      # gibt das generierte Admin-Passwort aus
sudo reboot
```
Danach `http://<raum-pc>:5080/admin/` aufrufen (Benutzer `admin`).

1. **Bildschirme** › „Monitore aus xrandr übernehmen“. Die Reihenfolge ggf. in `~/.xinitrc` per `xrandr` fixieren.
2. **Kameras** › IP, Zugangsdaten und RTSP-Pfad eintragen › „Snapshot testen“.
3. **Audio** › Quellen wählen (siehe Shure Stem unten) › „Übernehmen & neu starten“.
4. **Google-Konten:** Bei „Teilnehmer“ und „Präsentation“ jeweils „Google-Login öffnen“ wählen, am Bildschirm anmelden (Tastatur nötig), dann „Zurück in Kiosk“.
   Empfohlen sind **zwei Raumkonten** (z. B. `raum-x@`, `raum-x-praesi@`). Mit nur einem Konto muss in `meet-selectors.json` „Auch hier teilnehmen“ passen. „Hierher wechseln“ ist absichtlich nicht enthalten, weil es Instanz A aus dem Call werfen würde.
5. **Kalender:** Service-Account-JSON nach `/var/lib/meetroom/service-account.json` legen (`chmod 600`, Besitzer `meetroom`). In der Admin-Konsole die Domainweite Delegation für `calendar.readonly` freigeben. Kalender-ID ist die Raumressource, impersoniert wird das Raumkonto.
6. **Status** › Test-Meeting mit einem Meet-Code.

## Shure Stem – Netzwerk-Audio

Der Stem Hub liefert ein Raumsignal (Mix aller Stem-Geräte inkl. AEC) auf **zwei** Wegen:

| Weg | Konfiguration | Bewertung |
|---|---|---|
| **USB** vom Hub zum PC | Typ „Lokales Gerät“, Quelle „Stem Hub“ | Einfachster und stabilster Weg, offizieller Pfad. |
| **Dante-Port** (RJ45, 1 Kanal) + **Dante AVIO USB** | Typ „Lokales Gerät“, Quelle „Dante AVIO“ | Wenn der PC nicht am Hub stehen kann. Kostet ca. 150 €, ist robust. |
| Dante im **AES67-Modus** → RTP/Multicast | Typ „AES67/RTP“, Multicast und Port aus dem Dante Controller | Ohne Zusatzhardware. Voraussetzung: Das Gerät kann AES67, und PTP läuft im Netz. Vorher im Dante Controller prüfen. |
| Reverse-engineerter Dante-Empfänger ([Inferno](https://github.com/teodly/inferno), ALSA-Plugin) | Typ „Lokales Gerät“ | Experimentell, nicht für den Produktivbetrieb. |

Das proprietäre Stem-Steuerprotokoll muss nicht reverse-engineert werden. Audio kommt standardisiert über USB oder Dante. Läuft der gesamte Raumton über den Stem Hub, sollte die PipeWire-AEC aus sein, weil der Hub selbst AEC macht. Werden USB-Sprechermikro und Stem gemischt, AEC an lassen.

## Grenzen / Betrieb

- **Meet-UI-Automation ist inoffiziell.** Google ändert die Oberfläche gelegentlich. Dann im angemeldeten Profil die neuen `aria-label`s in den Selektoren nachtragen. Logs gibt es im Admin unter „Logs“.
- Rechtlich: eigene Workspace-Konten, die einem Meeting normal beitreten, also kein Bot-Zugriff auf fremde Daten. Trotzdem intern abstimmen.
- Kamerapasswörter liegen in `/var/lib/meetroom/config.json` (0600, Verzeichnis 0700) und werden in der API maskiert.
- Admin-Portal: Basic Auth über HTTP. Nur im Management-VLAN freigeben oder einen Reverse-Proxy mit TLS/Keycloak davorsetzen. Die Touch-API (`/api/meeting/*`) ist nur von localhost erreichbar.
- Noch nicht drin: PTZ-Presets (VISCA-over-IP/ONVIF), Lautstärkeregler im Touch-UI, automatisches Fixieren der Präsentationskachel über die Spotlight-Ansicht hinaus.

## Entwicklung

```bash
dotnet run                                  # DataDir via MEETROOM_DATA=./data
Xvfb :99 -screen 0 5760x1080x24 &           # 3 virtuelle Monitore, in config.json xDisplay=":99"
```
Projekt ohne NuGet-Abhängigkeiten (.NET 8 BCL only).
