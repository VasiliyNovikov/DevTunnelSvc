const state = document.body.dataset;
export const socketUrl = `wss://${location.host}${state.socket}`;
const startup = document.getElementById('startup');
const handlers = new Map();
let notify, scale;

export function report(message, failed = false) {
    state.status = message;
    state.failed = String(failed);
    if (notify) notify(failed ? 'error' : 'status', message);
    else startup.textContent = message;
}

export const tools = {
    label: () => state.label,
    desktop: () => !!window.chrome?.webview,
    clipboard: () => !!state.socket,
    subscribe(update) {
        notify = update;
        if (state.address) update('address', state.address);
        update('status', state.status ?? '');
        startup.hidden = true;
    },
    invoke(name) { handlers.get(name)?.(); },
    zoom(factor) {
        scale(factor);
        state.zoom = String(factor);
    }
};

export function bind(name, action) { handlers.set(name, action); }
export function displayAddress(url) { notify('address', url); }
export function enableZoom(apply) {
    scale = apply;
    notify('zoom', '');
}

document.addEventListener('fullscreenchange', () => notify('fullscreen', document.fullscreenElement ? 'on' : 'off'));
bind('Fullscreen', async () => {
    try {
        if (document.fullscreenElement) await document.exitFullscreen();
        else await document.documentElement.requestFullscreen();
    } catch { report('Full screen unavailable.', true); }
});
bind('Reconnect', () => location.assign(state.reconnect));
bind('Licenses', () => window.open('/viewer/notices.txt', '_blank', 'noopener'));
