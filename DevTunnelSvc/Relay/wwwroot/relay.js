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

function showPorts(container, name, ports) {
    const published = ports.join(', ') || 'None';
    if (container.dataset.published === published) return false;
    container.dataset.published = published;
    if (!ports.length || list.dataset.browser !== 'true') {
        container.textContent = published;
        return true;
    }
    container.replaceChildren(...ports.map(port => {
        const link = document.createElement('a');
        link.href = `/connect?${new URLSearchParams({ name, port })}`;
        link.target = '_blank';
        link.rel = 'noopener';
        link.title = `Connect to ${name}:${port}`;
        link.setAttribute('aria-label', link.title);
        link.textContent = port;
        return link;
    }));
    return true;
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
    card.querySelector('.state').textContent = hosted ? 'Online' : 'Waiting for host';
    card.classList.toggle('active', hosted);
    card.querySelector('form').hidden = hosted;
    card.querySelector('.connections').textContent = connections.toLocaleString();
    card.querySelector('.traffic').textContent = formatTraffic(bytes);
    if (!showPorts(card.querySelector('.ports'), name, ports)) return;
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
