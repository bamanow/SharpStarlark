import { dotnet } from './_framework/dotnet.js';

const statusEl = document.getElementById('status');
const outEl = document.getElementById('out');
const downloadBtn = document.getElementById('download');

try {
    const { getAssemblyExports, getConfig } = await dotnet
        .withDiagnosticTracing(false)
        .withConfig({ debugLevel: 0 })
        .create();

    const config = getConfig();
    const exports = await getAssemblyExports(config.mainAssemblyName);
    const raw = exports.SharpStarlark.WasmSmoke.WasmSmokeEntry.RunSmoke();

    const nl = raw.indexOf('\n');
    const verdict = nl >= 0 ? raw.slice(0, nl) : raw;
    const body = nl >= 0 ? raw.slice(nl + 1) : raw;

    const ok = verdict === 'PASS';
    statusEl.textContent = ok ? 'PASS (browser-wasm)' : 'FAIL (browser-wasm)';
    statusEl.className = ok ? 'pass' : 'fail';
    outEl.textContent = body;
    console.log(body);

    downloadBtn.disabled = false;
    downloadBtn.addEventListener('click', () => {
        const blob = new Blob([body], { type: 'text/plain;charset=utf-8' });
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = 'results_wasm_smoke.txt';
        a.click();
        URL.revokeObjectURL(url);
    });
} catch (err) {
    statusEl.textContent = 'FAIL (JS boot error)';
    statusEl.className = 'fail';
    outEl.textContent = String(err?.stack ?? err);
    console.error(err);
}