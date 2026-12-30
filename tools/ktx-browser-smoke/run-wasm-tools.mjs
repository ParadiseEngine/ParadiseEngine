// Runs the published net11.0 smoke: node run-wasm-tools.mjs <publish directory>
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

const loader = resolve(process.argv[2], 'wwwroot/_framework/dotnet.js');
const { dotnet } = await import(pathToFileURL(loader));
process.exitCode = await dotnet.run();
