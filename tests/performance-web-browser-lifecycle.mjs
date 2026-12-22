import {execFile} from 'node:child_process';
import {promisify} from 'node:util';

const run = promisify(execFile);

export async function qualificationSource(cwd) {
  const git = args => run('git', args, {
    cwd, encoding: 'utf8', timeout: 5000, killSignal: 'SIGKILL', maxBuffer: 1024 * 1024, windowsHide: true
  }).then(result => result.stdout.trim());
  const [revision, status] = await Promise.all([git(['rev-parse', 'HEAD']), git(['status', '--porcelain'])]);
  return {revision, sourceDirty: Boolean(status)};
}

export async function browserDeadline(action, milliseconds, label) {
  let timer;
  try {
    return await Promise.race([
      Promise.resolve().then(action),
      new Promise((_, reject) => {
        timer = setTimeout(() => reject(new Error(label + ' timed out.')), milliseconds);
      })
    ]);
  } finally {
    clearTimeout(timer);
  }
}

export async function retireQualification(server, browser, browserServer, timeout = 3000) {
  const closeHttp = browserDeadline(() => new Promise((resolve, reject) => {
    server.close(error => error ? reject(error) : resolve());
    server.closeAllConnections();
  }), timeout, 'Fixture HTTP shutdown');
  const closeBrowser = async () => {
    if (!browserServer) return;
    try {
      await browserDeadline(async () => {
        await browser?.close();
        await browserServer.close();
      }, timeout, 'Browser shutdown');
    } catch (error) {
      try {
        await browserDeadline(() => browserServer.kill(), timeout, 'Browser forced shutdown');
      } catch (killError) {
        browserServer.process().kill('SIGKILL');
        throw new AggregateError([error, killError], 'Browser graceful and forced shutdown failed.');
      }
      throw error;
    }
  };
  const results = await Promise.allSettled([closeHttp, closeBrowser()]);
  const failures = results.filter(result => result.status === 'rejected').map(result => result.reason);
  if (failures.length) throw new AggregateError(failures, failures.map(error => error.message).join(' '));
}
