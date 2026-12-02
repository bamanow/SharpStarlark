import { existsSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));

const dotnetJsPath = process.argv[2]
    ? resolve(process.argv[2])
    : resolve(
        here,
        'bin/Release/net10.0/publish/wwwroot/_framework/dotnet.js'
    );

if (!existsSync(dotnetJsPath)) {
    console.error(`WASM bundle not found: ${dotnetJsPath}`);
    process.exit(2);
}

console.log(`Loading WASM bundle: ${dotnetJsPath}\n`);

const bundleDir = resolve(dirname(dotnetJsPath), '..');
const resultPath = resolve(bundleDir, 'results_wasm_smoke.txt');

const { dotnet } = await import(pathToFileURL(dotnetJsPath).href);
const { getAssemblyExports, getConfig } = await dotnet
    .withDiagnosticTracing(false)
    .create();

const config = getConfig();
const exports = await getAssemblyExports(config.mainAssemblyName);
const raw = exports.SharpStarlark.WasmSmoke.WasmSmokeEntry.RunSmoke();

const nl = raw.indexOf('\n');
const verdict = nl >= 0 ? raw.slice(0, nl) : raw;
const body = nl >= 0 ? raw.slice(nl + 1) : raw;

writeFileSync(resultPath, body, 'utf8');
console.log(body);
console.log(`Saved: ${resultPath}`);

process.exit(verdict === 'PASS' ? 0 : 1);