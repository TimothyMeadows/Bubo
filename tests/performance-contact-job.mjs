import assert from 'node:assert/strict';
import {spawnSync} from 'node:child_process';
import {lstatSync, mkdirSync, mkdtempSync, readdirSync, realpathSync, rmdirSync, unlinkSync} from 'node:fs';
import path from 'node:path';
import {text} from 'node:stream/consumers';

// Never send the fixture's command line through PowerShell's argument parser.
export async function ownedArguments() {
  const payload = await text(process.stdin);
  return JSON.parse(Buffer.from(payload, 'base64').toString('utf8'));
}

// Retain identities across the run. Inspect the entire tree before unlinking any
// member, then recheck each path and its ancestors before each nonrecursive removal.
function physical(file, directory) {
  const stat = lstatSync(file, {bigint: true});
  assert.ok(!stat.isSymbolicLink() && (directory ? stat.isDirectory() : stat.isFile() && stat.nlink === 1n)
    && stat.ino !== 0n && realpathSync.native(file) === file, 'Unverified contact scratch member: ' + file);
  return [stat.dev, stat.ino, stat.birthtimeNs];
}

export function contactScratch() {
  const base = path.resolve(import.meta.dirname, '../.bubo');
  try { mkdirSync(base); } catch (error) { if (error.code !== 'EEXIST') throw error; }
  const baseId = physical(base, true);
  const scratch = mkdtempSync(path.join(base, 'contact-job-'));
  const rootId = physical(scratch, true);
  function clean() {
    const members = [];
    const verifyRoot = () => {
      assert.deepEqual(physical(base, true), baseId);
      assert.deepEqual(physical(scratch, true), rootId);
    };
    function inspect(folder, depth, verifyParent) {
      assert.ok(depth < 64, 'Unexpected contact scratch depth.');
      for (const entry of readdirSync(folder, {withFileTypes: true})) {
        const file = path.join(folder, entry.name);
        assert.ok(path.dirname(file) === folder && members.length < 8192, 'Unexpected contact scratch inventory.');
        const directory = entry.isDirectory();
        const identity = physical(file, directory);
        const verify = () => {
          verifyParent();
          assert.deepEqual(physical(file, directory), identity);
        };
        if (directory) inspect(file, depth + 1, verify);
        members.push({file, directory, verify});
      }
    }
    verifyRoot();
    inspect(scratch, 0, verifyRoot);
    for (const {file, directory, verify} of members) {
      verify();
      if (directory) rmdirSync(file);
      else unlinkSync(file);
    }
    verifyRoot();
    rmdirSync(scratch);
    assert.throws(() => lstatSync(scratch), {code: 'ENOENT'});
  }
  return {scratch, clean};
}

export function ownedContactReview(fixture, args) {
  const shell = path.join(process.env.SystemRoot, 'System32/WindowsPowerShell/v1.0/powershell.exe');
  const {scratch, clean} = contactScratch();
  const result = spawnSync(shell, ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
    '-File', path.join(import.meta.dirname, 'performance-contact-job.ps1'), '-Node', process.execPath, '-Fixture', fixture], {
    env: {...process.env, TEMP: scratch, TMP: scratch, TMPDIR: scratch},
    input: Buffer.from(JSON.stringify(args)).toString('base64'), encoding: 'utf8', windowsHide: true,
    timeout: 150000, killSignal: 'SIGKILL', maxBuffer: 2 * 1024 * 1024
  });
  const lines = result.stdout?.trim().split(/\r?\n/);
  if (result.error || ![0, 3].includes(result.status) || lines?.at(-1) !== 'CONTACT_JOB_EMPTY') {
    throw new Error('Contact retirement unverified. Preserved ' + scratch + '. ' + (result.error ?? result.stderr));
  }
  try { clean(); } catch (error) {
    throw new Error('Contact scratch cleanup unverified. Inspect ' + scratch, {cause: error});
  }
  assert.equal(result.status, 0, 'Windows contact review failed. ' + result.stderr);
  assert.equal(lines.length, 2);
  return Buffer.from(lines[0], 'base64');
}
