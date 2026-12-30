// Runs the published smoke of either route: node run.mjs <publish directory>
import { spawnSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

// One function with a legacy try/catch_all and one with a standard try_table. Browsers refuse such a mix,
// but Node 22 and 24 run it, so there this smoke would pass with the wrong archive (#641).
const mixedExceptions = new Uint8Array([
  0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00,
  0x01, 0x04, 0x01, 0x60, 0x00, 0x00,
  0x03, 0x03, 0x02, 0x00, 0x00,
  0x0a, 0x0f, 0x02,
  0x06, 0x00, 0x06, 0x40, 0x19, 0x0b, 0x0b,
  0x06, 0x00, 0x1f, 0x40, 0x00, 0x0b, 0x0b,
]);
if (WebAssembly.validate(mixedExceptions)) {
  console.error(`Node ${process.version} accepts a module that mixes exception instructions, which browsers refuse: use Node 26.`);
  process.exit(1);
}

const directory = resolve(process.argv[2]);
const loader = resolve(directory, 'wwwroot/_framework/dotnet.js');
if (existsSync(loader)) {
  const { dotnet } = await import(pathToFileURL(loader));
  process.exitCode = await dotnet.run();
} else {
  process.exitCode = spawnSync(process.execPath, [resolve(directory, 'KtxBrowserSmoke.js')], { stdio: 'inherit' }).status ?? 1;
}
