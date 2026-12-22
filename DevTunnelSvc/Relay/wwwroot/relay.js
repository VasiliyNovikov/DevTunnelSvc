let page = JSON.parse(document.body.dataset.screen);
let ids = document.body.dataset.keys.split(',');
const startup = document.getElementById('startup');
const failure = startup.textContent;
const canAttach = !!window.chrome?.webview && ['connect', 'keys'].includes(page.page);
let channel, timer, snapshot, refreshing, navigation, submitted = false;
let revision = 0, displayed = location.href;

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

// Keep the authenticated form and the running XAML frame in place. Key IDs
// and form tokens stay in the parent, and history records only the URL.
async function navigate(url, { fields, back = false } = {}) {
    const request = new AbortController();
    navigation?.abort();
    navigation = request;
    clearTimeout(timer);
    refreshing?.abort();
    refreshing = null;
    try {
        const options = {
            mode: 'same-origin', cache: 'no-store', signal: request.signal,
            headers: { Accept: 'application/json' }
        };
        if (fields) {
            options.method = 'POST';
            options.body = new FormData(document.getElementById('post'));
            for (const [name, value] of Object.entries(fields)) options.body.set(name, value);
        }
        const response = await fetch(url, options);
        if (navigation !== request) return;
        if (response.status === 401) return signedOut();
        const { screen, keyIds, launch } = await response.json();
        if (navigation !== request) return;
        if (response.ok && url === '/connect' && launch)
            return post('/connect/launch', { code: launch });
        if (!response.ok && !screen?.error) throw new Error();
        if (screen.page === 'welcome') return signedOut();
        if (screen.user !== page.user || screen.demo !== page.demo) return location.replace('/');
        if (!back && !fields) history.pushState(null, '', url);
        show(screen, keyIds);
    } catch {
        if (navigation !== request) return;
        if (back) history.replaceState(null, '', displayed);
        update('error', 'Could not load the updated page. Refresh and try again.');
        if (page.page === 'dashboard') timer = setTimeout(refresh, 5000);
    } finally {
        if (navigation === request) navigation = null;
    }
}

function show(screen, keyIds) {
    displayed = location.href;
    page = screen;
    ids = keyIds;
    document.body.dataset.keys = ids.join(',');
    document.body.dataset.screen = JSON.stringify(page);
    document.body.dataset.ready = '';
    channel.postMessage({ kind: 'screen', value: document.body.dataset.screen, revision: ++revision });
}

function signedOut() {
    snapshot = null;
    document.getElementById('post').replaceChildren();
    history.replaceState(null, '', '/');
    show({ page: 'welcome', demo: page.demo }, []);
}

function restoreHistory() {
    if (page.page === 'welcome') history.replaceState(null, '', '/');
    else navigate(location.href, { back: true });
}

window.addEventListener('popstate', () => {
    // Until the frame subscribes it can receive only the initial screen.
    if (channel && !submitted && document.body.dataset.ready) restoreHistory();
});

function account({ action, index, value, protocol }, native = false) {
    const change = (url, fields) => native ? post(url, fields) : navigate(url, { fields });
    if (action === 'home') return navigate('/');
    if (action === 'logout' && page.user) return change('/?handler=Logout', {});
    if (action === 'keys' && page.terminal) return native ? location.assign('/keys') : navigate('/keys');
    if (page.page === 'connect') {
        if (action !== 'connect' || typeof value !== 'string') return;
        const route = { name: page.name, port: page.port, protocol };
        if (protocol === 'ssh' && page.terminal && Number.isInteger(index) && ids[index])
            change('/connect', { ...route, username: value, key: ids[index], native });
        else if (page.preview && ['http', 'https'].includes(protocol))
            change('/connect', { ...route, address: value, native });
        return;
    }
    if (page.page !== 'keys' || !Number.isInteger(index)) return;
    if (action === 'add' && typeof value === 'string' && (index === -1 || page.imports[index]))
        change('/keys?handler=Add', { label: value, import: page.imports[index] ?? '' });
    if (action === 'revoke' && ids[index]) change('/keys?handler=Revoke', { id: ids[index] });
    if (action === 'copy' && page.keys[index]?.publicKey) copy(page.keys[index].publicKey);
    if (action === 'forget' && page.hosts[index]) {
        const { name, port } = page.hosts[index];
        change('/keys?handler=Forget', { name, port });
    }
}

async function copy(text) {
    try {
        await navigator.clipboard.writeText(text);
        if (page.page === 'dashboard') update('copied', text);
        else update('status', 'Public key copied.');
    }
    catch { update('error', 'Clipboard unavailable. Select and copy manually.'); }
}

// A message from the opaque frame is not permission to read the clipboard.
// Keyboard paste stays in the frame; the flyout needs explicit top-level consent.
async function pasteSelection(source, reply, screen) {
    const current = () => source === channel && screen === revision && !navigation && !submitted && page.page !== 'welcome';
    let text = '';
    try {
        if (!current()) return;
        if (!document.hasFocus() || !navigator.userActivation?.isActive)
            return update('error', 'Use Ctrl+V or Command+V to paste.');
        if (confirm('Paste plain text from your clipboard into the selected field?'))
            text = await navigator.clipboard.readText();
    } catch {
        if (current()) update('error', 'Clipboard unavailable. Use Ctrl+V or Command+V to paste.');
    } finally {
        reply.postMessage(current() ? text : '');
        reply.close();
    }
}

function dashboard({ action, value, index }) {
    if (action === 'keys' || action === 'logout') return account({ action });
    if (action === 'refresh') return refresh();
    if (action === 'create' && typeof value === 'string') return navigate('/?handler=Create', { fields: { name: value } });
    if (action === 'copy-command' && typeof value === 'string' &&
        (page.command === value || snapshot?.rows.some(row => row.commands.includes(value)))) return copy(value);
    if (!snapshot) return;
    const row = snapshot.rows.find(t => t.name === value);
    if (!row) return;
    if (action === 'delete' && row.canDelete) return navigate('/?handler=Delete', { fields: { name: row.name } });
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
        commands: [`devtunnelsvc host azure/${name}:${ports[0] ?? 8080}`,
            ...ports.map(port => `devtunnelsvc connect azure/${name}:${port}`)],
        ports: (portTraffic ?? ports.map(port => ({ port }))).map(item => ({
            tunnel: name, number: item.port, label: `${name}:${item.port}`,
            traffic: item.bytes == null ? '' : traffic(item.bytes),
            enabled: hosted && ports.includes(item.port) && (page.preview || page.terminal), showViewer: false
        }))
    };
}

async function refresh() {
    if (page.page !== 'dashboard' || navigation || refreshing) return;
    clearTimeout(timer);
    const request = new AbortController();
    refreshing = request;
    try {
        const response = await fetch('/?handler=Catalog', { cache: 'no-store', signal: request.signal });
        if (request.signal.aborted) return;
        if (response.status === 401) return signedOut();
        if (!response.ok) throw new Error();
        const tunnels = await response.json();
        if (request.signal.aborted) return;
        const next = { rows: tunnels.map(row) };
        const serialized = JSON.stringify(next);
        if (serialized !== JSON.stringify(snapshot)) update('rows', serialized);
        snapshot = next;
        update('status', page.demo ? 'Synthetic catalog | Choose a port to connect' : `Live | ${tunnels.length} total`);
    } catch {
        if (!request.signal.aborted) update('status', 'Could not refresh. Retrying...');
    } finally {
        if (refreshing === request) {
            refreshing = null;
            if (page.page === 'dashboard') timer = setTimeout(refresh, 5000);
        }
    }
}

function mount() {
    const frame = document.createElement('iframe');
    function unmount() {
        clearTimeout(deadline);
        window.removeEventListener('message', pair);
        channel?.close();
        channel = null;
        frame.remove();
    }
    function unavailable() {
        startup.textContent = failure;
        unmount();
    }
    const deadline = setTimeout(() => {
        startup.textContent = 'DevTunnelSvc is still loading. If this continues, refresh the page or check the relay UI assets.';
    }, 45000);
    function pair(event) {
        if (!frame.isConnected || event.source !== frame.contentWindow || event.origin !== 'null') return;
        if (event.data === 'portal-failed') return unavailable();
        if (event.data !== 'portal-ready' || event.ports.length !== 1) return;
        channel?.close();
        channel = event.ports[0];
        revision = 0;
        channel.onmessage = ({ data, ports, target }) => {
            if (data.action === 'paste' && ports.length === 1) return pasteSelection(target, ports[0], data.revision);
            if (!frame.isConnected || submitted || navigation || data.revision !== revision) return;
            if (data.action === 'ready') {
                clearTimeout(deadline);
                document.body.dataset.ready = 'true';
                if (location.href !== displayed) restoreHistory();
                else if (page.page === 'dashboard') refresh();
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
