import { bind, enableZoom, report, socketUrl, tools } from './shared.js';

async function run() {
    report('Loading terminal...');
    const [{ createScreen }, client] = await Promise.all([
        import('./screen.js'), import('/vendor/ui/client.js')
    ]);
    const screen = await createScreen();
    window.addEventListener('pagehide', () => screen.dispose(), { once: true });
    bind('Copy', async () => {
        const text = screen.selection();
        if (!text) return report('Select text to copy.');
        try { await navigator.clipboard.writeText(text); report('Copied.'); }
        catch { report('Clipboard unavailable.', true); }
    });
    bind('Paste', async () => {
        try { screen.paste(await navigator.clipboard.readText()); }
        catch { report('Use the keyboard to paste.', true); }
    });
    let failed = false;
    function failure(message) {
        if (!failed) report(message, true);
        failed = true;
    }
    globalThis.relayTerminal = screen;
    try {
        const connect = await client.run('terminal', {
            tools,
            failed: failure,
            trustPrompt(fingerprint) {
                const app = document.querySelector('#app');
                if (fingerprint) app.setAttribute('aria-label', `Trust this SSH host? ${fingerprint}`);
                else app.removeAttribute('aria-label');
            },
            ready(write, resize) { screen.ready(write, resize); report('Connected'); },
            write: screen.write,
            attach: screen.attach,
            fit: screen.fit,
            fontsLoaded(ok) { if (!ok && !failed) report('Additional character fonts unavailable.', true); },
            rows: () => screen.rows,
            cols: () => screen.cols
        });
        enableZoom(screen.zoom);
        report('Connecting...');
        await connect(socketUrl);
        if (!failed) report('Disconnected');
    } finally {
        screen.detach();
        delete globalThis.relayTerminal;
    }
}

run().catch(() => report('Could not start the terminal. Check your browser and the installed viewer assets.', true));
