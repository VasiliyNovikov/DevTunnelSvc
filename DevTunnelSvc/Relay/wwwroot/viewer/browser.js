import { bind, displayAddress, enableZoom, report, socketUrl, tools } from './shared.js';

// Runs inside each Gecko document, where the native scrollbars live.
function enableScrollbars() {
    const root = document.documentElement;
    const installed = Symbol.for('devtunnelsvc.scrollbars');
    if (document.readyState === 'loading' || !root?.style || root[installed]) return;
    root[installed] = true;

    // Windowless Gecko reserves the gutter but paints no thumb for the default colors.
    if (getComputedStyle(root).scrollbarColor === 'auto')
        root.style.scrollbarColor = 'GrayText Canvas';

    // Gecko pages the track on click, but its synthetic mouse events don't drag the thumb.
    window.addEventListener('pointerdown', start => {
        const page = document.scrollingElement;
        if (!page || start.target !== root || start.button !== 0) return;
        const vertical = start.clientX >= page.clientWidth;
        if (!vertical && start.clientY < page.clientHeight) return;
        const axis = vertical ? 'clientY' : 'clientX';
        const track = vertical ? page.clientHeight : page.clientWidth;
        const content = vertical ? page.scrollHeight : page.scrollWidth;
        const gutter = vertical ? window.innerWidth - page.clientWidth : window.innerHeight - page.clientHeight;
        const thumb = Math.max(gutter, track * track / content);
        if (thumb >= track) return;

        const range = content - track;
        const scale = range / (track - thumb);
        // On right-to-left pages the horizontal range ends at zero.
        const min = (vertical ? window.scrollMaxY : window.scrollMaxX) - range;
        const grab = start[axis] - ((vertical ? window.scrollY : window.scrollX) - min) / scale;
        if (grab < 0 || grab >= thumb) return;

        const drag = new AbortController();
        const options = { capture: true, signal: drag.signal };
        window.addEventListener('pointermove', move => {
            if (!(move.buttons & 1)) return drag.abort();
            const position = min + (move[axis] - grab) * scale;
            window.scrollTo({ [vertical ? 'top' : 'left']: position, behavior: 'instant' });
        }, options);
        window.addEventListener('pointerup', () => drag.abort(), options);
        window.addEventListener('pointercancel', () => drag.abort(), options);
    }, true);
}

export async function startPreview(initialUrl) {
    if (!crossOriginIsolated || typeof SharedArrayBuffer === 'undefined' || !WebAssembly.Suspending) {
        report('This browser lacks isolated WebAssembly threads or JSPI. Try a current desktop browser.', true);
        return;
    }
    report('Loading browser...');
    const [{ Gecko }, client] = await Promise.all([
        import('/vendor/gecko-0.0.1/gecko.js'), import('/vendor/ui/client.js')
    ]);
    await client.run('preview', { tools });
    const canvas = document.querySelector('#screen');
    const viewport = document.querySelector('#viewport');
    // Avalonia Browser places the single NativeControlHost's HTML child here.
    // Move the real input canvas once, without copying Gecko frames through .NET.
    const host = document.querySelector('#app .avalonia-native-host > div:only-child');
    if (!host) throw new Error('Missing Avalonia preview host.');
    host.append(viewport);
    viewport.hidden = false;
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
    await engine.load(initialUrl);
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
    // Gecko owns canvas keystrokes and drags, not the surrounding XAML toolbar.
    for (const type of ['keydown', 'keyup'])
        canvas.addEventListener(type, event => event.stopPropagation());
    canvas.addEventListener('pointerdown', event => {
        event.stopPropagation();
        canvas.setPointerCapture(event.pointerId);
    });
    // Only fixed expressions run in the embedded document, never user input.
    const inspectPage = `(${enableScrollbars})(); location.href`;
    for (const [id, expression] of [['Back', 'history.back()'], ['Forward', 'history.forward()'], ['Refresh', 'location.reload()']]) {
        bind(id, async () => {
            try { await engine.evalChrome(expression); canvas.focus(); }
            catch { report('Navigation failed.', true); }
        });
    }
    let stopped = false;
    async function update() {
        if (stopped) return;
        try {
            const url = await engine.evalChrome(inspectPage);
            if (/^https?:\/\//.test(url)) {
                displayAddress(url);
                report('Web preview');
            } else if (url.startsWith('about:neterror')) report('Application unavailable or certificate not trusted.', true);
        } catch { report('Preview unavailable. Reconnect to try again.', true); }
        setTimeout(update, 1000);
    }
    window.addEventListener('pagehide', () => { stopped = true; resize.disconnect(); engine.destroy(); }, { once: true });
    await update();
}

if (document.body.dataset.socket)
    startPreview(document.body.dataset.address).catch(() => report('Could not start Gecko. Check the viewer assets and browser compatibility.', true));
