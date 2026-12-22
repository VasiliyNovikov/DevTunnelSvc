// The opaque iframe receives only display data. It never gets a cookie, form token or launch grant.
const channel = new MessageChannel();
const port = channel.port1;
const origin = new URL(location.href).origin;
let revision = 0;
function ready() {
    // A background tab can exchange messages even while the browser suspends painting.
    port.postMessage({ action: 'ready', revision });
}

function browserShortcut(event) {
    if (event.isComposing || event.altKey) return false;
    if (event.shiftKey && ['Insert', 'Delete'].includes(event.key)) return true;
    if (!event.ctrlKey && !event.metaKey) return false;
    // Avalonia uses the layout's Latin letter (A is KeyQ on AZERTY), then the physical key on other layouts.
    const shortcut = /^[a-z]$/i.test(event.key) ? `Key${event.key.toUpperCase()}` : event.code;
    if (event.key === 'Insert' || ['KeyC', 'KeyX', 'KeyV'].includes(shortcut)) return true;
    // Avalonia handles select-all and undo/redo. Other browser commands must not become text input.
    return event.key.length === 1 && !['KeyA', 'KeyZ', 'KeyY'].includes(shortcut);
}

// The opaque frame has no async clipboard permission. A flyout Copy or Cut
// can dispatch the same synchronous copy event as a keyboard gesture.
let menuCopy;
function copySelection(text) {
    menuCopy = { text, written: false };
    try { return document.execCommand('copy') && menuCopy.written; }
    catch { return false; }
    finally { menuCopy = null; }
}

function pasteSelection() {
    return new Promise(resolve => {
        const { port1, port2 } = new MessageChannel();
        port1.onmessage = event => {
            port1.close();
            resolve(event.data);
        };
        port.postMessage({ action: 'paste', revision }, [port2]);
    });
}

function bindClipboard(selection, replace) {
    window.addEventListener('keydown', event => {
        if (browserShortcut(event)) event.stopPropagation();
    }, true);
    function edit(event) {
        if (!event.clipboardData) return;
        event.preventDefault();
        event.stopPropagation();
        if (event.type === 'paste') {
            const value = event.clipboardData.getData('text/plain');
            if (value) replace(value);
        } else {
            const text = menuCopy?.text ?? selection();
            if (!text) return;
            event.clipboardData.setData('text/plain', text);
            if (menuCopy) menuCopy.written = true;
            if (event.type === 'cut') replace('');
        }
    }
    for (const type of ['copy', 'cut', 'paste']) window.addEventListener(type, edit, true);
}

async function portal(run) {
    const initial = new Promise(resolve => { port.onmessage = event => resolve(event.data); });
    parent.postMessage('portal-ready', origin, [channel.port2]);
    const screen = await initial;
    await run('portal', {
        bindClipboard,
        copySelection,
        pasteSelection,
        screen: () => screen,
        subscribe(update) {
            port.onmessage = ({ data }) => {
                if (data.kind === 'screen') revision = data.revision;
                update(data.kind, data.value);
                if (data.kind === 'screen') ready();
            };
        },
        request(json) { port.postMessage({ ...JSON.parse(json), revision }); }
    });
    ready();
}

try {
    const { run } = await import('./client.js');
    if (self === top && location.hash === '#licenses') {
        document.title = 'DevTunnelSvc Licenses';
        await run('licenses', {});
    } else await portal(run);
} catch {
    if (self === top) document.getElementById('app').textContent = 'Could not display licenses. See /viewer/notices.txt.';
    else parent.postMessage('portal-failed', origin);
}
