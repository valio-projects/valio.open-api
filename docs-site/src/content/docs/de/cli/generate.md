---
title: valio generate
description: Code aus einem OpenAPI-Schema generieren.
translationKey: cli-generate
---

```
valio [--lang <culture>] generate
    [-s|--schema    <path-or-url>]
    [-o|--output    <folder-or-zip-path>]
    [-l|--language  <id>]
    [-c|--config    <config-file>]
    [-p|--projects  <name>...]
    [--format       folder|zip|auto]
    [--zip]
    [--allow-hooks | --skip-hooks]
```

## Optionen

| Option                | Beschreibung                                                                 |
|-----------------------|------------------------------------------------------------------------------|
| `-s` / `--schema`     | Pfad oder URL des OpenAPI-Schemas. Pflicht ohne `--config`.                  |
| `-o` / `--output`     | Ordner oder Pfad zur `.zip`-Datei. Pflicht ohne `--config`.                  |
| `-l` / `--language`   | Generator-ID (`typescript`, `csharp`, ...). Pflicht ohne `--config`.         |
| `-c` / `--config`     | JSON- oder YAML-Konfigurationsdatei mit einem oder mehreren Projekten.       |
| `-p` / `--projects`   | Projektname(n) innerhalb der Konfigurationsdatei. Standard: alle.            |
| `--format`            | `folder`, `zip` oder `auto`. Standard `auto`.                                |
| `--zip`               | Abkürzung für `--format zip`.                                                |
| `--allow-hooks`       | Geprüfte Befehle aus einer vertrauenswürdigen Konfiguration ausführen. |
| `--skip-hooks`        | Dateien ohne Projektbefehle generieren. |

## Hooks für die Generierung

Ergänzen Sie `hooks` im JSON- oder YAML-Projekt. Enthält ein ausgewähltes Projekt Befehle, wählen Sie genau eine der Optionen `--allow-hooks` und `--skip-hooks`. Nur die CLI führt die Befehle aus. Prüfen Sie die Skripte vorab, da sie mit Ihren Rechten laufen.

```yaml
hooks:
  beforeGenerate:
    - executable: node
      arguments: ["node_modules/prettier/bin/prettier.cjs", "--version"]
  afterGenerate:
    - executable: node
      arguments: ["node_modules/prettier/bin/prettier.cjs", "--write", "{output}"]
      showOutput: true
```

```bash
valio generate --config valio.config.yaml --allow-hooks
```

Die Befehle laufen nacheinander vor der Generierung und nach erfolgreichem Schreiben. Bei einem Fehler bricht die CLI das Projekt standardmäßig ab und liefert einen Exit-Code ungleich null. `timeoutSeconds` begrenzt die Laufzeit je Befehl auf 1–3600 Sekunden (Standard 120). Verwenden Sie `continueOnError: true` für optionale Schritte. `showOutput: true` zeigt die möglicherweise vertrauliche Ausgabe an.

`workingDirectory` ist standardmäßig das Konfigurationsverzeichnis. Relative Angaben beziehen sich darauf. Die CLI übergibt jeden Eintrag in `arguments` als einzelnes Argument ohne Shell. In Argumenten und im Arbeitsverzeichnis ersetzt sie `{project}` (Projektname), `{configDir}` (absolutes Konfigurationsverzeichnis), `{format}` (`folder` oder `zip`) und `{output}` (absoluter Zielpfad einschließlich CLI-Optionen und gegebenenfalls angehängtem `.zip`).

[Beispiele mit oxfmt, oxlint, Biome, Prettier und optionalem Git-Commit](https://github.com/valio-projects/valio.open-api/tree/main/samples/generation-hooks)

## Auflösung des Ausgabeformats

Auto-Erkennung anhand der `--output`-Endung:

| `--output`     | `--format` | Ergebnis                                  |
|----------------|------------|-------------------------------------------|
| `./out`        | (Standard) | Ordner `./out/`                           |
| `./out.zip`    | (Standard) | ZIP `./out.zip`                           |
| `./out`        | `zip`      | ZIP `./out.zip` (`.zip` angehängt)        |
| `./out.zip`    | `folder`   | Ordner namens `./out.zip/`                |

## Beispiele

```bash
# Ordner-Ausgabe
valio generate -s ./openapi.json -o ./generated -l typescript

# ZIP-Ausgabe (automatisch erkannt)
valio generate -s ./openapi.json -o ./generated.zip -l typescript

# Mehrprojekt-Lauf aus einer Konfigurationsdatei
valio generate -c ./valio.config.json -p web,mobile
```
