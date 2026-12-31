---
title: valio generate
description: Generate code from an OpenAPI schema.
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

## Options

| Option        | Description                                                 |
|---------------|-------------------------------------------------------------|
| `-s` / `--schema`     | Path or URL to OpenAPI schema. Required without `--config`. |
| `-o` / `--output`     | Folder or `.zip` file path. Required without `--config`.    |
| `-l` / `--language`   | Generator id (`typescript`, `csharp`, ...). Required without `--config`. |
| `-c` / `--config`     | JSON or YAML config file with one or more projects. |
| `-p` / `--projects`   | Project name(s) inside the config file. Default: all. |
| `--format`            | `folder`, `zip`, or `auto`. Default `auto`. |
| `--zip`               | Shortcut for `--format zip`. |
| `--allow-hooks`       | Run reviewed project commands from a trusted configuration. |
| `--skip-hooks`        | Generate files without running project commands. |

## Generation hooks

Add `hooks` to a project in JSON or YAML. When any selected project defines commands, choose exactly one of `--allow-hooks` or `--skip-hooks`. Only the CLI runs them. Review scripts first as they run with your permissions.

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

Commands run in order before generation and after a successful write. By default, a failure stops that project and the CLI returns a nonzero exit code. The timeout is 120 seconds per command. Use `timeoutSeconds` (1–3600), `continueOnError: true` for optional steps and `showOutput: true` to display potentially sensitive tool output.

`workingDirectory` defaults to the config directory and resolves relative to it. Each `arguments` entry is one argument, passed directly without a shell. Both arguments and the working directory expand `{project}` (project key), `{configDir}` (absolute config directory), `{format}` (`folder` or `zip`) and `{output}` (absolute destination including overrides and any added `.zip` extension).

[Examples with oxfmt, oxlint, Biome, Prettier and an optional Git commit](https://github.com/valio-projects/valio.open-api/tree/main/samples/generation-hooks)

## Output format resolution

Auto-detection by `--output` extension:

| `--output`     | `--format` | Result                                  |
|----------------|------------|-----------------------------------------|
| `./out`        | (default)  | folder `./out/`                         |
| `./out.zip`    | (default)  | zip `./out.zip`                         |
| `./out`        | `zip`      | zip `./out.zip` (`.zip` appended)       |
| `./out.zip`    | `folder`   | folder named `./out.zip/`               |

## Examples

```bash
# Folder output
valio generate -s ./openapi.json -o ./generated -l typescript

# Zip output (auto-detected)
valio generate -s ./openapi.json -o ./generated.zip -l typescript

# Multi-project run from config
valio generate -c ./valio.config.json -p web,mobile
```
