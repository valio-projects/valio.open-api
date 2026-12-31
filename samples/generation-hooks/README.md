# CLI generation hooks

From the repository root, use Node.js 22.12+ and a ValIO CLI built from this checkout.
The [config](valio.config.json) uses the local [Inventory schema](openapi.json).
It checks each tool with `--version` before generating and runs the tools in order after writing the files.

```sh
cd samples/generation-hooks
npm install --no-package-lock --no-audit --no-fund
valio generate --config valio.config.json --projects oxc --allow-hooks
```

Replace `valio` with `dotnet run --project ../../src/ValIO.Cli --` to run from source.
Choose a project with `--projects` or omit it to run all three.

| Project | Output | After writing |
| --- | --- | --- |
| `oxc` | `out/oxc/` | Format TypeScript with oxfmt, then lint with oxlint |
| `biome` | `out/biome/` | Format and lint models with Biome |
| `prettier` | `out/prettier/` | Format the SDK with Prettier |

The sample uses dedicated output folders. Formatters can modify **every** matching
file in the folder, including existing files. Avoid overriding the output to a
shared directory or a ZIP when using these commands.

## Configure your own command

Add a `hooks` object alongside the project's `language`, `schema` and `outputPath`.
JSON and YAML use the same keys. For example, to run a repository script from the
parent of the config directory and format the result from the config directory, use

```yaml
hooks:
  beforeGenerate:
    - executable: node
      arguments: ["scripts/prepare.mjs", "{project}", "{configDir}", "{format}"]
      workingDirectory: ..
      timeoutSeconds: 30
      continueOnError: false
  afterGenerate:
    - executable: node
      arguments: ["node_modules/prettier/bin/prettier.cjs", "--write", "{output}"]
      showOutput: true
```

ValIO launches the executable directly. Each `arguments` entry is one argument,
including paths with spaces. Shell operators, globbing and environment variable
expansion are unavailable. Use a native executable on PATH or a path to it.
For npm tools the sample passes the package's JavaScript entry point to `node`
so the same command works on Windows and Unix without shell wrappers.

| Field | Behavior |
| --- | --- |
| `executable` | Required program name or path. Relative executable paths with directory separators resolve from the hook's working directory. |
| `arguments` | Optional list of strings. Placeholders are expanded once. |
| `workingDirectory` | Defaults to the config directory. Relative values resolve from there. Use `{output}` in a folder post-hook to run in the generated directory. |
| `timeoutSeconds` | Per command, 1–3600 seconds. Defaults to 120. |
| `continueOnError` | Defaults to `false`. Set to `true` for an advisory step that may fail without blocking the next step. |
| `showOutput` | Defaults to `false`. Enable to show the process's stdout and stderr. Review what the tool prints before enabling it in CI. |

Substitutions are case-sensitive and applied once to arguments and the working directory. `{project}` is the project key,
`{configDir}` is the absolute directory containing the config and `{format}` is
`folder` or `zip`. `{output}` is the absolute destination after CLI overrides and
any automatic `.zip` suffix. Relative schema and output paths resolve from where
you invoke ValIO, even when a hook has its own working directory.

## Execution and failures

- Only CLI `generate --config` runs commands. Review the config and scripts first.
  Hooks have your account's permissions. If a selected project declares commands,
  choose exactly one of `--allow-hooks` and `--skip-hooks`. Without a choice the
  CLI stops before generation. Projects without hooks need no extra flag.
- The CLI checks hook definitions across the selected projects before running
  commands. Each project runs its `beforeGenerate` list in order, generates and
  writes its output, then runs `afterGenerate` in order. Failed generation or
  writing skips the post-generation commands.
- By default a failed launch, timeout or nonzero exit stops that project's
  remaining steps and makes the CLI exit nonzero. A failed post-generation
  command leaves files on disk. Cancellation stops the run. There is no rollback.

## Optional local Git commit

The separate [commit config](valio.commit.yaml) formats the SDK with Prettier and
**creates a commit on your current branch** if the generated files changed. It
never pushes. Try it in a disposable checkout with a configured Git identity,
an existing commit and a clean index. Review the [script](commit-generated.mjs)
and your repository's own Git hooks before running it.

```sh
valio generate --config valio.commit.yaml --allow-hooks
```

Keep the preflight first and the commit last. The script accepts only the
dedicated `generated/` folder next to it and regular `.ts` files. It refuses
pre-existing output changes (including untracked or ignored files), links and
staged changes anywhere in the repository. It records the invoking process and
HEAD in the worktree's Git directory, then checks them again before staging.
Unstaged work elsewhere stays outside the commit. The script handles additions,
edits and deletions. ValIO's folder writer does not prune stale files by itself.

Use the directory exclusively for this generator. No other process should edit it
between hooks. A new `.ts` file created there during generation can enter the commit.
If generation or formatting fails, inspect the output before retrying. If Git
rejects the commit, inspect the index too.

Run the script's tests without generating code or committing in your checkout
with `node --test commit-generated.test.mjs`. Each test uses its own temporary Git repository.
