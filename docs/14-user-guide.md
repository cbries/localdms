# 14 Benutzerhandbuch

Dieses Handbuch erklärt die tägliche Arbeit mit HomeDMS – für alle im Haushalt, die Dokumente ablegen, suchen und
prüfen, und für die Person, die HomeDMS verwaltet. Technische Vorkenntnisse brauchen Sie nicht.

HomeDMS läuft vollständig bei Ihnen zu Hause. Dokumente, Texterkennung, Suche und KI bleiben auf Ihrem Rechner; nichts
wird in eine Cloud übertragen. Wie HomeDMS installiert wird, beschreibt [3 Installation](03-installation.md).

**So funktioniert es in einem Satz:** Sie laden Dokumente hoch oder legen sie in einen Ordner. HomeDMS liest den Text
(bei Scans per Texterkennung), schlägt mit lokaler KI Titel, Typ, Kategorie und Absender vor und macht alles
durchsuchbar. Sie prüfen die Vorschläge im Posteingang und finden später alles über die Suche oder den Assistenten.

Begriffe in „Anführungszeichen“ sind Beschriftungen aus der Oberfläche. Wege durch das Menü sind fett gesetzt, z. B.
**Einstellungen → Quellen**.

**Inhalt**

1. [Erste Schritte](#141-erste-schritte)
2. [Rollen und Rechte](#142-rollen-und-rechte)
3. [Dokumente hinzufügen](#143-dokumente-hinzufügen)
4. [Suchen und Finden](#144-suchen-und-finden)
5. [Dokumente ansehen und bearbeiten](#145-dokumente-ansehen-und-bearbeiten)
6. [Posteingang prüfen](#146-posteingang-prüfen)
7. [Kategorien und Regeln](#147-kategorien-und-regeln)
8. [Dokumentenassistent](#148-dokumentenassistent)
9. [Steuern und Exporte](#149-steuern-und-exporte)
10. [Verarbeitung beobachten](#1410-verarbeitung-beobachten)
11. [Administration](#1411-administration)
12. [Tastenkürzel](#1412-tastenkürzel)
13. [Häufige Fragen](#1413-häufige-fragen)

## 14.1 Erste Schritte

### Ersteinrichtung

Beim allerersten Aufruf öffnet HomeDMS den Assistenten „Willkommen bei HomeDMS“. Alle Angaben lassen sich später
unter **Einstellungen** ändern.

Für die Ersteinrichtung ist ein einmaliger Einrichtungscode erforderlich. Den Link mit Code zeigt `install.sh` am
Ende an; alternativ finden Sie den Code in `data/setup-token` oder mit
`docker compose logs web | grep Einrichtungscode`. Damit kann kein anderes Gerät im Heimnetz die Einrichtung vor Ihnen
abschließen. Nach der Anlage des Administrators wird der Code ungültig.

1. **„Administrator anlegen“**: Anzeigename, Benutzername und Passwort.
   - Der Benutzername ist mit `admin` vorbelegt. Erlaubt sind 3–64 Zeichen aus Buchstaben, Ziffern und `.` `_` `@` `-`.
   - Das Passwort braucht mindestens 10 Zeichen, davon mindestens 4 verschiedene. Eine Passphrase aus mehreren Wörtern
     ist sicher und gut zu merken.
2. **„Vorhandene Ordner einbinden“**: Haken Sie die freigegebenen Ordner an, die HomeDMS als Archiv übernehmen soll.
   - Eingebundene Ordner werden nur **gelesen**. HomeDMS verändert, verschiebt oder löscht dort keine Dateien.
   - Jeder Ordner wird als Quelle „Archiv <Ordnername>“ angelegt und sofort durchsucht.
   - Zusätzlich überwacht HomeDMS immer den Eingangsordner (siehe [14.3](#143-dokumente-hinzufügen)).
3. **„Lokale KI (Ollama)“**: Mit „KI-Funktionen aktivieren (Klassifizierung, Zusammenfassung, semantische Suche,
   Assistent)“ schalten Sie die KI ein.
   - Sind bereits Modelle installiert, wählen Sie „Sprachmodell“ und „Embedding-Modell (semantische Suche)“ oder lassen
     „Automatisch wählen“ stehen.
   - Ist Ollama noch nicht erreichbar, ist das kein Problem: Suche, OCR und Archiv funktionieren trotzdem, und die
     KI-Auswertung startet automatisch, sobald Ollama verfügbar ist.

Nach „Einrichtung abschließen“ sind Sie direkt angemeldet. Neue Modelle laden Sie später unter
**Einstellungen → KI-Modelle** – immer erst nach Ihrer ausdrücklichen Bestätigung.

### Anmelden und Abmelden

- **Anmelden:** Melden Sie sich mit „Benutzername“ und „Passwort“ an.
  - „Angemeldet bleiben“ ist vorausgewählt. Die Anmeldung bleibt damit auch nach dem Schließen des Browsers erhalten.
  - Nach 12 Stunden ohne Nutzung müssen Sie sich neu anmelden.
- **Fehlversuche:** Nach 5 falschen Passwörtern wird das Konto für 5 Minuten gesperrt. Sie sehen dann „Zu viele
  Fehlversuche – das Konto ist für einige Minuten gesperrt.“
- **Passwort vergessen?** Ein Administrator kann es unter **Einstellungen → Benutzer** neu setzen.
- **Abmelden:** Klicken Sie unten in der Seitenleiste auf „Abmelden“.

### Die Oberfläche im Überblick

**Seitenleiste:**

| Menüpunkt | Inhalt | Sichtbar für |
|---|---|---|
| Start | Begrüßung, Kennzahlen, zuletzt hinzugefügte und angesehene Dokumente, gespeicherte Suchen | alle |
| Dokumente | Suche, Filter, Liste aller Dokumente, Papierkorb | alle |
| Posteingang | Dokumente, die noch geprüft werden sollten. Die Zahl am Menüpunkt nennt die offenen Dokumente | alle |
| Assistent | Fragen in natürlicher Sprache an Ihre Dokumente | alle |
| Steuern & Berichte | Jahresübersicht steuerrelevanter Belege mit Export | alle |
| Kategorien & Regeln | Dokumenttypen, Kategorien, Tags, Absender und Regeln pflegen | Benutzer, Administratoren |
| Verarbeitung | Fortschritt, Aufträge (Jobs) und Live-Protokoll. Die Zahl nennt offene Jobs oder, rot, fehlgeschlagene | alle |
| Einstellungen | Administration | Administratoren |

Unten in der Seitenleiste stehen Ihr Name und Ihre Rolle. Ein Klick darauf öffnet „Mein Profil“.

**Kopfzeile:**

- **Suchfeld** „Dokumente durchsuchen … (z. B. Rechnung Telekom 2024)“. Mit der Taste `/` springen Sie hinein.
- **Statusanzeige.** Sie wird alle 10 Sekunden aktualisiert; ein Klick öffnet „Verarbeitung“.

  | Anzeige | Bedeutung |
  |---|---|
  | „Bereit“ | Der Verarbeitungsdienst läuft, nichts ist offen |
  | „Verarbeite · N“ | N Aufträge laufen oder warten |
  | „Bereit · N Fehler“ | Nichts in Arbeit, aber N Aufträge sind fehlgeschlagen |
  | „Pausiert“ / „Pausiert · N wartend“ | Ein Administrator hat die Verarbeitung angehalten |
  | „Worker offline“ | Der Verarbeitungsdienst läuft nicht. Import, OCR und KI ruhen |
  | „Keine Verbindung“ | Der Server ist gerade nicht erreichbar |
  | „Abgemeldet“ | Ihre Sitzung ist abgelaufen – bitte neu anmelden |

- **„Hochladen“** (Benutzer und Administratoren), siehe [14.3](#143-dokumente-hinzufügen).
- **„Farbschema wechseln“** (Sonne/Mond-Symbol). Es wechselt reihum zwischen „wie System“, „Hell“ und „Dunkel“. Die
  Wahl wird für Ihr Konto gespeichert.

**Mein Profil:**

- Unter „Persönliche Angaben“ ändern Sie Anzeigename, „E-Mail (optional)“ und „Farbschema“.
- Unter „Passwort ändern“ setzen Sie ein neues Passwort. Andere angemeldete Sitzungen enden danach innerhalb weniger
  Minuten.

**Startseite:**

- Die Startseite begrüßt Sie mit der Zahl der Dokumente im Archiv und in Verarbeitung.
- Die Schaltflächen „N Dokument(e) prüfen“ und „Assistent fragen“ führen direkt zur Arbeit.
- Darunter folgen ein großes Suchfeld und die Kacheln „Dokumente“, „Zu prüfen“, „In Verarbeitung“ und „Steuer <Jahr>“.
- Die Listen zeigen „Zuletzt hinzugefügt“, „Gespeicherte Suchen“, „Zuletzt angesehen“ und „Kategorien“.
- Hinweise wie „KI eingeschränkt“ oder „Semantische Suche inaktiv“ zeigen, dass ein Administrator unter
  **Einstellungen → KI-Modelle** etwas einrichten sollte.

## 14.2 Rollen und Rechte

Es gibt drei Rollen. Ein Administrator vergibt sie unter **Einstellungen → Benutzer**; eine geänderte Rolle gilt ab der
nächsten Anmeldung.

| Aufgabe | Leser | Benutzer | Administrator |
|---|:---:|:---:|:---:|
| Suchen, Dokumente ansehen und herunterladen | ja | ja | ja |
| Dokumentenassistent nutzen | ja | ja | ja |
| Steuerübersicht ansehen und exportieren (XLSX, CSV, ZIP) | ja | ja | ja |
| Eigene gespeicherte Suchen, Farbschema, eigenes Passwort | ja | ja | ja |
| Posteingang und Jobstatus ansehen | ja | ja | ja |
| Verarbeitungsprotokoll ansehen | – | ja | ja |
| Dokumente hochladen | – | ja | ja |
| Angaben bearbeiten, prüfen und bestätigen, Sammelaktionen | – | ja | ja |
| Dokumente neu verarbeiten lassen | – | ja | ja |
| In den Papierkorb verschieben und wiederherstellen | – | ja | ja |
| Steuerbelege bestätigen, ablehnen, zurücksetzen | – | ja | ja |
| „Kategorien & Regeln“ pflegen | – | ja | ja |
| Fehlgeschlagene Jobs wiederholen, einzelne Jobs abbrechen | – | ja | ja |
| Verarbeitung pausieren, „Wartende abbrechen“ | – | – | ja |
| Dokumente „Endgültig löschen“, „Papierkorb leeren“ | – | – | ja |
| Einstellungen, Quellen, KI-Modelle, Benutzer, System, Änderungsprotokoll | – | – | ja |

Was Ihre Rolle nicht erlaubt, wird gar nicht erst angezeigt. Ein Leser sieht zum Beispiel keine Schaltfläche
„Hochladen“ und kann die Angaben eines Dokuments nur lesen.

## 14.3 Dokumente hinzufügen

### Hochladen im Browser

Hochladen dürfen Benutzer und Administratoren. Es gibt drei Wege:

1. Klicken Sie oben auf „Hochladen“ oder drücken Sie die Taste `u`.
2. Ziehen Sie Dateien per Drag & Drop an eine beliebige Stelle der Seite. Es erscheint „Dateien hier ablegen“.
3. Ziehen Sie ganze **Ordner** auf die Seite. HomeDMS übernimmt auch alle Unterordner.

Gut zu wissen:

- **Ignorierte Dateien:** Versteckte Dateien (Name beginnt mit `.`), Office-Sperrdateien (`~$…`) sowie `thumbs.db` und
  `desktop.ini` werden übersprungen.
- **Große Mengen:** Bei mehr als 100 Dateien fragt HomeDMS nach. Für große Bestände ist ein eingebundener Ordner
  meist besser geeignet, weil die Dateien dann nicht kopiert werden (siehe unten).
- **Fortschritt:** Das Fenster „Uploads“ zeigt jede Datei mit Prozentangabe und danach ihr Ergebnis:

  | Ergebnis | Bedeutung |
  |---|---|
  | „Importiert“ | Neues Dokument angelegt |
  | „Bereits vorhanden“ | Inhaltlich identische Datei ist schon im Archiv – es entsteht kein Duplikat |
  | „Wiederhergestellt“ | Das Dokument lag im Papierkorb und wurde zurückgeholt |
  | „Abgelehnt“ | Nicht übernommen, z. B. weil das Format nicht unterstützt wird oder die Datei leer oder zu groß ist |
  | „Fehler“ | Die Übertragung ist fehlgeschlagen; laden Sie die Datei erneut hoch |
- **Abschluss:** Am Ende meldet HomeDMS „N Dateien hochgeladen: N neu, N bereits vorhanden, N fehlgeschlagen. Die
  Verarbeitung (Text, OCR, KI) läuft im Hintergrund.“
- **Seite offen lassen:** Lassen Sie die Seite offen, bis alle Uploads fertig sind. Der Browser warnt, wenn Sie sie
  vorher verlassen.
- **Größenlimit:** Die Obergrenze je Datei legt der Administrator fest („Maximale Dateigröße“, Standard 250 MB).

Hochgeladene Dateien liegen sicher im DMS-Speicher (Quelle „Uploads“). Ob eine Datei schon vorhanden ist, erkennt
HomeDMS am Inhalt, nicht am Dateinamen.

### Eingangsordner

Dateien, die Sie in den **Eingangsordner** legen, übernimmt HomeDMS automatisch. In der Standardinstallation ist das
`./data/inbox` im HomeDMS-Verzeichnis; den genauen Pfad zeigt **Einstellungen → System & Wartung** unter
„Speicherorte“ (Eintrag „Eingang“).

Der Ordner eignet sich als Ziel für Scanner oder Mailprogramm. HomeDMS legt von jeder Datei eine eigene Kopie an.
Standardmäßig bleibt die Datei im Eingangsordner liegen. Ein Administrator kann einstellen, dass sie nach dem Import in
den Unterordner `processed` verschoben wird.

### Eingebundene Archivordner

Ihren vorhandenen Bestand – etwa einen Ordner auf dem NAS – bindet ein Administrator unter **Einstellungen → Quellen**
ein (siehe [14.11](#1411-administration)). HomeDMS liest diese Ordner nur, die Originale bleiben unverändert an ihrem
Ort. Neue und geänderte Dateien werden automatisch erkannt.

### Unterstützte Formate

| Art | Endungen |
|---|---|
| PDF | `pdf` |
| Bilder | `jpg`, `jpeg`, `png`, `tif`, `tiff`, `webp`, `bmp`, `gif` |
| Microsoft Office | `docx`, `xlsx`, `pptx`, `doc`, `xls`, `ppt`, `rtf` |
| OpenDocument | `odt`, `ods`, `odp` |
| Text und Web | `txt`, `md`, `markdown`, `csv`, `html`, `htm` |
| E-Mail | `eml`, `msg` |

### Was danach passiert

Jedes Dokument durchläuft im Hintergrund mehrere Schritte. Den Stand sehen Sie in der Liste und in der Statusanzeige.

1. **Text und OCR.** HomeDMS liest den Text aus. Gescannte Seiten ohne Text werden per Texterkennung erfasst.
   Danach ist das Dokument „Durchsuchbar“.
2. **KI-Analyse.** Die lokale KI schlägt Titel, Dokumenttyp, Kategorie, Absender, Datum, Betrag, Tags, eine
   Zusammenfassung und die Steuerrelevanz vor.
3. **Semantische Suche.** Das Dokument wird für die Suche nach Bedeutung vorbereitet.

Sind alle Schritte erledigt, steht das Dokument auf „Fertig“. Finden und öffnen können Sie es aber schon nach
Schritt 1. Die KI-Analyse braucht ohne Grafikkarte mit dem Standardmodell oft ein bis zweieinhalb Minuten je Dokument.
Läuft die KI gerade nicht, holt HomeDMS diese Schritte später automatisch nach. Technische Einzelheiten stehen in
[6 Dokumentverarbeitung](06-document-processing.md).

## 14.4 Suchen und Finden

Suchen können Sie oben im Suchfeld jeder Seite, auf der Startseite und in der Liste unter **Dokumente**. Ein leeres
Suchfeld zeigt alle Dokumente, neueste zuerst.

### Suchmodi

Neben dem Suchfeld der Dokumentliste wählen Sie den Modus:

| Modus | Was gefunden wird |
|---|---|
| „Intelligent“ (Standard) | Volltext, Titel und Angaben, Kennungen, ähnliche Schreibweisen (Tippfehler) und – wenn eingerichtet – Treffer nach Bedeutung |
| „Exakt“ | Nur Ihre Begriffe, ohne Tippfehler-Toleranz und ohne Bedeutungssuche |
| „Nach Bedeutung“ | Semantische Suche; ist das Anfrage-Embedding nicht verfügbar, wird mit Hinweis klassisch gesucht |

**Beispiel:** „Wände streichen lassen“ findet im Modus „Nach Bedeutung“ die Malerrechnung, obwohl dort nur von
„Malerarbeiten“ die Rede ist. Die Bedeutungssuche braucht eingerichtete KI und mindestens 3 Zeichen. Die erste solche
Suche nach einem Neustart dauert einige Sekunden, weil das Modell erst geladen wird.

### Suchsyntax

| Eingabe | Wirkung | Beispiel |
|---|---|---|
| mehrere Wörter | Alle Wörter müssen vorkommen | `Telekom Rechnung` |
| `"…"` | Genau diese Wortfolge | `"fristlose Kündigung"` |
| `-wort`, `-"Phrase"` | Wort, Phrase oder Kennung ausschließen | `Versicherung -Kfz`, `Rechnung -"Stadtwerke Musterstadt"` |
| `ODER`, `OR`, `\|` | Eines der Wörter genügt | `Heizung ODER Wärmepumpe` |
| `wort*` | Wortanfang | `versich*` |
| `jahr:` | Jahr oder Zeitraum des Dokumentdatums | `jahr:2024`, `jahr:2022-2024` |
| `typ:` | Dokumenttyp (Name oder Namensanfang) | `typ:rechnung` |
| `kategorie:` | Kategorie | `kategorie:wohnen` |
| `tag:` | Tag | `tag:steuer` |
| `von:` | Absender | `von:stadtwerke` |
| `format:` | `pdf`, `bild`, `word`, `excel`, `powerpoint`, `mail`, `text`, `html`, `office` | `format:mail` |
| `status:` | `pruefen`, `geprueft`, `fehler`, `ausstehend`, `verarbeitung`, `fertig`, `durchsuchbar` | `status:pruefen` |
| `steuer:` | `ja`, `nein` oder eine Steuerkategorie | `steuer:ja` |

Filter und Wörter lassen sich kombinieren, z. B. `Telekom jahr:2024 typ:rechnung`. Groß- und Kleinschreibung der
Suchbegriffe spielt keine Rolle; nur `ODER` bzw. `OR` schreiben Sie groß.

**Kennungen:** Sie können direkt nach IBAN, Rechnungs-, Kunden- oder Vertragsnummer suchen. Auch Beträge wie `1.234,56`
und Datumsangaben wie `31.12.2024` funktionieren. Solche Treffer tragen das Merkmal „Kennung“.

**Tippfehler:** Im Modus „Intelligent“ findet HomeDMS auch ähnliche Schreibweisen. Bei wenigen genauen Treffern
schlägt es eine Korrektur vor („Meinten Sie: …?“).

**Ausschlüsse** entfernen genau die Treffer, die der ausgeschlossene Begriff selbst exakt findet. Ein Code wie
`-RE-2024-0815` schließt nicht alle Dokumente mit dem Teilwort „2024“ aus. Phrasen können mit geraden oder deutschen
Anführungszeichen ausgeschlossen werden.

### Ergebnisse lesen

- **Kopfzeile:** Über der Liste stehen die Trefferzahl und die Suchdauer, ggf. mit „inkl. Bedeutungssuche“.
- **Merkmale:** Jeder Treffer zeigt, warum er gefunden wurde: „Volltext“, „Titel/Metadaten“, „Kennung“, „Ähnliche
  Schreibweise“ oder „Bedeutung“.
- **Textauszüge:** Sie enthalten einen Seitenverweis „S. n“. Ein Klick öffnet das Dokument auf dieser Seite und hebt
  Ihre Suchbegriffe hervor.
- **Ansicht:** Mit „Listenansicht“ und „Kachelansicht“ wechseln Sie die Darstellung, mit der Sortierung die Reihenfolge
  („Relevanz“ bzw. „Neueste zuerst“, „Dokumentdatum ↓“, „Dokumentdatum ↑“, „Zuletzt importiert“, „Titel A–Z“).

### Filter

Im Bereich „Filter“ (auf großen Bildschirmen links neben der Liste) grenzen Sie das Ergebnis per Klick ein:

- **Auswahllisten:** „Dokumenttyp“, „Kategorie“, „Jahr“ und „Tags“, jeweils mit Anzahl.
- **„Weitere Filter“:** Zeitraum (Von/Bis), „Absender enthält …“, Steuer, Prüfstatus, Verarbeitung, Format und Quelle,
  übernommen mit „Filter anwenden“.
- **„zurücksetzen“** entfernt alle Filter.

### Gespeicherte Suchen

Eine häufig gebrauchte Suche speichern Sie mit dem Lesezeichen-Symbol „Suche speichern“: Namen vergeben, fertig.

- Ist „Auf der Startseite anzeigen“ angehakt, erscheint die Suche auch auf der Startseite – stets mit aktuellen Treffern.
- Alle gespeicherten Suchen öffnen Sie über das Menü „Gespeicherte Suchen“ neben dem Suchfeld der Dokumentliste. Dort
  löschen Sie sie auch wieder.
- Gespeicherte Suchen gehören zu Ihrem Konto.

### Sammelaktionen und Papierkorb

Benutzer und Administratoren können in der Liste mehrere Dokumente ankreuzen (mit gedrückter Umschalttaste einen
ganzen Bereich). Die Leiste bietet dann:

- „Als geprüft markieren“, „Tag hinzufügen“, „Typ setzen …“ und „Kategorie setzen …“
- „Neu verarbeiten …“ (KI-Auswertung, OCR + Text, Semantik-Index, Vorschaubild oder alles)
- „Papierkorb“ und „Auswahl aufheben“

Den **Papierkorb** öffnen Sie über das Papierkorb-Symbol in der Dokumentliste:

- Dokumente im Papierkorb erscheinen nicht in der Suche.
- „Wiederherstellen“ holt sie zurück. „Endgültig löschen“ ist Administratoren vorbehalten.
- Originale in eingebundenen Ordnern werden nie gelöscht.

Mehr über die Technik der Suche steht in [8 Sucharchitektur](08-search-architecture.md).

## 14.5 Dokumente ansehen und bearbeiten

Ein Klick auf ein Dokument öffnet die Detailansicht: links die Vorschau, rechts die Angaben in mehreren Reitern.
Der Originaldateiname steht direkt unter Titel und Status im Kopfbereich.

### Vorschau

- **PDFs:**
  - Blättern Sie mit den Pfeilen oder geben Sie eine Seitenzahl ein. Die Seitenübersicht zeigt Miniaturen aller
    Seiten.
  - „Verkleinern“ und „Vergrößern“ ändern die Größe; die Seitenbreite können Sie umschalten.
  - „Drehen“ dreht die Ansicht, „Vollbild“ vergrößert sie auf den ganzen Bildschirm.
- **„Im Dokument suchen“:** hebt alle Fundstellen hervor und zählt sie („x / y“).
  - Eingabetaste springt zum nächsten Treffer, Umschalt+Eingabetaste zum vorherigen, Esc leert das Feld.
  - Kommen Sie aus einer Suche, ist das Feld mit Ihren Suchbegriffen vorbelegt.
- **Bilder** werden direkt angezeigt. Bei anderen Formaten sehen Sie den erkannten Text.
- **Passwortgeschützte PDFs:** HomeDMS kann sie nicht anzeigen; laden Sie in diesem Fall das Original herunter.

Über das Menü „Datei“ laden Sie herunter:

- „Original herunterladen“ – die unveränderte Datei
- „Durchsuchbares PDF“ – nach der Texterkennung, wenn vorhanden
- „PDF-Fassung“ – z. B. von Office-Dokumenten, wenn vorhanden
- „Im neuen Tab öffnen“ (bei PDFs)

### Reiter

| Reiter | Inhalt |
|---|---|
| Metadaten | Alle Angaben zum Dokument, Steuer, Notizen, erkannte Angaben, verknüpfte Dokumente |
| KI | Ergebnis der KI-Auswertung: Status, Modell, Sicherheit, Dauer, „Hinweise der Prüfung“ und ungeprüfte Rohvorschläge. Ein „⚠“ am Reiter weist auf Hinweise hin |
| Text | Erkannter Text je Seite mit Herkunft und Erkennungsqualität, zum Kopieren |
| Verlauf | Verarbeitungsschritte, Fundorte der Datei („vorhanden“ oder „fehlt“) und Historie |
| Datei | Dateiname, Fundorte mit Pfad und Status, Format, Größe, Seiten, Daten, Prüfsumme und Dokument-ID |

Unterhalb der KI-Prüfschwelle werden neue KI-Vorschläge nicht übernommen; vorhandene Angaben bleiben unverändert.
Die Rohvorschläge können Sie im Reiter „KI“ prüfen. KI-Titel, Tags und Zusammenfassungen sind keine automatisch
inhaltlich geprüften Aussagen.

### Angaben bearbeiten

Im Reiter „Metadaten“ ändern Benutzer und Administratoren:

- **Grundangaben:** „Titel“, „Dokumenttyp“, „Kategorie“, „Absender“, „Dokumentdatum“ und „Empfänger“.
- **Betrag:** „Betrag (brutto)“ in deutscher Schreibweise (z. B. `1.234,56`) und „Währung“.
- **„Tags“:** mehrere Tags durch Komma getrennt.
- **„Steuer“:** „Relevanz“, „Steuerjahr“ und „Steuerkategorie“.
- **Texte:** „Zusammenfassung“ und „Eigene Notizen“. Notizen werden bei der Suche berücksichtigt.

Unter „Dokumenttyp“ und „Kategorie“ steht, woher der Wert stammt: „Erkannt“, „KI“, „Regel“ oder „Manuell“, ggf. mit
dem Zusatz „· bestätigt“.

Gespeichert wird mit „Speichern“ oder `Strg+S`. Solange etwas ungespeichert ist, erscheint „Ungespeicherte
Änderungen“. Wollen Sie die Seite vorher verlassen, werden Sie gefragt, ob Sie die Änderungen verwerfen möchten.

**Ihre Korrekturen bleiben geschützt.** Jedes Feld, das Sie von Hand ändern, gilt als bestätigt. Spätere KI-Auswertungen
überschreiben es nicht – auch nicht nach „KI-Auswertung wiederholen“ oder „Komplett neu verarbeiten“. Eine Schaltfläche,
die diesen Schutz aufhebt, gibt es nicht; ändern Sie das Feld bei Bedarf einfach erneut von Hand.

**Für künftige Dokumente merken:** Ändern Sie Typ oder Kategorie eines Dokuments mit Absender, können Sie vor dem
Speichern „Typ/Kategorie für diesen Absender merken“ anhaken. HomeDMS legt dann eine Regel an, und künftige Dokumente
dieses Absenders werden automatisch so eingeordnet (siehe [14.7](#147-kategorien-und-regeln)).

### Erkannte Angaben und Belege

Unter „Erkannte Angaben“ stehen Einzelheiten wie Rechnungsnummer, IBAN oder Fristen. Mit „+ Feld hinzufügen“ ergänzen
Sie weitere. Ein Symbol zeigt, ob die KI die Angabe im Text belegen konnte:

- grün: „Im Dokument belegt“
- gelbes Fragezeichen: „Nicht im Text belegt – bitte prüfen“
- rot: „Verworfen“

Ein Verweis „S. n“ springt zur Fundstelle in der Vorschau. Die KI-Vorschläge werden also gegen den Dokumenttext
geprüft – bitte sehen Sie sich gelb markierte Angaben genauer an.

### Weitere Aktionen

- **Prüfen:** „Als geprüft markieren“ speichert Ihre Änderungen und markiert das Dokument als geprüft. Bei einem
  geprüften Dokument legt „Erneut prüfen“ es wieder in den Posteingang.
- **Menü ⋮ „Weitere Aktionen“** (Benutzer und Administratoren):
  - „KI-Auswertung wiederholen“, „OCR wiederholen“, „Semantik-Index erneuern“ und „Vorschaubild erneuern“
  - „Komplett neu verarbeiten“
  - „In den Papierkorb“; ein Dokument im Papierkorb lässt sich dort mit „Wiederherstellen“ zurückholen.
- **Laufende Verarbeitung:** Während ein Dokument verarbeitet wird, zeigt ein Hinweis den Fortschritt. Die Seite lädt
  sich danach selbst neu.
- **„Verknüpfte Dokumente“** zeigt „Versionen & Duplikate“, „Weitere von <Absender>“ und „Inhaltlich ähnlich“ mit einer
  Prozentangabe.

## 14.6 Posteingang prüfen

Der **Posteingang** sammelt neu importierte Dokumente und Dokumente, deren KI-Vorschläge geprüft werden sollten – also
alles, was noch nicht „Geprüft“ ist, neueste zuerst.

Als „Prüfung nötig“ markiert HomeDMS ein Dokument, wenn

- die KI sich unsicher ist (Sicherheit unter der „Prüfschwelle“, Standard 60 %),
- einzelne Angaben nicht im Text belegt sind oder
- die automatische Prüfung Hinweise gefunden hat.

**Reiter:** „Alle offenen“, „Prüfung nötig“, „Ungeprüft“, „Ohne erkannten Text“, „In Verarbeitung“ und
„Fehlgeschlagen“. „Ungeprüft“ bezeichnet den manuellen Prüfstatus, nicht den Verarbeitungsfortschritt: Auch vollständig
verarbeitete Dokumente bleiben dort, bis Sie sie bestätigen. „Prüfung nötig“ enthält zusätzlich Dokumente mit
Prüfhinweisen; auch sie sind noch nicht bestätigt.

„Ohne erkannten Text“ zeigt offene Dokumente, deren abgeschlossene Textindexierung keinen Text gefunden hat. Sie sind
auch in der Liste und im Dokument selbst gekennzeichnet. Prüfen Sie die Vorlage und versuchen Sie gegebenenfalls
„Weitere Aktionen → OCR wiederholen“. Bereits als geprüft markierte Dokumente erscheinen nicht im Posteingang.
Im Text-Reiter lassen sich OCR-Seiten kompakt oder mit den erkannten Zeilenumbrüchen anzeigen. Viele sehr kurze
OCR-Zeilen werden automatisch kompakt dargestellt; die Anzeige ändert weder den gespeicherten Text noch den kopierten
Text oder den Suchindex. OCR-Fehler werden dadurch nicht korrigiert.

**So prüfen Sie am schnellsten:**

1. Klicken Sie auf „Prüfung starten“. Das erste Dokument öffnet sich im Prüfmodus.
2. Kontrollieren Sie Vorschau und Angaben und korrigieren Sie, was nicht stimmt.
3. Klicken Sie „Bestätigen & weiter“ oder drücken Sie `Strg+Enter`. HomeDMS speichert, markiert als geprüft und
   öffnet das nächste Dokument.
4. Mit `j` und `k` (oder den Pfeilen oben) blättern Sie, ohne zu bestätigen.

Ist alles erledigt, meldet HomeDMS „Geschafft – der Posteingang ist leer.“

**Ohne Öffnen bestätigen:** „Bestätigen“ an einem Eintrag übernimmt die Vorschläge unverändert. Die Meldung „Als geprüft
markiert.“ bietet „Rückgängig“ an.

**Mehrere auf einmal:** Kreuzen Sie Einträge an (oder „Alle auf dieser Seite auswählen“) und wählen Sie „Als geprüft
markieren“ oder „Papierkorb“.

Leser sehen den Posteingang, können aber nichts bestätigen.

## 14.7 Kategorien und Regeln

Unter **Kategorien & Regeln** (Benutzer und Administratoren) pflegen Sie die Ordnung. Die Seite hat fünf Reiter:

- **Dokumenttypen** – was ein Dokument ist, z. B. Rechnung, Vertrag, Bescheid.
- **Kategorien** – wozu es gehört, z. B. Wohnen, Versicherungen, Gesundheit.
  - Typen und Kategorien haben „Name“, „Symbol“, „Farbe“ und „Reihenfolge“.
  - Die „Beschreibung (hilft der KI bei der Zuordnung)“ erklärt der KI, wann sie den Eintrag wählen soll.
  - Der „Schlüssel“ ist später nicht änderbar.
  - Löschen lässt sich ein Eintrag nur, solange kein Dokument und keine Regel ihn nutzt. Andernfalls nehmen Sie den
    Haken bei „Aktiv (für KI und Auswahl verfügbar)“ heraus.
- **Tags** – frei vergebene Stichwörter. Benennen Sie einen Tag in einen schon vorhandenen Namen um, werden beide
  zusammengeführt.
- **Absender** – Firmen, Behörden und Personen, von denen Dokumente stammen. Auch hier führt das Umbenennen in einen
  vorhandenen Namen die Einträge zusammen, z. B. „Telekom“ und „Telekom Deutschland GmbH“.
- **Regeln** – feste Zuordnungen, die Vorrang vor der KI haben.

**Aufbau einer Regel:**

- **Bedingung:** „Wenn der Absender … ist“, optional „… und der Dokumenttyp“.
- **Ergebnis:** „dann Dokumenttyp setzen“, „dann Kategorie setzen“, „Steuerkategorie“ und „Tags hinzufügen“.
- **Anlegen:** mit „Regel anlegen“.

So wirken Regeln:

- Gelten mehrere Regeln, gewinnt die genauere (mit Dokumenttyp).
- Regeln wirken bei allen künftigen Analysen.
- „Angewendet N×“ zeigt, wie oft eine Regel gegriffen hat.
- Ein Klick auf „aktiv“ bzw. „inaktiv“ schaltet die Regel um.

## 14.8 Dokumentenassistent

Der **Assistent** beantwortet Fragen in natürlicher Sprache – ausschließlich aus Ihren Dokumenten und mit
Quellenangabe. Für ausformulierte Antworten braucht er eingerichtete KI.

Über **Fragen** auf einer Dokumentdetailseite können Sie direkt zu diesem Dokument fragen. In der Dokumentliste können
Sie mehrere Dokumente auswählen und **Assistent fragen** wählen. Der gemeinsame Umfang ist auf 100 Dokumente
begrenzt; bei einer größeren Auswahl fragt HomeDMS nach, bevor die ersten 100 verwendet werden.

### Gute Fragen

Die Seite schlägt Beispiele vor, etwa:

- „Wie viel habe ich letztes Jahr für Strom bezahlt?“
- „Wie viele Rechnungen habe ich dieses Jahr erhalten?“
- „Welche Kündigungsfrist hat mein Mietvertrag?“
- „Welche Handwerkerleistungen sind steuerlich relevant?“

Tipps:

- Nennen Sie Thema, Absender und Zeitraum („2024“, „letztes Jahr“, „dieses Jahr“).
- Fragen nach Summen („Wie viel …“, „insgesamt“) und Anzahlen („Wie viele …“) rechnet HomeDMS **direkt aus der
  Datenbank** aus, nicht die KI.
- Eine Frage pro Nachricht liefert die besten Antworten. Rückfragen im selben Gespräch sind möglich.

Mit der Eingabetaste senden Sie, mit Umschalt+Eingabetaste beginnt eine neue Zeile. „Stopp“ (oder Esc) bricht eine
laufende Antwort ab. „Neues Gespräch“ löscht den Verlauf. Der Verlauf gilt nur für den aktuellen Browser-Tab.

### Antworten lesen

- **[n]:** Verweise wie [1] oder [2] in der Antwort führen zur zitierten Quelle; ein Klick öffnet das Dokument auf der
  passenden Seite.
- **„Quellen“:** Unter jeder Antwort stehen die verwendeten Dokumente. Aufgeklappt zeigen sie den Textauszug und unter
  „Gefunden über: …“ den Suchweg.
- **„Auswertung aus der Datenbank“** erscheint bei Summen- und Anzahlfragen:
  - Sie zeigt das Ergebnis und wie viele Dokumente berücksichtigt wurden.
  - Ein Hinweis wie „N ohne erkannten Betrag (nicht in der Summe)“ bedeutet, dass bei diesen Dokumenten kein Betrag
    erfasst ist. Tragen Sie ihn im Feld „Betrag (brutto)“ nach, dann stimmt die Summe.
  - „Einzelne Dokumente anzeigen“ listet die Belege.

### Grenzen

- **Dauer:** Ohne Grafikkarte dauert eine Antwort oft eine Minute oder länger. Der Fortschritt zeigt zuerst „Suche in
  Ihren Dokumenten …“, dann „Formuliere Antwort …“.
- **Fehlende Verweise:** Kleine Modelle lassen die Verweise [n] manchmal weg. Die Liste „Quellen“ wird trotzdem immer
  angezeigt.
- **Prüfen:** Antworten können Fehler enthalten. Prüfen Sie wichtige Angaben in den verlinkten Quellen.
- **Ohne KI:** Ist die KI ausgeschaltet, zeigt der Assistent nur passende Suchtreffer und Datenbank-Auswertungen.

## 14.9 Steuern und Exporte

**Steuern & Berichte** zeigt eine Jahresübersicht potenziell steuerrelevanter Belege für die private Steuererklärung –
mit Export für Sie oder Ihre Steuerberatung.

> Diese Übersicht ist eine Arbeitshilfe und **keine Steuerberatung**. Bitte prüfen Sie jeden Beleg vor der Verwendung in
> der Steuererklärung.

**Auswahl:** „Steuerjahr“, „Status“ („Potenziell und bestätigt“, „Nur bestätigte“, „Nur potenzielle (ungeprüft)“) und
„Kategorie“.

**Kacheln:**

- „Belege <Jahr>“
- „Rechnungsbeträge“
- „davon Arbeitskosten“ – relevant für § 35a EStG, also Handwerker- und haushaltsnahe Dienstleistungen
- „Belegte Zahlungen“ – nur wo ein gezahlter Betrag im Dokument steht

Darunter folgen eine Tabelle „Nach Kategorie“ und die Liste „Belege“.

**Hinweise:**

- Beträge in Fremdwährung werden nicht umgerechnet.
- Steuerrelevante Dokumente ohne Datum und Steuerjahr nennt ein eigener Hinweis. Ergänzen Sie dort das Steuerjahr, damit
  die Belege in der Übersicht erscheinen.

**Prüfen (Benutzer und Administratoren):** Markieren Sie Belege und wählen Sie:

- „Bestätigen“ – der Beleg gilt als steuerrelevant. Optional setzt „Kategorie beim Bestätigen“ gleich die
  Steuerkategorie.
- „Ablehnen“ – der Beleg ist nicht steuerrelevant.
- „Zurücksetzen“ – wieder als potenziell markieren.

Was Sie hier festlegen, ist wie eine manuelle Korrektur vor späteren KI-Auswertungen geschützt.

**Export** (alle Rollen; es gilt der aktuelle Filter, abgelehnte Belege sind nie enthalten):

- „Excel-Tabelle (XLSX)“
- „CSV (Semikolon, UTF-8)“
- „ZIP mit Originalbelegen + Übersicht“ – die Originale sind passend zur Liste nummeriert.

## 14.10 Verarbeitung beobachten

**Verarbeitung** zeigt, woran HomeDMS gerade arbeitet. Neben der Überschrift steht der Zustand der Verbindung: „Live“
bedeutet, dass sich die Anzeige selbst aktualisiert. „Pausiert“ heißt dort nur, dass der Browser-Tab im Hintergrund
liegt; „Getrennt“, dass der Server gerade nicht erreichbar ist.

- **Kennzahlen:** „Gesamtfortschritt“, „Warteschlange“, „Durchsatz“ und „Restzeit (geschätzt)“.
- **„Verarbeitungsschritte“:** wie weit Text & OCR, KI-Analyse und semantische Suche sind.
- **„Laufende Jobs“** und **„Jobs“:** alle Aufträge mit den Reitern „Alle“, „Laufend“, „Wartend“, „Erfolgreich“,
  „Fehlgeschlagen“ und „Abgebrochen“.
  - Benutzer und Administratoren können einzelne Jobs „Abbrechen“ oder „Erneut versuchen“.
  - „Fehlgeschlagene wiederholen“ startet alle fehlgeschlagenen Jobs neu.
- **„System“:** ob der Verarbeitungsdienst („Worker“) läuft, dazu CPU, Arbeitsspeicher und freier Speicherplatz.
- **„KI (Ollama)“:** ob die KI erreichbar ist und welche Modelle (Text-, Bild- und Embedding-Modell) verwendet werden.
- **„Live-Protokoll“:** laufende Meldungen von Web, Worker und Werkzeugen.
  - Filtern Sie nach „Stufe“ und „Quelle“ oder durchsuchen Sie es.
  - „Auto-Scroll“, „Ältere“, „Kopieren“, „Download“ und „Leeren“ steuern die Anzeige; „Leeren“ leert nur die Anzeige.

**Nur für Administratoren:**

- „Pausieren“ hält die Verarbeitung an; laufende Jobs werden noch beendet. Neue Dateien werden weiterhin erfasst und
  nach „Fortsetzen“ verarbeitet.
- Unter „Verarbeitungsspuren“ („Import & Dateien“, „Text & OCR“, „KI & Embeddings“) bricht „Wartende abbrechen“
  alle noch wartenden Aufträge einer Spur ab.

**Wenn Ollama nicht erreichbar ist,** laufen Import, OCR und Volltextsuche normal weiter. Die KI-Schritte werden später
automatisch nachgeholt.

Den Verlauf eines einzelnen Dokuments finden Sie in dessen Reiter „Verlauf“ unter „Protokoll zu diesem Dokument
anzeigen“.

## 14.11 Administration

Die **Einstellungen** sind Administratoren vorbehalten. Sie haben die Reiter „Allgemein“, „Quellen“, „KI-Modelle“,
„Benutzer“, „System & Wartung“ und „Änderungsprotokoll“. Alle Einstellungen wirken sofort; ein Neustart ist nicht nötig.

### Quellen

Hier binden Sie Ordner ein. Es gibt drei Arten:

| Art (Anzeige) | Zweck |
|---|---|
| „Archiv (nur lesen)“ | Vorhandener Bestand, z. B. auf dem NAS. Dateien bleiben unverändert an ihrem Ort |
| „Eingangsordner“ | Für neue Dokumente, z. B. Scanner-Ablage. HomeDMS legt eine eigene Kopie an |
| „Verwaltet (Uploads)“ | Speicher für hochgeladene Dateien, wird automatisch verwaltet |

**Neue Quelle anlegen:**

1. Klicken Sie auf „Quelle hinzufügen“ und vergeben Sie einen „Name“.
2. Wählen Sie die „Art“: „Archiv“ oder „Eingang“.
3. Wählen Sie den „Ordner“ über „Durchsuchen …“ und dann „Diesen Ordner verwenden“. Angeboten werden nur freigegebene
   Verzeichnisse; weitere Ordner muss der Betreiber zuerst einbinden (siehe [4 Docker-Betrieb](04-docker-deployment.md)).
4. Legen Sie die Optionen fest:
   - „Unterordner einbeziehen“
   - „Live überwachen“ – bei Netzlaufwerken (SMB/NFS) zusätzlich ein Intervall nutzen
   - „Regelmäßiger Scan“ in Minuten
   - nur bei Archiv: „Sicherheitskopie im DMS ablegen“
   - nur bei Eingang: „Nach dem Import“ mit **Datei liegen lassen** oder **In den Ordner „processed“ verschieben**
   - optional „Dateimuster“ für „Nur diese Dateien“ bzw. „Ausschließen“
5. Speichern Sie mit „Quelle anlegen und scannen“. Der erste Durchlauf startet sofort.

**Im Betrieb:**

- Jede Quelle zeigt ihren Zustand („Online“, „Offline“, „Warnung“, „Fehler“), die Zahl der Dokumente und den letzten
  Scan.
- „Jetzt scannen“ startet einen Durchlauf von Hand.
- „Deaktivieren“ pausiert eine Quelle. „Quelle entfernen“ löscht keine Dateien: Dokumente, die nur in dieser Quelle
  liegen, kommen in den Papierkorb. Wird die Quelle später erneut angelegt, ordnet HomeDMS sie wieder zu.
- **Ordner nicht erreichbar** (z. B. NAS aus): Die Dokumente bleiben erhalten und werden nicht als fehlend markiert.
- **Datei gelöscht:** Fehlt eine einzelne Datei, markiert HomeDMS den Fundort als „fehlt“; taucht sie wieder auf, wird
  sie neu zugeordnet.
- **Quarantäne:** Abgelehnte Eingangsdateien (etwa zu groß oder beschädigt) landen nur dann in der Quarantäne, wenn
  der Eingang nach dem Import in den Ordner `processed` verschoben wird. Dateien aus Archivquellen werden nicht auf
  diese Weise quarantänisiert.

### KI-Modelle

- **Status:** Oben sehen Sie, ob Ollama verbunden ist.
- **„Modellauswahl“:** Hier legen Sie fest, welches Modell welche Aufgabe übernimmt: „Analyse & Klassifizierung“,
  „Datenextraktion“, „Assistent“, „Bildverständnis“ und „Embeddings“ (semantische Suche).
  - „Automatisch (beste Wahl)“ ist ein guter Standard.
  - Ein Wechsel des Embedding-Modells berechnet die semantische Suche im Hintergrund neu.
- **„Installierte Modelle“:** alle vorhandenen Modelle.
- **„Modell herunterladen“:** Empfohlene Modelle laden Sie mit „Laden“. Für jedes andere Modell aus der
  Ollama-Bibliothek bestätigen Sie ausdrücklich, dass Sie es herunterladen möchten (typisch 0,3–10 GB). Ohne Ihre
  Bestätigung lädt HomeDMS nichts herunter. Der Download läuft im Hintergrund weiter.

Mehr dazu steht in [9 Lokale KI und Ollama](09-local-ai-and-ollama.md).

### Benutzer

- **„Benutzer anlegen“:** Geben Sie Anzeigename, „Benutzername (Anmeldung)“, „Rolle“ und Passwort an. „Erzeugen“ schlägt
  ein sicheres Passwort vor und kopiert es in die Zwischenablage.
- **„Bearbeiten“:** Hier ändern Sie die Rolle. Im Abschnitt „Passwort neu setzen“ vergeben Sie mit „Passwort setzen“
  ein neues Passwort; das hebt auch eine bestehende Sperre auf und beendet die Sitzungen dieses Benutzers.
- **„Sperren“ / „Entsperren“:** verhindert bzw. erlaubt die Anmeldung.
- **„Löschen“:** entfernt das Konto. Dokumente und Änderungsprotokoll bleiben erhalten.
- **Schutz:** Das eigene Konto können Sie weder sperren noch löschen, und der letzte aktive Administrator bleibt immer
  erhalten.

### Allgemein

| Bereich | Beispiele |
|---|---|
| „KI-Funktionen“ | KI ein/aus, neue Dokumente automatisch analysieren, „Prüfschwelle“, „Quellen je Assistent-Antwort“ |
| „Ollama-Verbindung“ | Adresse mit „Verbindung testen“, Zeitlimits, Kontextfenster |
| „Texterkennung (OCR)“ | „Wann OCR ausführen?“, „Sprachen“ (Reihenfolge = Priorität), Seiten automatisch drehen |
| „Verarbeitung & Import“ | Parallele Jobs, „Maximale Dateigröße“, Scanintervall, Vorschaubilder |
| „Suche“ | „Semantische Suche“, „Fehlertolerante Suche“, Treffer je Seite, Schwellenwerte |
| „Aufbewahrung von Protokollen“ | Wie lange Verarbeitungsprotokoll, Jobs und Änderungsprotokoll aufbewahrt werden |

- **Geänderte Werte** sind mit „geändert“ markiert. „Speichern“ übernimmt sie, „Verwerfen“ macht sie rückgängig.
- **„Auf Standardwerte zurücksetzen“** setzt alle Werte zurück; Modellauswahl, Quellen und Benutzer bleiben dabei
  unverändert.

Einzelheiten stehen in [5 Konfiguration](05-configuration.md).

### System & Wartung

- **„Datensicherung“** zeigt die letzte Sicherung und erklärt, wie Sie sichern. Lesen Sie dazu
  [11 Sicherung und Wiederherstellung](11-backup-and-restore.md).
- **Systemübersicht:** „Anwendung“, „Datenbank“, „Speicherorte“ (mit „Belegung ermitteln“) und „Verarbeitungsdienst
  (Worker)“.
- **„Wartung“:**
  - „KI-Analyse nachholen“ reiht Dokumente ein, die ohne KI importiert wurden. Das läuft sonst automatisch alle
    10 Minuten.
  - „Alle KI-Analysen erneut starten“ plant nach Bestätigung sämtliche Dokumente außerhalb des Papierkorbs für eine
    erneute Analyse im Hintergrund ein, auch bereits analysierte. Laufende Analysen werden anschließend wiederholt.
    Das kann lange dauern; geschützte manuelle Angaben und Originaldateien bleiben erhalten. Ohne auswertbaren Inhalt
    kann eine Analyse übersprungen werden. OCR und Embeddings werden nicht pauschal neu gestartet; bei aktivierter
    Bildtranskription kann die KI jedoch schwache Seiten erneut lesen und damit Embeddings veralten lassen.
  - „Semantische Suche abgleichen“ erzeugt fehlende oder veraltete Einträge der Bedeutungssuche.
  - „Textqualität prüfen“ bewertet gespeicherte Textebenen mit der aktuellen Prüflogik neu und lässt unlesbare
    (z. B. Zeichensalat in Kontoauszügen) per OCR neu erkennen. Läuft sonst automatisch alle 10 Minuten; die Schaltfläche
    ist nur aktiv, solange noch Dokumente ungeprüft sind.
  - „Papierkorb leeren“ löscht alle Dokumente im Papierkorb endgültig. Dateien in Ihren Quellordnern bleiben unberührt.
- **„Diagnose herunterladen“** erstellt einen Bericht für die Fehlersuche – ohne Dokumentinhalte und Passwörter.

### Änderungsprotokoll

Das **Änderungsprotokoll** hält fest, wer wann was geändert hat: Anmeldungen, Benutzer, Dokumente, Quellen,
Einstellungen, KI-Modelle, Katalog, Korrekturregeln, Verarbeitung und Exporte.

- **Filtern:** nach „Bereich“, Benutzer oder Objekt-ID.
- **Blättern:** mit „Neuer“ und „Älter“.
- **Exportieren:** mit „CSV-Export“.

Hinweise zur Absicherung stehen in [10 Sicherheit](10-security.md).

## 14.12 Tastenkürzel

Die Taste `?` zeigt auf jeder Seite die dort verfügbaren Kürzel. Während Sie in ein Feld tippen, sind Kürzel ohne `Strg`
abgeschaltet. „`g` dann `d`“ bedeutet: erst `g`, dann `d` drücken.

**Überall:**

| Taste | Wirkung |
|---|---|
| `/` | Suchfeld oben |
| `g` dann `d` | Startseite |
| `g` dann `o` | Dokumente |
| `g` dann `i` | Posteingang |
| `g` dann `a` | Assistent |
| `g` dann `r` | Steuern & Berichte |
| `g` dann `p` | Verarbeitung |
| `g` dann `e` | Einstellungen (Administratoren) |
| `u` | Dateien hochladen (Benutzer, Administratoren) |
| `?` | Übersicht der Tastenkürzel |

**Auf einzelnen Seiten:**

| Seite | Taste | Wirkung |
|---|---|---|
| Dokumente | `v` | Liste/Kacheln umschalten |
| Dokumente | `s` | Suchfeld der Liste |
| Posteingang | `j` / `k` | Nächster / vorheriger Eintrag |
| Posteingang | Eingabetaste | Eintrag prüfen |
| Posteingang | `x` | Eintrag auswählen |
| Dokument | `Strg+Enter` | Speichern und als geprüft markieren (im Prüfmodus: und weiter) |
| Dokument | `Strg+S` | Angaben speichern |
| Dokument | `e` | Titel bearbeiten |
| Dokument | `t` | Reiter „Text“ |
| Dokument (Prüfmodus) | `j` / `k` | Nächstes / vorheriges Dokument |
| Dokument (Vorschau) | `n` / `p` | Nächste / vorherige Seite |
| Dokument (Vorschau) | `+` / `-` | Vergrößern / Verkleinern |
| Dokument (Vorschau) | `f` | Vollbild |
| Dokument (Vorschau) | `s` | Im Dokument suchen |
| Assistent | `i` | Ins Eingabefeld |
| Assistent | Esc | Laufende Antwort abbrechen |
| Verarbeitung | `l` | Zum Live-Protokoll |
| Verarbeitung | `r` | Jobliste aktualisieren |

`Strg+Enter`, `Strg+S` und `e` stehen nur Benutzern und Administratoren zur Verfügung. Ist das Live-Protokoll
ausgewählt (z. B. nach `l`), schaltet die Leertaste „Auto-Scroll“ um, und `Ende` springt ans Ende. In der
Ordnerauswahl der Quellen bewegen Sie sich mit `↑`/`↓`; die Rücktaste wechselt in den übergeordneten Ordner.

## 14.13 Häufige Fragen

**Warum hat ein Dokument noch keine Kategorie?**
Die KI-Analyse ist noch nicht gelaufen. Prüfen Sie den Reiter „KI“ des Dokuments:

- „KI ausstehend“: Das Dokument wartet in der Warteschlange.
- „KI nicht erreichbar“: Ollama ist erreichbar, aber es ist kein passendes Modell verfügbar. Die Wartung versucht die
  Analyse später erneut, wenn ein Modell vorhanden ist. Ist Ollama selbst nicht erreichbar, bleiben KI-Jobs wartend
  und verbrauchen keine Versuche.
- „KI übersprungen“: Das Dokument enthält keinen erkennbaren Text, seine Verarbeitung ist fehlgeschlagen, oder ein
  Administrator hat „Neue Dokumente automatisch analysieren“ ausgeschaltet. Im letzten Fall starten Sie die Analyse
  über ⋮ „Weitere Aktionen“ → „KI-Auswertung wiederholen“.
- „KI deaktiviert“: Ein Administrator hat die KI ausgeschaltet.

Den Fortschritt sehen Sie unter **Verarbeitung**. Sie können die Kategorie natürlich auch selbst setzen.

**Werden meine Originale verändert?**
Nein. Archivordner werden nur gelesen, und hochgeladene Dateien bleiben unverändert gespeichert. Einzige Ausnahme: Bei
einem Eingangsordner mit **In den Ordner „processed“ verschieben** wird die Datei nach dem Import in diesen Unterordner
verschoben, aber nicht verändert.

**Mein NAS war aus – sind die Dokumente jetzt weg?**
Nein. Ist ein Ordner nicht erreichbar, bleiben alle Dokumente erhalten. Nur das Öffnen des Originals klappt erst wieder,
wenn der Ordner erreichbar ist – es sei denn, für die Quelle ist „Sicherheitskopie im DMS ablegen“ aktiv.

**Ich habe eine Datei doppelt hochgeladen.**
Das ist kein Problem: HomeDMS erkennt identische Inhalte und meldet „Bereits vorhanden“.

**Die Suche findet nichts.**
Prüfen Sie:

- ob noch Filter gesetzt sind („zurücksetzen“),
- ob der Modus „Exakt“ gewählt ist,
- ob das Dokument im Papierkorb liegt.

Für Umschreibungen hilft der Modus „Nach Bedeutung“.

**Der Assistent antwortet langsam oder ohne [n].**
Auf Rechnern ohne Grafikkarte ist eine Minute pro Antwort normal. Kleine Modelle lassen Verweise manchmal weg; die
Liste „Quellen“ zeigt trotzdem, worauf die Antwort beruht.

**Die Summe im Assistenten oder in der Steuerübersicht scheint zu niedrig.**
Bei manchen Dokumenten wurde kein Betrag erkannt; der Hinweis „… ohne erkannten Betrag“ nennt ihre Anzahl. Öffnen Sie
diese Dokumente (im Assistenten über „Einzelne Dokumente anzeigen“) und tragen Sie den „Betrag (brutto)“ ein.

**Ich sehe keine Schaltfläche „Hochladen“.**
Ihre Rolle ist „Leser“. Bitten Sie einen Administrator um die Rolle „Benutzer“.

**Ich habe mein Passwort vergessen.**
Ein Administrator vergibt unter **Einstellungen → Benutzer** über „Bearbeiten“ → „Passwort setzen“ ein neues.

**Ein KI-Auftrag meldet „KI-Fehler“ nach einer Zeitüberschreitung.**
Wenn Ollama nach der Zeitüberschreitung noch erreichbar ist, zählt der Aufruf als Fehlversuch. Erhöhen Sie unter
**Einstellungen → Allgemein → Ollama-Verbindung** das „Zeitlimit je Anfrage“ oder wählen Sie ein kleineres Modell.
Nach ausgeschöpften Versuchen wird „KI-Fehler“ nicht automatisch erneut eingeplant; starten Sie die KI-Auswertung
für das Dokument bei Bedarf manuell erneut. Ist Ollama nicht erreichbar, wartet der Job ohne Fehlversuch.

Weitere Hilfe bieten [12 Fehlerbehebung](12-troubleshooting.md) und [13 Leistung](13-performance.md).
