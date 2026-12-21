import { run } from '/vendor/ui/client.js';
import { enableZoom, report } from '/viewer/shared.js';

const tunnels = new Map([
    ['atlas-web', { clients: '2', traffic: '4.13 KB', ports: [[8080, '4.13 KB']] }],
    ['demo-api', { clients: '1', traffic: '10.83 MB', ports: [[443, '825 KB'], [8443, '10 MB']] }],
    ['lab-tools', { clients: '3', traffic: '202.63 MB', ports: [[22, '202.63 MB'], [2222, '0 bytes'], [3000, '0 bytes']] }],
    ['sandbox', { clients: '0', traffic: '0 bytes', ports: [], last: [[12345, '0 bytes']] }]
]);

async function workspace() {
    let refresh;
    function render() {
        const rows = [...tunnels].map(([name, { clients, traffic, ports, last }]) => {
            const online = ports.length > 0;
            return {
                name, clients, traffic, status: online ? 'Online' : 'Offline', online,
                canHost: false, canDelete: !online, expires: online ? '-' : '2027-03-15 14:30',
                details: `TCP connections: ${clients}   /   ${traffic}`,
                ports: (last ?? ports).map(([number, usage]) => ({
                    number, tunnel: name, label: `${name}:${number}`,
                    enabled: online, showViewer: false, traffic: usage
                }))
            };
        });
        refresh(JSON.stringify(rows));
    }
    await run('catalog', {
        subscribe(update) { refresh = update; },
        request(action, name, number) {
            if (action === 'connect') {
                const link = document.createElement('a');
                link.href = `/connect?${new URLSearchParams({ name, port: number })}`;
                link.target = '_blank';
                link.rel = 'noopener';
                link.click();
                return;
            }
            if (action === 'create') {
                const value = prompt('New synthetic tunnel name');
                if (!value) return;
                if (!/^[a-z0-9][a-z0-9-]{0,31}$/.test(value) || tunnels.has(value))
                    return report('Enter a unique lowercase tunnel name.', true);
                tunnels.set(value, { clients: '0', traffic: '0 bytes', ports: [] });
            }
            if (action === 'delete' && tunnels.get(name)?.ports.length === 0) tunnels.delete(name);
            render();
        }
    });
    render();
    report('Synthetic catalog | Choose a port to connect');
}

async function terminal() {
    const container = document.querySelector('#surface');
    container.id = 'terminal';
    const input = document.createElement('textarea');
    input.setAttribute('aria-label', 'Simulated shell input');
    container.append(input);
    const { createScreen } = await import('/viewer/screen.js');
    const screen = await createScreen();
    window.addEventListener('pagehide', () => screen.dispose(), { once: true });
    const fonts = Promise.withResolvers();
    await run('terminal', { attach: screen.attach, fit: screen.fit, fontsLoaded: fonts.resolve });
    enableZoom(screen.zoom);
    const write = text => screen.write(new TextEncoder().encode(text));
    const prompt = '\x1b[38;5;80mdemo@lab-tools\x1b[0m:\x1b[94m~\x1b[0m$ ';
    const usage = 'Try: help, status, size, clear. This demo never executes commands.';
    function reply(command) {
        switch (command) {
            case 'help': return usage;
            case 'status': return 'atlas-web:8080    \x1b[92monline\x1b[0m\r\nlab-tools:22      \x1b[92monline\x1b[0m';
            case 'size': return `${screen.cols} columns, ${screen.rows} rows`;
            case 'clear': return '\x1b[2J\x1b[H';
            default: return command ? 'Unknown demo command. Type help.' : '';
        }
    }
    let line = '';
    screen.ready(text => {
        if (text === '\r' || text === '\n') {
            write(`\r\n${reply(line.trim())}\r\n${prompt}`);
            line = '';
        } else if (text === '\x7f' && line) {
            line = line.slice(0, -1);
            write('\b \b');
        } else if (/^[ -~]+$/.test(text) && line.length + text.length <= 256) {
            line += text;
            write(text);
        }
    }, () => {});
    write(`\x1b[1;96mDevTunnelSvc  /  Ghostty terminal\x1b[0m\r\n${usage}\r\n\r\n${prompt}status\r\n${reply('status')}\r\n`);
    write(`\r\nWide characters: \u6f22\u5b57 \u{1f680}\u{1f642}\r\n\r\n${prompt}`);
    if (!await fonts.promise) throw new Error('The demo could not load the terminal fonts.');
    report('Simulated SSH | No remote shell');
}

async function preview() {
    const sample = `<!doctype html><html lang="en"><title>Atlas</title>
        <style>body { background:#122339; color:#f4f8ff; margin:10%; font:20px sans-serif }
        strong { color:#62e1cc } h1 { font-size:52px } button { padding:12px 20px; border:none;
        font-size:18px; background:#62e1cc; border-radius:8px; color:#102035; cursor:pointer }</style>
        <strong>ATLAS-WEB &nbsp; / &nbsp; LOCAL DEMO</strong><h1>Gecko is running.</h1>
        <p>This sample page runs inside Firefox WebAssembly. No network is required.</p>
        <button onclick="this.textContent='Count: '+(++count)">Try the counter</button><script>let count=0;</script>`;
    const { startPreview } = await import('/viewer/browser.js');
    await startPreview('data:text/html;charset=utf-8,' + encodeURIComponent(sample));
    const canvas = document.querySelector('#screen');
    await new Promise((resolve, reject) => {
        function painted() {
            if (document.querySelector('.viewer-status.error')) return reject(new Error('Gecko did not start.'));
            if (!canvas.closest('[hidden]') && canvas.getContext('2d').getImageData(5, 5, 1, 1).data[0] === 18) return resolve();
            requestAnimationFrame(painted);
        }
        painted();
    });
    report('Web preview');
}

try {
    if (!document.body.classList.contains('viewer')) await workspace();
    else if (document.querySelector('#address')) await preview();
    else await terminal();
    requestAnimationFrame(() => requestAnimationFrame(() => { document.body.dataset.ready = 'true'; }));
} catch (error) {
    report('The demo could not start. Check viewer assets and browser support.', true);
    throw error;
}
