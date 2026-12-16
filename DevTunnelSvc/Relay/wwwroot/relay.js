const list = document.querySelector('#tunnels');
const statusLine = document.querySelector('#status');
const cards = new Map();
const trafficNumber = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });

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
    }
    const usage = document.createElement('span');
    usage.className = 'port-traffic';
    row.append(number, usage);
    return row;
}

function showPorts(container, { name, hosted, ports, portTraffic }) {
    const display = portTraffic ?? ports.map(port => ({ port }));
    const key = `${hosted}:${display.map(item => item.port).join(',')}`;
    const changed = container.dataset.published !== key;
    if (changed) {
        container.dataset.published = key;
        container.replaceChildren(...display.map(({ port }) => portRow(name, port, hosted && ports.includes(port))));
        if (!display.length) container.textContent = 'None';
    }
    display.forEach(({ bytes }, index) => {
        container.children[index].querySelector('.port-traffic').textContent = bytes == null ? '' : formatTraffic(bytes);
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
    card.querySelector('.state').textContent = hosted ? 'Online' : 'Offline';
    card.querySelector('.port-label').textContent = hosted ? 'Published ports' : 'Last known ports';
    card.classList.toggle('active', hosted);
    card.querySelector('form').hidden = hosted;
    card.querySelector('.connections').textContent = connections.toLocaleString();
    card.querySelector('.traffic').textContent = formatTraffic(bytes);
    if (!showPorts(card.querySelector('.ports'), tunnel)) return;
    const commands = card.querySelector('.commands');
    commands.replaceChildren(command(`devtunnelsvc host relay/azure/${name}:${ports[0] ?? 8080}`));
    for (const port of ports) commands.append(command(`devtunnelsvc connect relay/azure/${name}:${port}`));
}

async function refresh() {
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
        tunnels.forEach(render);
        statusLine.textContent = tunnels.length ? `Live | ${tunnels.length} total` : 'No tunnels yet';
    } catch {
        statusLine.textContent = 'Could not refresh. Retrying...';
    }
    setTimeout(refresh, 5000);
}

refresh();
