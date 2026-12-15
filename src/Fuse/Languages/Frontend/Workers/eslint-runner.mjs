import readline from 'node:readline';

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
rl.on('line', (line) => {
  if (!line.trim()) return;
  let req;
  try { req = JSON.parse(line); } catch { return; }
  const id = req.id ?? 0;
  if (req.method === 'ping') {
    process.stdout.write(JSON.stringify({ id, ok: true, result: { pong: true, pid: process.pid } }) + '\n');
  } else if (req.method === 'stats') {
    const m = process.memoryUsage();
    process.stdout.write(JSON.stringify({ id, ok: true, result: { rssBytes: m.rss, heapUsedBytes: m.heapUsed } }) + '\n');
  } else {
    process.stdout.write(JSON.stringify({ id, ok: false, error: { code: 'NotImplemented', message: `unknown method: ${req.method}` } }) + '\n');
  }
});
