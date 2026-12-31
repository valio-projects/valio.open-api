import { appendFileSync, existsSync, readFileSync, readdirSync, renameSync, statSync, writeFileSync } from 'node:fs';
import { setTimeout } from 'node:timers/promises';

const [logPath, label, mode, output, format, ...args] = process.argv.slice(2);
let outputReady = false;
if (existsSync(output)) {
    outputReady = format === 'zip'
        ? readFileSync(output).includes(Buffer.from([0x50, 0x4b, 0x05, 0x06]))
        : statSync(output).isDirectory() && readdirSync(output, { recursive: true }).length > 0;
}

const workingDirectory = mode === 'cwd' ? process.cwd() : readFileSync('working directory.txt', 'utf8');
appendFileSync(logPath, JSON.stringify({ label, output, format, args, outputReady, workingDirectory }) + '\n');

if (mode === 'fail') {
    process.exitCode = 23;
} else if (mode === 'wait') {
    writeFileSync(`${logPath}.starting`, String(process.pid));
    renameSync(`${logPath}.starting`, `${logPath}.ready`);
    await setTimeout(60_000);
} else if (mode === 'output') {
    console.log('probe stdout marker');
    console.error('probe stderr marker');
}
