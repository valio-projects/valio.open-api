import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, unlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';

function fixture(t) {
  const cwd = mkdtempSync(join(tmpdir(), 'valio hooks '));
  t.after(() => rmSync(cwd, { recursive: true, force: true }));
  const env = { ...process.env };
  for (const key of Object.keys(env)) {
    if (key.startsWith('GIT_')) delete env[key];
  }
  const run = (exe, args) => execFileSync(exe, args, { cwd, env, encoding: 'utf8', stdio: 'pipe' }).trim();
  const git = (...args) => run('git', args);
  const folder = join(cwd, 'generated');
  const file = join(folder, 'product.ts');
  const other = join(cwd, 'other.ts');
  const hook = (phase, output = folder, format = 'folder') =>
    run(process.execPath, ['commit-generated.mjs', phase, output, format]);

  git('init', '--quiet');
  git('config', 'user.name', 'ValIO Test');
  git('config', 'user.email', 'valio@example.invalid');
  git('config', 'commit.gpgSign', 'false');
  git('config', 'core.hooksPath', '.git/no-hooks');
  copyFileSync(new URL('./commit-generated.mjs', import.meta.url), join(cwd, 'commit-generated.mjs'));
  writeFileSync(other, 'original');
  git('add', '.');
  git('commit', '-qm', 'Initial');
  return { cwd, folder, file, other, git, hook };
}

test('commit only generated files, skip identical output and include deletions', (t) => {
  const { folder, file, other, git, hook } = fixture(t);
  writeFileSync(other, 'unrelated work');
  hook('before');
  mkdirSync(folder);
  writeFileSync(file, 'export type Product = string;');
  hook('after');
  assert.equal(git('diff', '--name-only', 'HEAD~', 'HEAD'), 'generated/product.ts');
  assert.equal(git('show', 'HEAD:other.ts'), 'original');
  assert.equal(readFileSync(other, 'utf8'), 'unrelated work');
  const first = git('rev-parse', 'HEAD');
  hook('before');
  hook('after');
  assert.equal(git('rev-parse', 'HEAD'), first);
  hook('before');
  rmSync(file);
  hook('after');
  assert.equal(git('diff', '--name-status', 'HEAD~', 'HEAD'), 'D\tgenerated/product.ts');
  assert.equal(git('diff', '--cached', '--name-only'), '');
});

test('refuse pre-existing untracked, ignored or modified output', (t) => {
  const { cwd, folder, file, git, hook } = fixture(t);
  mkdirSync(folder);
  writeFileSync(file, 'manual');
  assert.throws(() => hook('before'), /existing changes/);
  writeFileSync(join(cwd, '.gitignore'), 'generated/\n');
  assert.throws(() => hook('before'), /existing changes/);
  rmSync(join(cwd, '.gitignore'));
  git('add', 'generated');
  git('commit', '-qm', 'Seed output');
  writeFileSync(file, 'edited');
  assert.throws(() => hook('before'), /existing changes/);
  assert.equal(readFileSync(file, 'utf8'), 'edited');
});

test('protect the index before and after generation', (t) => {
  const { folder, file, other, git, hook } = fixture(t);
  hook('before');
  mkdirSync(folder);
  writeFileSync(file, 'generated');
  writeFileSync(other, 'keep staged');
  git('add', 'other.ts');
  assert.throws(() => hook('after'), /index must be clean/);
  assert.throws(() => hook('before'), /index must be clean/);
  assert.equal(git('diff', '--cached', '--name-only'), 'other.ts');
  assert.equal(git('show', ':other.ts'), 'keep staged');
});

test('refuse unexpected output paths, zip archives, links and foreign files', (t) => {
  const { cwd, folder, hook } = fixture(t);
  for (const output of [cwd, tmpdir(), join(cwd, 'different'), 'generated']) {
    assert.throws(() => hook('before', output), /Expected the generated/);
  }
  assert.throws(() => hook('before', folder, 'zip'), /Expected the generated/);
  const otherDir = join(cwd, 'foreign');
  mkdirSync(otherDir);
  symlinkSync(otherDir, folder, 'junction');
  assert.throws(() => hook('before'), /Unsafe output/);
  unlinkSync(folder);
  hook('before');
  mkdirSync(folder);
  const link = join(folder, 'linked');
  symlinkSync(otherDir, link, 'junction');
  assert.throws(() => hook('after'), /Unexpected file/);
  unlinkSync(link);
  writeFileSync(join(folder, 'notes.txt'), 'do not commit');
  assert.throws(() => hook('after'), /Unexpected file/);
});

test('require a matching preflight and unchanged HEAD', (t) => {
  const { folder, file, git, hook } = fixture(t);
  assert.throws(() => hook('after'), /Missing matching preflight/);
  hook('before');
  git('commit', '--allow-empty', '-qm', 'Concurrent change');
  mkdirSync(folder);
  writeFileSync(file, 'generated');
  assert.throws(() => hook('after'), /HEAD changed/);
  assert.equal(git('diff', '--cached', '--name-only'), '');
});
