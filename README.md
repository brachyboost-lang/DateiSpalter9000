# DateiSpalter9000

Kleine WPF-App, die riesige Video-/Audio-Aufnahmen verlustfrei in kleinere Teile schneidet.

## Voraussetzungen

- .NET 10 SDK
- FFmpeg im PATH (`winget install Gyan.FFmpeg`) – wird für Schnitt (ffmpeg) und Analyse (ffprobe) genutzt

## Starten

```
dotnet run
```

## Tests

```
dotnet test
```

- **Planungstests** (`SplitPlanningTests`) prüfen die reine Rechenlogik (Größe→Dauer,
  Nummern-Polsterung, Bitrate) ohne ffmpeg.
- **Integrationstests** (`FfmpegIntegrationTests`) erzeugen mit ffmpeg ein kurzes Testvideo und
  prüfen Analyse, verlustfreies Aufteilen und die fortlaufenden Zeitstempel. Ohne ffmpeg im PATH
  werden sie übersprungen (`SkippableFact`), nicht als Fehler gewertet.

## Vorschau

Nach dem Laden zeigt die App eine Vorschau mit klickbarer Timeline, Play/Pause und Tempo
(1×/2×/4×/8×/16×). Die Wiedergabe nutzt das WPF-`MediaElement` (Windows-Codecs) – bei exotischen
Containern (z.B. mancher MKV) kann die Vorschau ausfallen; das Aufteilen läuft über ffmpeg und ist
davon unabhängig.

## Funktionsweise

- **Verlustfrei:** Es wird per Stream-Copy geschnitten (keine Neukodierung). Schnitte liegen auf
  Keyframes, Teile können daher geringfügig länger/größer sein als angegeben.
- **Nach Länge:** feste Segmentdauer in Minuten.
- **Nach Größe:** Zielgröße in MB wird über die mittlere Bitrate in eine Segmentdauer umgerechnet
  (mit 5 % Sicherheitsabschlag). Nach dem Schneiden wird nachgemessen: Liegen Teile über der
  Zielgröße (passiert bei stark schwankender Bitrate, z.B. Bildschirmaufnahmen mit Standbild-
  und Scroll-Phasen), schneidet die App die Datei mit engerem Abschlag komplett neu – bis zu
  drei Anläufe. Bleiben danach trotzdem Teile über dem Limit, sagt der Status das offen.
- **Chronologische Sortierung im Explorer:**
  - nach Name: Teile heißen `original_teil001.ext`, `_teil002`, … (nullgepolstert)
  - nach Datum: jeder Teil bekommt Erstelldatum = Erstelldatum des Originals + Startversatz des
    Teils in der Aufnahme, Änderungsdatum = Erstelldatum + Teildauer

Hinweis: Die Explorer-Spalte „Medium erstellt“ stammt aus den eingebetteten Metadaten und zeigt
weiterhin den Aufnahmezeitpunkt des Originals – zum Sortieren „Erstelldatum“ oder
„Änderungsdatum“ verwenden.

## Arbeitsweise

**KI-gestützt entwickelt** (Claude Code als Programmierassistenz), was die
Commit-History ausweist.

Das Werkzeug ist aus einem eigenen Problem entstanden: Mehrstündige
Rennaufnahmen sind zu groß zum Weitergeben, und beim Aufteilen war mir
zweierlei wichtig, das Standardwerkzeuge nicht liefern.

Erstens **verlustfrei** – Stream-Copy statt Neukodierung, mit der
Konsequenz, dass Schnitte auf Keyframes fallen und Teile geringfügig von
der Wunschgröße abweichen. Zweitens die **chronologische Sortierung im
Explorer**: Jeder Teil bekommt Erstell- und Änderungsdatum passend zu
seiner Position in der Aufnahme, sonst liegen die Teile später in
zufälliger Reihenfolge im Ordner.

Der Nachmess-Durchlauf beim Aufteilen nach Größe kam aus der Praxis:
Bildschirmaufnahmen schwanken stark in der Bitrate (Standbild-Phasen
gegen Scroll-Phasen), die aus der Durchschnittsbitrate errechnete Dauer
lag damit regelmäßig daneben. Die App misst deshalb nach und schneidet
mit engerem Abschlag neu – bis zu drei Anläufe, danach sagt der Status
offen, dass Teile über dem Limit liegen.
