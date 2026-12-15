import { enableZoom, report, socketUrl } from './shared.js';

async function run() {
    if (!crossOriginIsolated || typeof SharedArrayBuffer === 'undefined' || !WebAssembly.Suspending) {
        report('This browser lacks isolated WebAssembly threads or JSPI. Try a current desktop browser.', true);
        return;
    }
    report('Loading browser...');
    const { Gecko } = await import('/vendor/gecko-0.0.1/gecko.js');
    const address = document.querySelector('#address');
    const canvas = document.querySelector('#screen');
    const viewport = document.querySelector('#viewport');
    let zoom = 1;
    const width = () => Math.min(2560, Math.max(1, Math.floor(viewport.clientWidth / zoom)));
    const height = () => Math.min(1600, Math.max(1, Math.floor(viewport.clientHeight / zoom)));
    const engine = new Gecko({
        canvas, width: width(), height: height(), wispUrl: socketUrl,
        wasm: { url: '/vendor/gecko-0.0.1/gecko.wasm.zst', compressed: true },
        // This embed build otherwise persists one common "localhost" profile in OPFS.
        env: { GECKO_SKIP_OPFS: '1', GECKO_NOWASMJIT: '1' },
        print() {},
        printErr(message) {
            if (/abort|fatal|wasm trap/i.test(message)) report('Browser engine stopped. Reconnect to try again.', true);
        }
    });
    report('Starting Gecko...');
    await engine.init();
    report('Connecting...');
    await engine.load(address.value);
    function fit() {
        const w = width(), h = height();
        if (canvas.width !== w || canvas.height !== h)
            engine.resize(w, h).catch(() => report('Resize failed.', true));
    }
    enableZoom(scale => {
        // Gecko maps pointer input from the displayed canvas back to its logical viewport.
        zoom = scale;
        canvas.style.zoom = scale;
        fit();
        canvas.focus();
    });
    const resize = new ResizeObserver(fit);
    resize.observe(viewport);
    // Only fixed navigation expressions run in the embedded document, never user input.
    for (const [id, expression] of [['back', 'history.back()'], ['forward', 'history.forward()'], ['refresh', 'location.reload()']]) {
        document.getElementById(id).addEventListener('click', async () => {
            try { await engine.evalChrome(expression); canvas.focus(); }
            catch { report('Navigation failed.', true); }
        });
    }
    let stopped = false;
    async function update() {
        if (stopped) return;
        try {
            const url = await engine.evalChrome('location.href');
            if (/^https?:\/\//.test(url)) {
                address.value = url;
                report('Web preview');
            } else if (url.startsWith('about:neterror')) report('Application unavailable or certificate not trusted.', true);
        } catch { report('Preview unavailable. Reconnect to try again.', true); }
        setTimeout(update, 1000);
    }
    window.addEventListener('pagehide', () => { stopped = true; resize.disconnect(); engine.destroy(); }, { once: true });
    await update();
}

run().catch(() => report('Could not start Gecko. Check the viewer assets and browser compatibility.', true));
