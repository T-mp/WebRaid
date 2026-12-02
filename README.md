# Status
Nur gelegentliche, sporadische Entwicklung. (TooManyProjectsException ;-( )

# WebRaid
## Idee
Die billigen (zum Teil kostenlosen) Angebote sind naturgemäß "unzuverlässig" (im Verhältnis zu teuer bezahlten) und auch in der Kapazität begrenzt.

"Früher" gabs doch mal die "**r**edundant **a**rray of **i**nexpensive **d**isks" kurz RAID (auch als "**r**edundant **a**rray of ***i**ndependent* **d**isks" bekannt ;-).  
Diesen Ansatz unabhängigen, billigen Speicher zusammen zu fassen, kann man auch auf Cloud-Speicher anwenden.

*Einfach* die „Disks“ durch Cloud-Storage tauschen und fertig. :innocent:

## Historie
Leider habe ich (auf die Schnelle) nix gefunden was dies umsetzt.

Da ich nicht nur Beruflich Software entwickle, habe ich dieses Projekt begonnen.  
Allerdings habe ich keine Lust auf Treiber schreiben und mir gefällt der Blockspeicher-Ansatz auch nicht so gut.  
So bin ich auf die Idee gekommen das Ganze Dateibasiert auf zu ziehen und als Schnittstelle für die Programme / die Betriebssysteme WebDav zu verwenden.

## Ziele
- Beliebiges Programm greift auf Dateien / Ordner zu. Das Betriebssystem erfüllt diese Anfrage in dem es transparent, über WebDav und diesen Dienst auf mehrere Cloud-Speicher zugreift.
- Wenn einige (nicht zu viele) Cloud-Speicher nicht verfügbar sind merkt das Programm nix.
- Cloud-Speicher können beliebig hinzugefügt werden und im Rahmen der genutzten Kapazitäten auch entfernt oder ausgetauscht werden. (Ohne nennenswerte Auswirkungen auf das verwendende Programm.)

## Entwicklung
Benötigt das [.NET 10 SDK](https://dotnet.microsoft.com/download).  
`dotnet build` und `dotnet test` im Hauptordner. Die CI baut zusätzlich lauffähige Pakete für `win-x64`, `linux-x64` und `linux-arm64` (Raspberry Pi 4 mit 64-bit Raspberry Pi OS).

### Einrichten über die Verwaltung
Der einfachste Weg: Dienst starten (`WebRaid.UI`) und im Browser `http://127.0.0.1:8765/_verwaltung/` öffnen.

1. **Schlüssel anlegen**: Der Wiederherstellungscode wird genau einmal angezeigt. Ausdrucken und sicher aufbewahren. Auf einem neuen Rechner stattdessen den Code eingeben.
2. **Konten hinzufügen**: WebDAV-Zugänge (Web.de, GMX, Nextcloud, …) oder Ordner, z.B. auf einer USB-Platte. „Testen“ schreibt, liest und löscht einen kleinen Eintrag. Konten desselben Anbieters bekommen dieselbe Ausfallgruppe.
3. **Redundanz** einstellen (Daten- und Paritätsblöcke, Aufbewahrung, Zwischenspeicher).
4. Optional: **Zugriff aus dem Heimnetz** mit Benutzern, **Prüflauf** und **Laufwerksbuchstabe**.

Sobald Schlüssel und genug Konten da sind, ist das Laufwerk bereit; vorher antwortet es mit „nicht bereit“ und einem Hinweis auf die Verwaltung.

- Die Einstellungen liegen in `%LOCALAPPDATA%\WebRaid\einstellungen.json` bzw. `~/.local/share/WebRaid/einstellungen.json`; ein anderer Ort geht über `"Einstellungen": "Pfad"` in der `appsettings.json`.
- Passwörter der Konten stehen dort nur verschlüsselt, mit einem aus dem Hauptschlüssel abgeleiteten Schlüssel.
- Was in der Verwaltung eingestellt ist, hat Vorrang vor der `appsettings.json`. Konten aus der `appsettings.json` lassen sich mit „In die Verwaltung übernehmen“ umziehen; danach können die Passwörter dort raus.
- Die Verwaltung ist wie das Laufwerk geschützt: vom eigenen Rechner frei, aus dem Heimnetz nur über HTTPS mit Anmeldung. Änderungen werden nur aus der Seite selbst angenommen, nicht von fremden Webseiten.
- Der Name `_verwaltung` im Wurzelordner des Laufwerks ist dadurch belegt.

Die folgenden Abschnitte beschreiben dasselbe für die Einrichtung von Hand über die `appsettings.json`.

### WebDAV-Knoten konfigurieren
Ein WebDAV-Knoten deckt alle Anbieter mit WebDAV-Zugang ab (z.B. Web.de, GMX, Nextcloud). Beispiel:

```json
"WebDavNode": {
  "Knoten": [
    { "Name": "WebDe1", "Url": "https://webdav.smartdrive.web.de/webraid", "Benutzer": "...", "Passwort": "..." },
    { "Name": "Nextcloud1", "Url": "https://cloud.example.org/remote.php/dav/files/thomas/webraid" }
  ]
}
```

- Nur `https://` ist erlaubt (Ausnahme: `localhost`, oder ausdrücklich `"UnsicheresHttpErlauben": "true"`).
- Zugangsdaten nicht in `appsettings.json` einchecken, sondern z.B. per `dotnet user-secrets` oder Umgebungsvariablen (`WebDavNode__Knoten__0__Passwort`) setzen.
- Ob der eigene Tarif WebDAV-Zugriff erlaubt, ist beim jeweiligen Anbieter zu prüfen.

### RAID konfigurieren
Der RAID-Knoten fasst die Knoten zusammen, verschlüsselt alles und verteilt es per Reed-Solomon. Beispiel:

```json
"RaidNode": {
  "Name": "Thomas",
  "Knoten": [ "WebDe1", "Gmx1", "Nextcloud1" ],
  "DatenBloecke": 2,
  "ParitaetsBloecke": 1,
  "Ausfallgruppen": { "WebDe1": "UnitedInternet", "Gmx1": "UnitedInternet" }
}
```

- `Knoten` leer oder weggelassen: alle konfigurierten Knoten.
- `AufbewahrungTage` (Standard 7): so lange bleiben überschriebene und gelöschte Dateien wiederherstellbar, z.B. nach einem Versehen oder einem Verschlüsselungstrojaner. Kostet Platz für jede in dieser Zeit geänderte Datei; `0` löscht sofort.
- `Ausfallgruppen`: Knoten, die gemeinsam ausfallen können (gleicher Anbieter), zählen als einer. k + m darf die Zahl der Gruppen nicht übersteigen.
- Schlüsseldatei und Versionsregister liegen in `Datenordner`, Standard ist `%LOCALAPPDATA%\WebRaid\<Name>` bzw. `~/.local/share/WebRaid/<Name>`.
- `Schutz`: unter Windows standardmäßig `dpapi` (die Schlüsseldatei öffnet sich nur unter demselben Windows-Konto, der Dienst startet ohne Eingabe). Sonst `passphrase` (Argon2id); die Passphrase kommt aus `PassphraseDatei` (z.B. `%CREDENTIALS_DIRECTORY%/webraid` bei systemd) oder der Umgebungsvariable `WEBRAID_PASSPHRASE`.
- Die Schlüsseldatei wird nie automatisch angelegt. Beim Anlegen entsteht ein **Wiederherstellungscode** (14 Gruppen à 4 Zeichen). Ihn ausdrucken und sicher aufbewahren: ohne Schlüsseldatei und ohne Code sind die Daten verloren.
- Ein falscher Schlüssel (z.B. der Code eines anderen RAIDs) wird anhand eines Prüfwerts auf den Knoten erkannt und abgewiesen.
- `RaidNode.Pruefen(adresse)` prüft eine Datei samt aufbewahrter Versionen: fehlende oder beschädigte Blöcke werden neu berechnet und, wenn ein Knoten dauerhaft weg ist, auf einen anderen Knoten verlegt; abgelaufene Versionen werden entfernt.

### Laufwerk verbinden (Windows)
Der Dienst (`WebRaid.UI`) stellt das RAID per WebDAV unter `http://127.0.0.1:8765/` bereit, nur für den eigenen Rechner. Angenommen werden nur Anfragen an `localhost`, `127.0.0.1` oder `[::1]`; damit kann eine fremde Webseite im Browser nicht über einen umgebogenen DNS-Namen (DNS-Rebinding) auf die Dateien zugreifen.

1. Dienst starten: `WebRaid.UI`
2. Einrichten über `http://127.0.0.1:8765/_verwaltung/`, siehe oben. Von Hand: Knoten und `RaidNode` in der `appsettings.json` eintragen und den Schlüssel mit `WebRaid.UI schluessel-anlegen` anlegen (auf einem neuen Rechner `WebRaid.UI schluessel-wiederherstellen CODE`).
3. Laufwerk verbinden: `net use W: http://127.0.0.1:8765/` oder im Explorer „Netzlaufwerk verbinden“.

Hinweise zum Windows-WebDAV-Client (Dienst „WebClient“):
- Er lädt standardmäßig höchstens 50 MB je Datei. Für größere Dateien in der Registry unter
  `HKLM\SYSTEM\CurrentControlSet\Services\WebClient\Parameters` den Wert `FileSizeLimitInBytes` auf `0xFFFFFFFF` (4 GB) setzen und den Dienst „WebClient“ neu starten.
- Unter Linux geht es z.B. mit `davfs2` oder direkt im Dateimanager (`dav://127.0.0.1:8765/`).

Lokal liegen nur verschlüsselte Segmente im Zwischenspeicher (`CacheMB`, Standard 1024) im Datenordner.

### Dauerbetrieb
- **Autostart (Windows):** `WebRaid.UI autostart-einrichten` startet WebRaid bei jeder Anmeldung unter dem eigenen Konto, ohne Fenster (es blitzt höchstens kurz auf); `autostart-entfernen` nimmt das zurück. Keine Administratorrechte nötig, die DPAPI-Schlüsseldatei öffnet sich ohne Eingabe. Warnungen und Fehler stehen dann in der Ereignisanzeige unter „Anwendung“.
- **Als Windows-Dienst** (läuft auch ohne Anmeldung) geht es ebenfalls, z.B. `sc create WebRaid binPath= "C:\WebRaid\WebRaid.UI.exe" obj= .\thomas password= ...`. Der Dienst muss unter dem Konto laufen, mit dem die Schlüsseldatei angelegt wurde (DPAPI), und kann kein Laufwerk für die Anmeldesitzung verbinden.
- **Laufwerk automatisch verbinden:** `"Laufwerk": { "Buchstabe": "W:" }` verbindet das Laufwerk nach jedem Start in der Anmeldesitzung. Läuft WebRaid als Windows-Dienst, geht das nicht; dann einmalig `net use W: http://127.0.0.1:8765/ /persistent:yes`.
- **Prüflauf:** Im Hintergrund wird regelmäßig alles geprüft und repariert, auch abgelaufene Versionen und der Papierkorb werden aufgeräumt (`"Pruefung": { "IntervallTage": 7 }`, `0` schaltet ab). Ein Lauf liest alle Blöcke einmal, kostet also Übertragungsvolumen in Höhe des belegten Platzes. Der Zeitpunkt des letzten Laufs steht in `letzte-pruefung.txt` im Datenordner.
- **Pi / Linux:** Läuft als systemd-Dienst (`Type=notify`), z.B.:

  ```ini
  [Service]
  Type=notify
  ExecStart=/opt/webraid/WebRaid.UI
  User=webraid
  LoadCredential=webraid:/etc/webraid/passphrase
  Environment=RaidNode__PassphraseDatei=%%CREDENTIALS_DIRECTORY%%/webraid
  ```

### Zugriff aus dem Heimnetz (z.B. Pi)
Standardmäßig nimmt WebRaid nur Anfragen vom eigenen Rechner an. Für andere Rechner:

Benutzer und Freischaltung gehen auch in der Verwaltung (Abschnitt 4); HTTPS-Adresse und Zertifikat stehen in jedem Fall in der `appsettings.json` (Schritt 2, `Kestrel`).

1. Passwort-Hash erzeugen: `WebRaid.UI passwort-hash` (fragt das Passwort zweimal ab).
2. In der Konfiguration:
   ```json
   "WebDav": {
     "NurLokal": false,
     "Benutzer": [ { "Name": "thomas", "PasswortHash": "pbkdf2-sha256$600000$..." } ]
   },
   "Kestrel": {
     "Endpoints": {
       "Lokal": { "Url": "http://127.0.0.1:8765" },
       "Heimnetz": { "Url": "https://0.0.0.0:8766", "Certificate": { "Path": "webraid.pfx", "Password": "..." } }
     }
   }
   ```
3. Verbinden mit `net use W: https://pi:8766/ /user:thomas`.

- Aus dem Heimnetz geht es nur über HTTPS und mit Anmeldung. Ohne HTTPS würde das Passwort lesbar durchs Netz gehen; der Windows-Client schickt es dann ohnehin nicht.
- Das Zertifikat muss auf den Clients als vertrauenswürdig eingetragen sein. Ein selbst ausgestelltes Zertifikat reicht, z.B. `openssl req -x509 -newkey rsa:3072 -nodes -days 3650 -subj "/CN=pi" -addext "subjectAltName=DNS:pi" -keyout k.pem -out c.pem && openssl pkcs12 -export -inkey k.pem -in c.pem -out webraid.pfx`.
- Anfragen von fremden Webseiten (`Origin` passt nicht zum Host) werden auch mit Anmeldung abgewiesen.

## Rechtliches

### Lizenz
WebRaid steht unter der [PolyForm Noncommercial License 1.0.0](LICENSE): Private und andere nicht-kommerzielle Nutzung, Änderung und Weitergabe sind erlaubt.
Wer WebRaid gewerblich nutzen möchte, meldet sich bitte über die [Issues](https://github.com/T-mp/WebRaid/issues); das entscheide ich im Einzelfall.

WebRaid ist ein privates Hobbyprojekt ohne jede Geschäftstätigkeit: kein Verkauf, keine Spenden, kein bezahlter Support.

### Keine Gewähr
WebRaid ist experimentell. Es wird unentgeltlich und ohne Gewähr bereitgestellt; eine Haftung besteht nur, soweit sie gesetzlich nicht ausgeschlossen werden kann.  
**WebRaid ersetzt keine Datensicherung.** Wer Schlüsseldatei und Wiederherstellungscode verliert, verliert alle Daten. Wichtige Daten zusätzlich anderweitig sichern.

### Cloud-Anbieter
Ob ein Anbieter diese Nutzung erlaubt, regeln allein dessen AGB; das prüft jeder Nutzer für seine eigenen Konten. Besonders zu beachten:
- Mehrere kostenlose Konten beim selben Anbieter sind oft untersagt und können zur Sperrung aller Konten führen.
- WebDAV- oder API-Zugriff ist nicht in jedem Tarif enthalten; Prüfläufe erzeugen Datenverkehr in Höhe des belegten Platzes.
- Unbenutzte Gratis-Konten werden bei manchen Anbietern nach einiger Zeit gelöscht.

Web.de, GMX, Nextcloud, Google Drive und OneDrive sind Marken ihrer jeweiligen Inhaber. WebRaid steht in keiner Verbindung zu diesen Anbietern.

### Verschlüsselung und Datenschutz
- Dateiinhalte werden vor dem Hochladen mit ChaCha20-Poly1305 verschlüsselt, Dateinamen und Pfade per HMAC-SHA256 verschleiert und die Blöcke per Reed-Solomon auf mehrere Anbieter verteilt. Kein einzelner Anbieter kann Inhalte oder Namen lesen.
- Sichtbar bleiben für die Anbieter: das Konto, die IP-Adresse, Zeitpunkte sowie Anzahl und ungefähre Größe der Blöcke.
- Die Verschlüsselung wurde nicht unabhängig geprüft.
- WebRaid sendet keine Daten an den Entwickler und enthält keine Telemetrie.
- Für die private Nutzung im eigenen Haushalt gilt die DSGVO nicht (Art. 2 Abs. 2 lit. c). Wer WebRaid beruflich oder für Daten anderer einsetzt, muss die Anforderungen der DSGVO (z.B. Auftragsverarbeitung mit jedem Anbieter) selbst klären.
- Wer in einem Land mit Beschränkungen für Verschlüsselungssoftware lebt, prüft selbst, ob er WebRaid nutzen darf.

### Verwendete Verfahren und Bibliotheken
Die Verfahren sind offen veröffentlicht: Reed-Solomon (eigene Implementierung), WebDAV (RFC 4918), ChaCha20-Poly1305 (RFC 8439), HKDF (RFC 5869), Argon2id (RFC 9106).  
Mitgelieferte Bibliotheken und ihre Lizenzen stehen in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) (u.a. NWebDav, Konscious.Security.Cryptography, Microsoft.Extensions; alle MIT).

Ob einzelne Verfahren in bestimmten Ländern durch Patente berührt sind, habe ich nicht geprüft; das liegt bei der jeweiligen Nutzung in der Verantwortung des Nutzers.

### Kontakt
Wer meint, dass WebRaid seine Rechte verletzt, meldet sich bitte über die [Issues](https://github.com/T-mp/WebRaid/issues). Ich kümmere mich zügig darum.
