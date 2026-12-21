const page = JSON.parse(document.body.dataset.screen);
const ids = document.body.dataset.keys.split(',');
const startup = document.getElementById('startup');
const failure = startup.textContent;
const canAttach = !!window.chrome?.webview && ['connect', 'keys'].includes(page.page);
let channel, timer, snapshot, refreshing = false, submitted = false;

function update(kind, value) {
    channel?.postMessage({ kind, value });
}

function post(url, fields = {}) {
    if (submitted) return;
    const form = document.getElementById('post');
    form.action = url;
    for (const [name, value] of Object.entries(fields)) {
        const field = document.createElement('input');
        field.type = 'hidden';
        field.name = name;
        field.value = value;
        form.append(field);
    }
    submitted = true;
    form.requestSubmit();
}

function account({ action, index, value, protocol }, native = false) {
    if (action === 'home') return location.assign('/');
    if (page.page === 'connect') {
        if (action === 'keys' && page.terminal) return location.assign('/keys');
        if (action !== 'connect' || typeof value !== 'string') return;
        const route = { name: page.name, port: page.port, protocol };
        if (protocol === 'ssh' && page.terminal && Number.isInteger(index) && ids[index])
            post('/connect', { ...route, username: value, key: ids[index], native });
        else if (page.preview && ['http', 'https'].includes(protocol))
            post('/connect', { ...route, address: value });
        return;
    }
    if (page.page !== 'keys' || !Number.isInteger(index)) return;
    if (action === 'add' && typeof value === 'string' && (index === -1 || page.imports[index]))
        post('/keys?handler=Add', { label: value, import: page.imports[index] ?? '' });
    if (action === 'revoke' && ids[index]) post('/keys?handler=Revoke', { id: ids[index] });
    if (action === 'copy' && page.keys[index]?.publicKey) copy(page.keys[index].publicKey);
    if (action === 'forget' && page.hosts[index]) {
        const { name, port } = page.hosts[index];
        post('/keys?handler=Forget', { name, port });
    }
}

async function copy(text) {
    try { await navigator.clipboard.writeText(text); update('status', 'Copied.'); }
    catch { update('error', 'Clipboard unavailable. Select and copy manually.'); }
}

function dashboard({ action, value, index }) {
    if (action === 'keys' && page.terminal) return location.assign('/keys');
    if (action === 'logout' && !page.demo) return post('/?handler=Logout');
    if (action === 'refresh') return refresh();
    if (action === 'create' && typeof value === 'string') return post('/?handler=Create', { name: value });
    if (!snapshot) return;
    if (action === 'copy-command' && snapshot.commands.includes(value)) return copy(value);
    const row = snapshot.rows.find(t => t.name === value);
    if (!row) return;
    if (action === 'delete' && row.canDelete) post('/?handler=Delete', { name: row.name });
    if (action === 'open' && row.ports.some(p => p.enabled && p.number === index)) {
        const link = document.createElement('a');
        link.href = `/connect?${new URLSearchParams({ name: row.name, port: index })}`;
        link.target = '_blank';
        link.rel = 'noopener';
        link.click();
    }
}

const trafficNumber = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });
function traffic(bytes) {
    let unit = bytes === 1 ? 'byte' : 'bytes';
    for (const next of ['KB', 'MB', 'GB']) {
        if (bytes < 1000) break;
        bytes /= 1000;
        unit = next;
    }
    return `${trafficNumber.format(bytes)} ${unit}`;
}

function row({ name, hosted, ports, portTraffic, connections, bytes, expiresAt }) {
    const total = traffic(bytes);
    const clients = connections.toLocaleString();
    const expires = expiresAt ? new Date(expiresAt).toISOString().slice(0, 16).replace('T', ' ') : '-';
    return {
        name, status: hosted ? 'Online' : 'Offline', online: hosted, clients, expires, traffic: total,
        canDelete: !hosted, canHost: false, details: `TCP connections: ${clients}   /   ${total}`,
        ports: (portTraffic ?? ports.map(port => ({ port }))).map(item => ({
            tunnel: name, number: item.port, label: `${name}:${item.port}`,
            traffic: item.bytes == null ? '' : traffic(item.bytes),
            enabled: hosted && ports.includes(item.port) && (page.preview || page.terminal), showViewer: false
        }))
    };
}

async function refresh() {
    if (refreshing) return;
    clearTimeout(timer);
    refreshing = true;
    try {
        const response = await fetch('/?handler=Catalog', { cache: 'no-store' });
        if (response.status === 401) return location.replace('/');
        if (!response.ok) throw new Error();
        const tunnels = await response.json();
        const commands = page.command ? [page.command] : [];
        for (const { name, ports } of tunnels) {
            commands.push(`devtunnelsvc host azure/${name}:${ports[0] ?? 8080}`);
            for (const port of ports) commands.push(`devtunnelsvc connect azure/${name}:${port}`);
        }
        const next = { rows: tunnels.map(row), commands };
        const serialized = JSON.stringify(next);
        if (serialized !== JSON.stringify(snapshot)) update('rows', serialized);
        snapshot = next;
        update('status', page.demo ? 'Synthetic catalog | Choose a port to connect' : `Live | ${tunnels.length} total`);
    } catch { update('status', 'Could not refresh. Retrying...'); }
    finally { refreshing = false; timer = setTimeout(refresh, 5000); }
}

function mount() {
    const frame = document.createElement('iframe');
    function unmount() {
        clearTimeout(deadline);
        window.removeEventListener('message', pair);
        channel?.close();
        frame.remove();
    }
    function unavailable() {
        startup.textContent = failure;
        unmount();
    }
    const deadline = setTimeout(unavailable, 45000);
    function pair(event) {
        if (!frame.isConnected || event.source !== frame.contentWindow || event.origin !== 'null') return;
        if (event.data === 'portal-failed') return unavailable();
        if (event.data !== 'portal-ready' || event.ports.length !== 1) return;
        channel?.close();
        channel = event.ports[0];
        channel.onmessage = ({ data }) => {
            if (!frame.isConnected) return;
            if (data.action === 'ready') {
                clearTimeout(deadline);
                document.body.dataset.ready = 'true';
                if (page.page === 'dashboard') refresh();
            } else if (page.page === 'welcome' && data.action === 'login') location.assign('/login');
            else if (page.page === 'dashboard') dashboard(data);
            else account(data);
        };
        channel.postMessage(document.body.dataset.screen);
    }
    window.addEventListener('message', pair);
    frame.title = 'DevTunnelSvc';
    frame.sandbox = 'allow-scripts';
    if (canAttach) frame.loading = 'lazy';
    frame.src = '/vendor/ui/workspace.html';
    document.getElementById('workspace').append(frame);
    return unmount;
}

let unmount;
if (typeof WebAssembly !== 'undefined') {
    startup.textContent = 'Loading DevTunnelSvc...';
    unmount = mount();
}
if (canAttach) {
    // WebView2 alone is not a native viewer. Only a host that takes over this document can request a ticket.
    let id;
    window.portal = {
        attach() {
            id ??= crypto.randomUUID();
            unmount?.();
            return { id, page };
        },
        submit(expected, request) {
            if (!id || id !== expected) return false;
            account(request, true);
            return true;
        }
    };
}
