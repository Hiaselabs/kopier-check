<div align="center">

<img src="logo.svg" width="112" height="112" alt="Logo Kopier-Check">

# Kopier-Check

</div>

Kleiner Notizzettel für Windows, der aufleuchtet, wenn kopiert wurde – damit man sieht,
ob **Strg+C wirklich angekommen ist** oder ob man danebengegriffen hat, die Tastatur
gesponnen hat oder das Programm gehangen ist.

## Download

**[KopierCheck.exe (aktuell)](../../releases/download/aktuell/KopierCheck.exe)** – herunterladen, doppelklicken, fertig.
Keine Installation, braucht nur das .NET Framework 4.8, das in Windows 10/11 schon drin ist.

Beim ersten Start meckert Windows SmartScreen evtl. („Unbekannter Herausgeber“), weil die EXE
nicht signiert ist → *Weitere Informationen* → *Trotzdem ausführen*.

## Was es macht

Ein Begleiter fürs Kopieren und Einfügen, der als Notizzettel immer im Vordergrund bleibt:

- **In der Zwischenablage** – zeigt immer, was gerade drin ist (Text, Bild, Dateien), woher es kommt
  und seit wann. Hinweise wie „Leerzeichen am Ende“, „Zeilenumbruch am Ende“ oder „Tabs drin“.
- **Strg+C** – die Statuszeile leuchtet grün, wenn wirklich kopiert wurde. Orange, wenn das Programm
  getrödelt hat. Rot, wenn nichts kopiert wurde.
- **Strg+V** – leuchtet türkis und zeigt, was wo eingefügt wurde. **Rot**, wenn du gerade
  **alten Inhalt** einfügst (letztes Strg+C ging schief oder war noch nicht fertig) oder die
  Zwischenablage leer ist.
- **Fehlgriffe** (lila) – Strg zu früh losgelassen, nur Strg gedrückt, Taste prellt.
- **Tasten-Spur** – die letzten Tasten, nur im Arbeitsspeicher, nach 8 s ausgeblendet.
- **Verlauf** und **Notizen**.

Ausprobieren ohne Installation: Testseite mit Beispielen (Artefakt in Claude).

## Datenschutz

- **Kein Netzwerk.** Das Programm enthält keinen einzigen Netzwerkaufruf.
- Die Tasten-Spur hält die letzten Tasten nur im Arbeitsspeicher (max. 10 s / 80 Tasten,
  eine gehaltene Taste bis zu 60 s), vergisst sie beim Sperren von Windows sofort,
  wird nie auf die Platte geschrieben und lässt sich im ⚙-Menü abschalten.
- Der Inhalt der Zwischenablage wird nur im Fenster angezeigt (abschaltbar), nie gespeichert.
  Was ein Passwort-Manager als „nicht überwachen“ markiert, wird nicht angezeigt.
- Gespeichert wird nur deine Notiz und die Fenstereinstellungen, lokal unter
  `%APPDATA%\KopierCheck\`.

## Hinweise

- Programme, die **als Administrator** laufen, kann Kopier-Check nur sehen, wenn es selbst als
  Administrator gestartet wird (Windows-Sicherheitsregel).
- „Fehlgriffe“ (lila) kann bei Strg+Mausklick auch mal anschlagen – lässt sich unten abschalten.
- Manche Virenscanner schauen bei Programmen mit Tastatur-Hook genauer hin.

## Selbst bauen

```
dotnet build src/KopierCheck.csproj -c Release -o out
```

Jeder Push auf `main` baut die EXE per GitHub Actions neu und aktualisiert das Release „aktuell“.

## Lizenz

Der Code steht unter der [MIT-Lizenz](LICENSE). Die Schriften in `demo/fonts/` stehen unter der SIL Open Font License.
