import { enableZoom, report, socketUrl } from './shared.js';

async function run() {
    report('Loading terminal...');
    const { Terminal, FitAddon, Ghostty } = await import('/vendor/ghostty-0.4.0/ghostty-web.js');
    const go = new Go();
    const [ghostty, wasm] = await Promise.all([
        Ghostty.load('/vendor/ghostty-0.4.0/ghostty-vt.wasm'),
        WebAssembly.instantiateStreaming(fetch('/vendor/ssh/ssh.wasm'), go.importObject)
    ]);
    const container = document.querySelector('#terminal');
    const fontSize = 15;
    const terminal = new Terminal({ ghostty, cursorBlink: true, fontSize, scrollback: 5000 });
    const fit = new FitAddon();
    terminal.loadAddon(fit);
    terminal.open(container);
    function fitTerminal() {
        // FitAddon.fit() drops rapid changes, including a reset immediately after zooming.
        const size = fit.proposeDimensions();
        if (size) terminal.resize(size.cols, size.rows);
    }
    enableZoom(scale => {
        terminal.options.fontSize = Math.round(fontSize * scale);
        fitTerminal();
        terminal.focus();
    });
    new ResizeObserver(fitTerminal).observe(container);
    // Treat remote terminal output as text, not as browser navigation.
    container.addEventListener('click', event => {
        if (event.ctrlKey || event.metaKey) event.stopImmediatePropagation();
    }, true);
    document.querySelector('#copy').addEventListener('click', async () => {
        const text = terminal.getSelection();
        if (!text) return report('Select text to copy.');
        try { await navigator.clipboard.writeText(text); report('Copied.'); }
        catch { report('Clipboard unavailable.', true); }
    });
    document.querySelector('#paste').addEventListener('click', async () => {
        try { terminal.paste(await navigator.clipboard.readText()); terminal.focus(); }
        catch { report('Use the keyboard to paste.', true); }
    });
    const events = [];
    let failed = false;
    globalThis.relayTerminal = {
        url: socketUrl,
        get cols() { return terminal.cols; },
        get rows() { return terminal.rows; },
        verify(expected, actual) {
            if (expected && expected !== actual) {
                this.failed('SSH host key changed. Check the fingerprint with the administrator.');
                return false;
            }
            if (expected) return true;
            const trusted = confirm(`First connection. Verify the SSH host fingerprint with the administrator:\n\n${actual}\n\nTrust this host?`);
            if (!trusted) this.failed('Host not trusted.');
            return trusted;
        },
        ready(write, resize) {
            events.push(terminal.onData(write), terminal.onResize(({ rows, cols }) => resize(rows, cols)));
            terminal.focus();
            report('Connected');
        },
        write(bytes) { terminal.write(bytes); },
        detach() { for (const listener of events.splice(0)) listener.dispose(); },
        failed(message) { if (!failed) report(message, true); failed = true; },
        closed() { if (!failed) report('Disconnected'); }
    };
    report('Connecting...');
    try { await go.run(wasm.instance); }
    finally {
        globalThis.relayTerminal.detach();
        delete globalThis.relayTerminal;
        document.querySelector('#paste').disabled = true;
    }
}

run().catch(() => report('Could not start the terminal. Check your browser and the installed viewer assets.', true));
