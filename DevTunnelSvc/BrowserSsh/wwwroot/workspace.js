// Only the embedding dashboard holds a login and can submit antiforgery-protected forms.
const channel = new MessageChannel();
const port = channel.port1;
const origin = new URL(location.href).origin;
try {
    const { run } = await import('./client.js');
    await run('catalog', {
        subscribe(update) {
            port.onmessage = event => update(event.data);
            parent.postMessage('catalog-ready', origin, [channel.port2]);
        },
        request(action, name, number) { port.postMessage({ action, name, number }); }
    });
} catch {
    parent.postMessage('catalog-failed', origin);
    document.body.textContent = 'The workspace could not start. Use the text view.';
}
