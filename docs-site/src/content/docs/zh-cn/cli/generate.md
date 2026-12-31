---
title: valio generate
description: 从 OpenAPI 架构生成代码。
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

## 选项

| 选项                  | 说明                                                                 |
|-----------------------|----------------------------------------------------------------------|
| `-s` / `--schema`     | OpenAPI 架构的路径或 URL。不使用 `--config` 时必填。                 |
| `-o` / `--output`     | 文件夹或 `.zip` 文件路径。不使用 `--config` 时必填。                 |
| `-l` / `--language`   | 生成器 ID（`typescript`、`csharp` 等）。不使用 `--config` 时必填。   |
| `-c` / `--config`     | 包含一个或多个项目的 JSON 或 YAML 配置文件。                         |
| `-p` / `--projects`   | 配置文件中的项目名称。默认值：全部。                                 |
| `--format`            | `folder`、`zip` 或 `auto`。默认 `auto`。                             |
| `--zip`               | `--format zip` 的快捷方式。                                          |
| `--allow-hooks`       | 执行来自可信配置且已审查的项目命令。 |
| `--skip-hooks`        | 生成文件并跳过项目命令。 |

## 生成钩子

可在 JSON 或 YAML 项目中添加 `hooks`。只要所选项目中有命令，就必须在 `--allow-hooks` 和 `--skip-hooks` 中选择一个。只有 CLI 会运行这些命令。脚本将以您的权限运行，请先审查其内容。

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

命令在生成前和成功写入后依次执行。默认情况下，一旦失败，CLI 会停止处理当前项目并返回非零退出码。`timeoutSeconds` 为每条命令设置 1–3600 秒的超时时间，默认值为 120。可选步骤可以设置 `continueOnError: true`。设置 `showOutput: true` 会显示工具输出，其中可能包含敏感信息。

`workingDirectory` 默认为配置文件所在目录，相对路径也以此目录为基准。`arguments` 中的每一项都直接作为一个参数传递，无需 shell。参数和工作目录均支持替换 `{project}`（项目名）、`{configDir}`（配置文件所在目录的绝对路径）、`{format}`（`folder` 或 `zip`）和 `{output}`（应用命令行覆盖并按需补上 `.zip` 后的绝对目标路径）。

[oxfmt、oxlint、Biome、Prettier 和可选 Git 提交示例](https://github.com/valio-projects/valio.open-api/tree/main/samples/generation-hooks)

## 输出格式的解析规则

根据 `--output` 扩展名自动判断：

| `--output`     | `--format` | 结果                                       |
|----------------|------------|--------------------------------------------|
| `./out`        | （默认）   | 文件夹 `./out/`                            |
| `./out.zip`    | （默认）   | zip 文件 `./out.zip`                       |
| `./out`        | `zip`      | zip 文件 `./out.zip`（自动追加 `.zip`）     |
| `./out.zip`    | `folder`   | 名为 `./out.zip/` 的文件夹                 |

## 示例

```bash
# 输出到文件夹
valio generate -s ./openapi.json -o ./generated -l typescript

# 输出为 zip（自动识别）
valio generate -s ./openapi.json -o ./generated.zip -l typescript

# 通过配置文件运行多个项目
valio generate -c ./valio.config.json -p web,mobile
```
