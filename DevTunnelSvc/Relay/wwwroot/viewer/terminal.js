import { enableZoom, report, socketUrl } from './shared.js';

async function run() {
    report('Loading terminal...');
    const [{ createScreen }, client] = await Promise.all([
        import('./screen.js'), import('/vendor/ui/client.js')
    ]);
    const screen = await createScreen();
    window.addEventListener('pagehide', () => screen.dispose(), { once: true });
    const copy = document.querySelector('#copy');
    const paste = document.querySelector('#paste');
    copy.addEventListener('click', async () => {
        const text = screen.selection();
        if (!text) return report('Select text to copy.');
        try { await navigator.clipboard.writeText(text); report('Copied.'); }
        catch { report('Clipboard unavailable.', true); }
    });
    paste.addEventListener('click', async () => {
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
            verify(expected, actual) {
                if (expected === actual) return true;
                if (expected) failure('SSH host key changed. Check the fingerprint with the administrator.');
                else if (confirm(`First connection. Verify the SSH host fingerprint with the administrator:\n\n${actual}\n\nTrust this host?`))
                    return true;
                else failure('Host not trusted.');
                return false;
            },
            failed: failure,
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
        paste.disabled = true;
    }
}

run().catch(() => report('Could not start the terminal. Check your browser and the installed viewer assets.', true));
