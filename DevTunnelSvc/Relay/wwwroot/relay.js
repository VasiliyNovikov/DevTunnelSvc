const list = document.querySelector('#tunnels');
const statusLine = document.querySelector('#status');
const cards = new Map();
const trafficNumber = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });
const workspace = document.querySelector('#workspace');
const textView = document.querySelector('#text-view');
const toggle = document.querySelector('#view-toggle');
const create = document.querySelector('#create');
let catalog, snapshot, timer, refreshing = false;

function changeView(text) {
    textView.hidden = !text;
    workspace.hidden = text;
    toggle.textContent = text ? 'Tunnel workspace' : 'Text view & CLI commands';
}

function handleAction({ data: { action, name, number } }) {
    if (workspace.hidden) return;
    if (action === 'create') return create.showModal();
    if (action === 'refresh') return refresh();
    const card = cards.get(name);
    if (!card) return;
    // Only use links and forms from the current authenticated catalog. The
    // sandbox cannot supply a destination, antiforgery token or arbitrary POST.
    if (action === 'connect') {
        const link = [...card.querySelectorAll('.ports a')].find(a => a.textContent === String(number));
        if (link) link.click();
    } else if (action === 'delete' && !card.querySelector('form').hidden && confirm(`Delete ${name} and its history?`)) {
        card.querySelector('form').requestSubmit();
    }
}

function mountWorkspace() {
    const frame = document.createElement('iframe');
    function unavailable() {
        changeView(true);
        toggle.disabled = true;
        toggle.textContent = 'Workspace unavailable - using text view';
        frame.remove();
    }
    const deadline = setTimeout(unavailable, 45000);
    window.addEventListener('message', event => {
        if (!frame.isConnected || event.source !== frame.contentWindow || event.origin !== 'null') return;
        if (event.data === 'catalog-failed') {
            clearTimeout(deadline);
            unavailable();
        } else if (event.data === 'catalog-ready' && event.ports.length === 1) {
            clearTimeout(deadline);
            catalog?.close();
            catalog = event.ports[0];
            catalog.onmessage = handleAction;
            if (snapshot) catalog.postMessage(snapshot);
        }
    });
    toggle.addEventListener('click', () => changeView(textView.hidden));
    frame.title = 'Tunnel workspace';
    frame.sandbox = 'allow-scripts';
    frame.src = '/vendor/ui/workspace.html';
    workspace.append(frame);
}
if (toggle) mountWorkspace();
document.querySelector('#add').addEventListener('click', () => create.showModal());

function formatTraffic(bytes) {
    let amount = bytes;
    let unit = bytes === 1 ? 'byte' : 'bytes';
    for (const nextUnit of ['KB', 'MB', 'GB']) {
        if (amount < 1000) break;
        amount /= 1000;
        unit = nextUnit;
    }
    return `${trafficNumber.format(amount)} ${unit}`;
}

function command(text) {
    const row = document.createElement('div');
    const code = document.createElement('code');
    const copy = document.createElement('button');
    code.textContent = text;
    copy.textContent = 'Copy';
    copy.addEventListener('click', async () => {
        try {
            await navigator.clipboard.writeText(text);
            copy.textContent = 'Copied';
        } catch {
            copy.textContent = 'Select and copy manually';
        }
    });
    row.append(code, copy);
    return row;
}

function portRow(name, port, live) {
    const row = document.createElement('span');
    const number = document.createElement(live && list.dataset.browser === 'true' ? 'a' : 'span');
    number.textContent = port;
    if (number.tagName === 'A') {
        number.href = `/connect?${new URLSearchParams({ name, port })}`;
        number.target = '_blank';
        number.rel = 'noopener';
        number.title = `Connect to ${name}:${port}`;
        number.setAttribute('aria-label', number.title);
        number.addEventListener('click', event => {
            if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
            event.preventDefault();
            window.open(number.href, '_blank', 'popup,noopener');
        });
    }
    const usage = document.createElement('span');
    usage.className = 'port-traffic';
    row.append(number, usage);
    return row;
}

function showPorts(container, { name, hosted, ports }, display) {
    const key = `${hosted}:${ports.join(',')}:${display.map(item => item.number).join(',')}`;
    const changed = container.dataset.published !== key;
    if (changed) {
        container.dataset.published = key;
        container.replaceChildren(...display.map(({ number, enabled }) => portRow(name, number, enabled)));
        if (!display.length) container.textContent = 'None';
    }
    display.forEach(({ traffic }, index) => {
        container.children[index].querySelector('.port-traffic').textContent = traffic;
    });
    return changed;
}

function render(tunnel) {
    const { name, hosted, ports, connections, bytes } = tunnel;
    if (!cards.has(name)) {
        const card = document.querySelector('#tunnel').content.firstElementChild.cloneNode(true);
        card.querySelector('h2').textContent = name;
        card.querySelector('input').value = name;
        cards.set(name, card);
        list.append(card);
    }
    const card = cards.get(name);
    const status = hosted ? 'Online' : 'Offline';
    const label = hosted ? 'Published ports' : 'Last known ports';
    const traffic = formatTraffic(bytes);
    const display = (tunnel.portTraffic ?? ports.map(port => ({ port }))).map(item => ({
        tunnel: name, number: item.port, label: `${name}:${item.port}`,
        traffic: item.bytes == null ? '' : formatTraffic(item.bytes),
        enabled: hosted && ports.includes(item.port) && list.dataset.browser === 'true', showViewer: false
    }));
    card.querySelector('.state').textContent = status;
    card.querySelector('.port-label').textContent = label;
    card.classList.toggle('active', hosted);
    card.querySelector('form').hidden = hosted;
    card.querySelector('.connections').textContent = connections.toLocaleString();
    card.querySelector('.traffic').textContent = traffic;
    if (showPorts(card.querySelector('.ports'), tunnel, display)) {
        const commands = card.querySelector('.commands');
        commands.replaceChildren(command(`devtunnelsvc host azure/${name}:${ports[0] ?? 8080}`));
        for (const port of ports) commands.append(command(`devtunnelsvc connect azure/${name}:${port}`));
    }
    const details = `TCP connections: ${connections.toLocaleString()}   /   ${traffic}   /   ${label}: ${display.length}`;
    return { name, status, details, online: hosted, canHost: false, canDelete: !hosted, ports: display };
}

async function refresh() {
    if (refreshing) return;
    clearTimeout(timer);
    refreshing = true;
    try {
        const response = await fetch('/?handler=Catalog', { cache: 'no-store' });
        if (response.status === 401) {
            location.replace('/');
            return;
        }
        if (!response.ok) throw new Error();
        const tunnels = await response.json();
        for (const [name, card] of cards) {
            if (!tunnels.some(t => t.name === name)) {
                cards.delete(name);
                card.remove();
            }
        }
        const next = JSON.stringify(tunnels.map(render));
        if (next !== snapshot) catalog?.postMessage(next);
        snapshot = next;
        statusLine.textContent = tunnels.length ? `Live | ${tunnels.length} total` : 'No tunnels yet';
    } catch {
        statusLine.textContent = 'Could not refresh. Retrying...';
    } finally { refreshing = false; }
    timer = setTimeout(refresh, 5000);
}

refresh();
