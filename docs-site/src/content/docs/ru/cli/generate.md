---
title: valio generate
description: Генерация кода по OpenAPI-схеме.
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

## Опции

| Опция                 | Описание                                                                 |
|-----------------------|--------------------------------------------------------------------------|
| `-s` / `--schema`     | Путь или URL OpenAPI-схемы. Обязательна, если не указан `--config`.      |
| `-o` / `--output`     | Путь к папке или `.zip`-файлу. Обязательна, если не указан `--config`.    |
| `-l` / `--language`   | Идентификатор генератора (`typescript`, `csharp`, ...). Обязательна без `--config`. |
| `-c` / `--config`     | JSON- или YAML-файл конфигурации с одним или несколькими проектами.      |
| `-p` / `--projects`   | Имя (имена) проектов внутри файла конфигурации. По умолчанию — все.      |
| `--format`            | `folder`, `zip` или `auto`. По умолчанию `auto`.                         |
| `--zip`               | Сокращение для `--format zip`.                                           |
| `--allow-hooks`       | Запустить проверенные команды из доверенной конфигурации. |
| `--skip-hooks`        | Сгенерировать файлы без запуска команд проекта. |

## Хуки генерации

Добавьте `hooks` в проект в JSON или YAML. Если хотя бы один выбранный проект содержит команды, укажите ровно один флаг из `--allow-hooks` и `--skip-hooks`. Хуки запускает только CLI. Проверьте скрипты заранее, поскольку они выполняются с вашими правами.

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

Команды выполняются по порядку до генерации и после успешной записи. По умолчанию ошибка останавливает обработку проекта, и CLI возвращает ненулевой код. Лимит на команду задаётся в `timeoutSeconds` (1–3600 секунд, по умолчанию 120). Для необязательного шага укажите `continueOnError: true`. Параметр `showOutput: true` показывает вывод инструмента, который может содержать конфиденциальные данные.

`workingDirectory` по умолчанию указывает на каталог конфига. Относительные пути в этом поле отсчитываются от него. Каждый элемент `arguments` передаётся как один аргумент без оболочки. В аргументах и рабочем каталоге подставляются `{project}` (имя проекта), `{configDir}` (абсолютный путь к каталогу конфига), `{format}` (`folder` или `zip`) и `{output}` (абсолютный путь вывода с учётом флагов CLI и добавленного расширения `.zip`).

[Примеры с oxfmt, oxlint, Biome, Prettier и опциональным коммитом в Git](https://github.com/valio-projects/valio.open-api/tree/main/samples/generation-hooks)

## Определение формата вывода

Автоопределение по расширению `--output`:

| `--output`     | `--format` | Результат                                  |
|----------------|------------|--------------------------------------------|
| `./out`        | (по умолч.)| папка `./out/`                             |
| `./out.zip`    | (по умолч.)| zip-файл `./out.zip`                       |
| `./out`        | `zip`      | zip-файл `./out.zip` (`.zip` добавлен)     |
| `./out.zip`    | `folder`   | папка с именем `./out.zip/`                |

## Примеры

```bash
# Вывод в папку
valio generate -s ./openapi.json -o ./generated -l typescript

# Вывод в zip (определяется автоматически)
valio generate -s ./openapi.json -o ./generated.zip -l typescript

# Многопроектный запуск из файла конфигурации
valio generate -c ./valio.config.json -p web,mobile
```
