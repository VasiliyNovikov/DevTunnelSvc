// The opaque iframe receives only display data. It never gets a cookie, form token or launch grant.
const channel = new MessageChannel();
const port = channel.port1;
const origin = new URL(location.href).origin;
try {
    const { run } = await import('./client.js');
    const initial = new Promise(resolve => { port.onmessage = event => resolve(event.data); });
    parent.postMessage('portal-ready', origin, [channel.port2]);
    const screen = await initial;
    await run('portal', {
        screen: () => screen,
        subscribe(update) { port.onmessage = ({ data }) => update(data.kind, data.value); },
        request(json) { port.postMessage(JSON.parse(json)); }
    });
    requestAnimationFrame(() => requestAnimationFrame(() => port.postMessage({ action: 'ready' })));
} catch {
    parent.postMessage('portal-failed', origin);
}
