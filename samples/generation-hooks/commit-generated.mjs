import { execFileSync } from 'node:child_process';
import { lstatSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, isAbsolute, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

// Only this sibling directory belongs to the generator. CLI overrides cannot widen it.
const here = dirname(fileURLToPath(import.meta.url));
const target = 'generated';
const expected = join(here, target);
const [phase, output, format] = process.argv.slice(2);

function git(...args) {
  return execFileSync('git', ['--literal-pathspecs', ...args], { cwd: here, encoding: 'utf8' }).trimEnd();
}

function checkFiles(directory) {
  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    if (entry.isDirectory() && entry.name.toLowerCase() !== '.git') {
      checkFiles(join(directory, entry.name));
    } else if (!entry.isFile() || !entry.name.endsWith('.ts')) {
      throw new Error(`Unexpected file or link in generated/: ${entry.name}`);
    }
  }
}

function checkOutput() {
  if (format !== 'folder' || !output || !isAbsolute(output) || relative(expected, output)) {
    throw new Error('Expected the generated/ folder next to this script.');
  }
  const root = lstatSync(expected, { throwIfNoEntry: false });
  if (!root) return; // First run or all generated files removed.
  if (!root.isDirectory() || root.isSymbolicLink()) throw new Error('Unsafe output directory.');
  checkFiles(expected);
}

function main() {
  if (phase !== 'before' && phase !== 'after') throw new Error('Expected before or after.');
  if (process.env.GIT_DIR || process.env.GIT_WORK_TREE || process.env.GIT_INDEX_FILE) {
    throw new Error('Run in a regular checkout without Git path overrides.');
  }
  checkOutput();
  const marker = join(git('rev-parse', '--absolute-git-dir'), 'valio-generation-hooks.json');
  const run = JSON.stringify({ here, parent: process.ppid, head: git('rev-parse', '--verify', 'HEAD') });
  // Both Node processes are direct children of the same ValIO invocation.
  const previous = phase === 'after' && lstatSync(marker, { throwIfNoEntry: false })?.isFile()
    ? readFileSync(marker, 'utf8') : null;
  rmSync(marker, { force: true });
  if (git('diff', '--cached', '--name-only')) throw new Error('The Git index must be clean.');
  const changes = git('status', '--porcelain', '--untracked-files=all', '--ignored', '--', target);
  if (phase === 'before') {
    if (changes) throw new Error('Save or remove existing changes in generated/ first.');
    writeFileSync(marker, run, { flag: 'wx' });
    return;
  }
  if (previous !== run) throw new Error('Missing matching preflight or HEAD changed.');
  if (!changes) return;
  if (/^!!/m.test(changes)) throw new Error('Generated files must be tracked or trackable.');
  git('add', '-A', '--', target);
  if (git('diff', '--cached', '--name-only', '--', target)) {
    git('commit', '--only', '-m', 'Regenerate inventory SDK', '--', target);
  }
}

main();
