import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {lstatSync, mkdirSync, readFileSync, realpathSync, symlinkSync, unlinkSync, writeFileSync} from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import {contactScratch, ownedArguments, ownedContactReview} from './performance-contact-job.mjs';

if (process.argv[2] === '--owned-worker') {
  const [mode, value, witness] = await ownedArguments();
  const {TEMP, TMP, TMPDIR} = process.env;
  assert.equal(TEMP, TMP);
  assert.equal(TEMP, TMPDIR);
  assert.equal(realpathSync.native(TEMP), TEMP);
  assert.equal(path.dirname(TEMP), path.dirname(path.dirname(witness)));
  assert.notEqual(TEMP, path.dirname(witness));
  const profile = path.join(TEMP, 'playwright_chromiumdev_profile-owned', 'Default');
  mkdirSync(profile, {recursive: true});
  writeFileSync(path.join(profile, 'Preferences'), 'test profile');
  mkdirSync(path.join(TEMP, 'playwright-artifacts-owned'));
  writeFileSync(witness, TEMP, {flag: 'wx'});
  if (mode === 'residual') {
    // Detached avoids libuv's own parent-exit cleanup, leaving the supervisor responsible.
    const child = spawn(process.execPath, ['-e', 'setTimeout(() => {}, 60000)'],
      {detached: true, stdio: 'ignore', windowsHide: true});
    assert.ok(child.pid);
    child.unref();
  }
  process.stdout.write(Buffer.from(value).toString('base64') + '\n');
  if (mode === 'failed') process.exitCode = 1;
} else {
  function run(mode) {
    const witness = contactScratch();
    const file = path.join(witness.scratch, 'profile-location');
    let result, failure;
    try {
      result = ownedContactReview(import.meta.filename, [mode, 'candidate with spaces & \u03c0', file]);
    } catch (error) { failure = error; }
    // Check the witness separately, so neither a missing file nor an expected
    // worker failure can hide a failure in the other check.
    try {
      const scratch = readFileSync(file, 'utf8');
      assert.throws(() => lstatSync(scratch), {code: 'ENOENT'});
      witness.clean();
    } catch (error) {
      const errors = [failure, error].filter(Boolean);
      throw new AggregateError(errors, mode + ' profile verification failed. ' + errors.map(e => e.message).join('\n'));
    }
    return {result, failure};
  }
  const windows = {skip: process.platform !== 'win32'};
  test('contact worker bytes are released only after clean exit, empty job and profile cleanup', windows, () => {
    const {result, failure} = run('success');
    assert.ifError(failure);
    assert.equal(result.toString(), 'candidate with spaces & \u03c0');
  });
  test('a failed contact worker cannot return candidate bytes', windows, () => {
    const {result, failure} = run('failed');
    assert.equal(result, undefined);
    assert.match(failure?.message ?? '', /Contact review worker failed/);
  });
  test('a successful worker leaving a child is rejected and its owned job is retired', windows, () => {
    const {result, failure} = run('residual');
    assert.equal(result, undefined);
    assert.match(failure?.message ?? '', /left owned processes/);
    assert.match(failure.message, /Failed contact review job verified empty/);
  });
  test('profile cleanup refuses a junction before removing any owned file or external target', windows, () => {
    const owner = contactScratch(), other = contactScratch();
    const sentinel = path.join(other.scratch, 'external');
    const local = path.join(owner.scratch, 'local');
    const alias = path.join(owner.scratch, 'redirect');
    writeFileSync(sentinel, 'outside');
    writeFileSync(local, 'inside');
    symlinkSync(other.scratch, alias, 'junction');
    assert.throws(owner.clean, /Unverified contact scratch member/);
    assert.equal(readFileSync(sentinel, 'utf8'), 'outside');
    assert.equal(readFileSync(local, 'utf8'), 'inside');
    assert.equal(realpathSync.native(alias), other.scratch);
    assert.ok(lstatSync(alias).isSymbolicLink());
    unlinkSync(alias);
    owner.clean();
    other.clean();
  });
}
