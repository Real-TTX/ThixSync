<p align="center"><img src="branding/png/thixsync-full.png" alt="ThixSync" width="420"></p>

# ThixSync

Synchronisation und Backup für **Windows, macOS und Linux** – Teil der ThixApps. ThixSync hält Ordner zwischen Computer, USB-Laufwerk,
NAS, Server und Cloud gleich: **bidirektional**, als **Spiegel** oder als **Backup mit Versionen**. Konflikte erkennt es, alle
Änderungen zeigt es vorher in einer Vorschau, und Aufträge laufen von Hand, nach Zeitplan oder automatisch bei Änderungen – mit
Fortschritt, Geschwindigkeit (MB/s **und** Dateien/s) und Protokoll. Viele kleine Dateien kopiert ThixSync parallel.

![Synchronisationen](docs/images/main-jobs-light.png)

## Quellen und Ziele

Jeder Typ kann Quelle **und** Ziel sein – in jeder Kombination.

| Gruppe | Typen |
|---|---|
| **Lokal & Netzwerk** | Dieser Computer (Windows/macOS), externe Festplatten / USB-Laufwerke (erkannt an der Kennung, nicht am Buchstaben), SMB / CIFS, NFS, Synology NAS, QNAP NAS |
| **Server & Protokolle** | SFTP / SSH, FTP / FTPS, WebDAV / HTTPS, rsync über SSH, Hetzner Storage Box |
| **Cloud-Speicher** | Amazon S3 / S3-kompatibel, Google Drive, Microsoft OneDrive, SharePoint, Dropbox, Nextcloud / ownCloud, Backblaze B2, Wasabi, Azure Blob Storage, Google Cloud Storage, MEGA, pCloud, Box, Seafile |
| **ThixApps** | ThixSync Remote (PC zu PC, verschlüsselt, mit Kopplungscode), MatCloud (MatDrive) |
| **E-Mail** | IMAP-Postfach (Strato, IONOS, GMX, web.de, T-Online, iCloud … – der Server wird aus der Adresse gefunden), Gmail / Google Workspace (App-Passwort, Labels bleiben erhalten), Microsoft 365 / Outlook.com (Anmeldung im Browser) |

## Funktionen

- **Aufträge** mit einem oder mehreren Ordnerpaaren je Quelle und Ziel, Filtern (Muster, versteckte Dateien, Größe, Alter),
  Konfliktregeln (fragen, neuere gewinnt, Quelle/Ziel gewinnt, beide behalten), Versionen in `.thixsync/versions`,
  Erkennung von Umbenennungen, Prüfung nach dem Kopieren und einer Sicherheitsgrenze gegen Massenlöschungen.
- **Vorschau** (Analyse) mit allen geplanten Änderungen; Konflikte einzeln lösen.
- **Postfächer** ([docs/MAIL.md](docs/MAIL.md)): ein Ordner des Postfachs ist ein Ordner, jede Mail eine `.eml`-Datei
  (`2026-12-09 1432 Betreff ~3f9a1c07d2.eml` – derselbe Name auf jedem Server). Sichern (Postfach → NAS/Cloud), Zurückspielen
  und **Postfach umziehen** (Postfach → Postfach, auch zu einem anderen Anbieter) mit gelesen, markiert, beantwortet, Gmail-Labels
  und dem Eingangsdatum; die Sonderordner heißen überall gleich (Posteingang, Gesendet, Entwürfe, Spam, Archiv). Die Flags stehen
  auf der Dateiseite in `.mailbox.json` je Ordner; Gelöschtes kommt in den Papierkorb des Postfachs.
- **Wiederherstellen** aus jeder Sicherung (Backup oder Auftrag mit Versionen): Dateien und Ordner, jetzt oder als Version eines
  Laufs, zurück an den alten Ort oder woandershin – Vorhandenes wird nie ungefragt überschrieben.
- **Zeitpläne:** Intervall, täglich, wöchentlich, beim Start, bei Änderungen (lokale Ordner werden überwacht), verpasste Läufe nachholen.
- **Schnell:** zwei Bahnen – kleine Dateien mit voller Parallelität, große in Stücken –, Kopien mit dem Betriebssystem zwischen
  lokalen Ordnern, Anpassung an Ratenlimits der Clouds, globale Bandbreitengrenze.
- **Protokolle** jedes Laufs, durchsuchbar und filterbar.
- **MatCloud:** Aufträge und Verbindungen (ohne Passwörter) auf allen Computern gleich.
- **Kommandozeile** `thixsync-cli` (list, run, restore, status, runs, log, connections, test, pause, resume, export, import).
- **Setup, Autostart, Updates:** eigenes Setup, Start bei der Anmeldung, Updates über das Internet (auf Wunsch vollautomatisch);
  installierbar und aktualisierbar über den **MatLauncher**.

## Bilder

| Synchronisationen (hell) | Synchronisationen (dunkel) |
|---|---|
| ![Synchronisationen](docs/images/main-jobs-light.png) | ![Synchronisationen dunkel](docs/images/main-jobs-dark.png) |

| Läuft | Aktivität | Übersicht |
|---|---|---|
| ![Läuft](docs/images/main-jobs-running-light.png) | ![Aktivität](docs/images/main-activity-light.png) | ![Übersicht](docs/images/main-overview-light.png) |

| Vorschau mit Konflikten | Synchronisation bearbeiten | Ordnerpaare |
|---|---|---|
| ![Vorschau](docs/images/main-job-details-light.png) | ![Formular](docs/images/main-job-form-general-light.png) | ![Ordnerpaare](docs/images/main-job-form-pairs-light.png) |

| Geräte | Neue Verbindung | Zeitpläne |
|---|---|---|
| ![Geräte](docs/images/main-connections-light.png) | ![Typen](docs/images/main-connection-types-light.png) | ![Zeitpläne](docs/images/main-schedules-light.png) |

| Protokolle | Ein Lauf | Einstellungen › Remote |
|---|---|---|
| ![Protokolle](docs/images/main-protocol-light.png) | ![Lauf](docs/images/main-run-light.png) | ![Remote](docs/images/main-settings-remote-light.png) |

| Wiederherstellen | Postfach umziehen |
|---|---|
| ![Wiederherstellen](docs/images/main-job-restore-light.png) | ![Postfach umziehen](docs/images/main-mail-migration-light.png) |

## Bedienung

| Taste | Wirkung |
|---|---|
| `Strg/⌘ + 1 / 2 / 3 / 4` | Synchronisationen / Geräte / Zeitpläne / Protokolle |
| `Strg/⌘ + ,` | Einstellungen |
| `Strg/⌘ + N` | neue Synchronisation |
| `F5` | die gezeigte (bzw. erste) Synchronisation jetzt ausführen |
| `Enter` | im Formular: speichern; in einer Tabelle: die Zeile öffnen |
| `Strg/⌘ + B` | Menü ein- / ausklappen |
| `Esc` | zurück dorthin, wo die Seite geöffnet wurde |

Die Version unten links („Version 1.0.0 · release“) öffnet „Über ThixSync“.

## Installation

- **MatLauncher** (empfohlen): ThixSync im Store installieren – Updates kommen von dort.
- **Windows:** `ThixSyncSetup.exe` aus dem Release `release-channel` (Nightly: `nightly-channel`).
- **macOS:** `ThixSync-macOS-arm64.dmg` / `-x64.dmg`.
- **Linux** (x64): `ThixSync-linux-x64.tar.gz` entpacken und `./install.sh` starten – ohne Root-Rechte; `./install.sh --remove` entfernt es wieder.
- **Nur die Kommandozeile:** `ThixSync-CLI-win-x64.zip`, `ThixSync-CLI-macOS-{arm64,x64}.tar.gz`.

Mit dem Autostart (Standard) startet ThixSync bei der Anmeldung unsichtbar im Infobereich bzw. in der Menüleiste und führt dort die Zeitpläne aus.
**Anwendung ins Tray minimieren** (Einstellungen › Allgemein, auch beim Installieren gefragt, an als Standard): an – Schließen legt das
Fenster weg, Zeitpläne und Remote laufen weiter; auf dem Mac steht ThixSync nur bei offenem Fenster im Dock, sonst nur in der Menüleiste.
Aus – kein Symbol im Infobereich, Schließen beendet ThixSync, auf dem Mac ein normales Programm im Dock.

## Kommandozeile

```
thixsync-cli list
thixsync-cli run "Dokumente & Fotos" --preview
thixsync-cli run "Dokumente & Fotos"
thixsync-cli runs --job "Dokumente & Fotos" --limit 5
thixsync-cli restore "Fotos Backup" "2026/Sommerfest" --preview
thixsync-cli restore "Fotos Backup" "2026/Sommerfest" --to "NAS Wohnzimmer:/Zurück" --existing copy
thixsync-cli help
```

Exit-Codes: 0 erfolgreich, 1 Warnungen/Konflikte, 2 fehlgeschlagen, 3 falscher Aufruf, 4 nicht gefunden, 5 abgelehnt, 130 abgebrochen.

## Versionen, Kanäle, Updates

| Branch | Version | Desktop-Kanal |
|---|---|---|
| `main` | `0.1.<build>-<datum>` (z. B. `0.1.42-20261123`) | `release-channel` + Release `v<version>` |
| `dev` | `nightly-<build>-<datum>` | `nightly-channel` |
| sonst / lokal | `local-<datum>` | – (keine Updates) |

Jede installierte Version prüft beim Start und alle 6 Stunden ihren eigenen Kanal (abschaltbar); mit „Updates automatisch
installieren“ (Full-Auto-Update, bei neuen Installationen an) wird ohne Rückfrage aktualisiert und neu gestartet.
Nach „Update installieren“ im Fenster (oder einem Update bei offenem Fenster) kommt ThixSync mit seinem Fenster wieder; ein
automatisches Update im Hintergrund startet es wieder still im Infobereich bzw. in der Menüleiste.

## Für Administratoren

Richtlinien (Wert 1): Windows `HKLM\SOFTWARE\Policies\ThixSync`, macOS Konfigurationsprofil `info.schmoldt.thixsync`.

| Richtlinie | Wirkung |
|---|---|
| `LockConfiguration` | Einstellungen, Verbindungen und Aufträge nur lesbar (die Aufträge laufen weiter) |
| `DisableCloud` | keine Verbindung zur MatCloud |
| `DisableUpdates` | keine Update-Prüfung, keine Installation |
| `DisableDelete` | Aufträge löschen nirgends (Löschungen werden nicht übertragen) |
| `DisableCloudStorage` | keine Cloud-Speicher (S3, Google Drive, OneDrive …) als Quelle oder Ziel |
| `DisableRemote` | kein ThixSync Remote (keine Freigaben, keine Verbindungen zu anderen Computern) |
| `DisableMail` | keine Postfächer (IMAP, Gmail, Microsoft 365) als Quelle oder Ziel |

## Entwicklung

```
dotnet build ThixSync.slnx
dotnet test ThixSync.slnx
dotnet run --project src/ThixSync
dotnet run --project src/ThixSync -- --snapshot docs/images
```

Versionen: Release `<major>.<minor>.<build>-<datum>` (Branch `main`), Nightly `nightly-<build>-<datum>` (Branch `dev`), lokal
`local-<datum>`. Für Google Drive, OneDrive, SharePoint, Dropbox und Box braucht der Build App-Registrierungen:
[docs/APP-REGISTRIERUNG.md](docs/APP-REGISTRIERUNG.md). Aufbau und Regeln: [CLAUDE.md](CLAUDE.md).

© Matthias Schmoldt
