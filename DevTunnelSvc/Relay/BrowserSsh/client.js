import './wasm_exec.js';

export async function run() {
    const go = new Go();
    const wasm = await WebAssembly.instantiateStreaming(fetch('/vendor/ssh/ssh.wasm'), go.importObject);
    await go.run(wasm.instance);
}
